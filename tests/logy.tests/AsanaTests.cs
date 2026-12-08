using System.Text.Json.Nodes;
using Logy.Core.Asana;
using Logy.Core.Pulls;
using Logy.Core.Repos;

namespace Logy.Tests;

public sealed class AsanaTests
{
    // ---- ticket lines ----

    [Fact]
    public void Commit_lines_give_keys_and_verbs()
    {
        var refs = TicketRefs.Parse("fix: Point link at hub\n\nBody text\n\nasana: demo-2\ncloses: DEMO-4, DEMO-5\nsim: https://x");
        Assert.Equal(
            [new TicketRef("DEMO-2", TicketVerb.Link), new TicketRef("DEMO-4", TicketVerb.Close), new TicketRef("DEMO-5", TicketVerb.Close)],
            refs);
    }

    [Fact]
    public void Closes_wins_over_asana_for_the_same_key()
    {
        var refs = TicketRefs.Parse("asana: TRN-1\r\nCloses: TRN-1");
        Assert.Equal([new TicketRef("TRN-1", TicketVerb.Close)], refs);
    }

    [Theory]
    [InlineData("the asana: DEMO-2 line must start the line")]
    [InlineData("asana: not-a-key")]
    [InlineData("")]
    [InlineData(null)]
    public void Other_text_gives_nothing(string? text) => Assert.Empty(TicketRefs.Parse(text));

    [Fact]
    public void Keys_are_distinct_across_texts() =>
        Assert.Equal(["A-1", "B-2"], TicketRefs.Keys(["asana: A-1", "closes: B-2 A-1", null]));

    [Theory]
    [InlineData("[DEMO-4] Bug: wrong repo", "DEMO-4", true)]
    [InlineData("  [demo-4] lower case", "DEMO-4", true)]
    [InlineData("[DEMO-41] other", "DEMO-4", false)]
    [InlineData("DEMO-4 no brackets", "DEMO-4", false)]
    public void Task_names_carry_the_key_in_brackets(string name, string key, bool match) =>
        Assert.Equal(match, TicketRefs.NameHasKey(name, key));

    // ---- links ----

    [Fact]
    public void CodeCommit_commit_link_points_at_the_console()
    {
        var s = PullSource.From(RemoteInfo.Parse("codecommit::eu-west-1://admin-ae@trn3-rme-portal"));
        Assert.Equal(
            "https://eu-west-1.console.aws.amazon.com/codesuite/codecommit/repositories/trn3-rme-portal/commit/abc123?region=eu-west-1",
            CommitLinks.CommitUrl(s, "abc123"));
        Assert.Equal("CodeCommit", CommitLinks.HostName(s));
    }

    [Fact]
    public void CodeCommit_without_region_uses_eu_west_1()
    {
        var s = PullSource.From(RemoteInfo.Parse("codecommit://admin-ae@trn3-rme-wo"));
        Assert.StartsWith("https://eu-west-1.console.aws.amazon.com/", CommitLinks.CommitUrl(s, "abc"));
    }

    [Fact]
    public void GitHub_commit_link()
    {
        var s = PullSource.From(RemoteInfo.Parse("https://github.com/bara-bba/logy.git"));
        Assert.Equal("https://github.com/bara-bba/logy/commit/abc", CommitLinks.CommitUrl(s, "abc"));
        Assert.Null(CommitLinks.CommitUrl(null, "abc"));
    }

    [Theory]
    [InlineData("1220880156595069", "1220880156595069")]
    [InlineData("https://app.asana.com/1/8442528107068/project/1220880156595069/board", "1220880156595069")]
    [InlineData("https://app.asana.com/0/1220880156595069/list", "1220880156595069")]
    [InlineData(" ", null)]
    [InlineData("my board", null)]
    public void Board_gid_from_link_or_number(string input, string? gid) => Assert.Equal(gid, AsanaService.BoardGid(input));

