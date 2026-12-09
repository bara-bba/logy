using System.Windows;
using System.Windows.Input;

namespace Logy;

/// <summary>logy's own small update prompt: Update or Later, nothing else (design doc 6.6).</summary>
public partial class UpdatePromptWindow : Window
{
    private readonly string _notesUrl;

    private UpdatePromptWindow(string version)
    {
        InitializeComponent();
        Native.DwmHelper.Apply(this);
        MessageText.Text = $"logy {version} is ready to install";
        CurrentText.Text = $"You have {App.Version}. logy restarts after the update.";
        _notesUrl = $"{App.RepositoryUrl}/releases/tag/v{version}";
        NotesLink.ToolTip = _notesUrl;
    }

    /// <summary>True when the user pressed Update.</summary>
    public static bool Ask(Window owner, string version)
    {
        var w = new UpdatePromptWindow(version);
        if (owner is { IsLoaded: true })
        {
            w.Owner = owner;
        }
        else
        {
            w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        return w.ShowDialog() == true;
    }

    private void Notes_Click(object sender, RoutedEventArgs e) =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_notesUrl) { UseShellExecute = true });

    private void Update_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void Later_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
        }
    }
}
