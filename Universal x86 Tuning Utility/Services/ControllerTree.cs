using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using UI = Wpf.Ui.Controls;

namespace Universal_x86_Tuning_Utility.Services;

internal static class ControllerTree
{
    internal static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    internal static T? Ancestor<T>(DependencyObject element) where T : DependencyObject
    {
        for (var parent = VisualTreeHelper.GetParent(element); parent != null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is T match) return match;
        return null;
    }

    internal static bool Available(FrameworkElement element) =>
        element.IsVisible && element.IsEnabled && element.IsHitTestVisible && element.ActualWidth > 0 && element.ActualHeight > 0;

    internal static List<FrameworkElement> Options(DependencyObject root)
    {
        var options = new List<FrameworkElement>();
        Collect(root, options);
        return options;
    }

    private static void Collect(DependencyObject root, List<FrameworkElement> options)
    {
        if (root is Adorner or ScrollBar or RepeatButton) return;
        if (root is UIElement visual && (!visual.IsVisible || !visual.IsEnabled || !visual.IsHitTestVisible)) return;

        if (root is FrameworkElement element && element is not UI.CardControl &&
            element is ButtonBase or TextBox or ComboBox or Slider or TabItem or Border { Focusable: true })
        {
            if (Available(element)) options.Add(element);
            if (element.TemplatedParent is not Expander) return;
        }

        int start = options.Count;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
            Collect(VisualTreeHelper.GetChild(root, i), options);
        if (options.Count == start && root is ListBoxItem { Focusable: true } row && Available(row))
            options.Add(row);
    }

    internal static Rect Bounds(FrameworkElement element, Visual relativeTo) =>
        element.TransformToVisual(relativeTo).TransformBounds(new Rect(element.RenderSize));

    internal static FrameworkElement? First(FrameworkElement root)
    {
        FrameworkElement? first = null;
        FrameworkElement? nearest = null;
        double distance = double.MaxValue;
        var best = new Point(double.MaxValue, double.MaxValue);
        var viewport = new Rect(root.RenderSize);
        foreach (var option in Options(root))
        {
            var bounds = Bounds(option, root);
            if (!viewport.IntersectsWith(bounds) || Ancestor<ScrollViewer>(option) is { } scroll && !InView(option, scroll))
            {
                double gap = Math.Abs(bounds.Y + (bounds.Height - viewport.Height) / 2);
                if (gap < distance)
                {
                    nearest = option;
                    distance = gap;
                }
                continue;
            }
            if (bounds.Top < best.Y - 4 || Math.Abs(bounds.Top - best.Y) <= 4 && bounds.Left < best.X)
            {
                first = option;
                best = bounds.TopLeft;
            }
        }
        return first ?? nearest;
    }

    private static bool InView(FrameworkElement option, ScrollViewer scroll)
    {
        var bounds = Bounds(option, scroll);
        return bounds.Bottom > 0 && bounds.Top < scroll.ActualHeight;
    }

    internal static bool InViewport(FrameworkElement target)
    {
        var visible = new Rect(target.RenderSize);
        for (var parent = VisualTreeHelper.GetParent(target); parent != null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not FrameworkElement element || element is not ScrollContentPresenter && !element.ClipToBounds)
                continue;
            visible.Intersect(Bounds(element, target));
            if (visible.IsEmpty || visible.Width <= 0 || visible.Height <= 0) return false;
        }
        return true;
    }

    internal static FrameworkElement? Next(IEnumerable<FrameworkElement> options, FrameworkElement current, ControllerButton direction)
    {
        bool horizontal = direction is ControllerButton.Left or ControllerButton.Right;
        int sign = direction is ControllerButton.Up or ControllerButton.Left ? -1 : 1;
        var scroll = Ancestor<ScrollViewer>(current);
        var source = new Rect(current.RenderSize);
        double best = double.MaxValue;
        FrameworkElement? next = null;
        bool inside = false;
        foreach (var option in options)
        {
            if (option == current) continue;
            bool sameScroll = scroll != null && option.IsDescendantOf(scroll);
            if (inside && !sameScroll) continue;
            var bounds = Bounds(option, current);
            double dx = bounds.X + (bounds.Width - source.Width) / 2;
            double dy = bounds.Y + (bounds.Height - source.Height) / 2;
            double along = sign * (horizontal ? dx : dy);
            double across = Math.Abs(horizontal ? dy : dx);
            double gap = along - (horizontal ? bounds.Width + source.Width : bounds.Height + source.Height) / 2;
            double offset = across - (horizontal ? bounds.Height + source.Height : bounds.Width + source.Width) / 2;
            if (along <= 3 || horizontal && offset >= 0) continue;
            if (gap < -4 && !option.IsDescendantOf(current) && !current.IsDescendantOf(option)) continue;
            if (!sameScroll && Ancestor<ScrollViewer>(option) is { } other && !InView(option, other)) continue;

            double alignment = horizontal ? 0.12 * across : 0.6 * Math.Sqrt(across);
            double score = Math.Max(gap, 0) + 2 * Math.Max(offset, 0) + alignment + 0.05 * along;
            if (sameScroll == inside && score >= best) continue;
            inside = sameScroll;
            best = score;
            next = option;
        }
        return next;
    }
}
