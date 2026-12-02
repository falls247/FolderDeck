using System.Windows;
using System.Windows.Controls;
using FolderDeck.Shell;

namespace FolderDeck.Views;

/// <summary>このアプリについて (設定 → データ): the version and the kind of exe, with コピー for bug reports.</summary>
public partial class AboutDialog : Window
{
    public AboutDialog()
    {
        InitializeComponent();
        var lines = AppBuildInfo.Lines();
        for (int i = 0; i < lines.Count; i++)
        {
            InfoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new TextBlock { Text = lines[i].Label, Margin = new Thickness(0, 3, 16, 3), Foreground = (System.Windows.Media.Brush)FindResource("Brush.Muted") };
            // Selectable, so one value can be copied on its own too.
            var value = new TextBox
            {
                Text = lines[i].Value,
                IsReadOnly = true,
                BorderThickness = new Thickness(0),
                Background = System.Windows.Media.Brushes.Transparent,
                Foreground = (System.Windows.Media.Brush)FindResource("Brush.Text"),
                Padding = new Thickness(0),
                Margin = new Thickness(0, 3, 0, 3),
                TextWrapping = TextWrapping.Wrap,
            };
            System.Windows.Automation.AutomationProperties.SetName(value, lines[i].Label);
            Grid.SetRow(label, i);
            Grid.SetRow(value, i);
            Grid.SetColumn(value, 1);
            InfoGrid.Children.Add(label);
            InfoGrid.Children.Add(value);
        }

        SourceInitialized += (_, _) => (Application.Current as App)?.Theme?.ApplyTitleBar(this);
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        bool copied = ShellActions.CopyPath(AppBuildInfo.ClipboardText());
        CopiedText.Text = copied ? "クリップボードにコピーしました。" : "クリップボードを使えませんでした。もう一度お試しください。";
        CopiedText.Visibility = Visibility.Visible;
    }
}
