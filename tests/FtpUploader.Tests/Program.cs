using FtpUploader;
using System.IO;
using System.Security.Cryptography;

if (args.Length == 2 && args[0] == "--protocols")
    ProtocolTests.Run(args[1]);
else
    await new Tests().Run();

sealed class Tests
{
    int passed;
    readonly string root = Path.Combine(Path.GetTempPath(), "FtpUploader-tests-" + Guid.NewGuid().ToString("N"));
    public async Task Run()
    {
        Directory.CreateDirectory(root);
        Test("upload, hash verification and leave", () =>
        {
            using var f = Fixture(); var source = f.Source("hello.txt", "hello");
            f.Process(source); Equal("hello", f.Remote.Text("/out/hello.txt")); True(File.Exists(source)); Equal("Complete", f.Status());
        });
        Test("local archive preserves subfolders", () =>
        {
            using var f = Fixture(); f.P.AfterSuccess = SourceAction.Archive; f.P.Subfolders = true;
            var source = f.Source("sub/hello.txt", "hello"); f.Process(source);
            True(!File.Exists(source)); Equal("hello", File.ReadAllText(Directory.GetFiles(f.P.ArchiveFolder, "*", SearchOption.AllDirectories).Single()));
            Equal("hello", f.Remote.Text("/out/sub/hello.txt"));
        });
        Test("delete only after successful upload", () =>
        {
            using var f = Fixture(); f.P.AfterSuccess = SourceAction.Delete; var s = f.Source("a", "x"); f.Process(s); True(!File.Exists(s));
        });
        foreach (var collision in Enum.GetValues<Collision>())
            Test("upload collision " + collision, () =>
            {
                using var f = Fixture(); f.P.Collision = collision; f.P.AfterSuccess = SourceAction.Delete;
                f.Remote.Add("/out/a.txt", "old"); var s = f.Source("a.txt", "new");
                if (collision == Collision.Error) { Throws(() => f.Process(s)); True(File.Exists(s)); }
                else
                {
                    f.Process(s);
                    if (collision == Collision.Skip) { Equal("old", f.Remote.Text("/out/a.txt")); True(File.Exists(s)); Equal("Skipped", f.Status()); }
                    if (collision == Collision.Overwrite) { Equal("new", f.Remote.Text("/out/a.txt")); True(!File.Exists(s)); }
                    if (collision == Collision.Rename) { Equal("old", f.Remote.Text("/out/a.txt")); True(f.Remote.Files.Keys.Any(x => x.StartsWith("/out/a.") && x != "/out/a.txt")); }
                }
            });
        Test("download and remote archive", () =>
        {
            using var f = Fixture(); f.P.Direction = Direction.Download; f.P.AfterSuccess = SourceAction.Archive; f.P.ArchiveFolder = "/archive";
            f.Remote.Add("/in/sub/a.txt", "remote"); f.Process("/in/sub/a.txt", "sub/a.txt");
            Equal("remote", File.ReadAllText(Path.Combine(f.P.LocalFolder, "sub", "a.txt")));
            True(!f.Remote.Exists("/in/sub/a.txt")); True(f.Remote.Files.Keys.Any(x => x.StartsWith("/archive/sub/a.")));
        });
        Test("download delete and checksum fallback", () =>
        {
            using var f = Fixture(); f.P.Direction = Direction.Download; f.P.AfterSuccess = SourceAction.Delete; f.Remote.SupportsHash = false;
            f.Remote.Add("/in/a", "remote"); f.Process("/in/a", "a"); True(!f.Remote.Exists("/in/a")); Equal("remote", File.ReadAllText(Path.Combine(f.P.LocalFolder, "a")));
        });
        Test("download same hash avoids duplicate after metadata change", () =>
        {
            using var f = Fixture(); f.P.Direction = Direction.Download;
            f.Remote.Add("/in/a", "same"); f.Process("/in/a", "a");
            f.Remote.Add("/in/a", "same", DateTime.UtcNow.AddMinutes(1)); f.Process("/in/a", "a");
            Equal("Complete", f.Status()); Equal("same", File.ReadAllText(Path.Combine(f.P.LocalFolder, "a")));
        });
        Test("flatten collisions retain source", () =>
        {
            using var f = Fixture(); f.P.PreserveStructure = false;
            f.Process(f.Source("one/a", "one")); var two = f.Source("two/a", "two"); Throws(() => f.Process(two)); True(File.Exists(two));
        });
        foreach (var collision in Enum.GetValues<Collision>())
            Test("download collision " + collision, () =>
            {
                using var f = Fixture(); f.P.Direction = Direction.Download; f.P.AfterSuccess = SourceAction.Delete; f.P.Collision = collision;
                f.Remote.Add("/in/a", "remote"); f.Source("a", "old");
                if (collision == Collision.Error) { Throws(() => f.Process("/in/a", "a")); True(f.Remote.Exists("/in/a")); }
                else
                {
                    f.Process("/in/a", "a");
                    if (collision == Collision.Skip) { Equal("Skipped", f.Status()); True(f.Remote.Exists("/in/a")); }
                    else { True(!f.Remote.Exists("/in/a")); Equal("Complete", f.Status()); }
                    if (collision == Collision.Overwrite) Equal("remote", File.ReadAllText(Path.Combine(f.P.LocalFolder, "a")));
                    if (collision == Collision.Rename) { Equal("old", File.ReadAllText(Path.Combine(f.P.LocalFolder, "a"))); Equal(2, Directory.GetFiles(f.P.LocalFolder).Length); }
                }
            });
        Test("queued flag readiness is checked again before transfer", () =>
        {
            using var f = Fixture(); f.P.Readiness = Readiness.Flag; var source = f.Source("a", "data");
            Throws(() => f.Process(source)); Equal(0, f.Remote.Uploads); File.WriteAllText(source + ".ready", ""); f.Resume(); Equal(1, f.Remote.Uploads);
        });
        Test("retry backoff is durable and can be reset", () =>
        {
            using var f = Fixture(); var job = f.Queue(f.Source("a", "data")); Equal(1, f.State.Fail(job, 60, "outage"));
            Equal(0, f.State.Due(f.P.Id).Count); f.State.RetryAll(); Equal(1, f.State.Due(f.P.Id).Count);
        });
        Test("cleanup retry does not upload again", () =>
        {
            using var f = Fixture(); f.P.AfterSuccess = SourceAction.Archive; var s = f.Source("a", "data");
            File.WriteAllText(f.P.ArchiveFolder, "blocks directory"); Throws(() => f.Process(s)); Equal("Cleaning", f.Status()); Equal(1, f.Remote.Uploads);
            File.Delete(f.P.ArchiveFolder); f.Resume(); Equal(1, f.Remote.Uploads); Equal("Complete", f.Status());
        });
        Test("recover crash after destination rename", () =>
        {
            using var f = Fixture(); f.P.AfterSuccess = SourceAction.Delete; var s = f.Source("a", "data"); var job = f.Queue(s);
            f.State.Stage(job.Id, "Transferring", "/out/a", Paths.Hash(s)); f.Remote.Add("/out/a", "data");
            f.Resume(); Equal(0, f.Remote.Uploads); True(!File.Exists(s)); Equal("Complete", f.Status());
        });
        Test("failed upload retains source", () =>
        {
            using var f = Fixture(); f.P.AfterSuccess = SourceAction.Delete; f.Remote.FailUpload = true; var s = f.Source("a", "data");
            Throws(() => f.Process(s)); True(File.Exists(s)); f.Remote.FailUpload = false; f.Resume(); Equal("Complete", f.Status());
        });
        Test("changed source blocks destructive cleanup", () =>
        {
            using var f = Fixture(); f.P.AfterSuccess = SourceAction.Delete; var s = f.Source("a", "old"); var job = f.Queue(s);
            f.State.Stage(job.Id, "Transferred", "/out/a", Paths.Hash(s)); f.Remote.Add("/out/a", "old");
            File.WriteAllText(s, "newer"); Throws(f.Resume); Equal("newer", File.ReadAllText(s));
        });
        Test("missing destination blocks cleanup", () =>
        {
            using var f = Fixture(); f.P.AfterSuccess = SourceAction.Delete; var s = f.Source("a", "old"); var job = f.Queue(s);
            f.State.Stage(job.Id, "Transferred", "/out/a", Paths.Hash(s)); Throws(f.Resume); True(File.Exists(s));
        });
        Test("changed source supersedes pending job", () =>
        {
            using var f = Fixture(); var s = f.Source("a", "old"); f.Queue(s); File.WriteAllText(s, "new value"); f.Resume(); Equal("Superseded", f.Status()); Equal(0, f.Remote.Uploads);
        });
        Test("repeated discovery is idempotent and state survives reopen", () =>
        {
            using var f = Fixture(); var s = f.Source("a", "data"); f.Queue(s); f.Queue(s); Equal(1, f.State.Due(f.P.Id).Count);
            using var reopened = new StateStore(f.Store.DirectoryPath); Equal(1, reopened.Due(f.P.Id).Count);
        });
        Test("filters, flag and temporary exclusions", () =>
        {
            var p = new Profile { Include = "*.csv;*.xml", Exclude = "secret*" };
            True(p.Matches("sub/a.CSV")); True(!p.Matches("secret.csv")); True(!p.Matches("a.txt"));
            p.Include = "*"; p.Readiness = Readiness.Flag; True(!p.Matches("a.ready")); True(!p.Matches("a.ftp-uploader-part"));
        });
        Test("remote traversal and alternate data streams rejected", () =>
        {
            Throws(() => Paths.Local(root, "../escape")); Throws(() => Paths.Local(root, "a:stream")); Throws(() => Paths.Local(root, "a./file"));
            Throws(() => Paths.ValidateRemote("/in/../out"));
        });
        Test("configuration blocks overlap and internal archive", () =>
        {
            using var f = Fixture(); var c = f.Configuration(); c.Profiles.Add(new Profile { LocalFolder = Path.Combine(f.P.LocalFolder, "sub"), ConnectionId = c.Connections[0].Id });
            Throws(c.Validate); c.Profiles.RemoveAt(1); f.P.AfterSuccess = SourceAction.Archive; f.P.ArchiveFolder = Path.Combine(f.P.LocalFolder, "archive"); Throws(c.Validate);
        });
        Test("credentials encrypted and redacted", () =>
        {
            var c = new Connection(); c.SetPassword("test-secret"); True(!c.ProtectedPassword.Contains("test-secret")); Equal("test-secret", c.Password());
            True(!TransferEngine.SafeError(new IOException("password test-secret failed"), c).Contains("test-secret"));
        });
        Test("single engine and configuration lock", () =>
        {
            using var f = Fixture(); using var lease = new EngineLease(f.Store.DirectoryPath);
            True(EngineLease.IsRunning(f.Store.DirectoryPath)); Throws(() => f.Store.Save(f.Configuration()));
        });
        Test("unfinished work protects its configuration", () =>
        {
            using var f = Fixture(); var config = f.Configuration(); f.Store.Save(config); f.Queue(f.Source("a", "data"));
            f.P.RemoteFolder = "/changed"; Throws(() => f.Store.Save(config)); f.State.Abandon(f.P.Id); f.Store.Save(config);
        });
        Test("unfinished work allows credential repair and disabling", () =>
        {
            using var f = Fixture(); var config = f.Configuration(); f.Store.Save(config); f.Queue(f.Source("a", "data"));
            config.Connections[0].SetPassword("repaired"); f.P.Enabled = false; f.Store.Save(config);
            True(!f.Store.Load().Profiles[0].Enabled);
        });
        await AsyncTest("first SSH key requires acceptance; rejection leaves connection unchanged", async () =>
        {
            var c = new Connection(); var prompts = 0;
            True(!await HostKeyTrust.EnsureAsync(c, (oldKey, key) => { Equal("", oldKey); Equal("new-key", key); prompts++; return false; }, _ => "new-key"));
            Equal("", c.SshHostKey); Equal(1, prompts);
            True(await HostKeyTrust.EnsureAsync(c, (_, _) => true, _ => "new-key")); Equal("new-key", c.SshHostKey);
        });
        await AsyncTest("matching SSH key is reused without prompting", async () =>
        {
            var c = new Connection { SshHostKey = "other-key; known-key" };
            True(await HostKeyTrust.EnsureAsync(c, (_, _) => throw new Exception("Unexpected trust prompt"), _ => "known-key"));
        });
        await AsyncTest("changed SSH key requires explicit replacement", async () =>
        {
            var c = new Connection { SshHostKey = "old-key" };
            True(!await HostKeyTrust.EnsureAsync(c, (oldKey, key) => { Equal("old-key", oldKey); Equal("new-key", key); return false; }, _ => "new-key"));
            Equal("old-key", c.SshHostKey);
            True(await HostKeyTrust.EnsureAsync(c, (_, _) => true, _ => "new-key")); Equal("new-key", c.SshHostKey);
        });
        await AsyncTest("FTP does not scan an SSH key", async () =>
        {
            var c = new Connection { Protocol = TransferProtocol.Ftp };
            True(await HostKeyTrust.EnsureAsync(c, (_, _) => throw new Exception("Unexpected prompt"), _ => throw new Exception("Unexpected scan")));
        });
        await AsyncTest("empty or disabled profiles explain why the engine cannot start", async () =>
        {
            using var f = Fixture();
            foreach (var config in new[] { new Configuration(), f.Configuration() })
            {
                foreach (var p in config.Profiles) p.Enabled = false;
                f.Store.Save(config);
                try { await new TransferEngine(f.Store, f.Log).RunAsync(CancellationToken.None); throw new Exception("Expected startup rejection"); }
                catch (InvalidOperationException error) { True(error.Message.Contains("no enabled location profiles")); }
            }
            var activity = string.Join("", Directory.GetFiles(Path.Combine(f.Store.DirectoryPath, "logs")).Select(File.ReadAllText));
            True(activity.Contains("Engine not started")); True(!activity.Contains("Engine started.")); True(!activity.Contains("Engine stopped."));
        });
        Test("remote folder creation stays within the selected parent", () =>
        {
            Equal("/parent/new folder [1]", Paths.RemoteChild("/parent", "new folder [1]"));
            Equal("/new", Paths.RemoteChild("/", "new"));
            foreach (var invalid in new[] { "", " ", ".", "..", "../other", "/absolute", "a/b", "a\\b", "a\nb" })
                Throws(() => Paths.RemoteChild("/parent", invalid));
        });
        Test("missing service disables both service buttons", () =>
        {
            Equal(new RunControlState(true, false, false, false), RunControlState.From(false, false, null, false));
        });
        Test("standalone running enables only standalone stop", () =>
        {
            Equal(new RunControlState(false, true, false, false), RunControlState.From(true, true, System.ServiceProcess.ServiceControllerStatus.Stopped, false));
        });
        Test("external engine cannot be started or stopped by standalone buttons", () =>
        {
            Equal(new RunControlState(false, false, false, false), RunControlState.From(false, true, null, false));
        });
        Test("stopped and running services enable the applicable action", () =>
        {
            Equal(new RunControlState(true, false, true, false), RunControlState.From(false, false, System.ServiceProcess.ServiceControllerStatus.Stopped, false));
            Equal(new RunControlState(false, false, false, true), RunControlState.From(false, true, System.ServiceProcess.ServiceControllerStatus.Running, true));
            Equal(new RunControlState(false, false, false, false), RunControlState.From(false, true, System.ServiceProcess.ServiceControllerStatus.Running, false));
        });
        Test("transitional service states disable run controls", () =>
        {
            foreach (var state in new[] { System.ServiceProcess.ServiceControllerStatus.StartPending, System.ServiceProcess.ServiceControllerStatus.StopPending,
                System.ServiceProcess.ServiceControllerStatus.ContinuePending, System.ServiceProcess.ServiceControllerStatus.PausePending })
                Equal(new RunControlState(false, false, false, false), RunControlState.From(false, false, state, true));
        });
        Test("pending UI operations prevent repeated start or stop requests", () =>
        {
            var stopped = System.ServiceProcess.ServiceControllerStatus.Stopped;
            Equal(new RunControlState(false, false, false, false), RunControlState.From(false, false, stopped, false, startingStandalone: true));
            Equal(new RunControlState(false, false, false, false), RunControlState.From(true, true, stopped, false, stoppingStandalone: true));
            Equal(new RunControlState(false, false, false, false), RunControlState.From(false, false, stopped, false, serviceBusy: true));
        });
        Test("clearing upload records allows the same source revision to upload again", () =>
        {
            using var f = Fixture(); f.P.Collision = Collision.Overwrite; var source = f.Source("replay.txt", "same file");
            f.Process(source); Equal(1, f.Remote.Uploads);
            True(!f.State.Discover(f.P.Id, source, "replay.txt", TransferEngine.LocalSignature(source)));
            Equal(1, f.State.ClearUploadProfile(f.P));
            f.Process(source); Equal(2, f.Remote.Uploads); True(File.Exists(source)); Equal("same file", f.Remote.Text("/out/replay.txt"));
        });
        Test("clearing upload records preserves other profiles and configuration", () =>
        {
            using var f = Fixture(); var source = f.Source("a", "data"); f.Store.Save(f.Configuration()); f.Process(source);
            f.State.Discover("other-profile", source, "a", TransferEngine.LocalSignature(source));
            Equal(1, f.State.ClearUploadProfile(f.P)); Equal(1, f.State.Due("other-profile").Count);
            Equal(f.P.Id, f.Store.Load().Profiles.Single().Id); True(File.Exists(source)); True(f.Remote.Exists("/out/a"));
        });
        Test("clearing records is blocked for a running engine or a download profile", () =>
        {
            using var f = Fixture(); var source = f.Source("a", "data"); f.Queue(source);
            using (var lease = new EngineLease(f.Store.DirectoryPath)) Throws(() => f.State.ClearUploadProfile(f.P));
            Equal(1, f.State.Due(f.P.Id).Count); f.P.Direction = Direction.Download;
            Throws(() => f.State.ClearUploadProfile(f.P)); Equal(1, f.State.Due(f.P.Id).Count);
        });
        Test("clearing a profile removes pending retries and cleanup records too", () =>
        {
            using var f = Fixture(); var first = f.Queue(f.Source("a", "first")); f.State.Fail(first, 60, "retry");
            var second = f.Queue(f.Source("b", "second")); f.State.Stage(second.Id, "Cleaning", "/out/b", "hash", "/archive/b");
            Equal(2, f.State.ClearUploadProfile(f.P)); Equal(0, f.State.UnfinishedProfiles().Count); Equal(0, f.State.ClearUploadProfile(f.P));
        });
        Test("already-uploaded detection requires a completed matching profile and revision", () =>
        {
            using var f = Fixture(); var source = f.Source("a", "data"); var job = f.Queue(source);
            True(!f.State.IsComplete(f.P.Id, source, job.Signature));
            f.State.Stage(job.Id, "Skipped"); True(!f.State.IsComplete(f.P.Id, source, job.Signature));
            f.State.Stage(job.Id, "Complete"); True(f.State.IsComplete(f.P.Id, source, job.Signature));
            True(!f.State.IsComplete("another-profile", source, job.Signature)); True(!f.State.IsComplete(f.P.Id, source, "another-revision"));
        });
        await AsyncTest("unchanged uploaded files are logged once across repeated scans and again after restart", async () =>
        {
            using var f = Fixture(); f.P.StableSeconds = 1; f.P.PollSeconds = 2;
            var source = f.Source("already.txt", "uploaded data"); f.Process(source); f.Store.Save(f.Configuration());
            var messages = new System.Collections.Concurrent.ConcurrentQueue<string>(); f.Log.Written += messages.Enqueue;
            async Task ScanFor(double seconds)
            {
                using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
                try { await new TransferEngine(f.Store, f.Log, _ => f.Remote).RunAsync(cancel.Token); }
                catch (OperationCanceledException) { }
            }
            await ScanFor(5.5);
            Equal(1, messages.Count(m => m.Contains("Already uploaded; unchanged file skipped:"))); Equal(1, f.Remote.Uploads);
            await ScanFor(2.5);
            Equal(2, messages.Count(m => m.Contains("Already uploaded; unchanged file skipped:"))); Equal(1, f.Remote.Uploads);
            File.WriteAllText(source, "changed data"); await ScanFor(2.5);
            Equal(2, messages.Count(m => m.Contains("Already uploaded; unchanged file skipped:")));
        });
        Test("activity log JSON is parsed into grid columns", () =>
        {
            var entry = ActivityLogEntry.Parse("{\"time\":\"2026-11-30T12:30:00+11:00\",\"level\":\"Information\",\"profile\":\"Upload A\",\"message\":\"Already uploaded; unchanged file skipped: C:\\\\in\\\\a.txt\"}");
            Equal(TimeSpan.FromHours(11), entry.Time!.Value.Offset); Equal("Information", entry.Level); Equal("Upload A", entry.Profile);
            True(entry.Message.StartsWith("Already uploaded;"));
        });
        Test("activity grid tolerates incomplete and malformed log lines", () =>
        {
            Equal("Warning", ActivityLogEntry.Parse("{\"level\":\"Warning\",\"message\":\"Event log unavailable\"}").Level);
            Equal("", ActivityLogEntry.Parse("{\"message\":\"startup\"}").Profile);
            True(ActivityLogEntry.Parse("{\"time\":\"not a date\",\"message\":\"startup\"}").Time == null);
            foreach (var bad in new[] { "{incomplete", "[]", "null" }) Equal("Warning", ActivityLogEntry.Parse(bad).Level);
        });
        Test("corrected product name preserves existing configuration directory", () =>
        {
            var common = Path.Combine(root, "identity-config");
            Equal(Path.Combine(common, "ftp-uploader"), ProductIdentity.DataDirectoryFor(common));
            var old = Path.Combine(common, "FolderRelay"); Directory.CreateDirectory(old);
            File.WriteAllText(Path.Combine(old, "configuration.json"), "{}");
            Equal(old, ProductIdentity.DataDirectoryFor(common));
            Equal("FTP Uploader", ProductIdentity.DisplayName);
            Equal("ftp-uploader", ProductIdentity.ServiceName);
        });
        Test("corrected product name preserves history without an existing config file", () =>
        {
            var common = Path.Combine(root, "identity-history"); var old = Path.Combine(common, "FolderRelay"); Directory.CreateDirectory(old);
            File.WriteAllText(Path.Combine(old, "state.db"), "history"); Equal(old, ProductIdentity.DataDirectoryFor(common));
            var p = new Profile(); True(!p.Matches("old.folderrelay-part")); True(!p.Matches("new.ftp-uploader-part"));
        });
        Test("binary 101 MB transfer", () =>
        {
            using var f = Fixture(); var bytes = new byte[101 * 1024 * 1024]; RandomNumberGenerator.Fill(bytes); var s = f.Source("large.bin", ""); File.WriteAllBytes(s, bytes);
            f.Process(s); Equal(Convert.ToHexString(SHA256.HashData(bytes)), f.Remote.Hash("/out/large.bin")!);
        });
        await AsyncTest("continuous discovery waits for stability and handles new files", async () =>
        {
            using var f = Fixture(); f.P.StableSeconds = 1; f.P.PollSeconds = 2; f.P.AfterSuccess = SourceAction.Delete;
            f.Store.Save(f.Configuration()); var first = f.Source("first", "one");
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var task = new TransferEngine(f.Store, f.Log, _ => f.Remote).RunAsync(cancel.Token);
            await Task.Delay(300); True(File.Exists(first));
            while (File.Exists(first) && !cancel.IsCancellationRequested) await Task.Delay(100);
            True(!File.Exists(first)); var second = f.Source("second", "two");
            while (File.Exists(second) && !cancel.IsCancellationRequested) await Task.Delay(100);
            True(!File.Exists(second)); cancel.Cancel(); try { await task; } catch (OperationCanceledException) { }
        });
        Console.WriteLine($"PASS: {passed} tests");
        // Test directory is deliberately retained for inspecting failed or completed test evidence.
        Console.WriteLine("Test evidence: " + root);
    }
    Fixture Fixture() => new(Path.Combine(root, Guid.NewGuid().ToString("N")));
    void Test(string name, Action body) { body(); passed++; Console.WriteLine("PASS " + name); }
    async Task AsyncTest(string name, Func<Task> body) { await body(); passed++; Console.WriteLine("PASS " + name); }
    static void True(bool value) { if (!value) throw new Exception("Assertion failed."); }
    static void Equal<T>(T expected, T actual) { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"Expected {expected}, got {actual}."); }
    static void Throws(Action body) { try { body(); } catch { return; } throw new Exception("Expected an exception."); }
}

