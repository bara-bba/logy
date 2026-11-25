using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Logy.Core.Asana;

/// <summary>A ticket found on Asana. <see cref="Column"/> is its section on the board, if it is on the board.</summary>
public sealed record AsanaTask(string Key, string Gid, string Name, string Url, string? Column);

/// <summary>One write: a comment on the ticket and, optionally, the board column it should reach.</summary>
public sealed record TicketUpdate(string Key, string CommentHtml, string? Column);

/// <summary>What a batch of updates did, line by line, plus what went wrong.</summary>
public sealed record AsanaOutcome(IReadOnlyList<string> Done, IReadOnlyList<string> Problems)
{
    public bool Ok => Problems.Count == 0;

    public string Summary => string.Join("; ", Done.Concat(Problems));
}

/// <summary>
/// Jira-style ticket flow on an Asana board, through the enterprise-asana-mcp server.
/// Tickets are tasks named <c>[KEY] title</c>; the board's sections are the workflow columns.
/// Every call here is started by a click; the MCP server runs only for that call.
/// </summary>
public sealed partial class AsanaService
{
    public const string InProgress = "In Progress";
    public const string InReview = "In Review";
    public const string Done = "Done";

    /// <summary>Workflow order. A ticket only moves to the right, never back (a late commit must not reopen a Done ticket).</summary>
    public static readonly IReadOnlyList<string> Columns = ["Backlog", "To Do", InProgress, InReview, Done];

    private readonly Func<CancellationToken, Task<IAsanaTransport>> _connect;
    private readonly Func<string?> _board;
    private readonly Dictionary<string, AsanaTask> _tasks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _sections = new(StringComparer.OrdinalIgnoreCase);
    private string? _sectionsBoard;

    /// <param name="connect">Starts an MCP session (real server, or a fake in tests).</param>
    /// <param name="board">Board project GID or Asana URL from settings; empty turns the link off.</param>
    public AsanaService(Func<CancellationToken, Task<IAsanaTransport>> connect, Func<string?> board)
    {
        _connect = connect;
        _board = board;
    }

    public bool Enabled => BoardGid(_board()) is not null;

