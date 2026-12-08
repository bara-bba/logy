using System.Text.RegularExpressions;

namespace Logy.Core.Asana;

/// <summary>What a commit line asks for: <c>asana:</c> links work in progress, <c>closes:</c> marks it ready for review.</summary>
public enum TicketVerb
{
    Link,
    Close,
}

/// <summary>One ticket key found in a commit message, e.g. <c>DEMO-4</c>.</summary>
public sealed record TicketRef(string Key, TicketVerb Verb);

/// <summary>
/// Finds ticket lines in commit messages and pull request text:
/// <code>
/// asana: DEMO-2
/// closes: DEMO-4, DEMO-5
/// </code>
/// One line per verb; several keys may share a line. Case does not matter, keys come back upper-case.
/// </summary>
public static partial class TicketRefs
{
    [GeneratedRegex(@"^[ \t]*(asana|closes)[ \t]*:[ \t]*(.+?)[ \t]*$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex LineRegex();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9]*-\d+$")]
    private static partial Regex KeyRegex();

    /// <summary>Keys in order of first appearance. <c>closes</c> wins when a key appears with both verbs.</summary>
    public static IReadOnlyList<TicketRef> Parse(string? text)
    {
        var found = new List<TicketRef>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return found;
        }

        foreach (Match m in LineRegex().Matches(text.Replace("\r", "")))
        {
            var verb = m.Groups[1].Value.Equals("closes", StringComparison.OrdinalIgnoreCase) ? TicketVerb.Close : TicketVerb.Link;
            foreach (var raw in m.Groups[2].Value.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (!KeyRegex().IsMatch(raw))
                {
                    continue;
                }

                var key = raw.ToUpperInvariant();
                var i = found.FindIndex(r => r.Key == key);
                if (i < 0)
                {
                    found.Add(new TicketRef(key, verb));
                }
                else if (verb == TicketVerb.Close)
                {
                    found[i] = found[i] with { Verb = TicketVerb.Close };
                }
            }
        }

        return found;
    }

    /// <summary>Distinct keys across several texts (commit messages, PR title and description).</summary>
    public static IReadOnlyList<string> Keys(IEnumerable<string?> texts) =>
        texts.SelectMany(Parse).Select(r => r.Key).Distinct().ToList();

    [GeneratedRegex(@"^\s*\[([A-Za-z][A-Za-z0-9]*-\d+)\]\s*(.*)$", RegexOptions.Singleline)]
    private static partial Regex NameRegex();

    /// <summary><c>[IBOT-1] Feature: grey 0/n</c> gives (IBOT-1, "Feature: grey 0/n"); no key gives (null, name).</summary>
    public static (string? Key, string Title) SplitName(string? taskName)
    {
        var m = NameRegex().Match(taskName ?? "");
        return m.Success ? (m.Groups[1].Value.ToUpperInvariant(), m.Groups[2].Value.Trim()) : (null, (taskName ?? "").Trim());
    }

    /// <summary>True when an Asana task name starts with the key in brackets: <c>[DEMO-4] Bug: …</c>.</summary>
    public static bool NameHasKey(string? taskName, string key) =>
        taskName is not null && taskName.TrimStart().StartsWith($"[{key}]", StringComparison.OrdinalIgnoreCase);
}
