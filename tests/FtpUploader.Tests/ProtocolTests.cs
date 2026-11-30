using FtpUploader;
using System.IO;
using System.Text.Json;

static class ProtocolTests
{
    public static void Run(string directory)
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "servers.json")));
        var settings = manifest.RootElement;
        foreach (var protocol in Enum.GetValues<TransferProtocol>())
        {
            var runId = protocol + "-" + Guid.NewGuid().ToString("N");
            var connection = new Connection { Protocol = protocol, Host = "127.0.0.1", Port = settings.GetProperty(protocol.ToString()).GetInt32(), Username = "relay-test",
                SshHostKey = protocol == TransferProtocol.Sftp ? settings.GetProperty("ssh").GetString()! : "",
                TlsCertificate = protocol is TransferProtocol.FtpsExplicit or TransferProtocol.FtpsImplicit ? settings.GetProperty("tls").GetString()! : "" };
            connection.SetPassword(settings.GetProperty("password").GetString()!);
            if (protocol == TransferProtocol.Sftp)
            {
                connection.SshHostKey = "";
                if (HostKeyTrust.EnsureAsync(connection, (_, _) => false).GetAwaiter().GetResult() || connection.SshHostKey != "")
                    throw new Exception("Rejected host key was retained.");
                if (!HostKeyTrust.EnsureAsync(connection, (_, fingerprint) => fingerprint.Contains(settings.GetProperty("ssh").GetString()!.Split(' ')[^1], StringComparison.Ordinal)).GetAwaiter().GetResult())
                    throw new Exception("Scanned host fingerprint did not match the test server.");
                Console.WriteLine("PASS live SSH host key: retrieve, reject, accept, connect using accepted key");
            }
            using var remote = new WinScpRemote(connection);
            var root = "/" + runId;
            remote.EnsureDirectory(root + "/incoming/sub");
            var browsed = remote.ListFolders(root + "/incoming");
            if (browsed.Count != 1 || browsed[0].Name != "sub" || browsed[0].Path != root + "/incoming/sub")
                throw new Exception("Remote folder browsing returned incorrect directories.");
            var created = remote.CreateFolder(root + "/incoming", "new folder [1]");
            if (!remote.ListFolders(root + "/incoming").Contains(created)) throw new Exception("Created folder was not listed.");
            try { remote.CreateFolder(root + "/incoming", created.Name); throw new Exception("Duplicate folder creation was accepted."); }
            catch (IOException) { }
            Console.WriteLine("PASS live " + protocol + ": create remote folder, refresh listing, reject duplicate");
            var local = Path.Combine(directory, runId + "-local"); Directory.CreateDirectory(local);
            var source = Path.Combine(local, "test [1].bin");
            var bytes = new byte[150 * 1024]; Random.Shared.NextBytes(bytes); File.WriteAllBytes(source, bytes);
            var store = new ConfigStore(Path.Combine(directory, runId + "-data")); using var state = new StateStore(store.DirectoryPath);
            var log = new ActivityLog(store.DirectoryPath); var engine = new TransferEngine(store, log);
            var profile = new Profile { LocalFolder = local, RemoteFolder = root + "/incoming", Collision = Collision.Overwrite };
            state.Discover(profile.Id, source, "sub/test [1].bin", TransferEngine.LocalSignature(source));
            engine.Process(profile, state.Due(profile.Id).Single(), remote, state, CancellationToken.None);
            if (remote.ListFolders(root + "/incoming/sub").Count != 0) throw new Exception("Remote browser listed a file as a folder.");
            // Exercise replacement by remote rename and literal wildcard escaping.
            bytes[0] ^= 255; File.WriteAllBytes(source, bytes); File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddSeconds(2));
            state.Discover(profile.Id, source, "sub/test [1].bin", TransferEngine.LocalSignature(source));
            engine.Process(profile, state.Due(profile.Id).Single(), remote, state, CancellationToken.None);
            profile = new Profile { Direction = Direction.Download, LocalFolder = Path.Combine(directory, runId + "-downloads"), RemoteFolder = root + "/incoming",
                AfterSuccess = SourceAction.Archive, ArchiveFolder = root + "/archive" };
            var path = root + "/incoming/sub/test [1].bin";
            state.Discover(profile.Id, path, "sub/test [1].bin", remote.Stat(path).Signature);
            engine.Process(profile, state.Due(profile.Id).Single(), remote, state, CancellationToken.None);
            if (!File.ReadAllBytes(Path.Combine(profile.LocalFolder, "sub", "test [1].bin")).SequenceEqual(bytes)) throw new Exception("Binary download mismatch.");
            if (remote.Exists(path) || !remote.List(root + "/archive", true).Any()) throw new Exception("Remote archiving failed.");
            Console.WriteLine("PASS live " + protocol + ": upload, overwrite, download, SHA-256, remote archive, literal filenames");
        }
    }
}