sealed class Fixture : IDisposable
{
    public ConfigStore Store { get; }
    public StateStore State { get; }
    public ActivityLog Log { get; }
    public FakeRemote Remote { get; } = new();
    public Profile P { get; }
    public string LastId = "";
    readonly Connection connection = new() { Protocol = TransferProtocol.Ftp, Host = "localhost", Username = "test" };
    public Fixture(string root)
    {
        Store = new(Path.Combine(root, "data")); State = new(Store.DirectoryPath); Log = new(Store.DirectoryPath);
        P = new() { LocalFolder = Path.Combine(root, "local"), RemoteFolder = "/out", ArchiveFolder = Path.Combine(root, "archive"), ConnectionId = connection.Id };
        Directory.CreateDirectory(P.LocalFolder);
    }
    public Configuration Configuration() => new() { Connections = [connection], Profiles = [P] };
    public string Source(string relative, string text)
    {
        var path = Path.Combine(P.LocalFolder, relative); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); return path;
    }
    public Job Queue(string source, string? relative = null)
    {
        var sig = P.Direction == Direction.Upload ? TransferEngine.LocalSignature(source) : Remote.Stat(source).Signature;
        State.Discover(P.Id, source, relative ?? Path.GetRelativePath(P.LocalFolder, source), sig);
        var job = State.Due(P.Id).Last(); LastId = job.Id; return job;
    }
    public void Process(string source, string? relative = null) { var job = Queue(source, relative); new TransferEngine(Store, Log).Process(P, job, Remote, State, CancellationToken.None); }
    public void Resume() { var job = State.Due(P.Id).Single(x => x.Id == LastId); new TransferEngine(Store, Log).Process(P, job, Remote, State, CancellationToken.None); }
    public string Status()
    {
        using var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Combine(Store.DirectoryPath, "state.db")); db.Open();
        using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT status FROM jobs WHERE id=$id"; cmd.Parameters.AddWithValue("$id", LastId); return (string)cmd.ExecuteScalar()!;
    }
    public void Dispose() => State.Dispose();
}

