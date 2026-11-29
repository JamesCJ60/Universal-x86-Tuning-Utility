using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Universal_x86_Tuning_Utility.Services;

internal static class AutomationMcp
{
    private const string LatestVersion = "2025-11-25";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static async Task<int> RunAsync()
    {
        var negotiated = false;
        var ready = false;
        try
        {
            string? line;
            while ((line = await AutomationPipe.ReadLineAsync(Console.In, 65_536, CancellationToken.None).ConfigureAwait(false)) != null)
            {
                JsonDocument document;
                try { document = JsonDocument.Parse(line); }
                catch (JsonException)
                {
                    WriteError(null, -32700, "Invalid JSON.");
                    continue;
                }

                using (document)
                {
                    var request = document.RootElement;
                    var id = Get(request, "id");
                    if (GetString(request, "jsonrpc") != "2.0" || GetString(request, "method") is not { } method ||
                        id.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.String or JsonValueKind.Number))
                    {
                        WriteError(null, -32600, "Invalid JSON-RPC request.");
                        continue;
                    }

                    if (id.ValueKind == JsonValueKind.Undefined)
                    {
                        if (negotiated && method == "notifications/initialized") ready = true;
                        continue;
                    }

                    var parameters = Get(request, "params");
                    try
                    {
                        if (method == "initialize")
                        {
                            if (negotiated || GetString(parameters, "protocolVersion") is not { } requestedVersion)
                            {
                                WriteError(id, -32602, "Invalid initialisation parameters.");
                                continue;
                            }
                            var protocol = requestedVersion is "2024-11-05" or "2025-03-26" or "2025-06-18" ? requestedVersion : LatestVersion;
                            WriteResult(id, new
                            {
                                protocolVersion = protocol,
                                capabilities = new { tools = new { listChanged = false } },
                                serverInfo = new { name = "uxtu", version = App.version }
                            });
                            negotiated = true;
                        }
                        else if (method == "ping") WriteResult(id, new { });
                        else if (!ready) WriteError(id, -32002, "The MCP session is not initialised.");
                        else if (method == "tools/list") WriteResult(id, new
                        {
                            tools = new object[]
                            {
                                Tool("list_presets", "List saved UXTU presets for this processor."),
                                Tool("show_preset", "Read the saved arguments in a UXTU preset.", requiresName: true),
                                Tool("get_status", "Read UXTU's last-used settings. This does not read live hardware values."),
                                Tool("list_parameters", "List tuning parameters available to the UXTU CLI.")
                            }
                        });
                        else if (method == "tools/call")
                        {
                            var name = GetString(parameters, "name");
                            var arguments = Get(parameters, "arguments");
                            if (arguments.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object) ||
                                (name == "show_preset" && string.IsNullOrWhiteSpace(GetString(arguments, "name"))))
                            {
                                WriteError(id, -32602, "Invalid tool arguments.");
                                continue;
                            }
                            AutomationRequest? command = name switch
                            {
                                "list_presets" => new(AutomationKind.List),
                                "show_preset" => new(AutomationKind.Show, GetString(arguments, "name")),
                                "get_status" => new(AutomationKind.Status),
                                "list_parameters" => new(AutomationKind.Parameters),
                                _ => null
                            };
                            if (command == null)
                            {
                                WriteError(id, -32602, "Unknown UXTU tool.");
                                continue;
                            }

                            try
                            {
                                var result = AutomationCommands.Read(command);
                                WriteToolResult(id, JsonSerializer.Serialize(result, JsonOptions), result.ExitCode != 0);
                            }
                            catch (Exception ex)
                            {
                                WriteToolResult(id, ex.Message, true);
                            }
                        }
                        else WriteError(id, -32601, "Method not found.");
                    }
                    catch (Exception ex) when (ex is not IOException)
                    {
                        WriteError(id, -32603, "UXTU could not process the request.");
                    }
                }
            }
            return 0;
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static object Tool(string name, string description, bool requiresName = false) => new
    {
        name,
        description,
        inputSchema = new
        {
            type = "object",
            properties = requiresName ? (object)new { name = new { type = "string" } } : new { },
            required = requiresName ? new[] { "name" } : Array.Empty<string>(),
            additionalProperties = false
        },
        annotations = new { readOnlyHint = true, openWorldHint = false }
    };

    private static JsonElement Get(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var property) ? property : default;

    private static string? GetString(JsonElement value, string key)
    {
        var property = Get(value, key);
        return property.ValueKind == JsonValueKind.String ? property.GetString() : null;
    }

    private static void WriteToolResult(JsonElement id, string text, bool isError) =>
        WriteResult(id, new { content = new[] { new { type = "text", text } }, isError });

    private static void WriteResult(JsonElement id, object result) =>
        Console.WriteLine(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }, JsonOptions));

    private static void WriteError(JsonElement? id, int code, string message) =>
        Console.WriteLine(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code, message } }, JsonOptions));
}
