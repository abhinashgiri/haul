using System.Windows;
using System.Windows.Controls;

namespace Haul.App;

/// <summary>
/// Corrects two things in the Fluent theme's menus, for every menu in Haul: shortcut hints ("Ctrl+N") are in the colour
/// of switched-off text and not lined up on the right; and in a menu with a ticked item, items with a submenu start
/// further left than the others, because only their row has no column for the tick. On a low screen the rows are also
/// closer together: the download list's menu is longer than a 1366x768 screen at 125% otherwise. Works on the finished items instead
/// of copying the theme's templates; a theme with other part names simply stays as it is.
/// </summary>
static class MenuLook
{
    const string TickColumn = "MenuItemCheckBoxIconColumnGroup";
    static bool _attached;

    public static void Attach()
    {
        if (_attached) return;
        _attached = true;
        EventManager.RegisterClassHandler(typeof(MenuItem), MenuItem.SubmenuOpenedEvent, new RoutedEventHandler((s, e) =>
        {
            if (ReferenceEquals(s, e.OriginalSource)) Correct((ItemsControl)s);
        }), handledEventsToo: true);
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, new RoutedEventHandler((s, _) => Correct((ItemsControl)s)), handledEventsToo: true);
    }

    static void Correct(ItemsControl menu)
    {
        Items(menu);
        // Items made or filled by the menu's own "opening" code just now.
        menu.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => Items(menu));
    }

    static void Tighten(Grid row, bool lowScreen)
    {
        double space = lowScreen ? 2 : 6;   // 6 is the theme's own
        if (row.Margin.Top != space) row.Margin = new Thickness(row.Margin.Left, space, row.Margin.Right, space);
    }

    static void Items(ItemsControl menu)
    {
        try
        {
            bool lowScreen = SystemParameters.WorkArea.Height < 760;
            foreach (var item in menu.Items.OfType<MenuItem>())
            {
                item.ApplyTemplate();
                if (item.Template is not { } template) continue;
                if (template.FindName("InputGestureText", item) is TextBlock hint)
                {
                    hint.SetResourceReference(TextBlock.ForegroundProperty, "SubtleFg");
                    hint.FontSize = 12;
                    hint.HorizontalAlignment = HorizontalAlignment.Right;
                    hint.VerticalAlignment = VerticalAlignment.Center;
                    if (hint.Parent is Grid line) Tighten(line, lowScreen);
                }
                if (template.FindName("MenuItemContent", item) is not Grid row) continue;
                Tighten(row, lowScreen);
                if (row.ColumnDefinitions.All(c => c.SharedSizeGroup != TickColumn))
                {
                    row.ColumnDefinitions.Insert(0, new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = TickColumn });
                    foreach (UIElement part in row.Children) Grid.SetColumn(part, Grid.GetColumn(part) + 1);
                }
            }
        }
        catch (InvalidOperationException) { /* only the looks: never keep a menu from opening */ }
    }
}
