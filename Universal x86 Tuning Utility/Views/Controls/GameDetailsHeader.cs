using System;
using System.Windows;
using System.Windows.Controls;

namespace Universal_x86_Tuning_Utility.Views.Controls;

public sealed class GameDetailsHeader : Panel
{
    private const double Gap = 12;
    private bool _stacked;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (InternalChildren.Count != 2) return base.MeasureOverride(availableSize);
        var title = InternalChildren[0];
        var ratings = InternalChildren[1];
        ratings.Measure(availableSize);
        var badges = ratings.DesiredSize;
        var reserved = badges.Width > 0 ? badges.Width + Gap : 0;
        var inline = new Size(Math.Max(0, availableSize.Width - reserved), availableSize.Height);
        title.Measure(inline);
        _stacked = false;
        if (reserved > 0 && title.DesiredSize.Height > badges.Height * 2)
        {
            var height = title.DesiredSize.Height;
            title.Measure(availableSize);
            if (height - title.DesiredSize.Height > badges.Height / 2)
            {
                _stacked = true;
                return new Size(Math.Max(title.DesiredSize.Width, badges.Width), title.DesiredSize.Height + Gap + badges.Height);
            }
            title.Measure(inline);
        }
        return new Size(title.DesiredSize.Width + reserved, Math.Max(title.DesiredSize.Height, badges.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (InternalChildren.Count != 2) return base.ArrangeOverride(finalSize);
        var title = InternalChildren[0];
        var ratings = InternalChildren[1];
        var width = ratings.DesiredSize.Width;
        var left = Math.Max(0, finalSize.Width - width);
        if (_stacked)
        {
            title.Arrange(new Rect(0, 0, finalSize.Width, title.DesiredSize.Height));
            ratings.Arrange(new Rect(0, title.DesiredSize.Height + Gap, width, ratings.DesiredSize.Height));
        }
        else
        {
            title.Arrange(new Rect(0, 0, Math.Max(0, left - (width > 0 ? Gap : 0)), finalSize.Height));
            ratings.Arrange(new Rect(left, 0, width, finalSize.Height));
        }
        return finalSize;
    }
}
