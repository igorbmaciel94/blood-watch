using System.Globalization;
using System.Text;

namespace BloodWatch.Api.Copilot;

/// <summary>
/// Chooses the analytics queries for a question, asked in English or in Portuguese, by the words in it.
/// </summary>
public sealed class CopilotIntentRouter
{
    // Portuguese terms are word stems without accents: "mudanca", "mudou" and "mudaram" all contain "mud".
    private static readonly string[] ChangeTerms =
    [
        "change", "changed", "delta", "since last", "last week",
        "mud", "alter", "variac", "semana passada", "desde",
    ];

    private static readonly string[] InstabilityTerms =
    [
        "downgrade", "unstable", "instability", "volatile", "transitions",
        "pior", "rebaix", "desceu", "desceram", "instav", "instabil", "volat", "transic", "oscil",
    ];

    private static readonly string[] DeliveryTerms =
    [
        "delivery", "deliveries", "notification", "notifications", "failed", "fail", "subscription types",
        "entreg", "notific", "falh", "envio", "assinatura", "subscric", "canal", "canais",
    ];

    public IReadOnlyCollection<string> SelectQueryIds(string question)
    {
        var normalized = RemoveAccents(question.Trim().ToLowerInvariant());
        var queryIds = new HashSet<string>(StringComparer.Ordinal)
        {
            CopilotConstants.CurrentCriticalQueryId,
        };

        if (ContainsAny(normalized, ChangeTerms))
        {
            queryIds.Add(CopilotConstants.WeeklyDeltaQueryId);
        }

        if (ContainsAny(normalized, InstabilityTerms))
        {
            queryIds.Add(CopilotConstants.TopDowngradesQueryId);
            queryIds.Add(CopilotConstants.UnstableMetricsQueryId);
        }

        if (ContainsAny(normalized, DeliveryTerms))
        {
            queryIds.Add(CopilotConstants.FailedDeliveriesQueryId);
            queryIds.Add(CopilotConstants.FailingSubscriptionTypesQueryId);
        }

        if (queryIds.Count == 1)
        {
            queryIds.Add(CopilotConstants.WeeklyDeltaQueryId);
            queryIds.Add(CopilotConstants.UnstableMetricsQueryId);
        }

        return queryIds.ToArray();
    }

    private static bool ContainsAny(string value, string[] terms)
    {
        return terms.Any(term => value.Contains(term, StringComparison.Ordinal));
    }

    private static string RemoveAccents(string value)
    {
        var text = new StringBuilder(value.Length);
        foreach (var character in value.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
            {
                text.Append(character);
            }
        }

        return text.ToString().Normalize(NormalizationForm.FormC);
    }
}