sealed class FakeRemote : IRemote
{
    public Dictionary<string, (byte[] Bytes, DateTime Modified)> Files { get; } = new();
    public int Uploads;
    public bool SupportsHash = true, FailUpload;
    public void Add(string path, string text, DateTime? modified = null) => Files[path] = (System.Text.Encoding.UTF8.GetBytes(text), modified ?? DateTime.UtcNow);
    public string Text(string path) => System.Text.Encoding.UTF8.GetString(Files[path].Bytes);
    public IEnumerable<RemoteEntry> List(string folder, bool recursive) => Files.Where(kv => Paths.RemoteWithin(kv.Key, folder) &&
        (recursive || !kv.Key[(folder.TrimEnd('/').Length + 1)..].Contains('/'))).Select(kv => new RemoteEntry(kv.Key, kv.Value.Bytes.Length, kv.Value.Modified)).ToArray();
    public RemoteEntry Stat(string path) => new(path, Files[path].Bytes.Length, Files[path].Modified);
    public bool Exists(string path) => Files.ContainsKey(path);
    public string? Hash(string path) => SupportsHash ? Convert.ToHexString(SHA256.HashData(Files[path].Bytes)) : null;
    public void Upload(string local, string remote) { if (FailUpload) throw new IOException("Simulated outage"); Uploads++; Files[remote] = (File.ReadAllBytes(local), DateTime.UtcNow); }
    public void Download(string remote, string local) => File.WriteAllBytes(local, Files[remote].Bytes);
    public void Move(string source, string destination, bool overwrite = false) { if (!overwrite && Exists(destination)) throw new IOException("Destination exists"); Files[destination] = Files[source]; Files.Remove(source); }
    public void Delete(string path) => Files.Remove(path);
    public void EnsureDirectory(string folder) { }
    public void Dispose() { }
}
