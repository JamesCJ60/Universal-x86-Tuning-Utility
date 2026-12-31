using System;
using System.Collections.Specialized;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Windows.UI.ViewManagement;
using Cursor = System.Windows.Forms.Cursor;
using UI = Wpf.Ui.Controls;

namespace Universal_x86_Tuning_Utility.Services;

internal sealed class ControllerNavigation : IDisposable
{
    private readonly Window _window;
    private readonly UI.NavigationView? _navigation;
    private readonly FrameworkElement? _title;
    private readonly ControllerInput _input;
    private FrameworkElement? _page;
    private FrameworkElement? _selected;
    private ControllerFocusAdorner? _outline;
    private ComboBoxItem? _choice;
    private (ButtonBase Button, object? Item)? _returnTo;
    private System.Drawing.Point _pointer;
    private bool _active, _editing;

    internal ControllerNavigation(Window window, UI.NavigationView? navigation = null, FrameworkElement? title = null)
    {
        _window = window;
        _navigation = navigation;
        _title = title;
        if (navigation != null) navigation.Navigated += OnNavigated;
        window.PreviewMouseMove += OnMouseMove;
        window.PreviewMouseDown += OnDirectInput;
        window.PreviewMouseWheel += OnDirectInput;
        window.PreviewKeyDown += OnDirectInput;
        window.PreviewTouchDown += OnDirectInput;
        window.Deactivated += OnDeactivated;
        _input = new ControllerInput(window, Handle);
        _input.ControlLost += Stop;
    }

