using System.Globalization;
using System.Text.RegularExpressions;

namespace Moko.Publishing;

public sealed record TopicHeatEntry(string Name, double? HeatValue, string? RawHeatText, bool IsNewTopic);

/// <summary>话题候选/灵感列表行的纯文本解析：话题名（首行）与热度（次行或尾部「N万浏览」）互不污染。</summary>
public static partial class TopicHeatParser
{
    private static readonly Regex HeatRegex = new(@"([0-9][0-9,]*(?:\.[0-9]+)?)\s*(亿|万)?\s*(?:次\s*)?(?:浏览|阅读|热度)", RegexOptions.None, TimeSpan.FromMilliseconds(50));

    public static TopicHeatEntry ParseCandidate(string text)
    {
        var raw = text ?? "";
        var lines = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0) return new TopicHeatEntry("", null, null, false);

        string name;
        string tail;
        if (lines.Length > 1)
        {
            name = lines[0].Trim().TrimStart('#').Trim();
            tail = string.Join(" ", lines.Skip(1));
        }
        else
        {
            var single = lines[0];
            var match = HeatRegex.Match(single);
            if (match.Success)
            {
                name = single[..match.Index].Trim().TrimStart('#').Trim();
                tail = single[match.Index..];
            }
            else
            {
                var newIdx = single.IndexOf("新建话题", StringComparison.Ordinal);
                name = (newIdx > 0 ? single[..newIdx] : single).Trim().TrimStart('#').Trim();
                tail = newIdx > 0 ? single[newIdx..] : single;
            }
        }

        bool isNew = tail.Contains("新建话题", StringComparison.Ordinal);
        double? heat = null;
        string? rawHeat = null;
        if (!isNew)
        {
            var heatMatch = HeatRegex.Match(tail);
            if (heatMatch.Success)
            {
                var digits = heatMatch.Groups[1].Value.Replace(",", "", StringComparison.Ordinal);
                if (double.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                {
                    var unit = heatMatch.Groups[2].Value;
                    value *= unit switch { "亿" => 100_000_000d, "万" => 10_000d, _ => 1d };
                    heat = Math.Round(value, 0);
                    rawHeat = heatMatch.Value.Trim();
                }
            }
        }
        return new TopicHeatEntry(name, heat, rawHeat, isNew);
    }

    public static IReadOnlyList<TopicHeatEntry> ParseElements(Observation observation, string selectorKey)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<TopicHeatEntry>();
        foreach (var node in observation.Elements.Where(e => e.Key == selectorKey && e.Safe))
        {
            var entry = ParseCandidate(node.Text ?? node.Value ?? "");
            if (entry.Name.Length == 0 || !seen.Add(entry.Name)) continue;
            result.Add(entry);
        }
        return result;
    }
}
