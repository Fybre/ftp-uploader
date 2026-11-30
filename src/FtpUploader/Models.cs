using System.IO;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FtpUploader;

public enum TransferProtocol { Sftp, Ftp, FtpsExplicit, FtpsImplicit }
public enum Direction { Upload, Download }
public enum SourceAction { Leave, Archive, Delete }
public enum Collision { Overwrite, Skip, Rename, Error }
public enum Readiness { Stable, Exclusive, Flag }

public sealed class Connection
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "New connection";
    public TransferProtocol Protocol { get; set; } = TransferProtocol.Sftp;
    public string Host { get; set; } = "";
    public int Port { get; set; } = 22;
    public string Username { get; set; } = "";
    public string ProtectedPassword { get; set; } = "";
    public string SshHostKey { get; set; } = "";
    public string TlsCertificate { get; set; } = "";
    public override string ToString() => Name;
    public string Password() => ProtectedPassword.Length == 0 ? "" : Encoding.UTF8.GetString(
        ProtectedData.Unprotect(Convert.FromBase64String(ProtectedPassword), null, DataProtectionScope.LocalMachine));
    public void SetPassword(string password) => ProtectedPassword = Convert.ToBase64String(
        ProtectedData.Protect(Encoding.UTF8.GetBytes(password), null, DataProtectionScope.LocalMachine));
}

public sealed class Profile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "New profile";
    public bool Enabled { get; set; } = true;
    public string ConnectionId { get; set; } = "";
    public Direction Direction { get; set; }
    public string LocalFolder { get; set; } = "";
    public string RemoteFolder { get; set; } = "/";
    public string Include { get; set; } = "*";
    public string Exclude { get; set; } = "";
    public bool Subfolders { get; set; }
    public bool PreserveStructure { get; set; } = true;
    public SourceAction AfterSuccess { get; set; }
    public string ArchiveFolder { get; set; } = "";
    public Collision Collision { get; set; } = Collision.Error;
    public Readiness Readiness { get; set; }
    public string FlagSuffix { get; set; } = ".ready";
    public int StableSeconds { get; set; } = 10;
    public int PollSeconds { get; set; } = 30;
    public int RetrySeconds { get; set; } = 15;
    public int FailureThreshold { get; set; } = 5;
    public bool StrictRemoteHash { get; set; }
    public override string ToString() => Name;
    public bool Matches(string relative)
    {
        var name = Path.GetFileName(relative.Replace('/', Path.DirectorySeparatorChar));
        bool Match(string patterns) => patterns.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, name, true));
        return !name.EndsWith(".ftp-uploader-part", StringComparison.OrdinalIgnoreCase)
            && !name.EndsWith(".folderrelay-part", StringComparison.OrdinalIgnoreCase)
            && !(Readiness == Readiness.Flag && name.EndsWith(FlagSuffix, StringComparison.OrdinalIgnoreCase))
            && Match(Include) && !Match(Exclude);
    }
}

public sealed class Configuration
{
    public List<Connection> Connections { get; set; } = [];
    public List<Profile> Profiles { get; set; } = [];
    public void Validate()
    {
        if (Connections.Select(c => c.Id).Distinct().Count() != Connections.Count ||
            Profiles.Select(p => p.Id).Distinct().Count() != Profiles.Count)
            throw new InvalidOperationException("Connection and profile identifiers must be unique.");
        foreach (var c in Connections)
        {
            if (string.IsNullOrWhiteSpace(c.Name) || string.IsNullOrWhiteSpace(c.Host) || string.IsNullOrWhiteSpace(c.Username)
                || c.Port is < 1 or > 65535) throw new InvalidOperationException($"Complete connection '{c.Name}' (host, username, port).");
            if (c.Protocol == TransferProtocol.Sftp && string.IsNullOrWhiteSpace(c.SshHostKey))
                throw new InvalidOperationException($"Connection '{c.Name}' requires a verified SSH host key fingerprint.");
        }
        foreach (var p in Profiles)
        {
            if (string.IsNullOrWhiteSpace(p.Name) || !Connections.Any(c => c.Id == p.ConnectionId))
                throw new InvalidOperationException($"Profile '{p.Name}' needs a name and connection.");
            if (!Path.IsPathFullyQualified(p.LocalFolder)) throw new InvalidOperationException($"'{p.Name}': use an absolute local or UNC folder.");
            Paths.ValidateRemote(p.RemoteFolder);
            if (p.PollSeconds < 2 || p.StableSeconds < 1 || p.RetrySeconds < 1 || p.FailureThreshold < 1)
                throw new InvalidOperationException($"'{p.Name}': polling must be at least 2 seconds; other intervals and threshold must be positive.");
            if (string.IsNullOrWhiteSpace(p.Include)) throw new InvalidOperationException($"'{p.Name}': specify an include pattern, such as *.");
            if (p.Readiness == Readiness.Flag && (string.IsNullOrWhiteSpace(p.FlagSuffix) || p.FlagSuffix.IndexOfAny(['/', '\\', '*', '?']) >= 0))
                throw new InvalidOperationException("Flag suffix must be a nonempty filename suffix without wildcards or separators.");
            if (p.Direction == Direction.Download && p.Readiness == Readiness.Exclusive)
                throw new InvalidOperationException("Exclusive access is only available for local upload sources.");
            if (p.AfterSuccess == SourceAction.Archive)
            {
                if (p.Direction == Direction.Upload)
                {
                    if (!Path.IsPathFullyQualified(p.ArchiveFolder) || Paths.Overlaps(p.LocalFolder, p.ArchiveFolder))
                        throw new InvalidOperationException($"'{p.Name}': archive must be outside the monitored folder.");
                }
                else
                {
                    Paths.ValidateRemote(p.ArchiveFolder);
                    if (Paths.RemoteWithin(p.ArchiveFolder, p.RemoteFolder) || Paths.RemoteWithin(p.RemoteFolder, p.ArchiveFolder))
                        throw new InvalidOperationException($"'{p.Name}': remote archive must be outside the source folder.");
                }
            }
        }
        var enabled = Profiles.Where(p => p.Enabled).ToArray();
        for (var i = 0; i < enabled.Length; i++)
        for (var j = i + 1; j < enabled.Length; j++)
            if (Paths.Overlaps(enabled[i].LocalFolder, enabled[j].LocalFolder))
                throw new InvalidOperationException($"Enabled profiles '{enabled[i].Name}' and '{enabled[j].Name}' overlap locally. Use separate folders to prevent duplicate processing or loops.");
    }
}