    [Fact]
    public void Comments_escape_text_and_keep_https_links_only()
    {
        var html = AsanaComments.Commit("logy", "4a89f64", "fix: a < b & c", "Lorenzo", "https://x/commit/4a89f64", "GitHub");
        Assert.Equal("<body><strong>Commit</strong> <a href=\"https://x/commit/4a89f64\">4a89f64</a> in logy (GitHub) by Lorenzo: fix: a &lt; b &amp; c</body>", html);
        Assert.DoesNotContain("<a ", AsanaComments.Commit("r", "h", "s", "a", "file:///c", "git"));
    }

    // ---- workflow ----

    [Theory]
    [InlineData(null, "In Progress", true)]
    [InlineData("To Do", "In Progress", true)]
    [InlineData("In Review", "In Progress", false)]
    [InlineData("Done", "In Review", false)]
    [InlineData("In Review", "Done", true)]
    [InlineData("Untitled section", "Done", true)]
    public void Tickets_only_move_right(string? from, string to, bool move) => Assert.Equal(move, AsanaService.ShouldMove(from, to));

    // ---- MCP payloads ----

    [Fact]
    public void Write_tool_answers_are_unwrapped()
    {
        var result = JsonNode.Parse("""{"content":[{"type":"text","text":"{\"APIOutput\":{\"Response\":{\"data\":{\"gid\":\"7\"}}}}"}]}""");
        Assert.Equal("7", McpPayload.Unwrap(result, "t")!["data"]!["gid"]!.ToString());
    }

    [Fact]
    public void Read_tool_answers_pass_through()
    {
        var result = JsonNode.Parse("""{"content":[{"type":"text","text":"{\"data\":[{\"gid\":\"1\"}]}"}]}""");
        Assert.Equal("1", McpPayload.Unwrap(result, "t")!["data"]![0]!["gid"]!.ToString());
    }

    [Fact]
    public void Tool_errors_and_midway_failures_become_short_messages()
    {
        var err = JsonNode.Parse("""{"isError":true,"content":[{"type":"text","text":"bad gid"}]}""");
        Assert.Equal("t: bad gid", Assert.Throws<AsanaException>(() => McpPayload.Unwrap(err, "t")).Message);
        Assert.Equal("Asana: Midway login expired, run mwinit and try again",
            McpPayload.Friendly("Authentication failed. Please run mwinit and restart the MCP process."));
    }

    // ---- service against a fake server ----

    private const string Board = "100";

    private static FakeAsana Fake() => new FakeAsana()
        .On("asana___GetTasksFromProject", """
            {"data":[
              {"gid":"1","name":"[DEMO-1] Epic","permalink_url":"https://a/1","memberships":[{"project":{"gid":"100"},"section":{"name":"In Progress"}}]},
              {"gid":"4","name":"[DEMO-4] Bug","permalink_url":"https://a/4","memberships":[{"project":{"gid":"100"},"section":{"name":"To Do"}},{"project":{"gid":"200"},"section":{"name":"Untitled section"}}]},
              {"gid":"6","name":"[DEMO-6] Release","permalink_url":"https://a/6","memberships":[{"project":{"gid":"100"},"section":{"name":"Done"}}]}
            ]}
            """)
        .On("asana___AsanaSearch", """{"data":[{"gid":"9","name":"[DEMO-22] other"},{"gid":"2","name":"[DEMO-2] Subtask"}]}""")
        .On("asana___GetTaskDetails", """{"data":{"gid":"2","name":"[DEMO-2] Subtask","permalink_url":"https://a/2","memberships":[]}}""")
        .On("asana___GetProjectSections", """{"data":[{"gid":"s1","name":"To Do"},{"gid":"s2","name":"In Progress"},{"gid":"s3","name":"In Review"},{"gid":"s4","name":"Done"}]}""")
        .On("asana___CreateTaskStory", """{"data":{"gid":"st"}}""")
        .On("asana___AddTaskToSection", """{"data":{}}""");

