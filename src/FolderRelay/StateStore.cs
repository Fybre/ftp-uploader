using Microsoft.Data.Sqlite;
using System.IO;

namespace FolderRelay;

public sealed record Job(string Id, string ProfileId, string Source, string Relative, string Signature,
    string Status, string Destination, string Hash, string CleanupTarget, int Attempts);

public sealed class StateStore : IDisposable
{
    readonly SqliteConnection db;
    readonly string directoryPath;
    public StateStore(string directory)
    {
        directoryPath = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "state.db"), DefaultTimeout = 30 }.ToString());
        db.Open();
        Execute("PRAGMA journal_mode=WAL; CREATE TABLE IF NOT EXISTS jobs (id TEXT PRIMARY KEY, profile TEXT NOT NULL, source TEXT NOT NULL, relative TEXT NOT NULL, signature TEXT NOT NULL, status TEXT NOT NULL, destination TEXT NOT NULL DEFAULT '', hash TEXT NOT NULL DEFAULT '', cleanupTarget TEXT NOT NULL DEFAULT '', attempts INTEGER NOT NULL DEFAULT 0, nextAttempt TEXT NOT NULL DEFAULT '', error TEXT NOT NULL DEFAULT '', updated TEXT NOT NULL, UNIQUE(profile,source,signature));");
    }
    int Execute(string sql, params (string, object)[] values)
    {
        using var cmd = db.CreateCommand(); cmd.CommandText = sql;
        foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value);
        return cmd.ExecuteNonQuery();
    }
    public bool Discover(string profile, string source, string relative, string signature) => Execute(
        "INSERT OR IGNORE INTO jobs(id,profile,source,relative,signature,status,updated) VALUES($id,$p,$s,$r,$sig,'Pending',$now)",
        ("$id", Guid.NewGuid().ToString("N")), ("$p", profile), ("$s", source), ("$r", relative), ("$sig", signature), ("$now", DateTime.UtcNow.ToString("O"))) > 0;
    public List<Job> Due(string profile)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id,profile,source,relative,signature,status,destination,hash,cleanupTarget,attempts FROM jobs WHERE profile=$p AND status IN ('Pending','Transferring','Transferred','Cleaning') AND nextAttempt <= $now ORDER BY updated LIMIT 100";
        cmd.Parameters.AddWithValue("$p", profile); cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        using var r = cmd.ExecuteReader(); var jobs = new List<Job>();
        while (r.Read()) jobs.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7), r.GetString(8), r.GetInt32(9)));
        return jobs;
    }
    public void Stage(string id, string status, string? destination = null, string? hash = null, string? cleanup = null) => Execute(
        "UPDATE jobs SET status=$st,destination=COALESCE($d,destination),hash=COALESCE($h,hash),cleanupTarget=COALESCE($c,cleanupTarget),nextAttempt='',error='',updated=$now WHERE id=$id",
        ("$st", status), ("$d", (object?)destination ?? DBNull.Value), ("$h", (object?)hash ?? DBNull.Value),
        ("$c", (object?)cleanup ?? DBNull.Value), ("$now", DateTime.UtcNow.ToString("O")), ("$id", id));
    public int Fail(Job job, int seconds, string error)
    {
        var attempts = job.Attempts + 1;
        var delay = Math.Min(3600, seconds * Math.Pow(2, Math.Min(attempts - 1, 12)));
        Execute("UPDATE jobs SET attempts=attempts+1,nextAttempt=$next,error=$err,updated=$now WHERE id=$id",
            ("$next", DateTime.UtcNow.AddSeconds(delay).ToString("O")), ("$err", error), ("$now", DateTime.UtcNow.ToString("O")), ("$id", job.Id));
        return attempts;
    }
    public bool HasHash(string profile, string source, string hash)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM jobs WHERE profile=$p AND source=$s AND hash=$h AND status='Complete'";
        cmd.Parameters.AddWithValue("$p", profile); cmd.Parameters.AddWithValue("$s", source); cmd.Parameters.AddWithValue("$h", hash);
        return (long)cmd.ExecuteScalar()! > 0;
    }
    public bool IsComplete(string profile, string source, string signature)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM jobs WHERE profile=$p AND source=$s AND signature=$sig AND status='Complete')";
        cmd.Parameters.AddWithValue("$p", profile); cmd.Parameters.AddWithValue("$s", source); cmd.Parameters.AddWithValue("$sig", signature);
        return (long)cmd.ExecuteScalar()! != 0;
    }
    public void RetryAll() => Execute("UPDATE jobs SET nextAttempt='',attempts=0 WHERE status IN ('Pending','Transferring','Transferred','Cleaning')");
    public int ClearUploadProfile(Profile profile)
    {
        if (profile.Direction != Direction.Upload) throw new InvalidOperationException("Select an upload profile to clear its transfer records.");
        using var lease = new EngineLease(directoryPath);
        return Execute("DELETE FROM jobs WHERE profile=$p", ("$p", profile.Id));
    }
    public void Abandon(string profile) => Execute("UPDATE jobs SET status='Abandoned',updated=$now WHERE profile=$p AND status IN ('Pending','Transferring','Transferred','Cleaning')",
        ("$p", profile), ("$now", DateTime.UtcNow.ToString("O")));
    public List<string> UnfinishedProfiles()
    {
        using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT DISTINCT profile FROM jobs WHERE status IN ('Pending','Transferring','Transferred','Cleaning')";
        using var reader = cmd.ExecuteReader(); var result = new List<string>(); while (reader.Read()) result.Add(reader.GetString(0)); return result;
    }
    public void Dispose() => db.Dispose();
}
