using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Universal_x86_Tuning_Utility.ViewModels;
using Wpf.Ui.Abstractions.Controls;

namespace Universal_x86_Tuning_Utility.Views.Pages;

public partial class Games : INavigableView<GamesViewModel>
{
    public GamesViewModel ViewModel { get; }
    private Window? _window;

    public Games(GamesViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += (_, _) => UpdateActivity();
        SizeChanged += (_, _) => ViewModel.SetWidth(ActualWidth);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        for (var parent = VisualTreeHelper.GetParent(this); parent != null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not ScrollContentPresenter viewport) continue;
            Host.SetBinding(HeightProperty, new Binding(nameof(ActualHeight)) { Source = viewport, Mode = BindingMode.OneWay });
            break;
        }
        _window = Window.GetWindow(this);
        if (_window != null) _window.StateChanged += OnWindowStateChanged;
        UpdateActivity();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_window != null) _window.StateChanged -= OnWindowStateChanged;
        _window = null;
        UpdateActivity();
        Host.ClearValue(HeightProperty);
    }

    private void OnWindowStateChanged(object? sender, EventArgs e) => UpdateActivity();

    private void OnPerformanceOpened(object sender, RoutedEventArgs e)
    {
        if (sender is ToolTip tip) tip.Content = ViewModel.Detail?.GetPerformanceReport();
    }

    private void UpdateActivity()
    {
        if (_window is { WindowState: not WindowState.Minimized } && IsVisible && IsLoaded)
        {
            if (Host.Content != null) return;
            ViewModel.SetWidth(ActualWidth);
            Host.Content = ViewModel;
            Host.ContentTemplate = (DataTemplate)Resources["PageContent"];
            _ = ViewModel.ActivateAsync();
        }
        else if (Host.Content != null)
        {
            Host.ContentTemplate = null;
            Host.Content = null;
            ViewModel.Deactivate();
        }
    }
}
