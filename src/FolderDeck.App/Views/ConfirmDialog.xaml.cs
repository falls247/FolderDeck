using System.Windows;

namespace FolderDeck.Views;

/// <summary>Themed confirmation (登録解除, 実行形式, 履歴のクリア…).</summary>
public partial class ConfirmDialog : Window
{
    public ConfirmDialog(string title, string body, string? path, string primaryText, bool danger, bool focusPrimary = false)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        BodyText.Text = body;
        if (string.IsNullOrEmpty(path))
        {
            PathBox.Visibility = Visibility.Collapsed;
        }
        else
        {
            PathText.Text = path;
        }

        PrimaryButton.Content = primaryText;
        if (danger)
        {
            PrimaryButton.Style = (Style)FindResource("Btn.Danger");
        }

        // Risky actions start with the safe choice focused; Enter alone never confirms them. One that can be
        // undone (focusPrimary: ごみ箱に移動, Ctrl + Z brings it back) starts on the action, red all the same.
        Loaded += (_, _) =>
        {
            if (danger && !focusPrimary)
            {
                CancelButton.Focus();
            }
            else
            {
                PrimaryButton.IsDefault = true;
                PrimaryButton.Focus();
            }
        };
        SourceInitialized += (_, _) => (Application.Current as App)?.Theme?.ApplyTitleBar(this);

        // A key still held from what opened the dialog (the Enter that confirmed a name) repeats
        // into it: only a new press answers (Button.OnKeyDown does not look at IsRepeat).
        PreviewKeyDown += (_, e) =>
        {
            if (e.IsRepeat)
            {
                e.Handled = true;
            }
        };
    }

    private void OnPrimary(object sender, RoutedEventArgs e) => DialogResult = true;
}
