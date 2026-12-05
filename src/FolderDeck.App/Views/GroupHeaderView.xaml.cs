using System.Windows;
using System.Windows.Controls;
using FolderDeck.ViewModels;

namespace FolderDeck.Views;

/// <summary>What a click on a group's heading tells the window: the group's key (<see cref="CardGroupView.Key"/>).</summary>
public sealed class GroupToggleEventArgs(RoutedEvent routedEvent, object source, string key) : RoutedEventArgs(routedEvent, source)
{
    public string Key { get; } = key;
}

/// <summary>The heading row of a group (see the XAML): a click raises <see cref="ToggleEvent"/>, which bubbles to the window.</summary>
public partial class GroupHeaderView : UserControl
{
    public static readonly RoutedEvent ToggleEvent = EventManager.RegisterRoutedEvent(
        "Toggle", RoutingStrategy.Bubble, typeof(EventHandler<GroupToggleEventArgs>), typeof(GroupHeaderView));

    public GroupHeaderView()
    {
        InitializeComponent();
    }

    private void OnClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is CardGroupView group)
        {
            RaiseEvent(new GroupToggleEventArgs(ToggleEvent, this, group.Key));
        }
    }
}
