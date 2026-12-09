using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Logy.Core.Asana;
using Logy.Core.Repos;

namespace Logy;

/// <summary>
/// A repo's commit tree on the left and its Asana board (one column per section) in the main area.
/// Drop a commit from the tree on a card to comment it on that ticket; drag a card to another column
/// to move it. The board loads on open and on Refresh only; nothing runs in the background.
/// </summary>
public partial class BoardWindow : Window
{
    private const string CardFormat = "logy/card";
    private const double MinColumn = 150;
    private const double Gap = 8;

    /// <summary>Status colours: Backlog grey, To Do blue, In Progress amber, In Review purple, Done green.</summary>
    private static readonly Dictionary<string, string> StatusColors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Backlog"] = "#8A8A8A",
        ["To Do"] = "#4C9AFF",
        ["In Progress"] = "#F2A93B",
        ["In Review"] = "#A371F7",
        ["Done"] = "#3FB950",
    };

    private readonly RepoInfo _repo;
    private readonly RepoPanel _tree;
    private readonly CancellationTokenSource _life = new();
    private readonly List<(BoardColumn Column, List<BoardCard> Cards)> _columns = [];
    private AsanaBoard? _board;
    private bool _busy;
    private Point? _cardDown;
    private bool _dragged;

    public BoardWindow(RepoInfo repo)
    {
        InitializeComponent();
        Native.DwmHelper.Apply(this);
        _repo = repo;
        TitleText.Text = $"{repo.Name} · board";
        Title = $"logy board · {repo.Name}";
        _tree = new RepoPanel(repo) { InBoard = true };
        _tree.CloseRequested += (_, _) => Close();
        TreeHost.Content = _tree;
        FitToScreen();
        StateChanged += (_, _) => MaxButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        Loaded += async (_, _) => await LoadAsync();
    }

    /// <summary>Opens over most of the current screen so every column fits; the tree takes about a quarter.</summary>
    private void FitToScreen()
    {
        var area = SystemParameters.WorkArea;
        Width = Math.Max(MinWidth, Math.Floor(area.Width * 0.94));
        Height = Math.Max(MinHeight, Math.Floor(area.Height * 0.92));
        Left = area.Left + (area.Width - Width) / 2;
        Top = area.Top + (area.Height - Height) / 2;
        TreeColumn.Width = new GridLength(Math.Clamp(Math.Floor(Width * 0.24), 260, 380));
    }

    private static Brush StatusBrush(string column) =>
        App.Brush(StatusColors.TryGetValue(column, out var hex) ? hex : "#6E6E6E");

    private async Task LoadAsync()
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        RefreshButton.IsEnabled = false;
        StatusText.Text = "loading…";
        try
        {
            _board = await App.Asana.BoardAsync(_repo.Name, _life.Token);
            _columns.Clear();
            if (_board is null)
            {
                Columns.Children.Clear();
                BoardMessage.Text = $"No Asana project \"repo: {_repo.Name}\" in the portfolio set in Settings.";
                BoardMessage.Visibility = Visibility.Visible;
                StatusText.Text = "";
                return;
            }

            BoardMessage.Visibility = Visibility.Collapsed;
            TitleText.Text = _board.Project.Name;
            _columns.AddRange(_board.Columns.Select(c => (c, c.Cards.ToList())));
            Render();
        }
        catch (AsanaException ex)
        {
            BoardMessage.Text = ex.Message;
            BoardMessage.Visibility = Visibility.Visible;
            StatusText.Text = "";
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _busy = false;
            RefreshButton.IsEnabled = true;
        }
    }

    private void SetStatus()
    {
        var open = _columns.Sum(c => c.Cards.Count(x => !x.Completed));
        StatusText.Text = $"{open} open · drag a commit onto a card to link it, drag a card to move it";
    }

    private void Render()
    {
        Columns.Children.Clear();
        foreach (var (col, cards) in _columns)
        {
            Columns.Children.Add(ColumnView(col, cards));
        }

        FitColumns();
        SetStatus();
    }

    // ---- layout: columns share the width; scroll only below MinColumn each ----

    private void BoardScroll_SizeChanged(object sender, SizeChangedEventArgs e) => FitColumns();

    private void FitColumns()
    {
        var n = Columns.Children.Count;
        if (n == 0)
        {
            return;
        }

        var width = Math.Max(MinColumn, (BoardScroll.ActualWidth - Gap * (n - 1)) / n);
        foreach (var (child, i) in Columns.Children.OfType<FrameworkElement>().Select((c, i) => (c, i)))
        {
            child.Width = Math.Floor(width);
            child.Margin = new Thickness(0, 0, i == n - 1 ? 0 : Gap, 0);
        }
    }

    // ---- columns ----

    private Border ColumnView(BoardColumn col, List<BoardCard> cards)
    {
        var color = StatusBrush(col.Name);
        var list = new StackPanel();
        foreach (var card in cards)
        {
            list.Children.Add(CardView(card, col.Name));
        }

        if (cards.Count == 0)
        {
            list.Children.Add(new TextBlock
            {
                Text = "No tasks", FontSize = 11, Foreground = Res("Brush.TextTertiary"), Margin = new Thickness(4, 2, 4, 8),
            });
        }

        var header = new DockPanel { Margin = new Thickness(10, 8, 10, 8) };
        var count = new Border
        {
            Background = Res("Brush.Button"),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(7, 1, 7, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = cards.Count.ToString(), FontSize = 10, Foreground = Res("Brush.TextSecondary") },
        };
        DockPanel.SetDock(count, Dock.Right);
        header.Children.Add(count);
        header.Children.Add(new System.Windows.Shapes.Ellipse
        {
            Width = 8, Height = 8, Fill = color, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0),
        });
        header.Children.Add(new TextBlock
        {
            Text = col.Name, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var body = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        body.Children.Add(header);
        body.Children.Add(new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = list,
            Padding = new Thickness(6, 0, 6, 6),
        });

        var view = new Border
        {
            Background = Res("Brush.Card"),
            BorderBrush = color,
            BorderThickness = new Thickness(0, 3, 0, 0),
            CornerRadius = new CornerRadius(6),
            Child = body,
            AllowDrop = true,
        };
        var normal = view.Background;
        view.DragOver += (_, e) =>
        {
            if (e.Data.GetDataPresent(CardFormat))
            {
                e.Effects = DragDropEffects.Move;
                view.Background = Res("Brush.Row.Hover");
                e.Handled = true;
            }
        };
        view.DragLeave += (_, _) => view.Background = normal;
        view.Drop += async (_, e) =>
        {
            view.Background = normal;
            if (e.Data.GetData(CardFormat) is BoardCard card)
            {
                e.Handled = true;
                await MoveAsync(card, col);
            }
        };
        return view;
    }

    // ---- cards ----

    private Border CardView(BoardCard card, string column)
    {
        var text = new StackPanel();
        if (card.Key is not null)
        {
            text.Children.Add(new TextBlock
            {
                Text = card.Key,
                FontFamily = (FontFamily)FindResource("Font.Mono"),
                FontSize = 10,
                Foreground = StatusBrush(column),
            });
        }

        text.Children.Add(new TextBlock
        {
            Text = card.Title,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 0),
            Foreground = Res(card.Completed ? "Brush.TextSecondary" : "Brush.TextPrimary"),
        });
        var linked = new TextBlock { FontSize = 10, Foreground = Res("Brush.TextTertiary"), Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
        text.Children.Add(linked);

        var border = new Border
        {
            Background = Res("Brush.Header"),
            BorderBrush = StatusBrush(column),
            BorderThickness = new Thickness(3, 0, 0, 0),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 0, 0, 6),
            Child = text,
            AllowDrop = true,
            Cursor = Cursors.Hand,
            ToolTip = "Click to open in Asana. Drag to another column to move it. Drop a commit here to link it.",
        };
        var normal = border.Background;
        border.MouseEnter += (_, _) => border.Background = Res("Brush.Row.Hover");
        border.MouseLeave += (_, _) => border.Background = normal;
        border.PreviewMouseLeftButtonDown += (_, e) =>
        {
            _cardDown = e.GetPosition(this);
            _dragged = false;
        };
        border.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || _cardDown is not { } start)
            {
                return;
            }

            var d = e.GetPosition(this) - start;
            if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }

            _cardDown = null;
            _dragged = true;
            border.Opacity = 0.5;
            DragDrop.DoDragDrop(border, new DataObject(CardFormat, card), DragDropEffects.Move);
            border.Opacity = 1;
        };
        border.MouseLeftButtonUp += (_, _) =>
        {
            if (!_dragged)
            {
                OpenUrl(card.Url);
            }

            _cardDown = null;
            _dragged = false;
        };

        // Commits dropped from the tree. Cards being moved pass through to their column.
        void CommitOver(DragEventArgs e, bool over)
        {
            if (!e.Data.GetDataPresent(CommitDrag.Format))
            {
                return;
            }

            e.Effects = DragDropEffects.Link;
            border.Background = over ? Res("Brush.Button.Hover") : normal;
            e.Handled = true;
        }

        border.DragEnter += (_, e) => CommitOver(e, true);
        border.DragOver += (_, e) => CommitOver(e, true);
        border.DragLeave += (_, e) => CommitOver(e, false);
        border.Drop += async (_, e) =>
        {
            if (e.Data.GetData(CommitDrag.Format) is CommitDrag drag)
            {
                border.Background = normal;
                e.Handled = true;
                await LinkAsync(card, drag, linked);
            }
        };
        return border;
    }

    private async Task MoveAsync(BoardCard card, BoardColumn to)
    {
        var from = _columns.FirstOrDefault(c => c.Cards.Any(x => x.Gid == card.Gid));
        if (from.Column is null || from.Column.Gid == to.Gid)
        {
            return;
        }

        var toDone = to.Name.Equals(AsanaService.Done, StringComparison.OrdinalIgnoreCase);
        var fromDone = from.Column.Name.Equals(AsanaService.Done, StringComparison.OrdinalIgnoreCase);
        var name = card.Key ?? card.Title;

        // Show the move at once; reload the board if Asana refuses it.
        from.Cards.RemoveAll(x => x.Gid == card.Gid);
        _columns.First(c => c.Column.Gid == to.Gid).Cards.Insert(0, card with { Completed = toDone || (card.Completed && !fromDone) });
        Render();
        StatusText.Text = $"moving {name} to {to.Name}…";
        try
        {
            await App.Asana.MoveCardAsync(card.Gid, to.Gid, toDone, fromDone, _life.Token);
            SetStatus();
            StatusText.Text = $"moved {name} to {to.Name} · " + StatusText.Text;
        }
        catch (AsanaException ex)
        {
            await LoadAsync();
            StatusText.Text = ex.Message;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task LinkAsync(BoardCard card, CommitDrag drag, TextBlock linked)
    {
        var name = card.Key ?? card.Title;
        if (DialogWindow.Show(this, $"Link commit {drag.ShortHash} \"{drag.Subject}\" to {name}?\n\nlogy comments the commit, with its {drag.Host} link, on the ticket.",
                "logy", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        StatusText.Text = $"linking {drag.ShortHash} to {name}…";
        try
        {
            var html = AsanaComments.Commit(drag.Repo, drag.ShortHash, drag.Subject, drag.Author, drag.Url, drag.Host);
            await App.Asana.LinkCommitAsync(card.Gid, html, _life.Token);
            PostedCommits.Add(drag.GitDir, drag.Hash);
            linked.Text = (linked.Visibility == Visibility.Visible ? linked.Text + " · " : "linked ") + drag.ShortHash;
            linked.Visibility = Visibility.Visible;
            StatusText.Text = $"linked {drag.ShortHash} to {name}";
        }
        catch (AsanaException ex)
        {
            StatusText.Text = ex.Message;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static void OpenUrl(string url)
    {
        if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
    }

    private Brush Res(string key) => (Brush)FindResource(key);

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadAsync();

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _life.Cancel();
        _tree.Shutdown();
        base.OnClosed(e);
    }
}