    private static AsanaService Service(FakeAsana fake, string? board = Board) =>
        new(_ => Task.FromResult<IAsanaTransport>(fake), () => board);

    [Fact]
    public async Task Resolve_finds_board_tickets_and_searches_for_subtasks()
    {
        var fake = Fake();
        var found = await Service(fake).ResolveAsync(["DEMO-4", "DEMO-2", "DEMO-99"], default);

        Assert.Equal("4", found["DEMO-4"].Gid);
        Assert.Equal("To Do", found["DEMO-4"].Column);
        Assert.Equal("https://a/2", found["DEMO-2"].Url);
        Assert.False(found.ContainsKey("DEMO-99"));
    }

    [Fact]
    public async Task Resolve_is_cached_between_clicks()
    {
        var fake = Fake();
        var svc = Service(fake);
        await svc.ResolveAsync(["DEMO-4"], default);
        await svc.ResolveAsync(["DEMO-4"], default);
        Assert.Equal(1, fake.Count("asana___GetTasksFromProject"));
        Assert.Equal(1, fake.Sessions);
    }

    [Fact]
    public async Task Update_comments_and_moves_forward_only()
    {
        var fake = Fake();
        var outcome = await Service(fake).UpdateAsync(
        [
            new TicketUpdate("DEMO-4", "<body>c</body>", AsanaService.InReview),
            new TicketUpdate("DEMO-6", "<body>late</body>", AsanaService.InProgress),
            new TicketUpdate("DEMO-99", "<body>x</body>", AsanaService.Done),
        ], default);

        Assert.Equal(["DEMO-4 → In Review", "DEMO-6"], outcome.Done);
        Assert.Equal(["DEMO-99 not found"], outcome.Problems);
        Assert.Equal(2, fake.Count("asana___CreateTaskStory"));
        var move = Assert.Single(fake.Calls, c => c.Tool == "asana___AddTaskToSection");
        Assert.Equal("s3", move.Args["section_gid"]);
        Assert.Equal("4", move.Args["task"]);
        Assert.Equal(1, fake.Sessions);
        Assert.True(fake.Disposed);
    }

    [Fact]
    public async Task Update_needs_a_board()
    {
        var svc = Service(Fake(), board: "");
        Assert.False(svc.Enabled);
        await Assert.ThrowsAsync<AsanaException>(() => svc.UpdateAsync([new TicketUpdate("DEMO-4", "x", null)], default));
    }

    [Fact]
    public async Task Missing_column_is_reported_not_thrown()
    {
        var fake = Fake().On("asana___GetProjectSections", """{"data":[{"gid":"s1","name":"To Do"}]}""");
        var outcome = await Service(fake).UpdateAsync([new TicketUpdate("DEMO-4", "x", AsanaService.Done)], default);
        Assert.Equal(["DEMO-4"], outcome.Done);
        Assert.Equal(["board has no \"Done\" column"], outcome.Problems);
    }

    // ---- portfolio: one project per repo, found by key prefix ----

    [Theory]
    [InlineData("https://app.asana.com/0/portfolio/1221182327496783/1221182345493503", "1221182327496783", true)]
    [InlineData("https://app.asana.com/1/8442528107068/project/1221182388901221/board", "1221182388901221", false)]
    [InlineData("1221182327496783", "1221182327496783", true)]
    public void Targets_tell_portfolios_from_boards(string input, string gid, bool portfolio) =>
        Assert.Equal([new AsanaService.Target(gid, portfolio)], AsanaService.Targets(input));

    [Fact]
    public void Several_portfolios_can_be_listed() =>
        Assert.Equal(2, AsanaService.Targets("https://x/portfolio/1/2, https://x/portfolio/3/4\nhttps://x/portfolio/1/9").Count);

