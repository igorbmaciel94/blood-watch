using System.Security.Cryptography;
using System.Text;
using BloodWatch.Api.Contracts;
using BloodWatch.Api.Options;
using BloodWatch.Api.Services;
using BloodWatch.Copilot;
using BloodWatch.Copilot.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BloodWatch.Api.Copilot;

public sealed class CopilotService(
    CopilotAnalyticsTools analyticsTools,
    CopilotGuardrailEvaluator guardrailEvaluator,
    CopilotIntentRouter intentRouter,
    CopilotBriefingCache briefingCache,
    ILLMClient llmClient,
    IOptions<CopilotOptions> copilotOptions,
    ILogger<CopilotService> logger,
    Infrastructure.Persistence.BloodWatchDbContext dbContext) : ICopilotService
{
    private const string LastDay = "last 24 hours";

    // What the gateway enforces on the answer. Its validator needs a bound on every list.
    private static readonly object AnswerSchema = new
    {
        type = "object",
        properties = new
        {
            shortAnswer = new { type = "string" },
            summaryBullets = new { type = "array", items = new { type = "string" }, maxItems = 6 },
        },
        required = new[] { "shortAnswer", "summaryBullets" },
        additionalProperties = false,
    };

    private const string SystemPrompt = """
You are BloodWatch Copilot. BloodWatch monitors public blood reserve statuses and is informational only.
Rules:
- Never give medical advice.
- Severity order is: critical > warning > watch > normal > unknown.
- Use only the EVIDENCE in the message. Its counts, dates and statuses were computed by the application: copy them as written and do not compute new ones.
- A line "and N more not listed" means items were left out for space. The totals in each heading still count them.
- If the evidence does not answer the request, say that clearly.
- Answer in the language of the request, English or Portuguese.
Return valid JSON only with this schema:
{
  "shortAnswer": "one or two sentences",
  "summaryBullets": ["up to six short bullets"]
}
""";

    private readonly CopilotAnalyticsTools _analyticsTools = analyticsTools;
    private readonly CopilotGuardrailEvaluator _guardrailEvaluator = guardrailEvaluator;
    private readonly CopilotIntentRouter _intentRouter = intentRouter;
    private readonly CopilotBriefingCache _briefingCache = briefingCache;
    private readonly ILLMClient _llmClient = llmClient;
    private readonly CopilotOptions _options = copilotOptions.Value;
    private readonly ILogger<CopilotService> _logger = logger;
    private readonly Infrastructure.Persistence.BloodWatchDbContext _dbContext = dbContext;

    public async Task<ServiceResult<CopilotAnswerResponse>> AskAsync(CopilotAskRequest request, CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
        {
            return ServiceResult<CopilotAnswerResponse>.Failure(
                StatusCodes.Status503ServiceUnavailable,
                "Service unavailable",
                "Copilot is disabled.");
        }

        var question = Normalize(request.Question);
        if (question is null)
        {
            return ServiceResult<CopilotAnswerResponse>.Failure(
                StatusCodes.Status400BadRequest,
                "Bad request",
                "Field 'question' is required.");
        }

        var guardrailFailure = _guardrailEvaluator.Evaluate(question, _options.Guardrails);
        if (guardrailFailure is not null)
        {
            LogInteraction(question, Array.Empty<string>(), "n/a", null, 0, DateTime.UtcNow, "rejected");

            return ServiceResult<CopilotAnswerResponse>.Failure(
                StatusCodes.Status400BadRequest,
                "Bad request",
                guardrailFailure);
        }

        var sourceKey = Normalize(request.Source) ?? Normalize(_options.DefaultSource)!;
        var source = await _analyticsTools.ResolveSourceAsync(sourceKey, cancellationToken);
        if (source is null)
        {
            return ServiceResult<CopilotAnswerResponse>.Failure(
                StatusCodes.Status404NotFound,
                "Not found",
                $"Source '{sourceKey}' was not found.");
        }

        var queryIds = _intentRouter.SelectQueryIds(question);
        var nowUtc = DateTime.UtcNow;

        var toolOutputs = await ExecuteQuerySetAsync(
            source,
            queryIds,
            nowUtc.AddHours(-24),
            nowUtc,
            cancellationToken);

        return ServiceResult<CopilotAnswerResponse>.Success(await GenerateAnswerAsync(
            question,
            toolOutputs,
            CopilotEvidence.Build(source.SourceKey, toolOutputs, LastDay),
            cancellationToken));
    }

    public async Task<ServiceResult<CopilotBriefingResponse>> GetDailyBriefingAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
        {
            return ServiceResult<CopilotBriefingResponse>.Failure(
                StatusCodes.Status503ServiceUnavailable,
                "Service unavailable",
                "Copilot is disabled.");
        }

        var sourceKey = Normalize(_options.DefaultSource)!;
        var source = await _analyticsTools.ResolveSourceAsync(sourceKey, cancellationToken);
        if (source is null)
        {
            return ServiceResult<CopilotBriefingResponse>.Failure(
                StatusCodes.Status404NotFound,
                "Not found",
                $"Source '{sourceKey}' was not found.");
        }

        var windowEndUtc = DateTime.UtcNow;
        var windowStartUtc = windowEndUtc.AddHours(-24);

        var toolOutputs = await ExecuteQuerySetAsync(
            source,
            CopilotConstants.AllQueryIds,
            windowStartUtc,
            windowEndUtc,
            cancellationToken);

        var evidence = CopilotEvidence.Build(source.SourceKey, toolOutputs, LastDay);

        return await _briefingCache.GetOrCreateAsync("daily", source.SourceKey, evidence.Text, async () =>
        {
            var answer = await GenerateAnswerAsync(
                $"Generate a daily operational briefing for source {source.SourceKey} in the last 24 hours.",
                toolOutputs,
                evidence,
                cancellationToken);

            return ServiceResult<CopilotBriefingResponse>.Success(new CopilotBriefingResponse(
                BriefingType: "daily",
                WindowStartUtc: windowStartUtc,
                WindowEndUtc: windowEndUtc,
                Answer: answer));
        }, cancellationToken);
    }

    public async Task<ServiceResult<CopilotBriefingResponse>> GetWeeklyBriefingAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
        {
            return ServiceResult<CopilotBriefingResponse>.Failure(
                StatusCodes.Status503ServiceUnavailable,
                "Service unavailable",
                "Copilot is disabled.");
        }

        var sourceKey = Normalize(_options.DefaultSource)!;
        var source = await _analyticsTools.ResolveSourceAsync(sourceKey, cancellationToken);
        if (source is null)
        {
            return ServiceResult<CopilotBriefingResponse>.Failure(
                StatusCodes.Status404NotFound,
                "Not found",
                $"Source '{sourceKey}' was not found.");
        }

        var windowEndUtc = DateTime.UtcNow;
        var windowStartUtc = await ResolveWeeklyWindowStartUtcAsync(source.SourceId, windowEndUtc, cancellationToken);

        var toolOutputs = await ExecuteQuerySetAsync(
            source,
            CopilotConstants.AllQueryIds,
            windowStartUtc,
            windowEndUtc,
            cancellationToken);

        var evidence = CopilotEvidence.Build(
            source.SourceKey,
            toolOutputs,
            $"since {windowStartUtc:yyyy-MM-dd}");

        return await _briefingCache.GetOrCreateAsync("weekly", source.SourceKey, evidence.Text, async () =>
        {
            var answer = await GenerateAnswerAsync(
                $"Generate a weekly operational briefing for source {source.SourceKey} in the selected weekly window.",
                toolOutputs,
                evidence,
                cancellationToken);

            return ServiceResult<CopilotBriefingResponse>.Success(new CopilotBriefingResponse(
                BriefingType: "weekly",
                WindowStartUtc: windowStartUtc,
                WindowEndUtc: windowEndUtc,
                Answer: answer));
        }, cancellationToken);
    }

    private async Task<DateTime> ResolveWeeklyWindowStartUtcAsync(
        Guid sourceId,
        DateTime windowEndUtc,
        CancellationToken cancellationToken)
    {
        var referenceDates = await _dbContext.ReserveHistoryObservations
            .AsNoTracking()
            .Where(entry => entry.SourceId == sourceId)
            .Select(entry => entry.ReferenceDate)
            .Distinct()
            .OrderByDescending(entry => entry)
            .Take(2)
            .ToListAsync(cancellationToken);

        if (referenceDates.Count >= 2)
        {
            return DateTime.SpecifyKind(referenceDates[1].ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);
        }

        return windowEndUtc.AddDays(-7);
    }

    private async Task<IReadOnlyCollection<CopilotToolOutput>> ExecuteQuerySetAsync(
        CopilotSourceContext source,
        IReadOnlyCollection<string> queryIds,
        DateTime windowStartUtc,
        DateTime windowEndUtc,
        CancellationToken cancellationToken)
    {
        var weeks = Math.Clamp(_options.DefaultAnalyticsWeeks, 1, 104);
        var limit = Math.Clamp(_options.DefaultAnalyticsLimit, 5, 1000);

        var outputs = new List<CopilotToolOutput>();

        foreach (var queryId in queryIds.Distinct(StringComparer.Ordinal))
        {
            switch (queryId)
            {
                case CopilotConstants.CurrentCriticalQueryId:
                    outputs.Add(await _analyticsTools.GetCurrentCriticalAsync(source.SourceId, source.SourceKey, cancellationToken));
                    break;
                case CopilotConstants.WeeklyDeltaQueryId:
                    outputs.Add(await _analyticsTools.GetWeeklyDeltaAsync(source.SourceId, source.SourceKey, limit, cancellationToken));
                    break;
                case CopilotConstants.TopDowngradesQueryId:
                    outputs.Add(await _analyticsTools.GetTopDowngradesAsync(source.SourceId, source.SourceKey, weeks, limit, cancellationToken));
                    break;
                case CopilotConstants.UnstableMetricsQueryId:
                    outputs.Add(await _analyticsTools.GetUnstableMetricsAsync(source.SourceId, source.SourceKey, weeks, limit, cancellationToken));
                    break;
                case CopilotConstants.FailedDeliveriesQueryId:
                    outputs.Add(await _analyticsTools.GetFailedDeliveriesAsync(source.SourceId, source.SourceKey, windowStartUtc, windowEndUtc, limit, cancellationToken));
                    break;
                case CopilotConstants.FailingSubscriptionTypesQueryId:
                    outputs.Add(await _analyticsTools.GetFailingSubscriptionTypesAsync(source.SourceId, source.SourceKey, windowStartUtc, windowEndUtc, limit, cancellationToken));
                    break;
            }
        }

        return outputs;
    }

    private async Task<CopilotAnswerResponse> GenerateAnswerAsync(
        string requestDescription,
        IReadOnlyCollection<CopilotToolOutput> toolOutputs,
        CopilotEvidenceDocument evidence,
        CancellationToken cancellationToken)
    {
        var startedAtUtc = DateTime.UtcNow;
        var queryIdsUsed = toolOutputs.Select(output => output.QueryId).Distinct(StringComparer.Ordinal).ToArray();

        // Which results an answer rests on is taken from the queries, never from the model.
        var dataBasis = toolOutputs
            .Select(output => new CopilotDataBasisItem(output.QueryId, output.Description))
            .ToArray();

        var citations = toolOutputs
            .Select(output => new CopilotCitation(
                output.QueryId,
                output.Entries.Select(entry => entry.ResultId).Take(50).ToArray()))
            .ToArray();

        CopilotAnswerResponse Answer(string shortAnswer, IReadOnlyCollection<string> summaryBullets, string model) => new(
            ShortAnswer: shortAnswer,
            SummaryBullets: summaryBullets,
            DataBasis: dataBasis,
            Citations: citations,
            Disclaimer: CopilotConstants.Disclaimer,
            GeneratedAtUtc: DateTime.UtcNow,
            Model: model);

        // The evidence comes first: the engine keeps what it has read, so a second request about the same
        // evidence only has to read the request.
        var userPrompt = $"EVIDENCE\n{evidence.Text}\n\nREQUEST: {requestDescription}";

        try
        {
            var llmResult = await _llmClient.GenerateAsync(
                userPrompt,
                new LLMGenerateOptions(
                    SystemPrompt: SystemPrompt,
                    Temperature: 0.2,
                    MaxTokens: 400,
                    JsonSchema: AnswerSchema),
                cancellationToken);

            var parsed = CopilotResponseParser.Parse(llmResult.Text);
            LogInteraction(requestDescription, queryIdsUsed, llmResult.Model, llmResult.TotalTokens, userPrompt.Length, startedAtUtc, "success");
            return Answer(parsed.ShortAnswer, parsed.SummaryBullets, llmResult.Model);
        }
        catch (LLMClientException ex)
        {
            // Without a model the totals worked out by the application are the answer, and it says so.
            _logger.LogWarning(ex, "Copilot model call failed. Returning the computed summary.");
            LogInteraction(requestDescription, queryIdsUsed, CopilotConstants.ComputedSummaryModel, null, userPrompt.Length, startedAtUtc, "computed_summary");
            return Answer(evidence.ComputedShortAnswer, evidence.ComputedBullets, CopilotConstants.ComputedSummaryModel);
        }
    }

    private void LogInteraction(
        string request,
        IReadOnlyCollection<string> queryIdsUsed,
        string model,
        int? tokenCountEstimate,
        int promptCharacters,
        DateTime startedAtUtc,
        string outcome)
    {
        _logger.LogInformation(
            "Copilot interaction completed. timestampUtc={TimestampUtc} requestHashSha256={RequestHashSha256} queryIdsUsed={QueryIdsUsed} model={Model} tokenCountEstimate={TokenCountEstimate} promptCharacters={PromptCharacters} latencyMs={LatencyMs} outcome={Outcome}",
            DateTime.UtcNow,
            ComputeSha256Hex(request),
            string.Join(',', queryIdsUsed),
            model,
            tokenCountEstimate,
            promptCharacters,
            (long)(DateTime.UtcNow - startedAtUtc).TotalMilliseconds,
            outcome);
    }

    private static string ComputeSha256Hex(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string? Normalize(string? value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? null
            : value.Trim();
    }
}
