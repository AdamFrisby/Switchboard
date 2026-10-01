using System.Text.Json;

namespace Switchboard.Standalone;

/// <summary>
/// Explicit native-client exposure of existing owner-issued scopes. This check creates no authority;
/// the broker revalidates the authenticated session, scope and frozen request on every manager call.
/// </summary>
internal static class NativeManagementPreflight
{
    internal static readonly string[] ToolNames =
    ["switchboard_management_scopes", "switchboard_approval_requests", "switchboard_decide_connection", "switchboard_revoke_connection"];

    private static readonly Dictionary<string, Dictionary<string, string>> Fields = new(StringComparer.Ordinal)
    {
        [ToolNames[0]] = new(StringComparer.Ordinal),
        [ToolNames[1]] = new(StringComparer.Ordinal) { ["scope_id"] = "string", ["state"] = "string?", ["limit"] = "integer", ["after_id"] = "string?" },
        [ToolNames[2]] = new(StringComparer.Ordinal) { ["scope_id"] = "string", ["request_id"] = "string", ["fingerprint"] = "string", ["policy_revision"] = "integer", ["approve"] = "boolean" },
        [ToolNames[3]] = new(StringComparer.Ordinal) { ["scope_id"] = "string", ["request_id"] = "string" }
    };
    private static readonly Dictionary<string, string[]> Required = new(StringComparer.Ordinal)
    {
        [ToolNames[0]] = [], [ToolNames[1]] = ["scope_id"],
        [ToolNames[2]] = ["scope_id", "request_id", "fingerprint", "policy_revision", "approve"],
        [ToolNames[3]] = ["scope_id", "request_id"]
    };

    internal static void VerifyCatalog(IReadOnlyList<BrokerTool> tools)
    {
        try
        {
            foreach (var name in ToolNames)
            {
                var matching = tools.Where(tool => tool.Name == name).ToArray();
                if (matching.Length != 1) throw CatalogError();
                var schema = matching[0].InputSchema;
                Wire.UniqueProperties(schema);
                if (schema.GetProperty("type").GetString() != "object") throw CatalogError();
                var properties = schema.GetProperty("properties");
                if (properties.ValueKind != JsonValueKind.Object || properties.EnumerateObject().Count() != Fields[name].Count)
                    throw CatalogError();
                foreach (var field in Fields[name])
                {
                    if (!properties.TryGetProperty(field.Key, out var property) || !property.TryGetProperty("type", out var type))
                        throw CatalogError();
                    var expected = field.Value.TrimEnd('?');
                    var types = type.ValueKind == JsonValueKind.String ? new[] { type.GetString()! }
                        : type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Select(value => value.GetString()!).ToArray() : [];
                    if (!types.Contains(expected, StringComparer.Ordinal) || types.Distinct(StringComparer.Ordinal).Count() != types.Length ||
                        types.Any(value => value != expected && !(field.Value.EndsWith('?') && value == "null"))) throw CatalogError();
                }
                var required = schema.TryGetProperty("required", out var list)
                    ? list.EnumerateArray().Select(value => value.GetString()!).ToArray() : [];
                if (!required.Order(StringComparer.Ordinal).SequenceEqual(Required[name].Order(StringComparer.Ordinal))) throw CatalogError();
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or BridgeException)
        { throw CatalogError(); }
    }

    internal static void RequireLocalScopes(IReadOnlyList<ManagerScopeView> scopes, string session)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (scopes.Count is < 1 or > 256 || scopes.Any(view => view.Revoked || view.Scope.ManagerSession != session || view.Scope.ExpiresAt <= now) ||
            scopes.Select(view => view.Scope.Id).Distinct(StringComparer.Ordinal).Count() != scopes.Count)
            throw ScopeError();
    }

    internal static void VerifyScopes(BrokerResult result, IReadOnlyList<ManagerScopeView> local, string session)
    {
        RequireLocalScopes(local, session);
        if (result.IsError || result.Text.Count != 1) throw ScopeError();
        try
        {
            using var document = JsonDocument.Parse(result.Text[0]);
            var remote = document.RootElement;
            Wire.UniqueProperties(remote);
            if (remote.ValueKind != JsonValueKind.Array || remote.GetArrayLength() != local.Count) throw ScopeError();
            var byId = local.ToDictionary(view => view.Scope.Id, StringComparer.Ordinal);
            foreach (var view in remote.EnumerateArray())
            {
                var id = view.GetProperty("scope").GetProperty("id").GetString()!;
                if (!byId.Remove(id, out var expected) || !JsonElement.DeepEquals(view, Wire.Json(expected))) throw ScopeError();
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or BridgeException)
        { throw ScopeError(); }
    }

    private static BridgeException CatalogError() => new("native_management_catalog", "The broker must advertise the four supported scoped-management tools with their exact input fields; upgrade the running broker");
    private static BridgeException ScopeError() => new("native_management_unavailable", "Management opt-in requires matching current owner-issued scopes for this exact session in the local registry and configured broker; inspect delegation before launch");
}
