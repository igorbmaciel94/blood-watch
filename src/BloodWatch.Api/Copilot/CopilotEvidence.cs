using System.Globalization;
using System.Text;
using BloodWatch.Core.Models;

namespace BloodWatch.Api.Copilot;

/// <summary>
/// What the model reads, and what is answered when no model can be reached.
/// </summary>
public sealed record CopilotEvidenceDocument(
    string Text,
    string ComputedShortAnswer,
    IReadOnlyCollection<string> ComputedBullets);

/// <summary>
/// Writes the results of the analytics queries as short lines of text. Every total, date and severity is worked
/// out here, so the model only has to explain them. When the lines do not fit, the least important are left out
/// and the heading of each section still carries the totals.
/// </summary>
public static class CopilotEvidence
{
    public const int MaxCharacters = 5500;

    private const int MaxReasonLength = 100;

    public static CopilotEvidenceDocument Build(
        string sourceKey,
        IReadOnlyCollection<CopilotToolOutput> toolOutputs,
        string deliveryWindow,
        int maxCharacters = MaxCharacters)
    {
        var sections = toolOutputs
            .Select(output => BuildSection(output, deliveryWindow))
            .Where(section => section is not null)
            .Select(section => section!)
            .ToList();

        var title = $"SOURCE {sourceKey}";
        string Render() => string.Join("\n", new[] { title }.Concat(sections.Select(section => section.Render())));

        // Lines are dropped one at a time from the section that still shows the most.
        var text = Render();
        while (text.Length > maxCharacters)
        {
            var longest = sections.Where(section => section.Shown > 0).MaxBy(section => section.Shown);
            if (longest is null)
            {
                break;
            }

            longest.Shown--;
            text = Render();
        }

        var headings = sections.Select(section => section.Heading).ToArray();
        var shortAnswer = "AI summary unavailable, so this is the summary computed by BloodWatch. "
                          + (headings.FirstOrDefault() ?? "No analytics results were available.");

        return new CopilotEvidenceDocument(text, shortAnswer, headings.Skip(1).ToArray());
    }

    private static Section? BuildSection(CopilotToolOutput output, string deliveryWindow)
    {
        var entries = output.Entries.Select(entry => entry.Data).ToList();

        return output.QueryId switch
        {
            CopilotConstants.CurrentCriticalQueryId => Critical(entries),
            CopilotConstants.WeeklyDeltaQueryId => Changes(entries),
            CopilotConstants.TopDowngradesQueryId => Downgrades(entries),
            CopilotConstants.UnstableMetricsQueryId => Unstable(entries),
            CopilotConstants.FailedDeliveriesQueryId => FailedDeliveries(entries, deliveryWindow),
            CopilotConstants.FailingSubscriptionTypesQueryId => FailingTypes(entries, deliveryWindow),
            _ => null,
        };
    }

    private static Section Critical(List<IReadOnlyDictionary<string, object?>> entries)
    {
        if (entries.Count == 0)
        {
            return new Section("CRITICAL NOW: none.", []);
        }

        var regions = entries
            .GroupBy(Region)
            .OrderByDescending(group => group.Count())
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => $"{group.Key}: {string.Join(", ", group.Select(Metric).Distinct())}")
            .ToList();

