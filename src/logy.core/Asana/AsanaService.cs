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

/// <summary>An Asana project tickets live in. <see cref="Prefix"/> null = catch-all board.</summary>
public sealed record AsanaProject(string Gid, string Name, string? Prefix);

/// <summary>One card on a board: <c>[IBOT-1] Feature: …</c> splits into key and title.</summary>
public sealed record BoardCard(string Gid, string? Key, string Title, string Url, bool Completed);

/// <summary>One board column (an Asana section) with its cards, in board order.</summary>
public sealed record BoardColumn(string Gid, string Name, IReadOnlyList<BoardCard> Cards);

/// <summary>A repo's Asana board.</summary>
public sealed record AsanaBoard(AsanaProject Project, IReadOnlyList<BoardColumn> Columns);

/// <summary>
/// Jira-style ticket flow on Asana, through the enterprise-asana-mcp server.
/// Settings name one or more portfolios (or a single board). Every project in a portfolio whose
/// description says <c>Key prefix IBOT</c> holds the IBOT-n tickets; tickets are tasks named
/// <c>[KEY] title</c> and the project's board sections are the workflow columns.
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
    private readonly Func<string?> _setting;
    private readonly Dictionary<string, AsanaTask> _tasks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, string>> _sections = [];
    private readonly HashSet<string> _listed = [];
    private List<AsanaProject>? _projects;
    private string? _projectsFor;

    /// <param name="connect">Starts an MCP session (real server, or a fake in tests).</param>
    /// <param name="setting">Portfolio and/or board links or GIDs from settings; empty turns the link off.</param>
    public AsanaService(Func<CancellationToken, Task<IAsanaTransport>> connect, Func<string?> setting)
    {
        _connect = connect;
        _setting = setting;
    }

    public bool Enabled => Targets(_setting()).Count > 0;

    /// <summary>A portfolio or project named in settings.</summary>
    public sealed record Target(string Gid, bool IsPortfolio);

    /// <summary>
    /// Links or GIDs separated by spaces, commas or new lines. <c>…/portfolio/&lt;gid&gt;…</c> is a portfolio,
    /// <c>…/project/&lt;gid&gt;</c> and <c>asana.com/0/&lt;gid&gt;</c> are boards; a bare GID is tried as a portfolio first.
    /// </summary>
    public static IReadOnlyList<Target> Targets(string? input)
    {
        var list = new List<Target>();
        foreach (var part in (input ?? "").Split([' ', ',', ';', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            Match m;
            if ((m = PortfolioUrlRegex().Match(part)).Success)
            {
                list.Add(new Target(m.Groups[1].Value, true));
            }
            else if ((m = ProjectUrlRegex().Match(part)).Success || (m = OldUrlRegex().Match(part)).Success)
            {
                list.Add(new Target(m.Groups[1].Value, false));
            }
            else if (DigitsRegex().IsMatch(part))
            {
                list.Add(new Target(part, true));
            }
        }

        return list.DistinctBy(t => t.Gid).ToList();
    }

    /// <summary>Board GID of a single project link, for older settings and tests. Null for portfolios.</summary>
    public static string? BoardGid(string? input)
    {
        var t = Targets(input);
        if (t.Count == 0)
        {
            return null;
        }

        return t[0].IsPortfolio && !DigitsRegex().IsMatch(input!.Trim()) ? null : t[0].Gid;
    }

    /// <summary><c>Key prefix IBOT</c> in a project description, else null.</summary>
    public static string? PrefixIn(string? notes)
    {
        var m = PrefixRegex().Match(notes ?? "");
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() : null;
    }

    /// <summary>IBOT for IBOT-12.</summary>
    public static string PrefixOf(string key) => key.Contains('-') ? key[..key.LastIndexOf('-')].ToUpperInvariant() : key.ToUpperInvariant();

    /// <summary>The projects found, for the settings hint ("10 projects: IBOT, PORTAL, …").</summary>
    public async Task<IReadOnlyList<AsanaProject>> ProjectsAsync(CancellationToken ct)
    {
        await using var s = await _connect(ct);
        return await LoadProjectsAsync(s, ct, force: true);
    }

    /// <summary>
    /// The board of the project named <c>repo: &lt;repoName&gt;</c> in the settings' portfolios, or null when
    /// there is none. Columns follow the board; an empty "Untitled section" is left out.
    /// </summary>
    public async Task<AsanaBoard?> BoardAsync(string repoName, CancellationToken ct)
    {
        await using var s = await _connect(ct);
        var projects = await LoadProjectsAsync(s, ct, force: true);
        var project = projects.FirstOrDefault(p => p.Name.Equals("repo: " + repoName, StringComparison.OrdinalIgnoreCase));
        if (project is null)
        {
            return null;
        }

        var sections = Data(await s.CallAsync("asana___GetProjectSections",
            new Dictionary<string, string> { ["project_gid"] = project.Gid }, ct))
            .Select(x => (Gid: x?["gid"]?.ToString() ?? "", Name: x?["name"]?.ToString()?.Trim() ?? ""))
            .Where(x => x.Gid.Length > 0).ToList();
        var tasks = await s.CallAsync("asana___GetTasksFromProject", new Dictionary<string, string>
        {
            ["project_gid"] = project.Gid,
            ["opt_fields"] = "name,completed,permalink_url,memberships.section.gid,memberships.project.gid",
        }, ct);

        var cards = sections.ToDictionary(x => x.Gid, _ => new List<BoardCard>());
        foreach (var t in Data(tasks))
        {
            var section = (t?["memberships"] as JsonArray ?? [])
                .Where(m => m?["project"]?["gid"]?.ToString() is null || m["project"]!["gid"]!.ToString() == project.Gid)
                .Select(m => m?["section"]?["gid"]?.ToString())
                .FirstOrDefault(g => g is not null && cards.ContainsKey(g));
            if (section is null || t?["gid"]?.ToString() is not { } gid)
            {
                continue;
            }

            var (key, title) = TicketRefs.SplitName(t["name"]?.ToString());
            cards[section].Add(new BoardCard(gid, key, title, t["permalink_url"]?.ToString() ?? "",
                t["completed"]?.GetValueKind() == System.Text.Json.JsonValueKind.True));
        }

        var columns = sections
            .Where(x => !(x.Name.Equals("Untitled section", StringComparison.OrdinalIgnoreCase) && cards[x.Gid].Count == 0))
            .Select(x => new BoardColumn(x.Gid, x.Name, cards[x.Gid]))
            .ToList();
        _sections[project.Gid] = sections.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Gid, StringComparer.OrdinalIgnoreCase);
        return new AsanaBoard(project, columns);
    }

    /// <summary>
    /// Moves a card to another board column (a card dragged in the board window). Dropping in Done marks the
    /// ticket complete; dragging it out of Done reopens it. Manual moves may go left, unlike commit updates.
    /// </summary>
    public async Task MoveCardAsync(string taskGid, string sectionGid, bool toDone, bool fromDone, CancellationToken ct)
    {
        await using var s = await _connect(ct);
        await s.CallAsync("asana___AddTaskToSection", new Dictionary<string, string>
        {
            ["section_gid"] = sectionGid,
            ["task"] = taskGid,
        }, ct);
        if (toDone != fromDone)
        {
            await s.CallAsync("asana___UpdateTask", new Dictionary<string, string>
            {
                ["task_gid"] = taskGid,
                ["completed"] = toDone ? "true" : "false",
            }, ct);
        }
    }

    /// <summary>Comments a commit on one ticket (a commit dropped on a board card).</summary>
    public async Task LinkCommitAsync(string taskGid, string commentHtml, CancellationToken ct)
    {
        await using var s = await _connect(ct);
        await s.CallAsync("asana___CreateTaskStory", new Dictionary<string, string>
        {
            ["task_gid"] = taskGid,
            ["html_text"] = commentHtml,
        }, ct);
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

        if (!Enabled)
        {
            throw new AsanaException("Asana: set the portfolio in Settings first");
        }

        await using var s = await _connect(ct);
        _listed.Clear(); // fresh columns before moving anything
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
                var project = (await LoadProjectsAsync(s, ct)) is var ps ? ProjectFor(ps, u.Key) : null;
                if (u.Column is { } col && project is not null && ShouldMove(task.Column, col))
                {
                    var section = await SectionAsync(s, project.Gid, col, ct);
                    if (section is null)
                    {
                        problems.Add($"{project.Name} has no \"{col}\" column");
                    }
                    else
                    {
                        await s.CallAsync("asana___AddTaskToSection", new Dictionary<string, string>
                        {
                            ["section_gid"] = section,
                            ["task"] = task.Gid,
                        }, ct);
                        if (col == Done)
                        {
                            await s.CallAsync("asana___UpdateTask", new Dictionary<string, string>
                            {
                                ["task_gid"] = task.Gid,
                                ["completed"] = "true",
                            }, ct);
                        }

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

    /// <summary>The project for a key: the one with its prefix, else a catch-all board from settings.</summary>
    public static AsanaProject? ProjectFor(IReadOnlyList<AsanaProject> projects, string key)
    {
        var prefix = PrefixOf(key);
        return projects.FirstOrDefault(p => p.Prefix == prefix) ?? projects.FirstOrDefault(p => p.Prefix is null);
    }

    private async Task<List<AsanaProject>> LoadProjectsAsync(IAsanaTransport s, CancellationToken ct, bool force = false)
    {
        var setting = _setting() ?? "";
        if (!force && _projects is not null && _projectsFor == setting)
        {
            return _projects;
        }

        var list = new List<AsanaProject>();
        foreach (var t in Targets(setting))
        {
            if (t.IsPortfolio)
            {
                JsonNode? items = null;
                try
                {
                    items = await s.CallAsync("asana___GetPortfolioItems", new Dictionary<string, string>
                    {
                        ["portfolio_gid"] = t.Gid,
                        ["opt_fields"] = "name,notes,archived,resource_type",
                    }, ct);
                }
                catch (AsanaException) when (DigitsRegex().IsMatch(setting.Trim()))
                {
                    // A bare GID that is not a portfolio: use it as a board.
                }

                if (items is not null)
                {
                    foreach (var p in Data(items))
                    {
                        if (p?["resource_type"]?.ToString() is { } rt && rt != "project"
                            || p?["archived"]?.GetValueKind() == System.Text.Json.JsonValueKind.True)
                        {
                            continue;
                        }

                        if (p?["gid"]?.ToString() is { } gid && PrefixIn(p["notes"]?.ToString()) is { } prefix
                            && list.All(x => x.Prefix != prefix))
                        {
                            list.Add(new AsanaProject(gid, p["name"]?.ToString() ?? gid, prefix));
                        }
                    }

                    continue;
                }
            }

            if (list.All(x => x.Gid != t.Gid))
            {
                list.Add(new AsanaProject(t.Gid, "board", null));
            }
        }

        _projects = list;
        _projectsFor = setting;
        return list;
    }

    private async Task ResolveInAsync(IAsanaTransport s, IReadOnlyList<string> keys, CancellationToken ct, bool refresh = false)
    {
        var todo = refresh ? keys.ToList() : keys.Where(k => !_tasks.ContainsKey(k)).ToList();
        if (todo.Count == 0)
        {
            return;
        }

        var projects = await LoadProjectsAsync(s, ct);

        // 1. Each key's own project: one call lists name, link and column of every top-level ticket.
        foreach (var project in todo.Select(k => ProjectFor(projects, k)).OfType<AsanaProject>().DistinctBy(p => p.Gid).ToList())
        {
            if (!_listed.Add(project.Gid) && !refresh)
            {
                continue;
            }

            var list = await s.CallAsync("asana___GetTasksFromProject", new Dictionary<string, string>
            {
                ["project_gid"] = project.Gid,
                ["opt_fields"] = "name,permalink_url,memberships.section.name,memberships.project.gid",
            }, ct);
            foreach (var t in Data(list))
            {
                var name = t?["name"]?.ToString();
                foreach (var key in todo.Where(k => TicketRefs.NameHasKey(name, k)).ToList())
                {
                    _tasks[key] = new AsanaTask(key, t!["gid"]!.ToString(), name!, t["permalink_url"]?.ToString() ?? "", ColumnOn(t, project.Gid));
                    todo.Remove(key);
                }
            }
        }

        // 2. Subtasks are not listed on a board: search the workspace by key.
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
            var project = ProjectFor(projects, key);
            _tasks[key] = new AsanaTask(key, gid, d["name"]?.ToString() ?? key, d["permalink_url"]?.ToString() ?? "",
                project is null ? null : ColumnOn(d, project.Gid));
        }
    }

    private async Task<string?> SectionAsync(IAsanaTransport s, string project, string column, CancellationToken ct)
    {
        if (!_sections.TryGetValue(project, out var map))
        {
            map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var list = await s.CallAsync("asana___GetProjectSections", new Dictionary<string, string> { ["project_gid"] = project }, ct);
            foreach (var sec in Data(list))
            {
                if (sec?["name"]?.ToString() is { } n && sec["gid"]?.ToString() is { } g)
                {
                    map.TryAdd(n.Trim(), g);
                }
            }

            _sections[project] = map;
        }

        return map.GetValueOrDefault(column);
    }

    private static string? ColumnOn(JsonNode? task, string project) =>
        (task?["memberships"] as JsonArray ?? [])
        .Where(m => m?["project"]?["gid"]?.ToString() is null || m["project"]!["gid"]!.ToString() == project)
        .Select(m => m?["section"]?["name"]?.ToString())
        .Where(n => n is not null && IndexOf(n) >= 0)
        .OrderByDescending(IndexOf)
        .FirstOrDefault();

    private static IEnumerable<JsonNode?> Data(JsonNode? response) =>
        response?["data"] as JsonArray ?? (IEnumerable<JsonNode?>)[];

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex DigitsRegex();

    [GeneratedRegex(@"/portfolio/(\d+)")]
    private static partial Regex PortfolioUrlRegex();

    [GeneratedRegex(@"/project/(\d+)")]
    private static partial Regex ProjectUrlRegex();

    [GeneratedRegex(@"asana\.com/0/(\d+)")]
    private static partial Regex OldUrlRegex();

    [GeneratedRegex(@"Key prefix\s+([A-Za-z][A-Za-z0-9]*)")]
    private static partial Regex PrefixRegex();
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
