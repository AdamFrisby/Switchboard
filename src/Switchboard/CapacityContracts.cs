using System.Text.Json;
using System.Text.Json.Serialization;

namespace Switchboard;

/// <summary>Explicit local operator policy. It never issues a credential, route or delegation.
/// No implicit fleet preset: limits are logical storage charges, not filesystem space promises.</summary>
public sealed record CapacityPolicy(int FormatVersion, int RetainedSessions, int RetainedBindings,
    int RetainedScopes, int RetainedRequests, int RetainedMessages, int Routes, int ManagedRoutes,
    int RetainedSubscriptions, int RetainedOutbox, int RetainedApprovalEvents,
    int ActiveCallbacksPerSession, int RetainedCallbacksPerSession, int ApprovalFanout, int InboxFanout,
    long PolicyBytes, long MessageBytes, long EventBytes, long AuditBytes, long DataBytes)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    internal void Validate()
    {
        if(FormatVersion!=1 || !Between(RetainedSessions,131072) || !Between(RetainedBindings,65536)
            || !Between(RetainedScopes,16384) || !Between(RetainedRequests,32768) || !Between(RetainedMessages,100000)
            || !Between(Routes,65536) || !Between(ManagedRoutes,4096) || !Between(RetainedSubscriptions,262144)
            || !Between(RetainedOutbox,524288) || !Between(RetainedApprovalEvents,262144)
            || !Between(ActiveCallbacksPerSession,128) || !Between(RetainedCallbacksPerSession,256)
            || ActiveCallbacksPerSession>RetainedCallbacksPerSession || !Between(ApprovalFanout,8) || !Between(InboxFanout,4)
            || !Between(PolicyBytes,64L*1024*1024) || !Between(MessageBytes,1024L*1024*1024)
            || !Between(EventBytes,512L*1024*1024) || !Between(AuditBytes,2L*1024*1024*1024)
            || !Between(DataBytes,4L*1024*1024*1024))
            throw new SwitchboardException("invalid_capacity","Require format1 and positive limits within the supported bounded ranges");
    }
    private static bool Between(long value,long maximum)=>value>=1 && value<=maximum;
    public static CapacityPolicy Parse(ReadOnlySpan<byte> bytes)
    {
        if(bytes.Length is <2 or >8192)throw new SwitchboardException("invalid_capacity","Capacity policy exceeds its bounded JSON shape");
        try
        {
            using var document=JsonDocument.Parse(bytes.ToArray(),new(){MaxDepth=4});
            if(document.RootElement.ValueKind!=JsonValueKind.Object)throw new JsonException();
            var names=new HashSet<string>(StringComparer.Ordinal);
            foreach(var property in document.RootElement.EnumerateObject())
                if(!names.Add(property.Name) || property.Value.ValueKind!=JsonValueKind.Number)throw new JsonException();
            var policy=document.RootElement.Deserialize<CapacityPolicy>(Json)??throw new JsonException();policy.Validate();return policy;
        }
        catch(Exception error)when(error is JsonException or NotSupportedException)
        { throw new SwitchboardException("invalid_capacity","Malformed, duplicate or unsupported capacity fields"); }
    }
}

public sealed record CapacityUsage(string Name,long Used,long? Limit,long Reserved,long? Remaining);
public sealed record CapacityState(long Revision,bool Enabled,CapacityPolicy? Policy,string? PolicySha256,
    IReadOnlyList<CapacityUsage> Usage,long ReservedAuditBytes,long ReservedDataBytes,
    bool LogicalAccountingOnly=true,int RunnerReceiptsPerDirectory=4096);
public sealed record CapacityPreview(long CurrentRevision,CapacityPolicy Proposed,string ProposedSha256,
    bool Fits,IReadOnlyList<string> BlockedDimensions,long ConfigurationAuditBytes,
    bool ChangesAuthority=false,bool ChangesRetention=false);
