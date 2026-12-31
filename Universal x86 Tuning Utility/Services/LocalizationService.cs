using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace Universal_x86_Tuning_Utility.Services
{
    public sealed record LanguageOption(string CultureName, string DisplayName);

    public static class LocalizationService
    {
        private static readonly IReadOnlyList<LanguageOption> Languages = new LanguageOption[]
        {
            new("en-GB", "English"),
            new("cy-GB", "Cymraeg"),
            new("zh-CN", "简体中文"),
            new("ja-JP", "日本語"),
            new("uk-UA", "Українська"),
            new("de-DE", "Deutsch"),
            new("tr-TR", "Türkçe"),
            new("id-ID", "Bahasa Indonesia"),
            new("pt-BR", "Português (Brasil)"),
            new("fr-FR", "Français"),
            new("es-ES", "Español"),
            new("nl-NL", "Nederlands"),
            new("pt-PT", "Português"),
            new("ru-RU", "Русский"),
            new("it-IT", "Italiano"),
            new("pl-PL", "Polski"),
            new("hi-IN", "हिन्दी"),
            new("fil-PH", "Filipino"),
            new("ms-MY", "Bahasa Melayu"),
            new("th-TH", "ไทย"),
            new("ar-SA", "العربية (السعودية)")
        };

        private static readonly ConcurrentDictionary<string, Dictionary<string, string>> Catalogues = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, string> SourceKeys = new(StringComparer.Ordinal);
        private static readonly ConditionalWeakTable<object, Dictionary<string, (string Key, string Text)>> Sources = new();
        private static readonly ConditionalWeakTable<object, object> TrackedElements = new();
        private static readonly ConcurrentDictionary<Type, LocalisedProperty[]> Properties = new();
        private static readonly string[] StringProperties = { "Content", "Header", "Title", "Message", "ToolTip", "PlaceholderText" };
        private readonly record struct LocalisedProperty(PropertyInfo Info, DependencyProperty? Property);
        private static bool _isInitialised;

        public static IReadOnlyList<LanguageOption> SupportedLanguages => Languages;
        public static string CurrentCultureName { get; private set; } = "en-GB";
        public static event EventHandler? CultureChanged;

        public static void Initialize(string? cultureName)
        {
            if (!_isInitialised)
            {
                EventManager.RegisterClassHandler(typeof(FrameworkElement), FrameworkElement.LoadedEvent, new RoutedEventHandler(ElementLoaded), true);
                EventManager.RegisterClassHandler(typeof(FrameworkContentElement), FrameworkContentElement.LoadedEvent, new RoutedEventHandler(ElementLoaded), true);
                _isInitialised = true;
            }

            SetCulture(cultureName, false);
        }

        public static void SetCulture(string? cultureName, bool refreshWindows = true)
        {
            var selected = Languages.FirstOrDefault(language => string.Equals(language.CultureName, cultureName, StringComparison.OrdinalIgnoreCase)) ?? Languages[0];
            CurrentCultureName = selected.CultureName;
            var culture = CultureInfo.GetCultureInfo(selected.CultureName);
            CultureInfo.DefaultThreadCurrentUICulture = culture;
            Thread.CurrentThread.CurrentUICulture = culture;
            LoadCatalogue("en-GB");
            LoadCatalogue(CurrentCultureName);

            if (!refreshWindows || Application.Current == null)
            {
                CultureChanged?.Invoke(null, EventArgs.Empty);
                return;
            }

            var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
            foreach (Window window in Application.Current.Windows)
                ApplyTree(window, visited);

            foreach (var entry in TrackedElements)
                if (!visited.Contains(entry.Key)) ApplyElement(entry.Key);

            CultureChanged?.Invoke(null, EventArgs.Empty);
        }

        public static string Get(string source)
        {
            if (string.IsNullOrWhiteSpace(source))
            {
                return source;
            }

            if (Catalogues.TryGetValue(CurrentCultureName, out var current) && current.TryGetValue(source, out var translated))
            {
                return translated;
            }

            if (Catalogues.TryGetValue("en-GB", out var english) && english.TryGetValue(source, out var englishText))
            {
                if (Catalogues.TryGetValue(CurrentCultureName, out current) && current.TryGetValue(englishText, out translated))
                {
                    return translated;
                }

                return englishText;
            }

            return source;
        }

        public static string Format(string source, params object?[] arguments)
        {
            return string.Format(CultureInfo.CurrentCulture, Get(source), arguments);
        }

        private static void ElementLoaded(object sender, RoutedEventArgs e)
        {
            ApplyElement(sender);

            if (sender is Page or Window)
            {
                ((DispatcherObject)sender).Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                    ApplyTree(sender, new HashSet<object>(ReferenceEqualityComparer.Instance))));
            }
        }

        private static void ApplyTree(object element, HashSet<object> visited)
        {
            if (!visited.Add(element))
            {
                return;
            }

            ApplyElement(element);

            if (element is DependencyObject dependencyObject)
            {
                var visualCount = dependencyObject is Visual or Visual3D ? VisualTreeHelper.GetChildrenCount(dependencyObject) : 0;
                for (var index = 0; index < visualCount; index++)
                {
                    ApplyTree(VisualTreeHelper.GetChild(dependencyObject, index), visited);
                }

                foreach (var child in LogicalTreeHelper.GetChildren(dependencyObject).OfType<object>().ToArray())
                {
                    ApplyTree(child, visited);
                }
            }
        }

        private static void ApplyElement(object element)
        {
            if (element is FrameworkElement { TemplatedParent: not null })
            {
                return;
            }

            var properties = Properties.GetOrAdd(element.GetType(), GetLocalisedProperties);
            if (properties.Length == 0 && element is not (TextBlock or Run or AccessText)) return;
            TrackedElements.TryAdd(element, string.Empty);

            if (element is TextBlock textBlock)
                ApplyDependencyProperty(textBlock, TextBlock.TextProperty, "Text");
            else if (element is Run run)
                ApplyDependencyProperty(run, Run.TextProperty, "Text");
            else if (element is AccessText accessText)
                ApplyDependencyProperty(accessText, AccessText.TextProperty, "Text");

            foreach (var property in properties)
                ApplyProperty(element, property);
        }

        private static LocalisedProperty[] GetLocalisedProperties(Type type)
        {
            var properties = new List<LocalisedProperty>();
            foreach (var name in StringProperties)
            {
                var property = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
                if (property == null || (property.PropertyType != typeof(string) && property.PropertyType != typeof(object)) ||
                    !property.CanRead || !property.CanWrite || property.GetIndexParameters().Length != 0)
                    continue;

                var descriptor = typeof(DependencyObject).IsAssignableFrom(type)
                    ? DependencyPropertyDescriptor.FromName(name, type, type) : null;
                properties.Add(new LocalisedProperty(property, descriptor?.DependencyProperty));
            }
            return properties.ToArray();
        }

        private static void ApplyProperty(object element, LocalisedProperty localised)
        {
            if (localised.Property != null && element is DependencyObject dependencyObject &&
                BindingOperations.IsDataBound(dependencyObject, localised.Property))
                return;

            var property = localised.Info;
            var propertyName = property.Name;
            string? value;
            try
            {
                value = property.GetValue(element) as string;
            }
            catch
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(value)) return;
            var translated = TranslateProperty(element, propertyName, value);
            if (string.Equals(value, translated, StringComparison.Ordinal))
            {
                return;
            }

            try
            {
                property.SetValue(element, translated);
            }
            catch
            {
            }
        }

        private static void ApplyDependencyProperty(DependencyObject element, DependencyProperty property, string propertyName)
        {
            if (BindingOperations.IsDataBound(element, property))
            {
                return;
            }

            if (element.GetValue(property) is not string value || string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            var translated = TranslateProperty(element, propertyName, value);
            if (!string.Equals(value, translated, StringComparison.Ordinal))
            {
                element.SetCurrentValue(property, translated);
            }
        }

        private static string TranslateProperty(object element, string propertyName, string value)
        {
            var values = Sources.GetOrCreateValue(element);
            var key = values.TryGetValue(propertyName, out var previous) && previous.Text == value
                ? previous.Key : FindSource(value);
            var translated = Get(key);
            values[propertyName] = (key, translated);
            return translated;
        }

        private static void LoadCatalogue(string cultureName)
        {
            if (Catalogues.ContainsKey(cultureName))
            {
                return;
            }

            var resourceName = $"Universal_x86_Tuning_Utility.Localization.{cultureName}.json";
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName);
            if (stream == null)
            {
                Catalogues[cultureName] = new Dictionary<string, string>(StringComparer.Ordinal);
                return;
            }

            var catalogue = JsonSerializer.Deserialize<Dictionary<string, string>>(stream) ?? new(StringComparer.Ordinal);
            foreach (var entry in catalogue)
                SourceKeys.TryAdd(entry.Value, entry.Key);
            Catalogues[cultureName] = catalogue;
        }

        private static string FindSource(string value)
        {
            var english = Catalogues["en-GB"];
            if (english.ContainsKey(value) || !SourceKeys.TryGetValue(value, out var key)) return value;
            return SourceKeys.TryGetValue(key, out var original) && english.TryGetValue(original, out var text) && text == key
                ? original : key;
        }
    }
}
