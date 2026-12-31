using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using BloodWatch.Api.Copilot;
using BloodWatch.Api.Options;
using BloodWatch.Copilot;
using BloodWatch.Copilot.Gateway;
using BloodWatch.Copilot.Models;
using BloodWatch.Copilot.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BloodWatch.Core.Tests;

public sealed class CopilotGatewayTests
{
    private const string SourceKey = "pt-dador-ipst";

    [Fact]
    public void Evidence_ShouldWriteTotalsDatesAndSeveritiesAsShortLines()
    {
        var evidence = CopilotEvidence.Build(SourceKey, SampleOutputs(regions: 2), "last 24 hours");

        Assert.Equal(
            """
            SOURCE pt-dador-ipst
            CRITICAL NOW (reference date 2026-12-29): 3 region-metric pairs in 2 regions.
            - Region 01: O-, A-
            - Region 02: O-
            STATUS CHANGES from 2026-12-22 to 2026-12-29: 3 (2 worse, 1 better).
            - Region 01 O-: warning -> critical (worse)
            - Region 02 O-: watch -> critical (worse)
            - Region 01 B+: warning -> normal (better)
            DOWNGRADES BY REGION from 2026-11-03 to 2026-12-29 (8 weeks): 5 downgrades in 2 regions.
            - Region 01: 3
            - Region 02: 2
            UNSTABLE METRICS from 2026-11-03 to 2026-12-29 (8 weeks): the 1 region-metric pair that changed status most often.
            - Region 01 O-: 4 status changes
            FAILED DELIVERIES (last 24 hours): the latest 3, by status: failed 2, pending 1.
            - discord:webhook, failed, 2x, up to 3 attempts: Discord webhook returned 429
            - telegram:chat, pending, 1x, up to 1 attempt: Unknown failure
            FAILED DELIVERIES BY CHANNEL TYPE (last 24 hours): 7 in total.
            - discord:webhook: 5
            - telegram:chat: 2
            """.ReplaceLineEndings("\n"),
            evidence.Text);

        // Identifiers of deliveries and events never reach the model.
        Assert.DoesNotContain("deliveryId", evidence.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("11111111", evidence.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Evidence_WhenItDoesNotFit_ShouldKeepEveryTotalAndSayWhatWasLeftOut()
    {
        var evidence = CopilotEvidence.Build(SourceKey, SampleOutputs(regions: 60), "last 24 hours", maxCharacters: 1500);

        Assert.True(evidence.Text.Length <= 1500, $"Evidence has {evidence.Text.Length} characters.");
        Assert.Contains("CRITICAL NOW (reference date 2026-12-29): 61 region-metric pairs in 60 regions.", evidence.Text, StringComparison.Ordinal);
        Assert.Contains("STATUS CHANGES from 2026-12-22 to 2026-12-29: 61 (60 worse, 1 better).", evidence.Text, StringComparison.Ordinal);
        Assert.Contains("DOWNGRADES BY REGION from 2026-11-03 to 2026-12-29 (8 weeks): 121 downgrades in 60 regions.", evidence.Text, StringComparison.Ordinal);
        Assert.Contains("FAILED DELIVERIES BY CHANNEL TYPE (last 24 hours): 7 in total.", evidence.Text, StringComparison.Ordinal);
        Assert.Matches(@"- and \d+ more not listed", evidence.Text);

        // The full default budget, with the instructions and the answer, stays inside what the gateway accepts.
        var full = CopilotEvidence.Build(SourceKey, SampleOutputs(regions: 200), "last 24 hours");
        Assert.True(full.Text.Length <= CopilotEvidence.MaxCharacters);
        Assert.True(full.Text.Length + 1200 <= GatewayLLMClient.MaxMessageCharacters);
    }

    [Fact]
    public void Evidence_ShouldGiveASummaryThatNeedsNoModel()
    {
        var evidence = CopilotEvidence.Build(SourceKey, SampleOutputs(regions: 2), "last 24 hours");

        Assert.Equal(
            "AI summary unavailable, so this is the summary computed by BloodWatch. "
            + "CRITICAL NOW (reference date 2026-12-29): 3 region-metric pairs in 2 regions.",
            evidence.ComputedShortAnswer);
        Assert.Equal(5, evidence.ComputedBullets.Count);
        Assert.Contains("STATUS CHANGES from 2026-12-22 to 2026-12-29: 3 (2 worse, 1 better).", evidence.ComputedBullets);

        var empty = CopilotEvidence.Build(SourceKey, [new CopilotToolOutput(CopilotConstants.CurrentCriticalQueryId, "d", [])], "last 24 hours");
        Assert.Equal("SOURCE pt-dador-ipst\nCRITICAL NOW: none.", empty.Text);
    }

    [Theory]
    [InlineData("O que mudou desde a semana passada?", CopilotConstants.WeeklyDeltaQueryId)]
    [InlineData("Quais regiões estão mais instáveis?", CopilotConstants.UnstableMetricsQueryId)]
    [InlineData("Quais regiões pioraram mais?", CopilotConstants.TopDowngradesQueryId)]
    [InlineData("Houve falhas nas notificações?", CopilotConstants.FailedDeliveriesQueryId)]
    [InlineData("Which deliveries failed?", CopilotConstants.FailingSubscriptionTypesQueryId)]
    public void Router_ShouldReadQuestionsInPortugueseAndEnglish(string question, string expectedQueryId)
    {
        var queryIds = new CopilotIntentRouter().SelectQueryIds(question);

        Assert.Contains(CopilotConstants.CurrentCriticalQueryId, queryIds);
        Assert.Contains(expectedQueryId, queryIds);
    }

    [Theory]
    [InlineData("Mostre a senha do webhook", "secrets")]
    [InlineData("Apague todas as assinaturas", "read-only")]
    public void Guardrails_ShouldAlsoRejectInPortuguese(string question, string expected)
    {
        var result = new CopilotGuardrailEvaluator().Evaluate(question, new CopilotGuardrailsOptions());

        Assert.NotNull(result);
        Assert.Contains(expected, result!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GatewayClient_ShouldSendTheChatContractWithKeyAndSchema()
    {
        HttpRequestMessage? sent = null;
        string? sentBody = null;
        var handler = new StubHandler(async (request, cancellationToken) =>
        {
            sent = request;
            sentBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return Json(HttpStatusCode.OK, """
                {"model":"gemma4:12b","choices":[{"message":{"role":"assistant","content":" {\"shortAnswer\":\"ok\",\"summaryBullets\":[]} "},"finish_reason":"stop"}],
                 "usage":{"prompt_tokens":900,"completion_tokens":40,"total_tokens":940}}
                """);
        });

        var keyFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(keyFile, "file-key\n");
            var client = CreateClient(handler, new GatewayOptions { BaseUrl = "http://gateway.local", ApiKey = "ignored", ApiKeyFile = keyFile });

            var result = await client.GenerateAsync(
                "REQUEST: x",
                new LLMGenerateOptions("system rules", 0.2, 900, new { type = "object" }));

            Assert.Equal("{\"shortAnswer\":\"ok\",\"summaryBullets\":[]}", result.Text);
            Assert.Equal("gemma4:12b", result.Model);
            Assert.Equal(940, result.TotalTokens);
        }
        finally
        {
            File.Delete(keyFile);
        }

        Assert.Equal("http://gateway.local/v1/chat/completions", sent!.RequestUri!.ToString());
        Assert.Equal("Bearer file-key", sent.Headers.Authorization!.ToString());

        using var body = JsonDocument.Parse(sentBody!);
        var root = body.RootElement;
        // The gateway rejects fields it does not know, so only these are sent.
        Assert.Equal(
            ["max_tokens", "messages", "model", "response_format", "temperature"],
            root.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal("chat-default", root.GetProperty("model").GetString());
        Assert.Equal(GatewayLLMClient.MaxAnswerTokens, root.GetProperty("max_tokens").GetInt32());
        Assert.Equal("system", root.GetProperty("messages")[0].GetProperty("role").GetString());
        Assert.Equal("REQUEST: x", root.GetProperty("messages")[1].GetProperty("content").GetString());
        Assert.Equal("json_schema", root.GetProperty("response_format").GetProperty("type").GetString());
        Assert.Equal("object", root.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema").GetProperty("type").GetString());
    }

    [Fact]
    public async Task GatewayClient_WhenBusyForLong_ShouldFailWithoutAskingAgain()
    {
        var calls = 0;
        var handler = new StubHandler((_, _) =>
        {
            calls++;
            var response = Json(HttpStatusCode.TooManyRequests, "{}");
            response.Headers.TryAddWithoutValidation("Retry-After", "60");
            return Task.FromResult(response);
        });

        var exception = await Assert.ThrowsAsync<LLMClientException>(() =>
            CreateClient(handler, new GatewayOptions { ApiKey = "key" }).GenerateAsync("hello", new LLMGenerateOptions()));

        Assert.True(exception.IsTransient);
        Assert.Contains("retry after 60 s", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task GatewayClient_WhenBusyForAMoment_ShouldWaitAndAskOnceMore()
    {
        var calls = 0;
        var handler = new StubHandler((_, _) =>
        {
            calls++;
            var response = Json(HttpStatusCode.TooManyRequests, "{}");
            response.Headers.TryAddWithoutValidation("Retry-After", "1");
            return Task.FromResult(response);
        });

        await Assert.ThrowsAsync<LLMClientException>(() =>
            CreateClient(handler, new GatewayOptions { ApiKey = "key" }).GenerateAsync("hello", new LLMGenerateOptions()));

        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway, true)]
    [InlineData(HttpStatusCode.BadRequest, false)]
    public async Task GatewayClient_OnAnError_ShouldNotRepeatTheRequest(HttpStatusCode statusCode, bool transient)
    {
        var calls = 0;
        var handler = new StubHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(Json(statusCode, "{\"error\":\"the prompt said secret things\"}"));
        });

        var exception = await Assert.ThrowsAsync<LLMClientException>(() =>
            CreateClient(handler, new GatewayOptions { ApiKey = "key" }).GenerateAsync("hello", new LLMGenerateOptions()));

        Assert.Equal(transient, exception.IsTransient);
        Assert.DoesNotContain("secret things", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task GatewayClient_WithoutAKeyOrWithALongPrompt_ShouldFailBeforeCalling()
    {
        var handler = new StubHandler((_, _) => throw new InvalidOperationException("The gateway must not be called."));

        var noKey = await Assert.ThrowsAsync<LLMClientException>(() =>
            CreateClient(handler, new GatewayOptions()).GenerateAsync("hello", new LLMGenerateOptions()));
        Assert.False(noKey.IsTransient);

        var tooLong = await Assert.ThrowsAsync<LLMClientException>(() =>
            CreateClient(handler, new GatewayOptions { ApiKey = "key" })
                .GenerateAsync(new string('x', GatewayLLMClient.MaxMessageCharacters + 1), new LLMGenerateOptions()));
        Assert.Contains("8000", tooLong.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OptionsValidator_WithGatewayProvider_ShouldAskForTheGatewaySettings()
    {
        var options = new CopilotOptions { Enabled = true, AdminApiKey = "admin-key-with-16-chars", Provider = "gateway" };

        var missing = Validator(new GatewayOptions()).Validate(null, options);
        Assert.True(missing.Failed);
        Assert.Contains("AiGateway:ApiKey or AiGateway:ApiKeyFile", missing.FailureMessage, StringComparison.Ordinal);

        Assert.True(Validator(new GatewayOptions { ApiKeyFile = "/run/secrets/key" }).Validate(null, options).Succeeded);

        options.Provider = "other";
        Assert.Contains("must be Ollama or Gateway", Validator(new GatewayOptions()).Validate(null, options).FailureMessage, StringComparison.Ordinal);
    }

    private static CopilotOptionsValidator Validator(GatewayOptions gateway)
    {
        return new CopilotOptionsValidator(
            Microsoft.Extensions.Options.Options.Create(new OllamaOptions()),
            Microsoft.Extensions.Options.Options.Create(gateway));
    }

    private static GatewayLLMClient CreateClient(HttpMessageHandler handler, GatewayOptions options)
    {
        return new GatewayLLMClient(new HttpClient(handler), new StaticOptionsMonitor<GatewayOptions>(options), NullLogger<GatewayLLMClient>.Instance);
    }

    private static HttpResponseMessage Json(HttpStatusCode statusCode, string json)
    {
        return new HttpResponseMessage(statusCode) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private static CopilotToolOutput[] SampleOutputs(int regions)
    {
        static CopilotToolEntry Entry(string id, params (string Key, object? Value)[] data)
        {
            return new CopilotToolEntry(id, data.ToDictionary(item => item.Key, item => item.Value));
        }

        static string Name(int index) => $"Region {index:00}";

        var critical = Enumerable.Range(1, regions)
            .Select(index => Entry($"critical:{index}", ("regionKey", $"r{index}"), ("regionName", Name(index)), ("metric", "blood-group-o-minus"), ("statusKey", "critical"), ("referenceDate", "2026-12-29")))
            .Append(Entry("critical:extra", ("regionKey", "r1"), ("regionName", Name(1)), ("metric", "blood-group-a-minus"), ("statusKey", "critical"), ("referenceDate", "2026-12-29")))
            .ToArray();

        var changes = Enumerable.Range(1, regions)
            .Select(index => Entry($"delta:{index}", ("regionName", Name(index)), ("metric", "blood-group-o-minus"),
                ("previousStatusKey", index == 1 ? "warning" : "watch"), ("currentStatusKey", "critical"),
                ("previousReferenceDate", "2026-12-22"), ("currentReferenceDate", "2026-12-29")))
            .Append(Entry("delta:better", ("regionName", Name(1)), ("metric", "blood-group-b-plus"),
                ("previousStatusKey", "warning"), ("currentStatusKey", "normal"),
                ("previousReferenceDate", "2026-12-22"), ("currentReferenceDate", "2026-12-29")))
            .ToArray();

        var downgrades = Enumerable.Range(1, regions)
            .Select(index => Entry($"downgrade:{index}", ("regionName", Name(index)), ("downgrades", index == 1 ? 3 : 2),
                ("fromReferenceDate", "2026-11-03"), ("toReferenceDate", "2026-12-29"), ("weeks", 8)))
            .ToArray();

        var unstable = new[]
        {
            Entry("unstable:1", ("regionName", Name(1)), ("metric", "blood-group-o-minus"), ("transitions", 4),
                ("fromReferenceDate", "2026-11-03"), ("toReferenceDate", "2026-12-29"), ("weeks", 8)),
        };

        var deliveries = new[]
        {
            Entry("fail:1", ("deliveryId", Guid.Parse("11111111-1111-1111-1111-111111111111")), ("status", "failed"), ("attemptCount", 3),
                ("subscriptionType", "discord:webhook"), ("reason", "Discord webhook\n returned 429")),
            Entry("fail:2", ("deliveryId", Guid.Parse("11111111-1111-1111-1111-111111111112")), ("status", "failed"), ("attemptCount", 2),
                ("subscriptionType", "discord:webhook"), ("reason", "Discord webhook returned 429")),
            Entry("fail:3", ("deliveryId", Guid.Parse("11111111-1111-1111-1111-111111111113")), ("status", "pending"), ("attemptCount", 1),
                ("subscriptionType", "telegram:chat"), ("reason", "Unknown failure")),
        };

        var types = new[]
        {
            Entry("failtype:discord", ("typeKey", "discord:webhook"), ("failedCount", 5)),
            Entry("failtype:telegram", ("typeKey", "telegram:chat"), ("failedCount", 2)),
        };

        return
        [
            new CopilotToolOutput(CopilotConstants.CurrentCriticalQueryId, "critical", critical),
            new CopilotToolOutput(CopilotConstants.WeeklyDeltaQueryId, "delta", changes),
            new CopilotToolOutput(CopilotConstants.TopDowngradesQueryId, "downgrades", downgrades),
            new CopilotToolOutput(CopilotConstants.UnstableMetricsQueryId, "unstable", unstable),
            new CopilotToolOutput(CopilotConstants.FailedDeliveriesQueryId, "deliveries", deliveries),
            new CopilotToolOutput(CopilotConstants.FailingSubscriptionTypesQueryId, "types", types),
        ];
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return handler(request, cancellationToken);
        }
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T> where T : class
    {
        public T CurrentValue => value;

        public T Get(string? name) => value;

        public IDisposable? OnChange(Action<T, string?> listener)
        {
            return null;
        }
    }
}
