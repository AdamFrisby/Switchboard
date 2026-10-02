using Microsoft.Data.Sqlite;
internal static class LegacyCapacityFixture
{
    // Build an actual pre-capacity fixture, rather than dropping old columns beneath new triggers.
    internal static void Remove(string path)
    {using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Pooling=false}.ToString());db.Open();Remove(db);}
    internal static void Remove(SqliteConnection db)
    {
        var names=new List<string>();using(var read=db.CreateCommand())
        {read.CommandText="SELECT name FROM sqlite_schema WHERE type='trigger' AND name GLOB 'switchboard_capacity_*'";using var r=read.ExecuteReader();while(r.Read())names.Add(r.GetString(0));}
        foreach(var name in names){using var c=db.CreateCommand();c.CommandText="DROP TRIGGER \""+name.Replace("\"","\"\"")+"\"";c.ExecuteNonQuery();}
        using var drop=db.CreateCommand();drop.CommandText="DROP TABLE capacity_control; DROP TABLE capacity_usage; ALTER TABLE policy_control DROP COLUMN capacity_format";drop.ExecuteNonQuery();
    }
}
