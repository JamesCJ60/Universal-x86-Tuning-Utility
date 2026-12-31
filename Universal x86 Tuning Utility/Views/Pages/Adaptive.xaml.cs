using System.Windows.Input;
using Universal_x86_Tuning_Utility.ViewModels;
using Wpf.Ui.Abstractions.Controls;

namespace Universal_x86_Tuning_Utility.Views.Pages;

public partial class Adaptive : INavigableView<AdaptiveViewModel>
{
    public AdaptiveViewModel ViewModel { get; }

    public Adaptive(AdaptiveViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        Loaded += async (_, _) => await ViewModel.ActivateAsync();
        Unloaded += (_, _) => ViewModel.Deactivate();
    }

    private void SizeSlider_TouchDown(object sender, TouchEventArgs e)
    {
        e.Handled = true;
    }
}
