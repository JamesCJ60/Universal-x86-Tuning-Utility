using System.Collections.Generic;

namespace Universal_x86_Tuning_Utility.Services;

internal sealed record GameBarRequest(string Tab, string Action, string? Id = null, string? Value = null,
    Dictionary<string, string>? Changes = null);

internal sealed record GameBarChoice(string Id, string Label);

internal sealed record GameBarControl(string Id, string Label, string Kind, string? Value = null,
    double Min = 0, double Max = 0, double Step = 1, List<GameBarChoice>? Choices = null, string? Unit = null,
    string? Group = null, bool Enabled = true, string? DependsOn = null, string? ToolTip = null);

internal sealed record GameBarPanel(List<GameBarControl> Controls, string? Message = null, bool Error = false);
