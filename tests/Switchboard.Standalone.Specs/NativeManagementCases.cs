using System.Text.Json;
using System.Text.Json.Nodes;
using Switchboard;
using Switchboard.Standalone;

internal static class NativeManagementCases
{
    internal static async Task RunAsync(BrokerToolClient broker, IReadOnlyList<ManagerScopeView> scopes, string session, Action<bool, string> check)
    {
        void Denied(Action action, string code, string label)
        {
            try { action(); }
            catch (BridgeException error) when (error.Code == code) { check(true, label); return; }
            throw new Exception("Expected " + code + ": " + label);
        }
        var tools = await broker.ListToolsAsync();
        NativeManagementPreflight.VerifyCatalog(tools);
        var actual = await broker.ManagementScopesAsync();
        NativeManagementPreflight.VerifyScopes(actual, scopes, session);
        check(true, "actual MCP management schemas and complete scope records match trusted local registration");
        check((await ToolCatalog.DiscoverAsync(broker)).Names.Count == 6 && ToolCatalog.IsAllowed("switchboard_set_friendly_name") && NativeManagementPreflight.ToolNames.All(name => !ToolCatalog.IsAllowed(name)),
            "ordinary and exact-thread catalogs never promote manager tools automatically");
        foreach (var name in NativeManagementPreflight.ToolNames)
            Denied(() => NativeManagementPreflight.VerifyCatalog(tools.Where(tool => tool.Name != name).ToArray()),
                "native_management_catalog", "native management fails closed when required tool is missing: " + name);
        var decide = tools.Single(tool => tool.Name == "switchboard_decide_connection");
        Denied(() => NativeManagementPreflight.VerifyCatalog([.. tools, decide]), "native_management_catalog", "duplicate manager tool advertisements are rejected");
        foreach (var mutate in new Action<JsonObject>[]
        {
            schema => schema["properties"]!["manager_session"] = new JsonObject { ["type"] = "string" },
            schema => schema["properties"]!["approve"]!["type"] = "string",
            schema => schema["required"] = new JsonArray("scope_id", "request_id"),
            schema => schema["required"]!.AsArray().Add("scope_id")
        })
        {
            var schema = JsonNode.Parse(decide.InputSchema.GetRawText())!.AsObject(); mutate(schema);
            var changed = decide with { InputSchema = JsonSerializer.SerializeToElement(schema) };
            Denied(() => NativeManagementPreflight.VerifyCatalog(tools.Select(tool => tool.Name == decide.Name ? changed : tool).ToArray()),
                "native_management_catalog", "incompatible manager authority fields, types or required inputs fail preflight");
        }
        Denied(() => NativeManagementPreflight.VerifyScopes(actual, [], session), "native_management_unavailable", "revoked or expired local scopes cannot use cached remote authority");
        Denied(() => NativeManagementPreflight.VerifyScopes(actual, scopes, "different-session"), "native_management_unavailable", "manager preflight binds the exact authenticated session");
        var altered = scopes.Select(view => view with { Scope = view.Scope with { Principal = "another-principal" } }).ToArray();
        Denied(() => NativeManagementPreflight.VerifyScopes(actual, altered, session), "native_management_unavailable", "same scope ID with another owner-pinned principal is rejected");
        altered = scopes.Select(view => view with { Scope = view.Scope with { ExpiresAt = view.Scope.ExpiresAt - 1 } }).ToArray();
        Denied(() => NativeManagementPreflight.VerifyScopes(actual, altered, session), "native_management_unavailable", "remote scope cannot differ in its finite deadline");
        var remote = JsonNode.Parse(actual.Text.Single())!.AsArray(); remote[0]!["extraAuthority"] = true;
        Denied(() => NativeManagementPreflight.VerifyScopes(new(false, [remote.ToJsonString()]), scopes, session), "native_management_unavailable", "unknown remote scope authority is rejected instead of normalized away");
        Denied(() => NativeManagementPreflight.VerifyScopes(new(true, actual.Text), scopes, session), "native_management_unavailable", "broker scope errors cannot count as approved delegation");
        Denied(() => NativeManagementPreflight.VerifyScopes(new(false, ["[{\"scope\":{},\"scope\":{}}]"]), scopes, session), "native_management_unavailable", "duplicate scope properties fail native management preflight");
    }
}
