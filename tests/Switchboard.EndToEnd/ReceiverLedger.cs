using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Switchboard.EndToEnd;

// A receiver-owned example, deliberately separate from the broker database.
// The message ID and its synthetic side effect commit in the SAME transaction.
// This does not make arbitrary external effects exactly once.
internal sealed class ReceiverLedger
{
    private readonly string connectionString;
    public ReceiverLedger(string path)
    {
        SQLitePCL.Batteries_V2.Init();
        connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS handled(message_id TEXT PRIMARY KEY, body_hash TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS effect(id INTEGER PRIMARY KEY CHECK(id=1), total INTEGER NOT NULL);
            INSERT OR IGNORE INTO effect VALUES(1,0);
            """;
        cmd.ExecuteNonQuery();
    }
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString); db.Open();
        using var cmd = db.CreateCommand(); cmd.CommandText = "PRAGMA synchronous=FULL;"; cmd.ExecuteNonQuery();
        return db;
    }
    public LedgerResult Apply(JsonElement message)
    {
        var id = message.GetProperty("messageId").GetString()!;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(message.GetProperty("body").GetString()!)));
        using var db = Open(); using var tx = db.BeginTransaction(deferred: false);
        using var existing = db.CreateCommand(); existing.Transaction = tx;
        existing.CommandText = "SELECT body_hash FROM handled WHERE message_id=$id";
        existing.Parameters.AddWithValue("$id", id);
        var previous = existing.ExecuteScalar() as string;
        if (previous is not null && previous != hash) throw new InvalidOperationException("Message body changed across delivery");
        var applied = previous is null;
        if (applied)
        {
            using var change = db.CreateCommand(); change.Transaction = tx;
            change.CommandText = "INSERT INTO handled VALUES($id,$hash); UPDATE effect SET total=total+1 WHERE id=1;";
            change.Parameters.AddWithValue("$id", id); change.Parameters.AddWithValue("$hash", hash);
            change.ExecuteNonQuery();
        }
        tx.Commit(); // Only after this point may a receiver acknowledge processing.
        return Snapshot(applied);
    }
    public LedgerResult Snapshot(bool applied = false)
    {
        using var db = Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT total,(SELECT count(*) FROM handled) FROM effect WHERE id=1";
        using var rows = cmd.ExecuteReader(); rows.Read();
        return new(applied, rows.GetInt64(0), rows.GetInt64(1));
    }
}
internal sealed record LedgerResult(bool Applied, long EffectCount, long HandledCount);
