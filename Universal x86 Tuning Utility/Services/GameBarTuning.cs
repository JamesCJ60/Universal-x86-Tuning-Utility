using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Universal_x86_Tuning_Utility.Properties;
using Universal_x86_Tuning_Utility.ViewModels;

namespace Universal_x86_Tuning_Utility.Services;

internal static partial class GameBarTuning
{
    private const string Failed = "Could not apply settings. Check the values and try again.";

    internal static async Task<GameBarPanel> HandleAsync(GameBarRequest request)
    {
        var editor = new Editor { Failure = request.Action == "Save" ? "Could not save the preset." : Failed };
        try
        {
            switch (request.Tab)
            {
                case "Main":
                    return await PremadeAsync(request, editor);
                case "Custom":
                    return await CustomAsync(request, editor);
                case "Adaptive":
                    return await AdaptiveAsync(request, editor);
            }
        }
        catch (Exception error)
        {
            Serilog.Log.Error(error, "Game Bar could not process {Action} on {Tab}", request.Action, request.Tab);
        }
        return editor.Result(false);
    }

    private static async Task<GameBarPanel> PremadeAsync(GameBarRequest request, Editor editor)
    {
        var names = PremadePresetsViewModel.PresetNames;
        var choices = names.Select((label, index) => new GameBarChoice(Number(index), label)).ToList();
        bool success = request.Action == "Read";
        if (request.Action == "Select" && request.Changes is not { Count: > 0 })
        {
            var index = choices.FindIndex(choice => choice.Id == request.Id);
            var presets = App.GetService<PremadePresetsViewModel>();
            if (index >= 0 && !presets.ApplyCommand.IsRunning)
                success = await presets.ApplySelectedAsync(index, StopAdaptiveAsync);
        }

        editor.Controls.Add(new("Premade", "Premade Presets", "Preset", ActivePremadeId(), Choices: choices));
        return editor.Result(success, request.Action == "Select" ? "Preset Applied" : null);
    }

    internal static string? ActivePremadeId()
    {
        if (Settings.Default.isAdaptiveModeRunning || LastAppliedSettingsService.ActivePremade is not { } active) return null;
        var names = PremadePresetsViewModel.PresetNames;
        for (int i = 0; i < names.Count; i++)
            if (active == names[i] + " Preset") return Number(i);
        return null;
    }

    private static Task<bool> StopAdaptiveAsync() => App.GetService<AdaptiveViewModel>().SetRunningFromWidgetAsync(false);

    private static async Task<GameBarPanel> CustomAsync(GameBarRequest request, Editor editor)
    {
        var model = App.GetService<CustomPresetsViewModel>();
        await model.EnsureInitialisedAsync();
        if (model.IntelCurveVisibility == System.Windows.Visibility.Visible)
        {
            var read = model.ReadIntelCurvesCommand;
            if (read.ExecutionTask is { IsCompleted: false } pending) await pending;
            else if (request.Action == "Read" && read.ExecutionTask == null) await read.ExecuteAsync(null);
        }
        model.SyncSavedPresets();
        CustomControls(editor, model);
        if (request.Action == "Read") return editor.Result(true);
        if (model.ApplyPresetCommand.IsRunning || model.UndoOverclockCommand.IsRunning) return editor.Result(false);

        string? message = null;
        switch (request.Action)
        {
            case "Select" when request.Id != null && request.Changes is not { Count: > 0 }:
                if (!model.SelectSavedPreset(request.Id)) return editor.Result(false);
                break;
            case "Save" when !string.IsNullOrWhiteSpace(request.Id):
                if (!editor.IsCurrent(request.Id) || !editor.TryApply(request.Changes) ||
                    !model.SaveSelectedPreset(request.Id)) return editor.Result(false);
                message = "Preset Saved";
                break;
            case "Apply":
                if (!editor.IsCurrent(request.Id) || !editor.TryApply(request.Changes) ||
                    !await model.ApplyCurrentPresetAsync(StopAdaptiveAsync)) return editor.Result(false);
                message = "Preset Applied";
                break;
            default:
                return editor.Result(false);
        }
        var updated = new Editor();
        CustomControls(updated, model);
        return updated.Result(true, message);
    }

