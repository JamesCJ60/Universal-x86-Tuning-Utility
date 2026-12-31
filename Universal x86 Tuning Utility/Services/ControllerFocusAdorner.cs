using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;

namespace Universal_x86_Tuning_Utility.Services;

internal sealed class ControllerFocusAdorner : Adorner
{
    private static readonly Pen Outline = new(Brushes.White, 2);
    private const double OuterGap = 3;
    private readonly AdornerLayer _layer;
    private readonly double _inset;

    static ControllerFocusAdorner() => Outline.Freeze();

    internal ControllerFocusAdorner(FrameworkElement target, AdornerLayer layer, bool editing) : base(target)
    {
        _layer = layer;
        _inset = DrawOutside(target) ? -OuterGap : editing ? 4 : 1;
        IsHitTestVisible = false;
        Focusable = false;
        IsClipEnabled = true;
        layer.Add(this);
    }

    internal void Remove() => _layer.Remove(this);

    private static bool DrawOutside(FrameworkElement target) =>
        target is Slider or Thumb or CheckBox or Wpf.Ui.Controls.ToggleSwitch;

    private static Rect ContentBounds(UIElement target)
    {
        if (target is CheckBox && target is not Wpf.Ui.Controls.ToggleSwitch)
        {
            var content = VisualTreeHelper.GetDescendantBounds(target);
            if (!content.IsEmpty) return content;
        }
        return new Rect(target.RenderSize);
    }

    internal static void BringIntoView(FrameworkElement target)
    {
        if (!DrawOutside(target))
        {
            target.BringIntoView();
            return;
        }

        var bounds = ContentBounds(target);
        double margin = OuterGap + Outline.Thickness / 2;
        bounds.Inflate(margin, margin);
        target.BringIntoView(bounds);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var bounds = ContentBounds(AdornedElement);
        bounds.Inflate(-_inset, -_inset);
        if (bounds.IsEmpty) return;
        double radius = AdornedElement is Thumb ? bounds.Height / 2 : Math.Min(6, bounds.Height / 2);
        drawingContext.DrawRoundedRectangle(null, Outline, bounds, radius, radius);
    }
}
