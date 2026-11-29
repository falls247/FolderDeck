using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace FolderDeck.Views;

/// <summary>
/// The lines of a text preview (PreviewView.xaml: template, virtualizing panel, scroll bar). An
/// ItemsControl, not a ListBox: a ListBoxItem marks the left press handled, and the press on a line
/// has to reach the card, where it opens the file. Its automation peer is a plain element, as
/// <see cref="CardRowItems"/>'s: the children come from the realized rows only, not an item peer for
/// each of up to 50,000 lines.
/// </summary>
public sealed class PreviewLinesList : ItemsControl
{
    protected override AutomationPeer OnCreateAutomationPeer() => new PlainItemsPeer(this, AutomationControlType.Document, "PreviewLines");
}
