using System;
using System.Windows;
using System.Windows.Input;
using Universal_x86_Tuning_Utility.Services;
using Universal_x86_Tuning_Utility.ViewModels;
using Wpf.Ui.Abstractions.Controls;

namespace Universal_x86_Tuning_Utility.Views.Pages;

public partial class CustomPresets : INavigableView<CustomPresetsViewModel>
{
    public CustomPresetsViewModel ViewModel { get; }

    public CustomPresets(CustomPresetsViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        LocalizationService.CultureChanged -= OnCultureChanged;
        LocalizationService.CultureChanged += OnCultureChanged;
        ViewModel.RefreshTuningText();
        await ViewModel.ActivateAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        LocalizationService.CultureChanged -= OnCultureChanged;
        ViewModel.Deactivate();
    }

    private void OnCultureChanged(object? sender, EventArgs e) => ViewModel.RefreshTuningText();

    private void SizeSlider_TouchDown(object sender, TouchEventArgs e)
    {
        e.Handled = true;
    }
}
