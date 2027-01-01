using System.Text.Json;

namespace Switchboard.Standalone;

/// <summary>Discover schemas, but never promote a newly advertised operator tool into model authority.</summary>
public sealed class ToolCatalog
{
    private static readonly Dictionary<string, string[]> Allowed = new(StringComparer.Ordinal)
    {
        ["switchboard_send"] = ["recipient", "dedupe_key", "body", "parent_message_id", "ttl_seconds", "expires_at"],
        ["switchboard_read_inbox"] = ["limit"],
        ["switchboard_ack"] = ["message_id", "lease_receipt"],
        ["switchboard_message_status"] = ["message_id"],
        ["switchboard_session_info"] = [], ["switchboard_set_friendly_name"] = ["name"]
    };
    private static readonly Dictionary<string, string[]> RequiredFields = new(StringComparer.Ordinal)
    {
        ["switchboard_send"] = ["recipient", "dedupe_key", "body"],
        ["switchboard_read_inbox"] = [], ["switchboard_ack"] = ["message_id", "lease_receipt"],
        ["switchboard_message_status"] = ["message_id"], ["switchboard_session_info"] = [], ["switchboard_set_friendly_name"] = ["name"]
    };
    private readonly Dictionary<string, BrokerTool> _tools;
    private ToolCatalog(Dictionary<string, BrokerTool> tools) => _tools = tools;
    public static bool IsAllowed(string name) => Allowed.ContainsKey(name);
    public IReadOnlyList<string> Names => _tools.Keys.Order(StringComparer.Ordinal).ToArray();

    public static async Task<ToolCatalog> DiscoverAsync(IBrokerTools broker, CancellationToken cancellationToken = default)
    {
        var selected = new Dictionary<string, BrokerTool>(StringComparer.Ordinal);
        foreach (var tool in await broker.ListToolsAsync(cancellationToken))
        {
            if (!Allowed.TryGetValue(tool.Name, out var fields)) continue;
            Wire.UniqueProperties(tool.InputSchema);
            if (Wire.RequiredString(tool.InputSchema, "type") != "object" ||
                !tool.InputSchema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object ||
                properties.EnumerateObject().Any(p => !fields.Contains(p.Name, StringComparer.Ordinal)) ||
                RequiredFields[tool.Name].Any(field => !properties.TryGetProperty(field, out _)) || !selected.TryAdd(tool.Name, tool))
                throw new BridgeException("invalid_catalog", "Allowlisted broker tool has an incompatible or duplicate schema");
            if (tool.InputSchema.TryGetProperty("required", out var required) &&
                (required.ValueKind != JsonValueKind.Array || required.EnumerateArray().Any(field =>
                    field.ValueKind != JsonValueKind.String || !properties.TryGetProperty(field.GetString()!, out _))))
                throw new BridgeException("invalid_catalog", "Allowlisted broker tool has invalid required fields");
        }
        foreach (var required in Allowed.Keys.Where(name => name != "switchboard_session_info" && name != "switchboard_set_friendly_name"))
            if (!selected.ContainsKey(required)) throw new BridgeException("invalid_catalog", "Required messaging tool is missing: " + required);
        return new(selected);
    }

    /// <summary>Current canonical Codex DynamicToolSpec function union. No secrets or identity arguments.</summary>
    public JsonElement DynamicTools() => Wire.Json(_tools.Values.OrderBy(tool => tool.Name, StringComparer.Ordinal).Select(tool => new
    { type = "function", name = tool.Name, description = tool.Description, inputSchema = tool.InputSchema, deferLoading = false }).ToArray());

    internal void ValidateCall(string name, JsonElement arguments)
    {
        if (!_tools.TryGetValue(name, out var tool)) throw new BridgeException("tool_denied", "Tool is not registered for this bridge");
        if (arguments.ValueKind != JsonValueKind.Object) throw new BridgeException("invalid_arguments", "Tool arguments must be an object");
        if (arguments.GetRawText().Length > 65536) throw new BridgeException("invalid_arguments", "Tool arguments exceed the bridge limit");
        Wire.UniqueProperties(arguments);
        foreach (var property in arguments.EnumerateObject())
            if (!Allowed[name].Contains(property.Name, StringComparer.Ordinal) ||
                !tool.InputSchema.GetProperty("properties").TryGetProperty(property.Name, out _))
                throw new BridgeException("invalid_arguments", "Unexpected or unsupported tool argument");
        if (tool.InputSchema.TryGetProperty("required", out var required))
            foreach (var field in required.EnumerateArray())
                if (!arguments.TryGetProperty(field.GetString()!, out _)) throw new BridgeException("invalid_arguments", "Required tool argument missing");
        // The broker remains authoritative for types, value limits, route checks and lease fencing.
    }
}