    private FrameworkElement? Page => _page ?? (_navigation == null
        ? _window.Content as FrameworkElement
        : ControllerTree.Descendants<Page>(_navigation).FirstOrDefault(p => p.IsVisible));

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_active && Cursor.Position != _pointer) Reset();
    }

    private void OnDirectInput(object? sender, InputEventArgs e) => Reset();
    private void OnDeactivated(object? sender, EventArgs e) => Stop();

    private void Stop()
    {
        if (_selected is ComboBox { IsDropDownOpen: true } combo) combo.IsDropDownOpen = false;
        Reset();
    }

    private void Reset()
    {
        _active = false;
        _returnTo = null;
        Select(null);
    }

    private void OnNavigated(UI.NavigationView sender, UI.NavigatedEventArgs args)
    {
        _page = args.Page as FrameworkElement;
        _returnTo = null;
        if (!_active) return;
        Select(null);
        RestoreFocus();
    }

    private void RestoreFocus()
    {
        _window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!_active || _selected != null || Page is not { IsVisible: true } page) return;
            if (_returnTo is { } previous && previous.Button.DataContext == previous.Item &&
                ControllerTree.Available(previous.Button) && previous.Button.IsDescendantOf(page))
            {
                _returnTo = null;
                Select(previous.Button);
            }
            else Select(ControllerTree.First(page));
        });
    }

    private void OnAvailabilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_selected != null && !ControllerTree.Available(_selected))
        {
            Select(null);
            RestoreFocus();
        }
    }

    private void Select(FrameworkElement? target)
    {
        if (_selected != null)
        {
            _selected.IsVisibleChanged -= OnAvailabilityChanged;
            _selected.IsEnabledChanged -= OnAvailabilityChanged;
            if (_selected.ToolTip is ToolTip tip && tip.IsOpen) tip.IsOpen = false;
            if (_selected is ComboBox combo)
            {
                combo.DropDownClosed -= OnDropDownClosed;
                ((INotifyCollectionChanged)combo.Items).CollectionChanged -= OnChoicesChanged;
                if (_active && combo.IsDropDownOpen) combo.IsDropDownOpen = false;
            }
        }
        _choice = null;
        _editing = false;
        _selected = target;
        if (target != null)
        {
            target.IsVisibleChanged += OnAvailabilityChanged;
            target.IsEnabledChanged += OnAvailabilityChanged;
            if (target is ComboBox combo)
            {
                combo.DropDownClosed += OnDropDownClosed;
                ((INotifyCollectionChanged)combo.Items).CollectionChanged += OnChoicesChanged;
            }
            if (target is not TabItem { IsSelected: false }) target.Focus();
            ControllerFocusAdorner.BringIntoView(target);
        }
        DrawOutline();
    }

    private void DrawOutline()
    {
        _outline?.Remove();
        _outline = null;
        var target = _choice ?? _selected;
        if (_editing && target is Slider slider && slider.Template?.FindName("PART_Track", slider) is Track { Thumb: { } thumb })
            target = thumb;
        if (target != null && AdornerLayer.GetAdornerLayer(target) is { } layer)
            _outline = new ControllerFocusAdorner(target, layer, _editing);
    }

    private void Handle(ControllerButton button)
    {
        if (Page is not { IsVisible: true } page) return;
        _active = true;
        _pointer = Cursor.Position;
        if (button is ControllerButton.NextPage or ControllerButton.PreviousPage)
        {
            MovePage(page, button == ControllerButton.NextPage ? 1 : -1);
            return;
        }
        if (button is ControllerButton.NextTab or ControllerButton.PreviousTab)
        {
            if (ControllerTabs.Move(page, button == ControllerButton.NextTab ? 1 : -1) is { } tab)
            {
                _returnTo = null;
                Select(tab);
            }
            return;
        }

        if (_selected is ComboBox { IsDropDownOpen: true } combo)
        {
            if (button == ControllerButton.Accept && _choice is { IsEnabled: true })
            {
                int index = combo.ItemContainerGenerator.IndexFromContainer(_choice);
                if (index >= 0) combo.SetCurrentValue(ComboBox.SelectedIndexProperty, index);
            }
            if (button is ControllerButton.Accept or ControllerButton.Back) combo.IsDropDownOpen = false;
            else MoveChoice(combo, button is ControllerButton.Up or ControllerButton.Left ? -1 : 1);
            return;
        }

        if (_selected != null && !ControllerTree.Available(_selected)) Select(null);
        if (_editing)
        {
            if (button is ControllerButton.Accept or ControllerButton.Back || _selected is UI.NumberBox { IsReadOnly: true })
            {
                _editing = false;
                DrawOutline();
            }
            else Adjust(button is ControllerButton.Right or ControllerButton.Up ? 1 : -1);
        }
        else if (button == ControllerButton.Back) Back(page);
        else if (_selected == null) Select(ControllerTree.First(page));
        else if (button == ControllerButton.Accept) Activate(_selected);
        else Move(page, _selected, button);
    }

    private void MovePage(FrameworkElement page, int direction)
    {
        if (_navigation == null) return;
        var pages = _navigation.MenuItems.Cast<object>().Concat(_navigation.FooterMenuItems.Cast<object>())
            .OfType<UI.NavigationViewItem>().ToArray();
        int index = Array.FindIndex(pages, item => item.TargetPageType == page.GetType());
        if (index < 0 && direction < 0) index = 0;
        for (int i = 0; i < pages.Length; i++)
        {
            index = (index + direction + pages.Length) % pages.Length;
            var item = pages[index];
            if (!item.IsEnabled || item.Visibility != Visibility.Visible || item.TargetPageType is not { } type) continue;
            if (type != page.GetType()) _navigation.Navigate(type);
            break;
        }
    }

    private void Move(FrameworkElement page, FrameworkElement current, ControllerButton direction)
    {
        bool vertical = direction is ControllerButton.Up or ControllerButton.Down;
        int step = direction == ControllerButton.Down ? 1 : -1;
        if (vertical && SelectRow(current, step)) return;

        var options = ControllerTree.Options(page);
        if (_title != null) options.AddRange(ControllerTree.Options(_title));
        var next = ControllerTree.Next(options, current, direction);
        if (vertical && ControllerTree.Ancestor<ScrollViewer>(current) is { } scroll)
        {
            double offset = Math.Clamp(scroll.VerticalOffset + step * scroll.ViewportHeight * 0.7, 0, scroll.ScrollableHeight);
            if (Math.Abs(offset - scroll.VerticalOffset) > 0.5 && ShouldScroll(scroll, next, step))
            {
                scroll.ScrollToVerticalOffset(offset);
                return;
            }
        }
        if (next != null) Select(next);
    }

    private static bool ShouldScroll(ScrollViewer scroll, FrameworkElement? next, int step)
    {
        if (next == null || !next.IsDescendantOf(scroll)) return true;
        var bounds = ControllerTree.Bounds(next, scroll);
        double distance = step > 0 ? bounds.Top - scroll.ActualHeight : -bounds.Bottom;
        return distance > scroll.ActualHeight * 0.6;
    }

    private bool SelectRow(FrameworkElement current, int step)
    {
        var row = current as ListBoxItem ?? ControllerTree.Ancestor<ListBoxItem>(current);
        if (row == null || ItemsControl.ItemsControlFromItemContainer(row) is not ListBox list) return false;
        var generator = list.ItemContainerGenerator;
        int start = generator.IndexFromContainer(row);
        if (start < 0) return false;
        int index = start + step;
        if (index < 0 && ControllerTree.Ancestor<ScrollViewer>(row) is { VerticalOffset: > 0 } scroll)
        {
            scroll.ScrollToTop();
            list.UpdateLayout();
        }
        if (index < 0 || index >= list.Items.Count) return false;

        double left = ControllerTree.Bounds(current, list).X;
        if (generator.ContainerFromIndex(index) == null)
        {
            list.ScrollIntoView(list.Items[index]);
            list.UpdateLayout();
        }
        if (generator.ContainerFromIndex(index) is not ListBoxItem destination) return false;
        var next = ControllerTree.Options(destination).MinBy(item => Math.Abs(ControllerTree.Bounds(item, list).X - left));
        if (next == null) return false;
        Select(next);
        return true;
    }

    private void Back(FrameworkElement page)
    {
        if (_selected?.ToolTip is ToolTip { IsOpen: true } tip) tip.IsOpen = false;
        else if (_selected != null && ControllerTree.Ancestor<Expander>(_selected) is { IsExpanded: true } expander)
        {
            expander.SetCurrentValue(Expander.IsExpandedProperty, false);
            Select(ControllerTree.Options(expander).FirstOrDefault());
        }
        else if (ControllerTree.Options(page).OfType<ButtonBase>().FirstOrDefault(b => b.Name == "Back") is { } back)
        {
            Select(null);
            Press(back);
            RestoreFocus();
        }
        else if (_navigation?.CanGoBack == true) _navigation.GoBack();
        else Reset();
    }

    private void Activate(FrameworkElement target)
    {
        if (!ControllerTree.InViewport(target))
        {
            ControllerFocusAdorner.BringIntoView(target);
            return;
        }

        switch (target)
        {
            case ButtonBase button:
                if (ControllerTree.Ancestor<ListBoxItem>(button) != null) _returnTo = (button, button.DataContext);
                Press(button);
                break;
            case ComboBox combo:
                combo.IsDropDownOpen = true;
                combo.UpdateLayout();
                MoveChoice(combo, 0);
                break;
            case TabItem tab:
                tab.SetCurrentValue(TabItem.IsSelectedProperty, true);
                tab.Focus();
                break;
            case Slider or UI.NumberBox { IsReadOnly: false }:
                _editing = true;
                DrawOutline();
                break;
            case TextBox { IsReadOnly: false }:
                try
                {
                    InputPaneInterop.GetForWindow(new WindowInteropHelper(_window).Handle)?.TryShow();
                }
                catch (Exception error) when (error is COMException or UnauthorizedAccessException or InvalidOperationException)
                {
                    target.Focus();
                }
                break;
            case { ToolTip: ToolTip tip }:
                tip.PlacementTarget = target;
                tip.IsOpen = !tip.IsOpen;
                break;
        }
    }

    private static void Press(ButtonBase button)
    {
        if (!button.IsEnabled || PresentationSource.FromVisual(button) is not { } source) return;
        button.Focus();
        button.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Space)
            { RoutedEvent = Keyboard.KeyDownEvent });
        button.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Space)
            { RoutedEvent = Keyboard.KeyUpEvent });
    }

    private void Adjust(int direction)
    {
        if (_selected is Slider slider)
        {
            var command = direction > 0 ? Slider.IncreaseSmall : Slider.DecreaseSmall;
            command.Execute(null, slider);
        }
        else if (_selected is UI.NumberBox number && number.Minimum <= number.Maximum)
        {
            double value = (number.Value ?? 0) + number.SmallChange * direction;
            value = Math.Round(value, Math.Clamp(number.MaxDecimalPlaces, 0, 15));
            number.SetCurrentValue(UI.NumberBox.ValueProperty, Math.Clamp(value, number.Minimum, number.Maximum));
        }
    }

    private void OnChoicesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_selected is ComboBox { IsDropDownOpen: true } combo) combo.IsDropDownOpen = false;
    }

    private void OnDropDownClosed(object? sender, EventArgs e)
    {
        _choice = null;
        DrawOutline();
    }

    private void MoveChoice(ComboBox combo, int step)
    {
        int index = _choice == null ? combo.SelectedIndex : combo.ItemContainerGenerator.IndexFromContainer(_choice);
        if (step != 0) index += step;
        if (index < 0 && _choice == null) index = 0;
        if (step == 0) step = 1;
        for (; index >= 0 && index < combo.Items.Count; index += step)
        {
            if (combo.ItemContainerGenerator.ContainerFromIndex(index) is not ComboBoxItem { IsEnabled: true, Visibility: Visibility.Visible } item) continue;
            _choice = item;
            item.Focus();
            item.BringIntoView();
            DrawOutline();
            return;
        }
    }

    public void Dispose()
    {
        Stop();
        _input.ControlLost -= Stop;
        _input.Dispose();
        if (_navigation != null) _navigation.Navigated -= OnNavigated;
        _window.PreviewMouseMove -= OnMouseMove;
        _window.PreviewMouseDown -= OnDirectInput;
        _window.PreviewMouseWheel -= OnDirectInput;
        _window.PreviewKeyDown -= OnDirectInput;
        _window.PreviewTouchDown -= OnDirectInput;
        _window.Deactivated -= OnDeactivated;
    }
}
