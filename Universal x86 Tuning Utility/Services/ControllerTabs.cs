using System.Windows;
using System.Windows.Controls;

namespace Universal_x86_Tuning_Utility.Services;

internal static class ControllerTabs
{
    internal static TabItem? Move(FrameworkElement page, int direction)
    {
        if (direction is not (-1 or 1)) return null;

        foreach (var tabs in ControllerTree.Descendants<TabControl>(page))
        {
            if (!tabs.IsVisible || !tabs.IsEnabled || !tabs.IsHitTestVisible) continue;

            int count = tabs.Items.Count;
            int index = tabs.SelectedIndex;
            if (index < 0 && direction < 0) index = 0;
            for (int i = 0; i < count; i++)
            {
                index = (index + count + direction) % count;
                if (tabs.ItemContainerGenerator.ContainerFromIndex(index) is not TabItem item ||
                    item.IsSelected || !item.IsVisible || !item.IsEnabled || !item.IsHitTestVisible) continue;

                tabs.SetCurrentValue(TabControl.SelectedIndexProperty, index);
                return item.IsSelected ? item : null;
            }
        }

        return null;
    }
}