    [Theory]
    [InlineData("Tickets for the trn3-rme-ibot repo. Key prefix IBOT: name tickets [IBOT-n] title.", "IBOT")]
    [InlineData("no prefix here", null)]
    public void Prefix_comes_from_the_project_description(string notes, string? prefix) =>
        Assert.Equal(prefix, AsanaService.PrefixIn(notes));

    private static FakeAsana PortfolioFake() => new FakeAsana()
        .On("asana___GetPortfolioItems", """
            {"data":[
              {"gid":"p1","name":"repo: trn3-rme-ibot","resource_type":"project","notes":"Key prefix IBOT: tickets"},
              {"gid":"p2","name":"repo: logy","resource_type":"project","notes":"Key prefix LOGY: tickets"},
              {"gid":"p3","name":"repo: picky","resource_type":"project","archived":true,"notes":"Key prefix PICKY: x"}
            ]}
            """)
        .On("asana___GetTasksFromProject", """
            {"data":[{"gid":"t1","name":"[IBOT-1] Grey 0/n","permalink_url":"https://a/t1","memberships":[{"project":{"gid":"p1"},"section":{"name":"In Review"}}]}]}
            """)
        .On("asana___GetProjectSections", """{"data":[{"gid":"d1","name":"Done"}]}""")
        .On("asana___CreateTaskStory", """{"data":{}}""")
        .On("asana___AddTaskToSection", """{"data":{}}""")
        .On("asana___UpdateTask", """{"data":{}}""")
        .On("asana___AsanaSearch", """{"data":[]}""");

    [Fact]
    public async Task Keys_resolve_in_the_project_with_their_prefix()
    {
        var fake = PortfolioFake();
        var svc = Service(fake, board: "https://app.asana.com/0/portfolio/9/1");
        var found = await svc.ResolveAsync(["IBOT-1", "PICKY-1"], default);

        Assert.Equal("In Review", found["IBOT-1"].Column);
        Assert.False(found.ContainsKey("PICKY-1"));
        var list = Assert.Single(fake.Calls, c => c.Tool == "asana___GetTasksFromProject");
        Assert.Equal("p1", list.Args["project_gid"]);
    }

    [Fact]
    public async Task Moving_to_done_also_completes_the_ticket()
    {
        var fake = PortfolioFake();
        var outcome = await Service(fake, board: "https://app.asana.com/0/portfolio/9/1")
            .UpdateAsync([new TicketUpdate("IBOT-1", "<body>m</body>", AsanaService.Done)], default);

        Assert.Equal(["IBOT-1 → Done"], outcome.Done);
        Assert.Equal("d1", Assert.Single(fake.Calls, c => c.Tool == "asana___AddTaskToSection").Args["section_gid"]);
        Assert.Equal("true", Assert.Single(fake.Calls, c => c.Tool == "asana___UpdateTask").Args["completed"]);
    }

    // ---- board view ----

    [Theory]
    [InlineData("[IBOT-1] Feature: grey 0/n", "IBOT-1", "Feature: grey 0/n")]
    [InlineData("  [logy-5]   Link commits", "LOGY-5", "Link commits")]
    [InlineData("No key here", null, "No key here")]
    public void Task_names_split_into_key_and_title(string name, string? key, string title) =>
        Assert.Equal((key, title), TicketRefs.SplitName(name));