    /// <summary>
    /// GID from what the user pasted: a bare GID, <c>app.asana.com/1/&lt;ws&gt;/project/&lt;gid&gt;…</c>
    /// or the older <c>app.asana.com/0/&lt;gid&gt;/list</c>.
    /// </summary>
    public static string? BoardGid(string? input)
    {
        input = input?.Trim();
        if (string.IsNullOrEmpty(input))
        {
            return null;
        }

        if (DigitsRegex().IsMatch(input))
        {
            return input;
        }

        var m = ProjectUrlRegex().Match(input);
        if (m.Success)
        {
            return m.Groups[1].Value;
        }

        m = OldUrlRegex().Match(input);
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>Finds tickets by key. Keys that do not exist are left out.</summary>
    public async Task<IReadOnlyDictionary<string, AsanaTask>> ResolveAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        var missing = keys.Where(k => !_tasks.ContainsKey(k)).ToList();
        if (missing.Count > 0)
        {
            await using var s = await _connect(ct);
            await ResolveInAsync(s, missing, ct);
        }

        return keys.Where(_tasks.ContainsKey).ToDictionary(k => k, k => _tasks[k], StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Posts each comment and moves each ticket forward to its column. Goes on after a failed ticket.</summary>
    public async Task<AsanaOutcome> UpdateAsync(IReadOnlyList<TicketUpdate> updates, CancellationToken ct)
    {
        var done = new List<string>();
        var problems = new List<string>();
        if (updates.Count == 0)
        {
            return new AsanaOutcome(done, problems);
        }

        var board = BoardGid(_board()) ?? throw new AsanaException("Asana: set the board in Settings first");
        await using var s = await _connect(ct);
        await ResolveInAsync(s, updates.Select(u => u.Key).Distinct().ToList(), ct, refresh: true);
        foreach (var u in updates)
        {
            if (!_tasks.TryGetValue(u.Key, out var task))
            {
                problems.Add($"{u.Key} not found");
                continue;
            }

            try
            {
                await s.CallAsync("asana___CreateTaskStory", new Dictionary<string, string>
                {
                    ["task_gid"] = task.Gid,
                    ["html_text"] = u.CommentHtml,
                }, ct);

                var moved = "";
                if (u.Column is { } col && ShouldMove(task.Column, col))
                {
                    var section = await SectionAsync(s, board, col, ct);
                    if (section is null)
                    {
                        problems.Add($"board has no \"{col}\" column");
                    }
                    else
                    {
                        await s.CallAsync("asana___AddTaskToSection", new Dictionary<string, string>
                        {
                            ["section_gid"] = section,
                            ["task"] = task.Gid,
                        }, ct);
                        _tasks[u.Key] = task with { Column = col };
                        moved = $" → {col}";
                    }
                }

                done.Add($"{u.Key}{moved}");
            }
            catch (AsanaException ex)
            {
                problems.Add($"{u.Key}: {ex.Message}");
            }
        }

        return new AsanaOutcome(done, problems);
    }

    /// <summary>True when <paramref name="target"/> is further right than <paramref name="current"/> (or current is unknown).</summary>
    public static bool ShouldMove(string? current, string target)
    {
        var from = IndexOf(current);
        var to = IndexOf(target);
        return to >= 0 && to > from;
    }

    private static int IndexOf(string? column) =>
        column is null ? -1 : Columns.ToList().FindIndex(c => c.Equals(column, StringComparison.OrdinalIgnoreCase));

    private async Task ResolveInAsync(IAsanaTransport s, IReadOnlyList<string> keys, CancellationToken ct, bool refresh = false)
    {
        var board = BoardGid(_board());
        var todo = refresh ? keys.ToList() : keys.Where(k => !_tasks.ContainsKey(k)).ToList();
        if (todo.Count == 0)
        {
            return;
        }

        // 1. The board itself: one call gives name, link and column of every top-level ticket.
        if (board is not null)
        {
            var list = await s.CallAsync("asana___GetTasksFromProject", new Dictionary<string, string>
            {
                ["project_gid"] = board,
                ["opt_fields"] = "name,permalink_url,memberships.section.name,memberships.project.gid",
            }, ct);
            foreach (var t in Data(list))
            {
                var name = t?["name"]?.ToString();
                foreach (var key in todo.Where(k => TicketRefs.NameHasKey(name, k)).ToList())
                {
                    _tasks[key] = new AsanaTask(key, t!["gid"]!.ToString(), name!, t["permalink_url"]?.ToString() ?? "", ColumnOn(t, board));
                    todo.Remove(key);
                }
            }
        }

        // 2. Subtasks are not listed on the board: search the workspace by key.
        foreach (var key in todo)
        {
            var hits = await s.CallAsync("asana___AsanaSearch", new Dictionary<string, string>
            {
                ["query"] = key,
                ["resource_type"] = "task",
                ["count"] = "10",
            }, ct);
            var hit = Data(hits).FirstOrDefault(t => TicketRefs.NameHasKey(t?["name"]?.ToString(), key));
            if (hit is null)
            {
                continue;
            }

            var gid = hit["gid"]!.ToString();
            var details = await s.CallAsync("asana___GetTaskDetails", new Dictionary<string, string>
            {
                ["task_gid"] = gid,
                ["opt_fields"] = "name,permalink_url,memberships.section.name,memberships.project.gid",
            }, ct);
            var d = details?["data"] ?? hit;
            _tasks[key] = new AsanaTask(key, gid, d["name"]?.ToString() ?? key, d["permalink_url"]?.ToString() ?? "",
                board is null ? null : ColumnOn(d, board));
        }
    }

    private async Task<string?> SectionAsync(IAsanaTransport s, string board, string column, CancellationToken ct)
    {
        if (_sectionsBoard != board)
        {
            _sections.Clear();
            var list = await s.CallAsync("asana___GetProjectSections", new Dictionary<string, string> { ["project_gid"] = board }, ct);
            foreach (var sec in Data(list))
            {
                if (sec?["name"]?.ToString() is { } n && sec["gid"]?.ToString() is { } g)
                {
                    _sections.TryAdd(n.Trim(), g);
                }
            }

            _sectionsBoard = board;
        }

        return _sections.GetValueOrDefault(column);
    }

    private static string? ColumnOn(JsonNode? task, string board) =>
        (task?["memberships"] as JsonArray ?? [])
        .Where(m => m?["project"]?["gid"]?.ToString() is null || m["project"]!["gid"]!.ToString() == board)
        .Select(m => m?["section"]?["name"]?.ToString())
        .Where(n => n is not null && IndexOf(n) >= 0)
        .OrderByDescending(IndexOf)
        .FirstOrDefault();

    private static IEnumerable<JsonNode?> Data(JsonNode? response) =>
        response?["data"] as JsonArray ?? (IEnumerable<JsonNode?>)[];

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex DigitsRegex();

    [GeneratedRegex(@"/project/(\d+)")]
    private static partial Regex ProjectUrlRegex();

    [GeneratedRegex(@"asana\.com/0/(\d+)")]
    private static partial Regex OldUrlRegex();
}

/// <summary>Comment text in Asana's rich-text XML (only body, strong, a, code are used).</summary>
public static class AsanaComments
{
    public static string Commit(string repo, string shortHash, string subject, string author, string? url, string host) =>
        Body($"<strong>Commit</strong> {Link(shortHash, url)} in {E(repo)} ({E(host)}) by {E(author)}: {E(subject)}");

    public static string PullCreated(string repo, string id, string title, string source, string target, string? url) =>
        Body($"<strong>Pull request</strong> {Link("#" + id, url)} opened in {E(repo)}: {E(title)} <code>{E(source)}</code> → <code>{E(target)}</code>");

    public static string PullMerged(string repo, string id, string title, string target, string? url) =>
        Body($"<strong>Merged</strong> {Link("#" + id, url)} into <code>{E(target)}</code> in {E(repo)}: {E(title)}");

    private static string Body(string inner) => $"<body>{inner}</body>";

    private static string Link(string text, string? url)
    {
        var t = E(text);
        return url is not null && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? $"<a href=\"{E(url)}\">{t}</a>"
            : t;
    }

    private static string E(string s) => WebUtility.HtmlEncode(s);
}
