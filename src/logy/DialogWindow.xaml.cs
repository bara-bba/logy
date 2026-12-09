using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Logy;

/// <summary>
/// logy's dark replacement for <see cref="MessageBox"/>: same arguments and result, themed like the rest
/// of the app. Enter picks the accent button (Yes / OK), Esc picks No / Cancel or closes.
/// </summary>
public partial class DialogWindow : Window
{
    private MessageBoxResult _result;
    private readonly MessageBoxResult _escape;

    private DialogWindow(string text, string title, MessageBoxButton buttons, MessageBoxImage image)
    {
        InitializeComponent();
        Native.DwmHelper.Apply(this);
        MessageText.Text = text;
        TitleText.Text = title;
        Title = title;

        (IconText.Text, IconText.Foreground) = image switch
        {
            MessageBoxImage.Error => ("\uEA39", (Brush)FindResource("Brush.Danger")),
            MessageBoxImage.Warning => ("\uE7BA", (Brush)FindResource("Brush.Danger")),
            MessageBoxImage.Question => ("\uE9CE", (Brush)FindResource("Brush.TextSecondary")),
            _ => ("\uE946", (Brush)FindResource("Brush.TextSecondary")),
        };

        var spec = buttons switch
        {
            MessageBoxButton.YesNo => new[] { ("No", MessageBoxResult.No), ("Yes", MessageBoxResult.Yes) },
            MessageBoxButton.YesNoCancel => [("Cancel", MessageBoxResult.Cancel), ("No", MessageBoxResult.No), ("Yes", MessageBoxResult.Yes)],
            MessageBoxButton.OKCancel => [("Cancel", MessageBoxResult.Cancel), ("OK", MessageBoxResult.OK)],
            _ => [("OK", MessageBoxResult.OK)],
        };
        _escape = spec[0].Item2;
        _result = _escape;

        for (var i = 0; i < spec.Length; i++)
        {
            var (label, result) = spec[i];
            var primary = i == spec.Length - 1;
            var b = new Button
            {
                Content = label,
                MinWidth = 72,
                Style = (Style)FindResource(primary ? "AccentTextButton" : "TextButton"),
                Margin = new Thickness(i == 0 ? 0 : 8, 0, 0, 0),
                IsDefault = primary,
                IsCancel = i == 0 && spec.Length > 1,
            };
            b.Click += (_, _) =>
            {
                _result = result;
                Close();
            };
            Buttons.Children.Add(b);
        }
    }

    /// <summary>Same as <see cref="MessageBox.Show(Window, string, string, MessageBoxButton, MessageBoxImage)"/>.</summary>
    public static MessageBoxResult Show(Window? owner, string text, string title = "logy",
        MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage image = MessageBoxImage.None)
    {
        var w = new DialogWindow(text, title, buttons, image);
        if (owner is { IsLoaded: true })
        {
            w.Owner = owner;
        }
        else
        {
            w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            w.ShowInTaskbar = true;
        }

        w.ShowDialog();
        return w._result;
    }

    /// <summary>Owner-less form, for startup and crash messages.</summary>
    public static MessageBoxResult Show(string text, string title = "logy",
        MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage image = MessageBoxImage.None) =>
        Show(Application.Current?.MainWindow, text, title, buttons, image);

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        _result = _escape;
        Close();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _result = _escape;
            Close();
        }
    }
}
