using System;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Markup;

namespace Universal_x86_Tuning_Utility.Services;

public sealed class LocaliseExtension : MarkupExtension, IMultiValueConverter
{
    private static readonly LanguageSignal Signal = new();

    public string Key { get; set; } = string.Empty;
    public Binding? Value { get; set; }
    public string? Only { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider) => CreateBinding().ProvideValue(serviceProvider);

    internal MultiBinding CreateBinding()
    {
        var binding = new MultiBinding { Converter = this, Mode = BindingMode.OneWay };
        binding.Bindings.Add(new Binding(nameof(LanguageSignal.Language)) { Source = Signal });
        if (Value != null)
            binding.Bindings.Add(Value);
        return binding;
    }

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        var source = Value == null ? Key : values.Length > 1 ? values[1] as string : null;
        if (source == null)
            return string.Empty;
        if (Only != null && Array.IndexOf(Only.Split('|'), source) < 0)
            return source;
        return LocalizationService.Get(source);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private sealed class LanguageSignal : INotifyPropertyChanged
    {
        public string Language => LocalizationService.CurrentCultureName;
        public event PropertyChangedEventHandler? PropertyChanged;

        public LanguageSignal()
        {
            LocalizationService.CultureChanged += (_, _) =>
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Language)));
        }
    }
}
