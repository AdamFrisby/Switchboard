using Microsoft.Data.Sqlite;
namespace Switchboard;
public sealed partial class QueueStore
{
    private static bool ValidateCapacitySnapshot(SqliteConnection db)
    {
        var tables=Scalar<long>(db,null,"SELECT count(*) FROM sqlite_schema WHERE type='table' AND name IN ('capacity_control','capacity_usage')");
        var marker=HasColumn(db,null,"policy_control","capacity_format");
        if(tables==0)
        {
            if(marker && Scalar<long>(db,null,"SELECT capacity_format FROM policy_control WHERE id=1")!=0)throw CapacityInvalid();
            if(Scalar<long>(db,null,"SELECT count(*) FROM sqlite_schema WHERE type='trigger'")!=0)
                throw new SwitchboardException("unsupported_snapshot_schema","Snapshot contains unsupported executable schema");
            return false;
        }
        if(tables!=2 || !marker)throw CapacityInvalid();
        ValidateCapacityControl(db,null);
        var definitions=CapacityTriggerDefinitions();
        if(Scalar<long>(db,null,"SELECT count(*) FROM sqlite_schema WHERE type='trigger'")!=definitions.Count)
            throw new SwitchboardException("unsupported_snapshot_schema","Snapshot has unknown or missing operational accounting triggers");
        foreach(var(name,sql)in definitions)
            if(Scalar<string>(db,null,"SELECT sql FROM sqlite_schema WHERE type='trigger' AND name=$name",("$name",name))!=sql)
                throw new SwitchboardException("unsupported_snapshot_schema","Snapshot accounting trigger definitions require an explicit version migration");
        using var tx=db.BeginTransaction(deferred:true);ValidateCapacityStates(db,tx);
        if(Scalar<long>(db,tx,"SELECT count(*) FROM capacity_usage")!=CapacityMetrics.Length)throw CapacityInvalid();
        foreach(var metric in CapacityMetrics)
        {
            var actual=Scalar<long>(db,tx,"SELECT "+CapacitySum(metric));
            if(Scalar<long>(db,tx,"SELECT count(*) FROM capacity_usage WHERE name=$name AND typeof(used)='integer' AND used=$actual",("$name",metric.Name),("$actual",actual))!=1)throw CapacityInvalid();
        }
        tx.Commit();return true;
    }
}