    private static async Task<GameBarPanel> AdaptiveAsync(GameBarRequest request, Editor editor)
    {
        var model = App.GetService<AdaptiveViewModel>();
        await model.EnsureInitialisedAsync();
        if (request.Action == "Read" || model.PowerPresetOptions.Count == 0) model.SyncGameOptions();
        AdaptiveControls(editor, model);
        if (request.Action == "Read") return editor.Result(true);
        if (!model.CanStart || model.ToggleAdaptiveCommand.IsRunning) return editor.Result(false);

        string? message = null;
        switch (request.Action)
        {
            case "Select" when request.Changes is not { Count: > 0 } && request.Id != null &&
                model.PowerPresetOptions.Contains(request.Id):
                model.SelectedPresetName = request.Id;
                break;
            case "Stop" when model.IsRunning:
                if (!await model.SetRunningFromWidgetAsync(false)) return editor.Result(false);
                break;
            case "Start" when !model.IsRunning:
            case "Apply" when model.CanSave:
                if (!editor.IsCurrent(request.Id) || !editor.TryApply(request.Changes)) return editor.Result(false);
                if (model.IsAutoSwitchEnabled != Settings.Default.autoSwitch)
                    model.SaveAutoSwitchCommand.Execute(null);
                if (request.Action == "Start")
                {
                    if (request.Changes?.ContainsKey("PresetAutoSwitch") == true && !model.SavePresetAutoSwitch())
                        return editor.Result(false);
                    if (!await model.SetRunningFromWidgetAsync(true)) return editor.Result(false);
                }
                else
                {
                    if (!model.SaveSelectedPreset()) return editor.Result(false);
                    message = "Preset Saved";
                }
                break;
            default:
                return editor.Result(false);
        }
        var updated = new Editor();
        AdaptiveControls(updated, model);
        return updated.Result(true, message);
    }

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private sealed class Editor
    {
        internal List<GameBarControl> Controls { get; } = new();
        private readonly Dictionary<string, Action<int>> setters = new(StringComparer.Ordinal);
        internal string? Group { get; set; }
        internal string Failure { get; init; } = Failed;

        internal GameBarPanel Result(bool success, string? message = null) =>
            new(Controls, success ? message : Failure, !success);

        internal void Presets(string label, IEnumerable<string> options, string selected, bool allowNone = false)
        {
            var choices = options.Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => new GameBarChoice(name, name)).ToList();
            bool available = choices.Count > 0;
            if (allowNone) choices.Insert(0, new("", available ? "None" : "No custom presets found"));
            else if (!available) return;
            var current = choices.Find(choice => choice.Id == selected)?.Id ?? "";
            Controls.Add(new("Preset", label, "Preset", current, Choices: choices, Enabled: available));
        }

        internal bool IsCurrent(string? id) =>
            (Controls.Find(item => item.Kind == "Preset")?.Value ?? "") == (id ?? "");

        internal void Toggle(string id, string label, bool value, Action<bool> update, string? dependsOn = null,
            string? toolTip = null)
        {
            Controls.Add(new(id, label, "Toggle", value ? "true" : "false", Group: Group, DependsOn: dependsOn, ToolTip: toolTip));
            setters.Add(id, number => update(number != 0));
        }

        internal void Slider(string id, string label, double value, double min, double max, Action<int> update, string? dependsOn = null, int step = 1)
        {
            Controls.Add(new(id, label, "Slider", Number((int)value), min, max, step, Group: Group, DependsOn: dependsOn));
            setters.Add(id, update);
        }

        internal void Limit(string id, string label, bool enabled, Action<bool> toggle, double value, double min, double max,
            Action<int> update, int step = 1, string? toolTip = null)
        {
            Toggle(id + "Enabled", label, enabled, toggle, toolTip: toolTip);
            Slider(id, label, value, min, max, update, id + "Enabled", step);
        }

        internal void Choice(string id, string label, int value, IEnumerable<string> options, Action<int> update, string? dependsOn = null)
        {
            var choices = options.Select((option, index) => new GameBarChoice(Number(index), option)).ToList();
            Controls.Add(new(id, label, "Choice", Number(value), Choices: choices, Group: Group, DependsOn: dependsOn));
            setters.Add(id, update);
        }

        internal bool TryApply(Dictionary<string, string>? changes)
        {
            if (changes != null && changes.Keys.Any(id => !setters.ContainsKey(id))) return false;
            var values = new Dictionary<string, int>(StringComparer.Ordinal);
            var edits = new List<(Action<int> Set, int Value)>();
            foreach (var control in Controls)
            {
                if (!setters.TryGetValue(control.Id, out var set)) continue;
                bool active = control.DependsOn == null || values.GetValueOrDefault(control.DependsOn) != 0;
                bool changed = changes?.ContainsKey(control.Id) == true;
                if (!active && !changed) continue;
                var value = changed ? changes![control.Id] : control.Value;
                int number;
                if (control.Kind == "Toggle")
                {
                    if (value is not ("true" or "false")) return false;
                    number = value == "true" ? 1 : 0;
                }
                else
                {
                    if (!int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number)) return false;
                    if (control.Kind == "Slider" && (number < control.Min || number > control.Max ||
                        control.Step > 1 && changed && (number - control.Min) % control.Step != 0)) return false;
                    if (control.Kind == "Choice" && control.Choices?.Any(choice => choice.Id == value) != true) return false;
                }
                if (active) values.Add(control.Id, number);
                if (changed && (active || control.DependsOn == control.Id + "Enabled")) edits.Add((set, number));
            }

            bool InOrder(string first, string second) =>
                !values.TryGetValue(first, out var lower) || !values.TryGetValue(second, out var upper) || lower <= upper;
            if (!InOrder("PL1", "PL2") || !InOrder("MinGfx", "MaxGfx") ||
                !InOrder("WindowsMinState", "WindowsMaxState") ||
                changes?.ContainsKey("MinPower") == true && !InOrder("MinPower", "Power") ||
                values.GetValueOrDefault("AsusEco") != 0 && values.GetValueOrDefault("AsusUltimate") != 0) return false;

            foreach (var edit in edits) edit.Set(edit.Value);
            return true;
        }
    }
}
