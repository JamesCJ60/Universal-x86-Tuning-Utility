using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Universal_x86_Tuning_Utility.ViewModels;

namespace Universal_x86_Tuning_Utility.Views.Controls;

public sealed class GameRows : ListBox
{
    private bool _queued;

    public GameRows()
    {
        Loaded += (_, _) => QueueUpdate();
        IsVisibleChanged += (_, _) => QueueUpdate();
        AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => QueueUpdate()));
    }

    protected override void OnItemsChanged(NotifyCollectionChangedEventArgs e)
    {
        base.OnItemsChanged(e);
        QueueUpdate();
    }

    protected override void ClearContainerForItemOverride(DependencyObject element, object item)
    {
        if (item is GameTile[] row)
            foreach (var tile in row) GamesViewModel.CancelPriceCheck(tile);
        base.ClearContainerForItemOverride(element, item);
    }

    private void QueueUpdate()
    {
        if (_queued || DataContext is not GamesViewModel { Tab: 1 }) return;
        _queued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateViewport);
    }

    private void UpdateViewport()
    {
        _queued = false;
        if (!IsVisible || !IsLoaded || Items.Count == 0 || DataContext is not GamesViewModel { Tab: 1, Detail: null } games ||
            VisualTreeHelper.GetChildrenCount(this) == 0 || VisualTreeHelper.GetChild(this, 0) is not ScrollViewer viewer ||
            viewer.ViewportHeight <= 0) return;

        if (viewer.Content is ItemsPresenter presenter && VisualTreeHelper.GetChildrenCount(presenter) > 0 &&
            VisualTreeHelper.GetChild(presenter, 0) is Panel panel)
        {
            foreach (ListBoxItem item in panel.Children)
                if (item.IsVisible && item.Content is GameTile[] row)
                    foreach (var tile in row) games.CheckPrice(tile);
        }
        if (viewer.ScrollableHeight - viewer.VerticalOffset <= viewer.ViewportHeight * 0.7)
            games.LoadMore();
    }
}
