using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace FtpUploader;

public sealed class TransferEngine(ConfigStore store, ActivityLog log, Func<Connection, IRemote>? remoteFactory = null)
{
    readonly Func<Connection, IRemote> connect = remoteFactory ?? (c => new WinScpRemote(c));
    public async Task RunAsync(CancellationToken token)
    {
        var config = store.Load(); store.Validate(config);
        var profiles = config.Profiles.Where(p => p.Enabled).ToArray();
        if (profiles.Length == 0)
        {
            const string reason = "Engine not started: no enabled location profiles. Add or enable a location profile, save configuration, then start again.";
            log.Write("Warning", reason);
            throw new InvalidOperationException(reason);
        }
        log.Write("Information", "Engine started.");
        try
        {
            await Task.WhenAll(profiles.Select(p => Task.Run(
                () => RunProfile(p, config.Connections.Single(c => c.Id == p.ConnectionId), token), token)));
        }
        finally { log.Write("Information", "Engine stopped."); }
    }

    async Task RunProfile(Profile p, Connection connection, CancellationToken token)
    {
        using var state = new StateStore(store.DirectoryPath);
        using var wake = new SemaphoreSlim(0, 1);
        var seen = new Dictionary<string, (string Signature, DateTime Since)>(StringComparer.Ordinal);
        var reportedUploads = new HashSet<(string Source, string Signature)>();
        FileSystemWatcher? watcher = null;
        var failures = 0;
        log.Write("Information", $"Profile started: {p.Direction}, local {p.LocalFolder}, remote {p.RemoteFolder}", p.Name);
        void Signal(object? sender, FileSystemEventArgs e) { try { if (wake.CurrentCount == 0) wake.Release(); } catch (SemaphoreFullException) { } }
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (p.Direction == Direction.Upload && watcher == null && Directory.Exists(p.LocalFolder))
                    {
                        watcher = new FileSystemWatcher(p.LocalFolder)
                        {
                            IncludeSubdirectories = p.Subfolders,
                            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                            InternalBufferSize = 32768
                        };
                        watcher.Created += Signal; watcher.Changed += Signal; watcher.Renamed += Signal;
                        watcher.Error += (_, _) => Signal(null, new FileSystemEventArgs(WatcherChangeTypes.All, p.LocalFolder, ""));
                        watcher.EnableRaisingEvents = true;
                    }
                    using var remote = connect(connection);
                    Discover(p, remote, state, seen, reportedUploads, token);
                    foreach (var job in state.Due(p.Id))
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            Process(p, job, remote, state, token);
                            if (job.Attempts >= p.FailureThreshold) log.Write("Information", $"Recovered transfer: {job.Source}", p.Name, true);
                        }
                        catch (Exception e) when (e is not OperationCanceledException)
                        {
                            var count = state.Fail(job, p.RetrySeconds, SafeError(e, connection));
                            log.Write("Error", $"Attempt {count}: {job.Source}: {SafeError(e, connection)}", p.Name, count == p.FailureThreshold);
                        }
                    }
                    if (failures >= p.FailureThreshold) log.Write("Information", "Profile connection and scanning recovered.", p.Name, true);
                    failures = 0;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception e)
                {
                    failures++;
                    log.Write("Error", $"Profile scan failed ({failures}): {SafeError(e, connection)}", p.Name, failures == p.FailureThreshold);
                    watcher?.Dispose(); watcher = null;
                }
                var seconds = failures == 0 ? Math.Min(p.PollSeconds, p.StableSeconds) : Math.Min(3600, p.RetrySeconds * Math.Pow(2, Math.Min(failures - 1, 12)));
                try { await wake.WaitAsync(TimeSpan.FromSeconds(seconds), token); }
                catch (OperationCanceledException) { break; }
            }
        }
        finally { watcher?.Dispose(); log.Write("Information", "Profile stopped.", p.Name); }
    }

    public static string LocalSignature(string path)
    {
        var f = new FileInfo(path); return $"{f.Length}:{f.LastWriteTimeUtc.Ticks}";
    }
    static string Metadata(string signature) => signature.Split('#')[0];

    void Discover(Profile p, IRemote remote, StateStore state, Dictionary<string, (string Signature, DateTime Since)> seen,
        HashSet<(string Source, string Signature)> reportedUploads, CancellationToken token)
    {
        IEnumerable<RemoteEntry> candidates;
        if (p.Direction == Direction.Upload)
        {
            if (!Directory.Exists(p.LocalFolder)) throw new DirectoryNotFoundException(p.LocalFolder);
            candidates = Directory.EnumerateFiles(p.LocalFolder, "*", new EnumerationOptions
            {
                RecurseSubdirectories = p.Subfolders, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint
            }).Select(path => { var f = new FileInfo(path); return new RemoteEntry(path, f.Length, f.LastWriteTimeUtc); });
        }
        else candidates = remote.List(p.RemoteFolder, p.Subfolders);
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in candidates)
        {
            token.ThrowIfCancellationRequested();
            var relative = p.Direction == Direction.Upload ? Path.GetRelativePath(p.LocalFolder, file.Path) : file.Path[(p.RemoteFolder.TrimEnd('/').Length + 1)..];
            if (!p.Matches(relative)) continue;
            present.Add(file.Path);
            if (!seen.TryGetValue(file.Path, out var previous) || previous.Signature != file.Signature)
            { seen[file.Path] = (file.Signature, DateTime.UtcNow); continue; }
            if ((DateTime.UtcNow - previous.Since).TotalSeconds < p.StableSeconds) continue;
            if (p.Readiness == Readiness.Flag && !(p.Direction == Direction.Upload ? File.Exists(file.Path + p.FlagSuffix) : remote.Exists(file.Path + p.FlagSuffix))) continue;
            if (p.Readiness == Readiness.Exclusive)
            {
                try { using var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.None); }
                catch (IOException) { continue; }
            }
            var signature = file.Signature;
            if (p.Direction == Direction.Download)
            {
                var hash = remote.Hash(file.Path);
                if (hash == null && p.StrictRemoteHash)
                {
                    var probe = Path.Combine(store.DirectoryPath, "staging", Guid.NewGuid().ToString("N") + ".probe");
                    Directory.CreateDirectory(Path.GetDirectoryName(probe)!);
                    try { remote.Download(file.Path, probe); hash = Paths.Hash(probe); }
                    finally { File.Delete(probe); }
                    if (remote.Stat(file.Path).Signature != file.Signature) continue;
                }
                if (hash != null) signature += "#" + hash;
            }
            if (state.Discover(p.Id, file.Path, relative, signature)) log.Write("Information", $"Queued: {file.Path}", p.Name);
            else if (p.Direction == Direction.Upload && !reportedUploads.Contains((file.Path, signature))
                && state.IsComplete(p.Id, file.Path, signature))
            {
                log.Write("Information", $"Already uploaded; unchanged file skipped: {file.Path}", p.Name);
                reportedUploads.Add((file.Path, signature));
            }
        }
        foreach (var absent in seen.Keys.Where(k => !present.Contains(k)).ToArray()) seen.Remove(absent);
    }

    public void Process(Profile p, Job job, IRemote remote, StateStore state, CancellationToken token)
    {
        var staging = Path.Combine(store.DirectoryPath, "staging", job.Id + ".ftp-uploader-part");
        Directory.CreateDirectory(Path.GetDirectoryName(staging)!);
        var download = p.Direction == Direction.Download;
        bool Exists(string path) => download ? File.Exists(path) : remote.Exists(path);
        string DestinationHash(string path)
        {
            if (download) return Paths.Hash(path);
            var hash = remote.Hash(path);
            if (hash != null) return hash;
            var verify = staging + ".verify";
            try { remote.Download(path, verify); return Paths.Hash(verify); }
            finally { File.Delete(verify); }
        }
        var status = job.Status;
        var hashValue = job.Hash;
        var destination = job.Destination;
        // Reconcile a crash after rename but before committing transfer success.
        if (status == "Transferring" && hashValue.Length > 0 && Exists(destination) && DestinationHash(destination) == hashValue)
        {
            state.Stage(job.Id, "Transferred"); status = "Transferred";
            log.Write("Information", $"Recovered completed transfer: {job.Source}", p.Name);
        }
        if (status is "Pending" or "Transferring")
        {
            token.ThrowIfCancellationRequested();
            if (p.Readiness == Readiness.Flag && !(download ? remote.Exists(job.Source + p.FlagSuffix) : File.Exists(job.Source + p.FlagSuffix)))
                throw new IOException("Source flag file is absent; waiting for producer readiness.");
            var signature = download ? remote.Stat(job.Source).Signature : LocalSignature(job.Source);
            if (signature != Metadata(job.Signature))
            { state.Stage(job.Id, "Superseded"); log.Write("Information", $"Source changed; waiting for rediscovery: {job.Source}", p.Name); return; }
            if (download)
            {
                var discoveredHash = job.Signature.Contains('#') ? job.Signature.Split('#')[1] : null;
                if (discoveredHash != null && state.HasHash(p.Id, job.Source, discoveredHash))
                {
                    state.Stage(job.Id, "Complete", hash: discoveredHash); File.Delete(staging);
                    log.Write("Information", $"Known remote content skipped without downloading: {job.Source}", p.Name); return;
                }
                remote.Download(job.Source, staging);
                if (remote.Stat(job.Source).Signature != signature) throw new IOException("Remote source changed during download.");
            }
            else
            {
                using var source = new FileStream(job.Source, FileMode.Open, FileAccess.Read, p.Readiness == Readiness.Exclusive ? FileShare.None : FileShare.Read);
                using var target = new FileStream(staging, FileMode.Create, FileAccess.Write, FileShare.None);
                source.CopyTo(target); target.Flush(true);
            }
            hashValue = Paths.Hash(staging);
            if (job.Signature.Contains('#') && job.Signature.Split('#')[1] != hashValue) throw new IOException("Remote content changed after discovery.");
            if (download && state.HasHash(p.Id, job.Source, hashValue))
            {
                state.Stage(job.Id, "Complete", hash: hashValue); File.Delete(staging);
                log.Write("Information", $"Unchanged content skipped: {job.Source}", p.Name); return;
            }
            if (destination.Length == 0)
            {
                var relative = p.PreserveStructure ? job.Relative : Path.GetFileName(job.Relative.Replace('/', Path.DirectorySeparatorChar));
                destination = download ? Paths.Local(p.LocalFolder, relative) : Paths.Remote(p.RemoteFolder, relative);
                if (Exists(destination))
                {
                    switch (p.Collision)
                    {
                        case Collision.Skip:
                            state.Stage(job.Id, "Skipped", destination); File.Delete(staging);
                            log.Write("Information", $"Existing destination skipped; source retained: {destination}", p.Name); return;
                        case Collision.Error: throw new IOException($"Destination already exists: {destination}");
                        case Collision.Rename: destination = UniqueName(destination, job.Id); break;
                    }
                }
            }
            state.Stage(job.Id, "Transferring", destination, hashValue);
            if (download)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                var temporary = destination + "." + job.Id + ".ftp-uploader-part";
                File.Copy(staging, temporary, true);
                if (Paths.Hash(temporary) != hashValue) throw new IOException("Local verification failed.");
                File.Move(temporary, destination, p.Collision == Collision.Overwrite);
            }
            else
            {
                remote.EnsureDirectory(destination[..destination.LastIndexOf('/')]);
                var temporary = destination + "." + job.Id + ".ftp-uploader-part";
                remote.Upload(staging, temporary);
                if (remote.Stat(temporary).Length != new FileInfo(staging).Length) throw new IOException("Uploaded size mismatch.");
                var remoteHash = remote.Hash(temporary);
                if (remoteHash != null && remoteHash != hashValue) throw new IOException("Uploaded checksum mismatch.");
                if (p.Collision != Collision.Overwrite && remote.Exists(destination)) throw new IOException("Destination appeared during transfer; refusing to replace it.");
                remote.Move(temporary, destination, p.Collision == Collision.Overwrite);
            }
            state.Stage(job.Id, "Transferred", destination, hashValue);
            log.Write("Information", $"Transferred {job.Source} to {destination}; SHA256 {hashValue}", p.Name);
        }
        token.ThrowIfCancellationRequested();
        if (p.AfterSuccess != SourceAction.Leave && (!Exists(destination) || DestinationHash(destination) != hashValue))
            throw new IOException("Destination no longer matches the transferred content; source cleanup blocked.");
        Cleanup(p, job with { Hash = hashValue, Destination = destination }, remote, state, staging);
    }

    void Cleanup(Profile p, Job job, IRemote remote, StateStore state, string staging)
    {
        if (p.AfterSuccess != SourceAction.Leave)
        {
            var local = p.Direction == Direction.Upload;
            var exists = local ? File.Exists(job.Source) : remote.Exists(job.Source);
            if (exists)
            {
                var signature = local ? LocalSignature(job.Source) : remote.Stat(job.Source).Signature;
                if (signature != Metadata(job.Signature)) throw new IOException("Source changed after transfer; cleanup blocked to protect the newer file.");
                var verify = staging + ".cleanup";
                string currentHash;
                if (local) currentHash = Paths.Hash(job.Source);
                else
                {
                    var serverHash = remote.Hash(job.Source);
                    if (serverHash != null) currentHash = serverHash;
                    else
                    {
                        try { remote.Download(job.Source, verify); currentHash = Paths.Hash(verify); }
                        finally { File.Delete(verify); }
                    }
                }
                if (currentHash != job.Hash) throw new IOException("Source content changed after transfer; cleanup blocked.");
                var archive = job.CleanupTarget;
                if (p.AfterSuccess == SourceAction.Archive && archive.Length == 0)
                {
                    var relative = job.Relative.Replace('\\', '/');
                    archive = UniqueName(local ? Paths.Local(p.ArchiveFolder, relative) : Paths.Remote(p.ArchiveFolder, relative), job.Id);
                }
                state.Stage(job.Id, "Cleaning", cleanup: archive);
                if (p.AfterSuccess == SourceAction.Delete)
                {
                    if (local) File.Delete(job.Source); else remote.Delete(job.Source);
                }
                else if (local)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
                    if (File.Exists(archive))
                    {
                        if (Paths.Hash(archive) != job.Hash) throw new IOException("Archive collision.");
                        File.Delete(job.Source);
                    }
                    else
                    {
                        // Copy first so archiving works across volumes and network shares.
                        var temporary = archive + ".ftp-uploader-part";
                        File.Copy(job.Source, temporary, true);
                        if (Paths.Hash(temporary) != job.Hash) throw new IOException("Archive verification failed.");
                        File.Move(temporary, archive); File.Delete(job.Source);
                    }
                }
                else
                {
                    remote.EnsureDirectory(archive[..archive.LastIndexOf('/')]);
                    if (remote.Exists(archive)) throw new IOException("Remote archive collision; source retained.");
                    remote.Move(job.Source, archive);
                }
                log.Write("Information", $"Source {p.AfterSuccess}: {job.Source}", p.Name);
            }
            if (p.Readiness == Readiness.Flag)
            {
                if (local) File.Delete(job.Source + p.FlagSuffix);
                else if (remote.Exists(job.Source + p.FlagSuffix)) remote.Delete(job.Source + p.FlagSuffix);
            }
        }
        state.Stage(job.Id, "Complete"); File.Delete(staging);
        log.Write("Information", $"Completed: {job.Source}", p.Name);
    }
    static string UniqueName(string path, string id)
    {
        var extension = Path.GetExtension(path);
        return path[..^extension.Length] + "." + id + extension;
    }
    public static string SafeError(Exception e, Connection c)
    {
        // Transport exceptions may contain credentials supplied by a server; never emit URLs or passwords.
        var message = e.Message;
        try { var password = c.Password(); if (password.Length > 0) message = message.Replace(password, "[redacted]", StringComparison.Ordinal); }
        catch (CryptographicException) { return "Credentials could not be decrypted. Configure them on this Windows machine."; }
        return message;
    }
}
