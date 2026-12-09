using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Logy.Core.Asana;
using Logy.Core.Git;
using Logy.Core.Graph;
using Logy.Core.Pulls;
using Logy.Core.Repos;

namespace Logy;

/// <summary>One repo column: header, error bar, commit graph, details pane (design doc 6.3).</summary>
public partial class RepoPanel : UserControl
{
    public static readonly DependencyProperty GraphWidthProperty = DependencyProperty.Register(
        nameof(GraphWidth), typeof(double), typeof(RepoPanel), new PropertyMetadata(21.0));

    public static readonly DependencyProperty GraphStyleProperty = DependencyProperty.Register(
        nameof(GraphStyle), typeof(GraphStyle), typeof(RepoPanel), new PropertyMetadata(null));

    public static readonly DependencyProperty GraphClippedProperty = DependencyProperty.Register(
        nameof(GraphClipped), typeof(bool), typeof(RepoPanel), new PropertyMetadata(false));

    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(500);

    private readonly CancellationTokenSource _life = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly DispatcherTimer _debounce;

    private int _jobs;
    private bool _refreshPending;
    private bool _shutdown;

    private string? _fingerprint;
    private RepoStatus _status = new();
    private List<RefLine> _refLines = [];
    private string _mainBranch = "HEAD";
    private List<CommitRowViewModel> _rows = [];
    private int _maxSlots = 1;

    private Button? _failedButton;
    private Button? _spinningButton;
    private object? _spinningContent;
    private string _errorShort = "";
    private string _errorFull = "";
    private bool _errorExpanded;

    private CancellationTokenSource? _detailsCts;

    private readonly PullSource? _pullSource;
    private bool _pullsLoading;
    private bool _pullBusy;

    private CommitRowViewModel? _ticketRow;
    private IReadOnlyList<TicketRef> _ticketRefs = [];
    private bool _asanaBusy;

