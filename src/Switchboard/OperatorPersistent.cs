namespace Switchboard;

public sealed partial class QueueStore
{
    internal void RegisterPersistent(SessionBinding binding)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        RegisterSessionCore(db, tx, binding with { ExpiresAt = OperatorPersistent }, true);
        Active(db, tx, binding.Id);
        tx.Commit();
    }

    // SQLite stores deadlines as signed integers. Reserve the top value for
    // reviewed local operator enrollment only. No timer should consume this value.
    internal const long OperatorPersistent = long.MaxValue;
}