    [Fact]
    public async Task Board_lists_columns_in_order_and_drops_empty_untitled()
    {
        var fake = PortfolioFake()
            .On("asana___GetProjectSections", """
                {"data":[{"gid":"u","name":"Untitled section"},{"gid":"b","name":"Backlog"},{"gid":"p","name":"In Progress"},{"gid":"d","name":"Done"}]}
                """)
            .On("asana___GetTasksFromProject", """
                {"data":[
                  {"gid":"t1","name":"[IBOT-1] Grey 0/n","completed":false,"permalink_url":"https://a/t1","memberships":[{"project":{"gid":"p1"},"section":{"gid":"b"}}]},
                  {"gid":"t2","name":"[IBOT-2] Done thing","completed":true,"permalink_url":"https://a/t2","memberships":[{"project":{"gid":"other"},"section":{"gid":"u"}},{"project":{"gid":"p1"},"section":{"gid":"d"}}]}
                ]}
                """);
        var board = await Service(fake, board: "https://app.asana.com/0/portfolio/9/1").BoardAsync("trn3-rme-ibot", default);

        Assert.NotNull(board);
        Assert.Equal("p1", board!.Project.Gid);
        Assert.Equal(["Backlog", "In Progress", "Done"], board.Columns.Select(c => c.Name));
        Assert.Equal(new BoardCard("t1", "IBOT-1", "Grey 0/n", "https://a/t1", false), Assert.Single(board.Columns[0].Cards));
        Assert.True(Assert.Single(board.Columns[2].Cards).Completed);
    }

    [Fact]
    public async Task Board_is_null_for_a_repo_without_a_project() =>
        Assert.Null(await Service(PortfolioFake(), board: "https://app.asana.com/0/portfolio/9/1").BoardAsync("picky", default));

    [Theory]
    [InlineData(true, false, "true")]
    [InlineData(false, true, "false")]
    [InlineData(false, false, null)]
    public async Task Moving_a_card_sets_complete_only_across_done(bool toDone, bool fromDone, string? completed)
    {
        var fake = PortfolioFake();
        await Service(fake, board: "https://app.asana.com/0/portfolio/9/1").MoveCardAsync("t1", "s9", toDone, fromDone, default);
        var move = Assert.Single(fake.Calls, c => c.Tool == "asana___AddTaskToSection");
        Assert.Equal(("s9", "t1"), (move.Args["section_gid"], move.Args["task"]));
        var update = fake.Calls.Where(c => c.Tool == "asana___UpdateTask").Select(c => c.Args["completed"]).SingleOrDefault();
        Assert.Equal(completed, update);
    }

    [Fact]
    public async Task Linking_a_commit_comments_the_card()
    {
        var fake = PortfolioFake();
        await Service(fake, board: "https://app.asana.com/0/portfolio/9/1").LinkCommitAsync("t1", "<body>c</body>", default);
        var call = Assert.Single(fake.Calls);
        Assert.Equal(("asana___CreateTaskStory", "t1"), (call.Tool, call.Args["task_gid"]));
    }

    [Fact]
    public void Posted_commits_round_trip()
    {
        var dir = Directory.CreateTempSubdirectory("logy-asana").FullName;
        try
        {
            Assert.Empty(PostedCommits.Load(dir));
            PostedCommits.Add(dir, "abc");
            PostedCommits.Add(dir, "abc");
            PostedCommits.Add(dir, "def");
            Assert.Equal(["abc", "def"], PostedCommits.Load(dir).Order());
            Assert.Equal(2, File.ReadAllLines(Path.Combine(dir, PostedCommits.FileName)).Length);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private sealed class FakeAsana : IAsanaTransport
    {
        private readonly Dictionary<string, string> _answers = [];

        public List<(string Tool, IReadOnlyDictionary<string, string> Args)> Calls { get; } = [];

        public int Sessions { get; private set; }

        public bool Disposed { get; private set; }

        public FakeAsana On(string tool, string json)
        {
            _answers[tool] = json;
            return this;
        }

        public int Count(string tool) => Calls.Count(c => c.Tool == tool);

        public Task<JsonNode?> CallAsync(string tool, IReadOnlyDictionary<string, string> args, CancellationToken ct)
        {
            if (Calls.Count == 0 || Disposed)
            {
                Sessions++;
                Disposed = false;
            }

            Calls.Add((tool, args));
            return _answers.TryGetValue(tool, out var json)
                ? Task.FromResult(JsonNode.Parse(json))
                : throw new AsanaException($"{tool}: not a recognized ID");
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
