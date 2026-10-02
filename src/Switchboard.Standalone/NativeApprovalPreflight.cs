using System.Text.Json;

namespace Switchboard.Standalone;

public sealed record NativeApprovalRequirement(string RequestId, string Fingerprint);

/// <summary>Optional admission against a saved operator preparation receipt. This creates no route
/// or authority lease; actual broker operations still check current policy after process launch.</summary>
internal static class NativeApprovalPreflight
{
    internal static ConnectionApproval RequireLocal(QueueStore store, NativeApprovalRequirement requirement, string session)
    {
        try
        {
            var ready = store.InspectWorkerRequest(requirement.RequestId, requirement.Fingerprint);
            if (!ready.Ready || ready.Request.Sender.Id != session) throw Unavailable();
            var expected = ready.Request.Recipients.Select(x => new RecipientView(x.Id, x.Harness, x.Project)).OrderBy(x => x.Id, StringComparer.Ordinal);
            if (!store.DescribeSession(session).Recipients.OrderBy(x => x.Id, StringComparer.Ordinal).SequenceEqual(expected)) throw Unavailable();
            return ready.Request;
        }
        catch (SwitchboardException) { throw Unavailable(); }
    }

    internal static void VerifyRemote(BrokerResult result, ConnectionApproval approved)
    {
        if (result.IsError || result.Text.Count != 1) throw Unavailable();
        try
        {
            using var document = JsonDocument.Parse(result.Text[0]); Wire.UniqueProperties(document.RootElement);
            var remote = document.RootElement.GetProperty("recipients");
            if (remote.ValueKind != JsonValueKind.Array || remote.GetArrayLength() != approved.Recipients.Count) throw Unavailable();
            var expected = approved.Recipients.ToDictionary(x => x.Id, x => new RecipientView(x.Id, x.Harness, x.Project), StringComparer.Ordinal);
            foreach (var item in remote.EnumerateArray())
            {
                var id = item.GetProperty("id").GetString()!;
                if (!expected.Remove(id, out var binding) || !JsonElement.DeepEquals(item, Wire.Json(binding))) throw Unavailable();
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or BridgeException)
        { throw Unavailable(); }
    }

    private static BridgeException Unavailable() => new("native_approval_unavailable",
        "The saved request must currently approve this exact session and its complete initial recipient set. Inspect worker-status with the saved fingerprint before launch; no approval or retry is performed here.");
}
