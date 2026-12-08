using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Logy.Core.Asana;
using Logy.Core.Repos;

namespace Logy;

/// <summary>
/// A repo's commit tree on the left and its Asana board (one column per section) in the main area.
/// Dropping a commit from the tree on a card comments the commit, with its link, on that ticket.
/// The board loads on open and on Refresh only; nothing runs in the background.
/// </summary>
public partial class BoardWindow : Window
{
    private const double ColumnWidth = 250;

    private readonly RepoInfo _repo;
    private readonly RepoPanel _tree;
    private readonly CancellationTokenSource _life = new();
    private AsanaBoard? _board;
    private bool _busy;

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
        StateChanged += (_, _) => MaxButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        Loaded += async (_, _) => await LoadAsync();
    }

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
            if (_board is null)
            {
                Columns.Children.Clear();
                BoardMessage.Text = $"No Asana project \"repo: {_repo.Name}\" in the portfolio set in Settings.";
                BoardMessage.Visibility = Visibility.Visible;
                StatusText.Text = "";
                return;
            }

            BoardMessage.Visibility = Visibility.Collapsed;
            OpenButton.IsEnabled = true;
            TitleText.Text = _board.Project.Name;
            var open = _board.Columns.Sum(c => c.Cards.Count(x => !x.Completed));
            StatusText.Text = $"{open} open · drop a commit on a card to link it";
            Render(_board);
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

    private void Render(AsanaBoard board)
    {
        Columns.Children.Clear();
        foreach (var col in board.Columns)
        {
            var cards = new StackPanel();
            foreach (var card in col.Cards)
            {
                cards.Children.Add(Card(card));
            }

            var header = new DockPanel { Margin = new Thickness(10, 8, 10, 6) };
            var count = new TextBlock
            {
                Text = col.Cards.Count.ToString(),
                FontSize = 11,
                Foreground = Res("Brush.TextTertiary"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            DockPanel.SetDock(count, Dock.Right);
            header.Children.Add(count);
            header.Children.Add(new TextBlock { Text = col.Name, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });

            var body = new DockPanel();
            DockPanel.SetDock(header, Dock.Top);
            body.Children.Add(header);
            body.Children.Add(new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = cards,
                Padding = new Thickness(6, 0, 6, 6),
            });

            Columns.Children.Add(new Border
            {
                Width = ColumnWidth,
                Margin = new Thickness(0, 0, 8, 0),
                Background = Res("Brush.Card"),
                CornerRadius = new CornerRadius(6),
                Child = body,
            });
        }
    }

    private Border Card(BoardCard card)
    {
        var text = new StackPanel();
        if (card.Key is not null)
        {
            text.Children.Add(new TextBlock
            {
                Text = card.Key,
                FontFamily = (FontFamily)FindResource("Font.Mono"),
                FontSize = 10,
                Foreground = Res("Brush.TextTertiary"),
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
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 0, 0, 6),
            Child = text,
            AllowDrop = true,
            Cursor = Cursors.Hand,
            ToolTip = "Click to open in Asana. Drop a commit here to link it.",
        };
        var normal = border.Background;
        border.MouseEnter += (_, _) => border.Background = Res("Brush.Row.Hover");
        border.MouseLeave += (_, _) => border.Background = normal;
        border.MouseLeftButtonUp += (_, _) => OpenUrl(card.Url);
        border.DragEnter += (_, e) => CardDrag(border, e, true);
        border.DragOver += (_, e) => CardDrag(border, e, true);
        border.DragLeave += (_, e) => CardDrag(border, e, false);
        border.Drop += async (_, e) =>
        {
            border.Background = normal;
            if (e.Data.GetData(CommitDrag.Format) is CommitDrag drag)
            {
                e.Handled = true;
                await LinkAsync(card, drag, linked);
            }
        };
        return border;
    }

    private void CardDrag(Border border, DragEventArgs e, bool over)
    {
        var ok = e.Data.GetDataPresent(CommitDrag.Format);
        e.Effects = ok ? DragDropEffects.Link : DragDropEffects.None;
        border.Background = Res(ok && over ? "Brush.Button.Hover" : "Brush.Header");
        e.Handled = true;
    }

    private async Task LinkAsync(BoardCard card, CommitDrag drag, TextBlock linked)
    {
        var name = card.Key ?? card.Title;
        if (MessageBox.Show(this, $"Link commit {drag.ShortHash} \"{drag.Subject}\" to {name}?\n\nlogy comments the commit, with its {drag.Host} link, on the ticket.",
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

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (_board is not null)
        {
            OpenUrl($"https://app.asana.com/0/{_board.Project.Gid}/board");
        }
    }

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
