using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Windows.Devices.Radios;

namespace Universal_x86_Tuning_Utility.Services;

internal static partial class GameBarSystem
{
    private const string Unavailable = "This setting is unavailable.";
    private const string Denied = "Windows denied access to this setting.";

    internal static async Task<GameBarPanel> HandleAsync(GameBarRequest request)
    {
        var id = request.Action == "Set" ? request.Id : null;
        var value = 0;
        if (request.Tab != "Main" || request.Changes is { Count: > 0 } ||
            request.Action != "Read" && (string.IsNullOrEmpty(id) || !TryValue(id, request.Value, out value)))
            return new(new(), Unavailable, true);

        var overlay = System.Windows.Application.Current is App ? App.GetService<OverlayManagerService>() : null;
        if (id == "overlay" && overlay != null && overlay.IsOverlayVisible != (value != 0))
        {
            if (value != 0) overlay.ShowOverlay(preview: true);
            else overlay.HideOverlay();
        }
        if (overlay?.IsOverlayVisible == true && id is ("overlayScale" or "overlayOpacity"))
        {
            overlay.SetAppearance(id == "overlayScale" ? value / 100d : null, id == "overlayOpacity" ? value / 100d : null);
            return new(OverlayControls(overlay));
        }

        var devices = Task.Run(() =>
        {
            var audio = AudioControls(id, value);
            var display = DisplayControls(id, value);
            return (display, audio);
        });
        var radios = new List<GameBarControl>(2);
        string? error = null;
        try
        {
            error = await ReadRadiosAsync(radios, id, value != 0);
        }
        catch (Exception ex)
        {
            if (id is "wifi" or "bluetooth") error = ex is UnauthorizedAccessException ? Denied : Unavailable;
        }

        var (display, audio) = await devices;
        var controls = new List<GameBarControl>(7);
        if (display.Brightness != null) controls.Add(display.Brightness);
        controls.AddRange(audio);
        controls.AddRange(radios);
        if (overlay != null)
            controls.Add(new("overlay", "Overlay", "Toggle", overlay.IsOverlayVisible ? "true" : "false"));
        if (display.Refresh != null) controls.Add(display.Refresh);
        if (overlay?.IsOverlayVisible == true) controls.AddRange(OverlayControls(overlay));
        if (id != null && !controls.Any(control => control.Id == id && control.Enabled)) error ??= Unavailable;
        return new(controls, error, error != null);
    }

    private static List<GameBarControl> OverlayControls(OverlayManagerService overlay)
    {
        var options = overlay.CurrentOptions;
        return new()
        {
            new("overlayScale", "Overlay scale", "Slider", Number((int)Math.Round(options.Scale * 100)), 50, 200, 10, Unit: "%", Group: "Overlay"),
            new("overlayOpacity", "Panel opacity", "Slider", Number((int)Math.Round(options.Opacity * 100)), 25, 100, 5, Unit: "%", Group: "Overlay")
        };
    }

    private static bool TryValue(string id, string? text, out int value)
    {
        value = 0;
        if (id is "mute" or "wifi" or "bluetooth" or "overlay")
        {
            if (!bool.TryParse(text, out var enabled)) return false;
            value = enabled ? 1 : 0;
            return true;
        }
        if (string.IsNullOrEmpty(text) || !text.All(char.IsAsciiDigit) ||
            !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value)) return false;
        if (id == "volume" || id.StartsWith("brightness:", StringComparison.Ordinal)) return value <= 100;
        if (id == "overlayScale") return value is >= 50 and <= 200 && value % 10 == 0;
        if (id == "overlayOpacity") return value is >= 25 and <= 100 && value % 5 == 0;
        return id.StartsWith("refresh:", StringComparison.Ordinal) && value > 1;
    }

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static async Task<string?> ReadRadiosAsync(List<GameBarControl> controls, string? id, bool enabled)
    {
        var radios = await Radio.GetRadiosAsync();
        string? error = null;
        foreach (var (kind, key, label) in new[] { (RadioKind.WiFi, "wifi", "Wi-Fi"), (RadioKind.Bluetooth, "bluetooth", "Bluetooth") })
        {
            var available = radios.Where(radio => radio.Kind == kind && radio.State is RadioState.On or RadioState.Off).ToArray();
            if (available.Length == 0) continue;
            if (id == key) error = await SetRadiosAsync(available, enabled ? RadioState.On : RadioState.Off);
            controls.Add(new(key, label, "Toggle", available.Any(radio => radio.State == RadioState.On) ? "true" : "false"));
        }
        return error;
    }

    private static async Task<string?> SetRadiosAsync(Radio[] radios, RadioState state)
    {
        if (radios.All(radio => radio.State == state)) return null;
        if (await Radio.RequestAccessAsync() != RadioAccessStatus.Allowed) return Denied;
        foreach (var radio in radios)
            if (radio.State != state && await radio.SetStateAsync(state) != RadioAccessStatus.Allowed)
                return Denied;
        for (int i = 0; i < 20 && radios.Any(radio => radio.State != state); i++)
            await Task.Delay(100);
        return radios.All(radio => radio.State == state) ? null : Unavailable;
    }
}
