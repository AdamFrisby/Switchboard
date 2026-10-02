using System.Globalization;

namespace Switchboard;

/// <summary>Trusted local operator commands only; no MCP or manager capability.</summary>
internal static class CapacityCli
{
    internal const string Help = """

          switchboard admin DATABASE capacity
          switchboard admin DATABASE capacity-preview POLICY.json
          switchboard admin DATABASE capacity-apply POLICY.json --expected-revision N

        Capacity is an explicit operational policy, separate from routing and retention. New and
        upgraded stores keep legacy bounds until owner apply. Preview reports retained usage plus
        reserved containment/progress bytes; apply uses the saved operational revision. No data is
        deleted, credential issued or route approved. These are logical charges, not a disk/WAL quota.
        Stop old binaries before upgrade; mixed-version writers are unsupported. Opening a database
        can perform schema migration even when the selected capacity command only reads/ previews.
        Runner receipt directories remain capped at4096 per root. See docs/operational-capacity.md.
        """;

    internal static bool Handles(string command) => command is "capacity" or "capacity-preview" or "capacity-apply";
    internal static object Run(QueueStore store,string[] args)
    {
        if(args is ["capacity"])return store.CapacityStatus();
        if(args is ["capacity-preview",var path])return store.PreviewCapacityPolicy(ReadPolicy(path));
        if(args is ["capacity-apply",var applyPath,"--expected-revision",var text] &&
            long.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var revision))
            return store.ApplyCapacityPolicy(ReadPolicy(applyPath),revision);
        throw new SwitchboardException("invalid_argument","Use capacity, capacity-preview POLICY.json or capacity-apply POLICY.json --expected-revision N");
    }

    private static CapacityPolicy ReadPolicy(string path)
    {
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(stream.Length is <2 or >8192)throw new SwitchboardException("invalid_capacity","Capacity policy exceeds its bounded JSON shape");
        var bytes=new byte[8193];var count=0;
        while(count<bytes.Length)
        {
            var read=stream.Read(bytes,count,bytes.Length-count);if(read==0)break;count+=read;
        }
        return CapacityPolicy.Parse(bytes.AsSpan(0,count));
    }
}
