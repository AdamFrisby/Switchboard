using System.Text.Json.Nodes;
using Switchboard;
using Switchboard.Standalone;

internal static class NativeApprovalCases
{
    internal static async Task RunAsync(BrokerToolClient broker, QueueStore store, NativeApprovalRequirement proof, string session, Action<bool, string> check)
    {
        void Denied(Action action, string label)
        {
            try { action(); } catch (BridgeException error) when (error.Code == "native_approval_unavailable") { check(true, label); return; }
            throw new Exception("Expected native approval denial: " + label);
        }
        var local = NativeApprovalPreflight.RequireLocal(store, proof, session);
        var actual = await broker.CallAsync("switchboard_session_info", System.Text.Json.JsonSerializer.SerializeToElement(new { }));
        NativeApprovalPreflight.VerifyRemote(actual, local);
        check(true, "approval admission compares exact owner receipt with actual authenticated MCP recipients");
        Denied(() => NativeApprovalPreflight.RequireLocal(store, proof with { Fingerprint = new string('0', 64) }, session),
            "native approval proof cannot substitute another request fingerprint");
        foreach (var change in new Action<JsonArray>[]
        {
            recipients => recipients.Clear(),
            recipients => recipients.Add(recipients[0]!.DeepClone()),
            recipients => recipients[0]!["id"] = "unapproved-recipient",
            recipients => recipients[0]!["project"] = "different-project",
            recipients => recipients[0]!["harness"] = "different-harness",
            recipients => recipients[0]!["broaderAuthority"] = true
        })
        {
            var altered = JsonNode.Parse(actual.Text.Single())!.AsObject(); change(altered["recipients"]!.AsArray());
            Denied(() => NativeApprovalPreflight.VerifyRemote(new(false, [altered.ToJsonString()]), local),
                "missing, duplicate, altered or broadened remote recipient metadata fails approval admission");
        }
        Denied(() => NativeApprovalPreflight.VerifyRemote(new(true, actual.Text), local), "broker error cannot prove approved recipients");
        Denied(() => NativeApprovalPreflight.VerifyRemote(new(false, ["{\"recipients\":[],\"recipients\":[]}"]), local),
            "duplicate JSON fields cannot replace native approval metadata");
    }
}