        var referenceDate = entries.Select(entry => Text(entry, "referenceDate")).Where(value => value.Length > 0).Max();
        return new Section(
            $"CRITICAL NOW{(referenceDate is null ? string.Empty : $" (reference date {referenceDate})")}: "
            + $"{Count(entries.Count, "region-metric pair")} in {Count(regions.Count, "region")}.",
            regions);
    }

    private static Section Changes(List<IReadOnlyDictionary<string, object?>> entries)
    {
        if (entries.Count == 0)
        {
            return new Section("STATUS CHANGES since the previous reference date: none.", []);
        }

        var changes = entries
            .Select(entry =>
            {
                var previous = Text(entry, "previousStatusKey");
                var current = Text(entry, "currentStatusKey");
                var direction = Math.Sign(Severity(current) - Severity(previous));
                var known = Severity(current) > 0 && Severity(previous) > 0;
                return new
                {
                    Order = known ? -direction : 2,
                    Severity = Severity(current),
                    Label = !known ? "changed" : direction > 0 ? "worse" : direction < 0 ? "better" : "same severity",
                    Line = $"{Region(entry)} {Metric(entry)}: {previous} -> {current}",
                };
            })
            .OrderBy(change => change.Order)
            .ThenByDescending(change => change.Severity)
            .ThenBy(change => change.Line, StringComparer.Ordinal)
            .ToList();

        var totals = changes
            .GroupBy(change => change.Label)
            .OrderBy(group => group.Min(change => change.Order))
            .Select(group => $"{group.Count()} {group.Key}");

        return new Section(
            $"STATUS CHANGES from {Text(entries[0], "previousReferenceDate")} to {Text(entries[0], "currentReferenceDate")}: "
            + $"{entries.Count} ({string.Join(", ", totals)}).",
            changes.Select(change => $"{change.Line} ({change.Label})").ToList());
    }

    private static Section Downgrades(List<IReadOnlyDictionary<string, object?>> entries)
    {
        if (entries.Count == 0)
        {
            return new Section("DOWNGRADES BY REGION: none in the window.", []);
        }

        var regions = entries.OrderByDescending(entry => Number(entry, "downgrades")).ThenBy(Region, StringComparer.Ordinal).ToList();
        return new Section(
            $"DOWNGRADES BY REGION {Window(entries[0])}: {Count(regions.Sum(entry => Number(entry, "downgrades")), "downgrade")} "
            + $"in {Count(regions.Count, "region")}.",
            regions.Select(entry => $"{Region(entry)}: {Number(entry, "downgrades")}").ToList());
    }

    private static Section Unstable(List<IReadOnlyDictionary<string, object?>> entries)
    {
        if (entries.Count == 0)
        {
            return new Section("UNSTABLE METRICS: none in the window.", []);
        }

        var metrics = entries.OrderByDescending(entry => Number(entry, "transitions")).ThenBy(Region, StringComparer.Ordinal).ToList();
        return new Section(
            $"UNSTABLE METRICS {Window(entries[0])}: the {Count(metrics.Count, "region-metric pair")} that changed status most often.",
            metrics.Select(entry => $"{Region(entry)} {Metric(entry)}: {Count(Number(entry, "transitions"), "status change")}").ToList());
    }

    private static Section FailedDeliveries(List<IReadOnlyDictionary<string, object?>> entries, string deliveryWindow)
    {
        if (entries.Count == 0)
        {
            return new Section($"FAILED DELIVERIES ({deliveryWindow}): none.", []);
        }

        var statuses = entries
            .GroupBy(entry => Text(entry, "status"))
            .OrderByDescending(group => group.Count())
            .Select(group => $"{group.Key} {group.Count()}");

        // The same failure repeated is one line with a count. Identifiers of deliveries and events are left out.
        var reasons = entries
            .GroupBy(entry => (Type: Text(entry, "subscriptionType"), Status: Text(entry, "status"), Reason: Reason(entry)))
            .OrderByDescending(group => group.Count())
            .ThenBy(group => group.Key.Type, StringComparer.Ordinal)
            .Select(group =>
                $"{group.Key.Type}, {group.Key.Status}, {group.Count()}x, up to {Count(group.Max(entry => Number(entry, "attemptCount")), "attempt")}: {group.Key.Reason}")
            .ToList();

        return new Section(
            $"FAILED DELIVERIES ({deliveryWindow}): the latest {entries.Count}, by status: {string.Join(", ", statuses)}.",
            reasons);
    }

    private static Section FailingTypes(List<IReadOnlyDictionary<string, object?>> entries, string deliveryWindow)
    {
        if (entries.Count == 0)
        {
            return new Section($"FAILED DELIVERIES BY CHANNEL TYPE ({deliveryWindow}): none.", []);
        }

        var types = entries.OrderByDescending(entry => Number(entry, "failedCount")).ToList();
        return new Section(
            $"FAILED DELIVERIES BY CHANNEL TYPE ({deliveryWindow}): {types.Sum(entry => Number(entry, "failedCount"))} in total.",
            types.Select(entry => $"{Text(entry, "typeKey")}: {Number(entry, "failedCount")}").ToList());
    }

    private static string Window(IReadOnlyDictionary<string, object?> entry)
    {
        return $"from {Text(entry, "fromReferenceDate")} to {Text(entry, "toReferenceDate")} ({Count(Number(entry, "weeks"), "week")})";
    }

    private static string Region(IReadOnlyDictionary<string, object?> entry)
    {
        var name = Text(entry, "regionName");
        return name.Length > 0 ? name : Text(entry, "regionKey");
    }

    // "blood-group-o-minus" is written as "O-".
    private static string Metric(IReadOnlyDictionary<string, object?> entry)
    {
        var metric = Text(entry, "metric");
        const string prefix = "blood-group-";
        if (!metric.StartsWith(prefix, StringComparison.Ordinal))
        {
            return metric;
        }

        var group = metric[prefix.Length..];
        var sign = group.EndsWith("-minus", StringComparison.Ordinal) ? "-" : group.EndsWith("-plus", StringComparison.Ordinal) ? "+" : null;
        return sign is null ? metric : group[..group.LastIndexOf('-')].ToUpperInvariant() + sign;
    }

    private static string Reason(IReadOnlyDictionary<string, object?> entry)
    {
        var reason = string.Join(' ', Text(entry, "reason").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return reason.Length > MaxReasonLength ? reason[..MaxReasonLength] + "..." : reason;
    }

    private static int Severity(string statusKey)
    {
        return ReserveStatusCatalog.NormalizeKey(statusKey) switch
        {
            ReserveStatusCatalog.Critical => 4,
            ReserveStatusCatalog.Warning => 3,
            ReserveStatusCatalog.Watch => 2,
            ReserveStatusCatalog.Normal => 1,
            _ => 0,
        };
    }

    private static string Text(IReadOnlyDictionary<string, object?> entry, string key)
    {
        return entry.TryGetValue(key, out var value) && value is not null
            ? Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty
            : string.Empty;
    }

    private static int Number(IReadOnlyDictionary<string, object?> entry, string key)
    {
        return int.TryParse(Text(entry, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : 0;
    }

    private static string Count(int number, string noun)
    {
        return $"{number} {noun}{(number == 1 ? string.Empty : "s")}";
    }

    private sealed class Section(string heading, List<string> lines)
    {
        public string Heading { get; } = heading;

        public int Shown { get; set; } = lines.Count;

        public string Render()
        {
            var text = new StringBuilder(Heading);
            foreach (var line in lines.Take(Shown))
            {
                text.Append("\n- ").Append(line);
            }

            if (Shown < lines.Count)
            {
                text.Append("\n- and ").Append(lines.Count - Shown).Append(" more not listed");
            }

            return text.ToString();
        }
    }
}
