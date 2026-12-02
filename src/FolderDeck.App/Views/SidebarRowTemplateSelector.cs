using System.Windows;
using System.Windows.Controls;
using FolderDeck.ViewModels;

namespace FolderDeck.Views;

/// <summary>A row of a grouped sidebar section: a 登録グループ heading gets <see cref="Group"/>, an entry <see cref="Item"/>.</summary>
public sealed class SidebarRowTemplateSelector : DataTemplateSelector
{
    public DataTemplate? Group { get; set; }

    public DataTemplate? Item { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container) =>
        item is SidebarGroupViewModel ? Group : Item;
}
