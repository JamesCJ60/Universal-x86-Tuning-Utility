using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Universal_x86_Tuning_Utility.Scripts.Misc;
using Universal_x86_Tuning_Utility.SuperResolution.Graphics;

namespace Universal_x86_Tuning_Utility.Views.Pages;

public partial class SuperResolutionCard : UserControl
{
    public SuperResolutionCard() => InitializeComponent();

    private void LoadAdapters(object sender, RoutedEventArgs args)
    {
        Adapters.Loaded -= LoadAdapters;
        try
        {
            var adapters = GraphicsAdapterCatalog.GetAvailableAdapters();
            for (int index = 1; index < adapters.Count; index++)
                Adapters.Items.Add(new ComboBoxItem { Content = adapters[index].DisplayName });
        }
        catch (Exception error)
        {
            DiagnosticLogger.LogError(error, "Unable to list SR graphics adapters");
        }

        Adapters.SetBinding(ComboBox.SelectedIndexProperty, new Binding("SuperResolution.AdapterIndex") { Mode = BindingMode.TwoWay });
    }
}