public static class Paths
{
    public static string RemoteChild(string parent, string name)
    {
        ValidateRemote(parent);
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Contains('/') || name.Contains('\\') || name.Any(char.IsControl))
            throw new ArgumentException("Enter one folder name without slashes, control characters, or dot segments.");
        return Remote(parent, name);
    }
    public static bool Overlaps(string a, string b) => Within(a, b) || Within(b, a);
    static bool Within(string a, string b) => (Path.GetFullPath(a).TrimEnd('\\', '/') + "\\")
        .StartsWith(Path.GetFullPath(b).TrimEnd('\\', '/') + "\\", StringComparison.OrdinalIgnoreCase);
    public static bool RemoteWithin(string a, string b) => (a.TrimEnd('/') + "/").StartsWith(b.TrimEnd('/') + "/", StringComparison.Ordinal);
    public static void ValidateRemote(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith('/') || path.Contains('\\') || path.Split('/').Any(s => s is "." or ".."))
            throw new InvalidOperationException("Remote folders must be absolute POSIX paths without dot segments.");
    }
    public static string Remote(string root, string relative) => root.TrimEnd('/') + "/" + relative.Replace('\\', '/');
    public static string Local(string root, string relative)
    {
        if (relative.Split(['/', '\\']).Any(s => s is ".." or "." || s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || s.EndsWith('.') || s.EndsWith(' ')) || Path.IsPathRooted(relative))
            throw new IOException("Unsafe remote filename.");
        var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!Within(path, root) || string.Equals(path, Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase)) throw new IOException("Path escapes destination.");
        for (var parent = Path.GetDirectoryName(path); parent != null && Within(parent, root); parent = Path.GetDirectoryName(parent))
            if (Directory.Exists(parent) && (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Destination contains a junction or symbolic link.");
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Destination is a symbolic link.");
        return path;
    }
    public static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}

public sealed class ConfigStore
{
    public ConfigStore(string directory)
    {
        DirectoryPath = Path.GetFullPath(directory);
        if (!Directory.Exists(DirectoryPath))
        {
            var acl = new DirectorySecurity(); acl.SetAccessRuleProtection(true, false);
            foreach (var sid in new[] { WindowsIdentity.GetCurrent().User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
                acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            var parent = Path.GetDirectoryName(DirectoryPath); if (parent != null) Directory.CreateDirectory(parent);
            new DirectoryInfo(DirectoryPath).Create(acl);
        }
    }
    public string DirectoryPath { get; }
    public string FilePath => Path.Combine(DirectoryPath, "configuration.json");
    public static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    public Configuration Load() => File.Exists(FilePath) ? JsonSerializer.Deserialize<Configuration>(File.ReadAllText(FilePath), Json)
        ?? throw new IOException("Empty configuration.") : new();
    public void Save(Configuration config)
    {
        using var lease = new EngineLease(DirectoryPath);
        Validate(config);
        Directory.CreateDirectory(DirectoryPath);
        var old = Load();
        using var state = new StateStore(DirectoryPath);
        foreach (var id in state.UnfinishedProfiles())
        {
            var before = old.Profiles.SingleOrDefault(p => p.Id == id);
            var after = config.Profiles.SingleOrDefault(p => p.Id == id);
            var oldConnection = old.Connections.SingleOrDefault(c => c.Id == before?.ConnectionId);
            var newConnection = config.Connections.SingleOrDefault(c => c.Id == after?.ConnectionId);
            // Operational and credential updates do not change the meaning of an unfinished transfer.
            if (before != null && after != null)
            {
                before.Enabled = after.Enabled; before.Name = after.Name; before.PollSeconds = after.PollSeconds;
                before.RetrySeconds = after.RetrySeconds; before.FailureThreshold = after.FailureThreshold;
            }
            if (oldConnection != null && newConnection != null)
            {
                oldConnection.Name = newConnection.Name; oldConnection.ProtectedPassword = newConnection.ProtectedPassword;
                oldConnection.SshHostKey = newConnection.SshHostKey; oldConnection.TlsCertificate = newConnection.TlsCertificate;
            }
            if (JsonSerializer.Serialize(before, Json) != JsonSerializer.Serialize(after, Json) ||
                JsonSerializer.Serialize(oldConnection, Json) != JsonSerializer.Serialize(newConnection, Json))
                throw new InvalidOperationException($"Profile '{before?.Name ?? id}' has unfinished work. Finish or abandon its pending work before changing it or its connection.");
        }
        File.WriteAllText(FilePath + ".tmp", JsonSerializer.Serialize(config, Json));
        File.Move(FilePath + ".tmp", FilePath, true);
    }
    public void Validate(Configuration config)
    {
        config.Validate();
        foreach (var p in config.Profiles)
            if (Paths.Overlaps(p.LocalFolder, DirectoryPath))
                throw new InvalidOperationException($"'{p.Name}': local folders must be separate from the application data directory.");
    }
}