    public RepoPanel(RepoInfo repo)
    {
        Repo = repo;
        InitializeComponent();

        NameText.Text = repo.Name;
        ChipText.Text = repo.Remote.Chip;
        ChipBorder.Visibility = repo.Remote.Chip.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _pullSource = PullSource.From(repo.Remote);
        PullsToggle.Visibility = _pullSource is null ? Visibility.Collapsed : Visibility.Visible;

        _debounce = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = Debounce };
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            RequestRefresh();
        };

        GraphStyle = new GraphStyle(App.Settings.TreeColors(), _mainBranch);
        App.TreeColorsChanged += OnTreeColorsChanged;
        SizeChanged += (_, _) => UpdateGraphWidth();
        UpdateHeader();

        if (!App.GitAvailable)
        {
            ShowListMessage("git not found on PATH");
            FetchButton.IsEnabled = PullButton.IsEnabled = PushButton.IsEnabled = false;
            return;
        }

        StartWatchers();
        RequestRefresh();
        _ = LoadPullsAsync();
    }

    public event EventHandler? CloseRequested;

    /// <summary>True for the tree inside a board window: no Board button there.</summary>
    public bool InBoard
    {
        get => _inBoard;
        set
        {
            _inBoard = value;
            UpdateHeaderLayout();
        }
    }

    private bool _inBoard;
    private Point? _dragStart;

    public RepoInfo Repo { get; }

    /// <summary>"Fetch", "Pull" or "Push" while one runs in this panel, else null.</summary>
    public string? RunningCommand { get; private set; }

    public double GraphWidth
    {
        get => (double)GetValue(GraphWidthProperty);
        set => SetValue(GraphWidthProperty, value);
    }

    public GraphStyle? GraphStyle
    {
        get => (GraphStyle?)GetValue(GraphStyleProperty);
        set => SetValue(GraphStyleProperty, value);
    }

    public bool GraphClipped
    {
        get => (bool)GetValue(GraphClippedProperty);
        set => SetValue(GraphClippedProperty, value);
    }

    /// <summary>Cancels running git commands (kills their process trees) and stops watching.</summary>
    public void Shutdown()
    {
        if (_shutdown)
        {
            return;
        }

        _shutdown = true;
        App.TreeColorsChanged -= OnTreeColorsChanged;
        _debounce.Stop();
        foreach (var w in _watchers)
        {
            w.EnableRaisingEvents = false;
            w.Dispose();
        }

        _watchers.Clear();
        _detailsCts?.Cancel();
        _life.Cancel();
    }

    // ---- job queue (6.3) ----

    private void RequestRefresh()
    {
        if (_shutdown)
        {
            return;
        }

        if (_jobs > 0)
        {
            _refreshPending = true;
            return;
        }

        _ = RunJobAsync(RefreshAsync);
    }

    private async Task RunJobAsync(Func<CancellationToken, Task> job)
    {
        _jobs++;
        try
        {
            await _gate.WaitAsync(_life.Token);
            try
            {
                await job(_life.Token);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            ShowError(ex.Message, ex.Message, null);
        }
        finally
        {
            _jobs--;
        }

        if (_jobs == 0 && _refreshPending && !_shutdown)
        {
            _refreshPending = false;
            _ = RunJobAsync(RefreshAsync);
        }
    }

    private Task<GitResult> GitAsync(IEnumerable<string> args, bool network, CancellationToken ct) =>
        App.Git.RunAsync(Repo.Path, args, skipCredentialStore: network && Repo.AllCodeCommit, ct: ct);

    // ---- refresh ----

    private async Task RefreshAsync(CancellationToken ct)
    {
        var statusResult = await GitAsync(RepoStatus.Args, false, ct);
        var refsResult = await GitAsync(BranchTips.Args, false, ct);
        if (!statusResult.Ok)
        {
            ShowListMessage(GitErrors.Friendly(statusResult, Repo.Remote));
            return;
        }

        var status = RepoStatus.Parse(statusResult.StdOut);
        var refsText = refsResult.Ok ? refsResult.StdOut : "";
        var refLines = BranchTips.ParseLines(refsText);
        _status = status;
        _refLines = refLines;

        var fingerprint = status.Branch + "\n" + status.HeadHash + "\n" + refsText;
        if (fingerprint == _fingerprint)
        {
            UpdateHeader();
            return;
        }

        var main = BranchTips.MainBranch(refLines, status.Branch);
        List<GraphRow> rows = [];
        if (status.HeadHash is not null || refLines.Count > 0)
        {
            var log = await GitAsync(LogParser.Args, false, ct);
            if (!log.Ok)
            {
                ShowListMessage(GitErrors.Friendly(log, Repo.Remote));
                UpdateHeader();
                return;
            }

            var remotes = Repo.RemoteNames;
            rows = await Task.Run(() =>
            {
                var commits = LogParser.Parse(log.StdOut, remotes);
                var branchOf = BranchTips.FromLines(refLines, remotes);
                return LaneLayout.Build(commits, main, branchOf);
            }, ct);
        }

        ct.ThrowIfCancellationRequested();
        _fingerprint = fingerprint;
        _mainBranch = main;
        ApplyRows(rows);
        UpdateHeader();
    }

    private void ApplyRows(List<GraphRow> rows)
    {
        var style = new GraphStyle(App.Settings.TreeColors(), _mainBranch);
        var now = DateTimeOffset.Now;
        var items = rows.Select(r => CommitRowViewModel.For(r, style, now)).ToList();
        if (rows.Count >= LogParser.MaxCommits)
        {
            items.Add(CommitRowViewModel.Footer(LogParser.MaxCommits));
        }

        _maxSlots = rows.Count == 0 ? 1 : rows.Max(r => r.SlotCount);
        GraphStyle = style;
        UpdateGraphWidth();

        var selected = (CommitList.SelectedItem as CommitRowViewModel)?.Hash;
        var scroller = FindScrollViewer(CommitList);
        var offset = scroller?.VerticalOffset ?? 0;

        _rows = items;
        CommitList.ItemsSource = items;
        if (PullsToggle.IsChecked != true)
        {
            ListMessage.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ListMessage.Text = items.Count == 0 ? "no commits yet" : "";
        }

        var keep = selected is null ? null : items.FirstOrDefault(i => i.Hash == selected);
        if (keep is not null)
        {
            CommitList.SelectedItem = keep;
        }
        else if (selected is not null)
        {
            CommitList.SelectedItem = null;
        }

        if (scroller is not null && offset > 0)
        {
            Dispatcher.BeginInvoke(() => scroller.ScrollToVerticalOffset(offset), DispatcherPriority.Loaded);
        }
    }

    private void UpdateGraphWidth()
    {
        var wanted = GraphCell.LaneOffset + _maxSlots * GraphCell.LaneWidth;
        var cap = Math.Max(GraphCell.LaneOffset + GraphCell.LaneWidth, ActualWidth * 0.4);
        GraphWidth = Math.Min(wanted, cap);
        GraphClipped = wanted > cap;
    }

    private void OnTreeColorsChanged()
    {
        var style = new GraphStyle(App.Settings.TreeColors(), _mainBranch);
        GraphStyle = style;
        foreach (var row in _rows)
        {
            row.Recolour(style);
        }
    }

    private void ShowListMessage(string text)
    {
        ListMessage.Text = text;
        ListMessage.Visibility = Visibility.Visible;
    }

    // ---- header and buttons ----

    private (string Remote, string Name)? Upstream =>
        _status.Branch is { } b ? BranchTips.UpstreamOf(_refLines, b) : null;

    private bool HasRemote => Repo.RemoteNames.Count > 0;

    private void UpdateHeader()
    {
        var s = _status;
        BranchText.Text = s.IsDetached ? "detached" : s.Branch ?? "";
        SetBadge(AheadText, s.HasUpstream && s.Ahead > 0 ? $"↑{s.Ahead}" : null);
        SetBadge(BehindText, s.HasUpstream && s.Behind > 0 ? $"↓{s.Behind}" : null);
        SetBadge(DirtyText, s.Dirty > 0 ? $"●{s.Dirty}" : null);
        GoneText.Visibility = s.UpstreamGone ? Visibility.Visible : Visibility.Collapsed;
        DivergedText.Visibility = s.Diverged ? Visibility.Visible : Visibility.Collapsed;
        UpdateButtons();
        Dispatcher.BeginInvoke(UpdateHeaderLayout, DispatcherPriority.Loaded);
    }

    private const double IconSlot = 30;     // 26 px icon button plus its 2 + 2 px margin
    private const double TitleReserve = 90; // the title keeps at least this much before buttons overflow

    /// <summary>Header buttons that move into the More menu when the panel is narrow, first to go first.</summary>
    private Button[] OverflowOrder => [BoardButton, PullButton, FetchButton];

    private readonly HashSet<Button> _overflowed = [];

    private void HeaderGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
        {
            UpdateHeaderLayout();
        }
    }

    /// <summary>
    /// Keeps the header on one row. Widths come from the text and fixed button sizes, never from the
    /// current layout, so hiding a button cannot flip the result back. If the title (up to
    /// <see cref="TitleReserve"/>) and every button do not fit, Board, then Pull, then Fetch move into
    /// the More menu. The branch name then trims so the name and the ahead/behind badges stay readable.
    /// </summary>
    private void UpdateHeaderLayout()
    {
        var available = HeaderGrid.ActualWidth;
        if (available <= 0)
        {
            return;
        }

        var name = TextWidth(NameText);
        var chip = ChipBorder.Visibility == Visibility.Visible ? TextWidth(ChipText) + ChipBorder.Padding.Left + ChipBorder.Padding.Right + ChipBorder.Margin.Left : 0;
        var badges = new[] { AheadText, BehindText, DirtyText, GoneText, DivergedText }.Sum(TextWidth);
        var branch = TextWidth(BranchText);
        var title = name + chip + Math.Min(branch, 140) + badges + HeaderTitle.Margin.Right;

        var candidates = OverflowOrder.Where(Allowed).ToList();
        var fixedWidth = (PullsToggle.Visibility == Visibility.Visible ? PullsToggle.DesiredSize.Width : 0)
                         + IconSlot /* push */ + IconSlot - 2 /* close */;
        var keep = candidates.Count;
        bool Fits(int n, bool more) => Math.Min(title, TitleReserve) + fixedWidth + (n + (more ? 1 : 0)) * IconSlot <= available;
        if (keep > 0 && !Fits(keep, false))
        {
            while (keep > 0 && !Fits(keep, true))
            {
                keep--;
            }

            keep = Math.Min(keep, candidates.Count - 1); // the More button needs at least one item
        }

        _overflowed.Clear();
        foreach (var b in OverflowOrder)
        {
            var shown = Allowed(b) && candidates.IndexOf(b) >= candidates.Count - keep;
            b.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
            if (Allowed(b) && !shown)
            {
                _overflowed.Add(b);
            }
        }

        MoreButton.Visibility = _overflowed.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        // Space left for the branch name once the buttons, name, chip and badges are placed.
        var buttons = fixedWidth + (keep + (_overflowed.Count > 0 ? 1 : 0)) * IconSlot;
        var room = available - buttons - name - chip - badges - BranchText.Margin.Left - HeaderTitle.Margin.Right;
        BranchText.Visibility = room >= 24 && BranchText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        BranchText.MaxWidth = Math.Clamp(room, 24, 140);
    }

    /// <summary>A header button that applies to this panel (Board needs Asana and a panel outside a board).</summary>
    private bool Allowed(Button b) => b == BoardButton ? !_inBoard && App.Asana.Enabled : true;

    /// <summary>Natural width of a one-line text block plus its margins; 0 when hidden or empty.</summary>
    private double TextWidth(TextBlock t)
    {
        if (t.Visibility == Visibility.Collapsed && t != BranchText || t.Text.Length == 0)
        {
            return 0;
        }

        var ft = new FormattedText(t.Text, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(t.FontFamily, t.FontStyle, t.FontWeight, t.FontStretch), t.FontSize, t.Foreground,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
        return Math.Ceiling(ft.WidthIncludingTrailingWhitespace) + t.Margin.Left + t.Margin.Right;
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = MoreButton, Placement = PlacementMode.Bottom };
        foreach (var b in OverflowOrder.Where(_overflowed.Contains))
        {
            var (glyph, label, handler) = b == BoardButton ? ("\uE8A9", "Asana board", (RoutedEventHandler)Board_Click)
                : b == PullButton ? ("\uE896", "Pull (fast-forward only)", Pull_Click)
                : ("\uE895", "Fetch", (RoutedEventHandler)Fetch_Click);
            menu.Items.Add(MenuEntry(glyph, label, b.IsEnabled || b == BoardButton, handler));
        }

        menu.IsOpen = true;
    }

    /// <summary>A context menu item with a Segoe Fluent glyph.</summary>
    private MenuItem MenuEntry(string glyph, string label, bool enabled, RoutedEventHandler click)
    {
        var item = new MenuItem
        {
            Header = label,
            IsEnabled = enabled,
            Icon = new TextBlock { Text = glyph, Style = (Style)FindResource("Glyph") },
        };
        item.Click += click;
        return item;
    }

    private static void SetBadge(TextBlock t, string? text)
    {
        t.Text = text ?? "";
        t.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateButtons()
    {
        var s = _status;
        var idle = RunningCommand is null && App.GitAvailable;
        FetchButton.IsEnabled = idle && HasRemote;
        PullButton.IsEnabled = idle && HasRemote && !s.IsDetached && s.HasUpstream;
        MoreButton.IsEnabled = !ReferenceEquals(_spinningButton, MoreButton);

        var up = Upstream;
        var localUpstream = up is { Remote: "." };
        PushButton.ToolTip = localUpstream ? "Upstream is a local branch" : "Push";
        PushButton.IsEnabled = idle && HasRemote && !s.IsDetached && s.Branch is not null && s.HeadHash is not null
                               && !localUpstream && !(s.HasUpstream && s.Ahead == 0);
    }

    private async void Fetch_Click(object sender, RoutedEventArgs e) =>
        await RunCommandAsync("Fetch", FetchButton, ct => GitAsync(["fetch", "--all", "--prune"], true, ct));

    private async void Pull_Click(object sender, RoutedEventArgs e) =>
        await RunCommandAsync("Pull", PullButton, ct => GitAsync(["pull", "--ff-only", "--no-rebase"], true, ct));

    private async void Push_Click(object sender, RoutedEventArgs e)
    {
        var branch = _status.Branch;
        if (branch is null)
        {
            return;
        }

        string[] args;
        if (Upstream is { } up && _status.Upstream is not null)
        {
            if (up.Remote == ".")
            {
                return;
            }

            args = ["push", up.Remote, "HEAD:" + up.Name];
        }
        else
        {
            var remote = Repo.RemoteNames.Contains("origin") ? "origin" : Repo.RemoteNames.FirstOrDefault();
            if (remote is null)
            {
                return;
            }

            var ok = DialogWindow.Show(Window.GetWindow(this)!, $"Publish {branch} to {remote}?", "logy",
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (ok != MessageBoxResult.Yes)
            {
                return;
            }

            args = ["push", "-u", remote, branch];
        }

        await RunCommandAsync("Push", PushButton, ct => GitAsync(args, true, ct));
    }

    private async Task<bool> RunCommandAsync(string name, Button button, Func<CancellationToken, Task<GitResult>> command)
    {
        if (RunningCommand is not null || _shutdown)
        {
            return false;
        }

        RunningCommand = name;
        StartSpinner(Shown(button));
        UpdateButtons();
        GitResult? result = null;
        await RunJobAsync(async ct =>
        {
            result = await command(ct);
            await RefreshAsync(ct);
        });

        StopSpinner();
        RunningCommand = null;
        if (result is not null)
        {
            if (result.Ok)
            {
                ClearFailure();
                if (name == "Fetch")
                {
                    _ = LoadPullsAsync();
                }
            }
            else
            {
                var friendly = GitErrors.Friendly(result, Repo.Remote);
                if (name == "Pull" && friendly == "branches diverged")
                {
                    friendly = "branches diverged: rebase or merge in a terminal";
                }

                var full = GitErrors.CleanStdErr(result.StdErr).Trim();
                ShowError(friendly, full.Length == 0 ? friendly : full, Shown(button));
            }
        }

        UpdateButtons();
        return result?.Ok == true;
    }

    /// <summary>The button itself, or More while it sits in the overflow menu.</summary>
    private Button Shown(Button button) => _overflowed.Contains(button) ? MoreButton : button;

    private void StartSpinner(Button button)
    {
        _spinningButton = button;
        _spinningContent = button.Content;
        var glyph = new TextBlock
        {
            Text = "\uE895",
            FontFamily = (FontFamily)FindResource("Font.Icons"),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new RotateTransform(),
        };
        button.Content = glyph;
        button.IsEnabled = false;
        if (SystemParameters.ClientAreaAnimation)
        {
            var spin = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1)) { RepeatBehavior = RepeatBehavior.Forever };
            glyph.RenderTransform.BeginAnimation(RotateTransform.AngleProperty, spin);
        }
    }

    private void StopSpinner()
    {
        if (_spinningButton is not null)
        {
            _spinningButton.Content = _spinningContent;
        }

        _spinningButton = null;
        _spinningContent = null;
    }

    private void ShowError(string shortText, string fullText, Button? button)
    {
        ClearFailure();
        if (button is not null)
        {
            _failedButton = button;
            button.Background = (Brush)FindResource("Brush.Danger");
        }

        _errorShort = shortText;
        _errorFull = fullText;
        _errorExpanded = false;
        ErrorText.Text = shortText;
        ErrorText.TextWrapping = TextWrapping.NoWrap;
        ErrorBar.Visibility = Visibility.Visible;
    }

    private void ClearFailure()
    {
        _failedButton?.ClearValue(BackgroundProperty);
        _failedButton = null;
        ErrorBar.Visibility = Visibility.Collapsed;
    }

    private void ErrorText_Click(object sender, MouseButtonEventArgs e)
    {
        _errorExpanded = !_errorExpanded;
        ErrorText.Text = _errorExpanded ? _errorFull : _errorShort;
        ErrorText.TextWrapping = _errorExpanded ? TextWrapping.Wrap : TextWrapping.NoWrap;
    }

    private void DismissError_Click(object sender, RoutedEventArgs e) => ErrorBar.Visibility = Visibility.Collapsed;

    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    // ---- pull requests ----

    private void PullsToggle_Changed(object sender, RoutedEventArgs e)
    {
        var on = PullsToggle.IsChecked == true;
        PullView.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        CommitList.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        if (on)
        {
            DetailsPane.Visibility = Visibility.Collapsed;
            ListMessage.Visibility = Visibility.Collapsed;
            ShowPullPane();
            _ = LoadPullsAsync();
        }
        else
        {
            PullPane.Visibility = Visibility.Collapsed;
            ListMessage.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ListMessage.Text = _rows.Count == 0 ? "no commits yet" : "";
            DetailsPane.Visibility = CommitList.SelectedItem is CommitRowViewModel ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>Reads open pull requests and updates the PR button count and list. Keeps the selection by id.</summary>
    private async Task LoadPullsAsync(string? select = null)
    {
        if (_pullSource is null || _pullsLoading || _shutdown)
        {
            return;
        }

        _pullsLoading = true;
        if (PullsToggle.IsChecked == true && PullList.Items.Count == 0)
        {
            SetPullMessage("loading pull requests…");
        }

        try
        {
            var keep = select ?? (PullList.SelectedItem as PullRowViewModel)?.Pull.Id;
            var result = await App.Pulls.LoadAsync(_pullSource, Repo.Path, _life.Token);
            var now = DateTimeOffset.Now;
            var rows = result.Pulls.Select(p => new PullRowViewModel(p, now)).ToList();
            PullList.ItemsSource = rows;
            PullList.SelectedItem = rows.FirstOrDefault(r => r.Pull.Id == keep);
            var count = result.Error is null && result.Pulls.Count > 0 ? result.Pulls.Count.ToString() : "";
            PullsToggleText.Text = count;
            PullsToggleText.Visibility = count.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            PullsToggle.ToolTip = result.Error is null
                ? result.Pulls.Count == 0 ? "Pull requests: none open" : $"Pull requests: {result.Pulls.Count} open"
                : "Pull requests: " + result.Error;
            _ = Dispatcher.BeginInvoke(UpdateHeaderLayout, DispatcherPriority.Loaded);
            SetPullMessage(result.Error ?? (result.Pulls.Count == 0 ? "no open pull requests" : null));
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _pullsLoading = false;
        }
    }

    private void SetPullMessage(string? text)
    {
        PullMessage.Text = text ?? "";
        PullMessage.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void PullList_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowPullPane();

    private void PullList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            PullList.SelectedItem = null;
            e.Handled = true;
        }
    }

    private PullRequest? SelectedPull => (PullList.SelectedItem as PullRowViewModel)?.Pull;

    private void ShowPullPane()
    {
        var pr = SelectedPull;
        if (pr is null || PullsToggle.IsChecked != true || _pullSource is null)
        {
            PullPane.Visibility = Visibility.Collapsed;
            return;
        }

        PullPane.Visibility = Visibility.Visible;
        PullTitle.Text = $"#{pr.Id} {pr.Title}";
        PullSourceText.Text = pr.SourceBranch;
        PullTargetText.Text = pr.TargetBranch;
        var row = PullList.SelectedItem as PullRowViewModel;
        PullLine2.Text = string.Join(" · ", new[]
        {
            pr.IsDraft ? "draft" : "",
            pr.Author,
            row is { Age.Length: > 0 } ? "updated " + row.Age : "",
        }.Where(x => x.Trim().Length > 0));
        PullDescription.Text = pr.Description.Trim();
        PullDescription.Visibility = pr.Description.Trim().Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        _mergeMethods = MergeMethods.For(_pullSource.Kind);
        var first = _mergeMethods[0];
        MergeLabel.Text = Capitalise(MergeMethods.Label(first));
        MergeButton.ToolTip = $"Merge into {pr.TargetBranch} ({MergeMethods.Label(first)})";
        MergeMenuButton.Visibility = _mergeMethods.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        SetPullActionsEnabled(!_pullBusy);
    }

    private IReadOnlyList<MergeMethod> _mergeMethods = [];

    private static string Capitalise(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private async void Merge_Click(object sender, RoutedEventArgs e)
    {
        if (_mergeMethods.Count > 0)
        {
            await MergeAsync(_mergeMethods[0]);
        }
    }

    /// <summary>Every merge method the host supports; the default (the main button's) is ticked.</summary>
    private void MergeMenu_Click(object sender, RoutedEventArgs e)
    {
        var target = SelectedPull?.TargetBranch ?? "";
        var menu = new ContextMenu { PlacementTarget = MergeButton, Placement = PlacementMode.Bottom };
        foreach (var m in _mergeMethods)
        {
            var method = m;
            var item = MenuEntry(m == _mergeMethods[0] ? "\uE73E" : "", Capitalise(MergeMethods.Label(m)), true,
                async (_, _) => await MergeAsync(method));
            item.ToolTip = $"Merge into {target} ({MergeMethods.Label(m)})";
            menu.Items.Add(item);
        }

        menu.IsOpen = true;
    }

    private void SetPullActionsEnabled(bool on)
    {
        NewPullButton.IsEnabled = on;
        ApproveButton.IsEnabled = on;
        MergeButton.IsEnabled = on;
        MergeMenuButton.IsEnabled = on;
    }

    private void ReloadPulls_Click(object sender, RoutedEventArgs e) => _ = LoadPullsAsync();

    private void OpenPull_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedPull is { } pr && pr.WebUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(pr.WebUrl) { UseShellExecute = true });
        }
    }

    /// <summary>Remote the pull requests live on: origin, else the first remote (same rule as the chip).</summary>
    private string? PullRemote => Repo.RemoteNames.Contains("origin") ? "origin" : Repo.RemoteNames.FirstOrDefault();

    private string? LocalHash(string branch) => _refLines.FirstOrDefault(l => l.RefName == "refs/heads/" + branch)?.ObjectName;

    private async void NewPull_Click(object sender, RoutedEventArgs e)
    {
        if (_pullSource is null || PullRemote is not { } remote || _pullBusy)
        {
            return;
        }

        var locals = _refLines.Where(l => l.RefName.StartsWith("refs/heads/", StringComparison.Ordinal))
            .Select(l => l.RefName["refs/heads/".Length..]).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        var prefix = $"refs/remotes/{remote}/";
        var targets = _refLines.Where(l => l.RefName.StartsWith(prefix, StringComparison.Ordinal))
            .Select(l => l.RefName[prefix.Length..]).Where(x => x != "HEAD").OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        if (locals.Count == 0 || targets.Count == 0)
        {
            ShowError($"no branches on {remote} yet: push a branch first", $"no branches on {remote} yet: push a branch first", null);
            return;
        }

        var target = new[] { "main", "master" }.FirstOrDefault(targets.Contains) ?? targets[0];
        var source = _status.Branch is { } cur && cur != target ? cur : locals.FirstOrDefault(b => b != target);
        string TitleFor(string b) =>
            LocalHash(b) is { } h ? _rows.FirstOrDefault(r => r.Hash == h)?.Subject ?? "" : "";

        var input = CreatePullWindow.Ask(Window.GetWindow(this)!, locals, targets, source, target, remote, TitleFor);
        if (input is null)
        {
            return;
        }

        // The pull request is built from the remote branch, so it must exist there and match local.
        var local = LocalHash(input.Source);
        var onRemote = _refLines.FirstOrDefault(l => l.RefName == prefix + input.Source)?.ObjectName;
        if (local is not null && local != onRemote)
        {
            var what = onRemote is null ? $"{input.Source} is not on {remote} yet." : $"{input.Source} has commits that are not on {remote}.";
            if (DialogWindow.Show(Window.GetWindow(this)!, $"{what} Push it first?", "logy", MessageBoxButton.YesNo, MessageBoxImage.Question)
                != MessageBoxResult.Yes)
            {
                return;
            }

            var hasUpstream = _refLines.Any(l => l.RefName == "refs/heads/" + input.Source && l.UpstreamRemote.Length > 0);
            string[] args = hasUpstream
                ? ["push", remote, $"{input.Source}:{input.Source}"]
                : ["push", "-u", remote, input.Source];
            if (!await RunCommandAsync("Push", PushButton, ct => GitAsync(args, true, ct)))
            {
                return;
            }
        }

        await PullActionAsync("creating pull request…", async ct =>
        {
            var r = await App.Pulls.CreateAsync(_pullSource, Repo.Path, input.Source, input.Target, input.Title, input.Description, ct);
            if (r.Ok)
            {
                PullStatus.Text = r.Pull is { } p ? $"created #{p.Id}" : "created";
                await LoadPullsAsync(r.Pull?.Id);
            }

            return r;
        }, async created =>
        {
            if (created.Pull is not { } pr)
            {
                return;
            }

            var keys = await PullKeysAsync(remote, input.Source, input.Target, input.Title, input.Description);
            await PullTicketsAsync(keys, AsanaService.InReview,
                AsanaComments.PullCreated(Repo.Name, pr.Id, input.Title, input.Source, input.Target, pr.WebUrl));
        });
    }

    private async void Approve_Click(object sender, RoutedEventArgs e)
    {
        if (_pullSource is null || SelectedPull is not { } pr || _pullBusy)
        {
            return;
        }

        if (DialogWindow.Show(Window.GetWindow(this)!, $"Approve #{pr.Id} \"{pr.Title}\"?", "logy", MessageBoxButton.YesNo, MessageBoxImage.Question)
            != MessageBoxResult.Yes)
        {
            return;
        }

        await PullActionAsync("approving…", async ct =>
        {
            var r = await App.Pulls.ApproveAsync(_pullSource, Repo.Path, pr, ct);
            if (r.Ok)
            {
                PullStatus.Text = $"approved #{pr.Id}";
            }

            return r;
        });
    }

    private async Task MergeAsync(MergeMethod method)
    {
        if (_pullSource is null || SelectedPull is not { } pr || _pullBusy)
        {
            return;
        }

        var q = $"Merge #{pr.Id} \"{pr.Title}\" into {pr.TargetBranch} ({MergeMethods.Label(method)})?\n\nThis changes {pr.TargetBranch} on the remote.";
        if (DialogWindow.Show(Window.GetWindow(this)!, q, "logy", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        var mergeKeys = PullRemote is { } pullRemote
            ? await PullKeysAsync(pullRemote, pr.SourceBranch, pr.TargetBranch, pr.Title, pr.Description)
            : TicketRefs.Keys([pr.Title, pr.Description]);
        var merged = false;
        await PullActionAsync("merging…", async ct =>
        {
            var r = await App.Pulls.MergeAsync(_pullSource, Repo.Path, pr, method, ct);
            if (r.Ok)
            {
                merged = true;
                PullStatus.Text = $"merged #{pr.Id} into {pr.TargetBranch}";
                PullList.SelectedItem = null;
                await LoadPullsAsync();
            }

            return r;
        });

        if (merged)
        {
            await PullTicketsAsync(mergeKeys, AsanaService.Done,
                AsanaComments.PullMerged(Repo.Name, pr.Id, pr.Title, pr.TargetBranch, pr.WebUrl));
        }

        if (merged && HasRemote)
        {
            // Bring the merge into the tree.
            await RunCommandAsync("Fetch", FetchButton, ct => GitAsync(["fetch", "--all", "--prune"], true, ct));
        }
    }

    /// <summary>One pull request write at a time per panel; failures go to the error bar.</summary>
    private async Task PullActionAsync(string busyText, Func<CancellationToken, Task<PullActionResult>> action,
        Func<PullActionResult, Task>? afterOk = null)
    {
        PullActionResult? ok = null;
        _pullBusy = true;
        SetPullActionsEnabled(false);
        PullStatus.Text = busyText;
        try
        {
            var r = await action(_life.Token);
            if (r.Ok)
            {
                ClearFailure();
                ok = r;
            }
            else
            {
                PullStatus.Text = "";
                ShowError(r.Error!, r.Error!, null);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _pullBusy = false;
            SetPullActionsEnabled(true);
        }

        if (ok is not null && afterOk is not null)
        {
            await afterOk(ok);
        }
    }

    // ---- selection and details ----

    private void CommitList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(CommitList);
        // Clicking the selected row again clears the selection and hides the pane.
        if (e.OriginalSource is DependencyObject src
            && ItemsControl.ContainerFromElement(CommitList, src) is ListBoxItem { IsSelected: true })
        {
            CommitList.SelectedItem = null;
            e.Handled = true;
        }
    }

    private void CommitList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CommitList.SelectedItem = null;
            e.Handled = true;
        }
    }

    private async void CommitList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _detailsCts?.Cancel();
        if (CommitList.SelectedItem is not CommitRowViewModel { IsFooter: false } row)
        {
            DetailsPane.Visibility = Visibility.Collapsed;
            return;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        _detailsCts = cts;
        DetailsPane.Visibility = Visibility.Visible;
        DetailsMessage.Text = "loading…";
        DetailsFiles.Text = "";
        TicketBar.Visibility = Visibility.Collapsed;
        try
        {
            var hash = row.Hash;
            var msg = await GitAsync(["show", "--no-patch", "--format=%B", hash], false, cts.Token);
            var files = await GitAsync(
                ["diff-tree", "--root", "--no-commit-id", "--name-status", "-r", "-m", "--first-parent", hash], false, cts.Token);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            DetailsMessage.Text = msg.Ok ? msg.StdOut.Trim() : GitErrors.Friendly(msg, Repo.Remote);
            if (msg.Ok)
            {
                ShowTickets(row, msg.StdOut, cts.Token);
            }
            DetailsFiles.Text = files.Ok
                ? string.Join('\n', files.StdOut.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(l => l.Replace('\t', ' ')))
                : "";
        }
        catch (OperationCanceledException)
        {
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            DetailsMessage.Text = ex.Message;
        }
    }

    // ---- board ----

    private void Board_Click(object sender, RoutedEventArgs e) =>
        new BoardWindow(Repo) { Owner = Window.GetWindow(this) }.Show();

    /// <summary>Drags a commit row; a board card accepts it (<see cref="CommitDrag.Format"/>).</summary>
    private void CommitList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragStart is not { } start)
        {
            _dragStart = null;
            return;
        }

        var d = e.GetPosition(CommitList) - start;
        if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _dragStart = null;
        if (e.OriginalSource is not DependencyObject src
            || ItemsControl.ContainerFromElement(CommitList, src) is not ListBoxItem { DataContext: CommitRowViewModel { Row: { } row } vm })
        {
            return;
        }

        var drag = new CommitDrag(Repo.Name, Repo.GitDir, vm.Hash, vm.ShortHash, vm.Subject, row.Commit.Author,
            CommitLinks.CommitUrl(_pullSource, vm.Hash), CommitLinks.HostName(_pullSource));
        DragDrop.DoDragDrop(CommitList, new DataObject(CommitDrag.Format, drag), DragDropEffects.Link);
    }

    // ---- Asana tickets ----

    /// <summary>Ticket chips and "Send to Asana" for a commit whose message has asana:/closes: lines.</summary>
    private void ShowTickets(CommitRowViewModel row, string message, CancellationToken ct)
    {
        _ticketRow = row;
        _ticketRefs = TicketRefs.Parse(message);
        TicketChips.Children.Clear();
        TicketStatus.Text = "";
        if (_ticketRefs.Count == 0 || !App.Asana.Enabled || ct.IsCancellationRequested)
        {
            TicketBar.Visibility = Visibility.Collapsed;
            return;
        }

        foreach (var r in _ticketRefs)
        {
            var key = r.Key;
            var b = new Button
            {
                Content = r.Verb == TicketVerb.Close ? key + " ✓" : key,
                Style = (Style)FindResource("TextButton"),
                Height = 24,
                Padding = new Thickness(8, 0, 8, 0),
                FontSize = 11,
                Margin = new Thickness(0, 0, 4, 4),
                ToolTip = r.Verb == TicketVerb.Close ? $"Closes {key}: open it in Asana" : $"Open {key} in Asana",
            };
            b.Click += async (_, _) => await OpenTicketAsync(key);
            TicketChips.Children.Add(b);
        }

        SetTicketSent(PostedCommits.Load(Repo.GitDir).Contains(row.Hash));
        TicketBar.Visibility = Visibility.Visible;
    }

    private bool _ticketSent;

    /// <summary>Send icon while the commit can still be sent; a check once it is on its tickets.</summary>
    private void SetTicketSent(bool sent)
    {
        _ticketSent = sent;
        SendTicketsButton.Content = sent ? "\uE73E" : "\uE724";
        SendTicketsButton.ToolTip = sent
            ? "Sent: already commented on its tickets"
            : "Send to Asana: comment this commit on its tickets and move them on the board";
        SendTicketsButton.IsEnabled = !sent && !_asanaBusy;
    }

    private async Task OpenTicketAsync(string key)
    {
        if (_asanaBusy)
        {
            return;
        }

        await AsanaJobAsync($"finding {key}…", async ct =>
        {
            var found = await App.Asana.ResolveAsync([key], ct);
            if (!found.TryGetValue(key, out var t) || !t.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return $"{key} not found on Asana";
            }

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(t.Url) { UseShellExecute = true });
            return "";
        });
    }

    private async void SendTickets_Click(object sender, RoutedEventArgs e)
    {
        if (_ticketRow is not { Row: { } graphRow } row || _ticketRefs.Count == 0 || _asanaBusy)
        {
            return;
        }

        var refs = _ticketRefs;
        var plan = string.Join("\n", refs.Select(r =>
            $"{r.Key} → {(r.Verb == TicketVerb.Close ? AsanaService.InReview : AsanaService.InProgress)}"));
        if (DialogWindow.Show(Window.GetWindow(this)!, $"Comment commit {row.ShortHash} on Asana and move:\n\n{plan}", "logy",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        var url = CommitLinks.CommitUrl(_pullSource, row.Hash);
        if (url is not null)
        {
            var onRemote = await GitAsync(["branch", "-r", "--contains", row.Hash], false, _life.Token);
            if (onRemote.Ok && onRemote.StdOut.Trim().Length == 0
                && DialogWindow.Show(Window.GetWindow(this)!,
                    $"{row.ShortHash} is not pushed yet, so its {CommitLinks.HostName(_pullSource)} link will not open until you push. Send anyway?",
                    "logy", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }
        }

        var html = AsanaComments.Commit(Repo.Name, row.ShortHash, row.Subject, graphRow.Commit.Author, url, CommitLinks.HostName(_pullSource));
        var updates = refs.Select(r => new TicketUpdate(r.Key, html,
            r.Verb == TicketVerb.Close ? AsanaService.InReview : AsanaService.InProgress)).ToList();
        await AsanaJobAsync("sending to Asana…", async ct =>
        {
            var outcome = await App.Asana.UpdateAsync(updates, ct);
            if (outcome.Done.Count > 0)
            {
                PostedCommits.Add(Repo.GitDir, row.Hash);
                if (ReferenceEquals(_ticketRow, row))
                {
                    SetTicketSent(true);
                }
            }

            return outcome.Ok ? "sent: " + outcome.Summary : throw new AsanaException(outcome.Summary);
        });
    }

    /// <summary>Ticket keys of a pull request: its title, description and the commits it brings.</summary>
    private async Task<IReadOnlyList<string>> PullKeysAsync(string remote, string source, string target, string title, string description)
    {
        var log = await GitAsync(["log", "--format=%B", $"{remote}/{target}..{remote}/{source}"], false, _life.Token);
        return TicketRefs.Keys([title, description, log.Ok ? log.StdOut : ""]);
    }

    /// <summary>After a pull request is created or merged: asks, then comments the link and moves the tickets.</summary>
    private async Task PullTicketsAsync(IReadOnlyList<string> keys, string column, string html)
    {
        if (keys.Count == 0 || !App.Asana.Enabled || _shutdown)
        {
            return;
        }

        if (DialogWindow.Show(Window.GetWindow(this)!,
                $"Move {string.Join(", ", keys)} to {column} on Asana and comment the pull request link?", "logy",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        var updates = keys.Select(k => new TicketUpdate(k, html, column)).ToList();
        await AsanaJobAsync("updating Asana…", async ct =>
        {
            var outcome = await App.Asana.UpdateAsync(updates, ct);
            return outcome.Ok ? "Asana: " + outcome.Summary : throw new AsanaException(outcome.Summary);
        }, PullStatus);
    }

    /// <summary>One Asana job per panel. The job returns a status line; failures go to the error bar.</summary>
    private async Task AsanaJobAsync(string busyText, Func<CancellationToken, Task<string>> job, TextBlock? status = null)
    {
        status ??= TicketStatus;
        _asanaBusy = true;
        SendTicketsButton.IsEnabled = false;
        status.Text = busyText;
        try
        {
            status.Text = await job(_life.Token);
        }
        catch (AsanaException ex)
        {
            status.Text = "";
            ShowError(ex.Message, ex.Message, null);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _asanaBusy = false;
            SendTicketsButton.IsEnabled = !_ticketSent;
        }
    }

    // ---- live refresh (6.3) ----

    private void StartWatchers()
    {
        AddWatcher(Repo.GitDir);
        if (Repo.CommonDir is { } common && !string.Equals(common, Repo.GitDir, StringComparison.OrdinalIgnoreCase))
        {
            AddWatcher(common);
        }
    }

    private void AddWatcher(string dir)
    {
        if (!Directory.Exists(dir))
        {
            return;
        }

        try
        {
            var w = new FileSystemWatcher(dir)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            w.Changed += (_, e) => OnFsEvent(dir, e.FullPath);
            w.Created += (_, e) => OnFsEvent(dir, e.FullPath);
            w.Deleted += (_, e) => OnFsEvent(dir, e.FullPath);
            w.Renamed += (_, e) => OnFsEvent(dir, e.FullPath);
            w.Error += (_, _) => Kick();
            w.EnableRaisingEvents = true;
            _watchers.Add(w);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            // No live refresh for this dir; buttons still refresh.
        }
    }

    /// <summary>True for HEAD, index, packed-refs, FETCH_HEAD, ORIG_HEAD and anything under refs/; never *.lock or objects/.</summary>
    internal static bool Counts(string root, string fullPath)
    {
        var rel = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
        if (rel.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) || rel.StartsWith("objects/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return rel is "HEAD" or "index" or "packed-refs" or "FETCH_HEAD" or "ORIG_HEAD"
               || rel.StartsWith("refs/", StringComparison.Ordinal);
    }

    private void OnFsEvent(string root, string fullPath)
    {
        if (Counts(root, fullPath))
        {
            Kick();
        }
    }

    private void Kick() => Dispatcher.BeginInvoke(() =>
    {
        if (_shutdown)
        {
            return;
        }

        _debounce.Stop();
        _debounce.Start();
    });

    private static ScrollViewer? FindScrollViewer(DependencyObject d)
    {
        if (d is ScrollViewer sv)
        {
            return sv;
        }

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
        {
            if (FindScrollViewer(VisualTreeHelper.GetChild(d, i)) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
