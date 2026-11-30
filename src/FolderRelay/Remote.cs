using System.IO;
using WinSCP;

namespace FolderRelay;

public sealed record RemoteEntry(string Path, long Length, DateTime Modified)
{
    public string Signature => $"{Length}:{Modified.ToUniversalTime().Ticks}";
}

public sealed record RemoteFolder(string Name, string Path);

public interface IRemote : IDisposable
{
    IEnumerable<RemoteEntry> List(string folder, bool recursive);
    RemoteEntry Stat(string path);
    bool Exists(string path);
    string? Hash(string path);
    void Upload(string local, string remote);
    void Download(string remote, string local);
    void Move(string source, string destination, bool overwrite = false);
    void Delete(string path);
    void EnsureDirectory(string folder);
}

public sealed class WinScpRemote : IRemote
{
    public static string ScanHostKey(Connection connection)
    {
        if (connection.Protocol != TransferProtocol.Sftp) throw new ArgumentException("Host-key scanning requires SFTP.");
        using var scanner = new Session();
        return scanner.ScanFingerprint(new SessionOptions
        {
            Protocol = Protocol.Sftp, HostName = connection.Host, PortNumber = connection.Port,
            Timeout = TimeSpan.FromSeconds(30)
        }, "SHA-256");
    }
    readonly Session session = new();
    readonly bool ftp;
    readonly TransferOptions binary = new() { TransferMode = TransferMode.Binary, PreserveTimestamp = false,
        ResumeSupport = new TransferResumeSupport { State = TransferResumeSupportState.Off } };
    public WinScpRemote(Connection connection)
    {
        ftp = connection.Protocol != TransferProtocol.Sftp;
        var options = new SessionOptions
        {
            Protocol = connection.Protocol == TransferProtocol.Sftp ? Protocol.Sftp : Protocol.Ftp,
            HostName = connection.Host, PortNumber = connection.Port, UserName = connection.Username,
            Password = connection.Password(),
            FtpSecure = connection.Protocol switch { TransferProtocol.FtpsExplicit => FtpSecure.Explicit, TransferProtocol.FtpsImplicit => FtpSecure.Implicit, _ => FtpSecure.None },
            Timeout = TimeSpan.FromSeconds(30)
        };
        if (!string.IsNullOrWhiteSpace(connection.SshHostKey)) options.SshHostKeyFingerprint = connection.SshHostKey;
        if (!string.IsNullOrWhiteSpace(connection.TlsCertificate)) options.TlsHostCertificateFingerprint = connection.TlsCertificate;
        try { session.Open(options); }
        catch { session.Dispose(); throw; }
    }
    public IEnumerable<RemoteEntry> List(string folder, bool recursive)
    {
        // List explicitly: EnumerateRemoteFiles silently ignores some subdirectory failures.
        foreach (RemoteFileInfo file in session.ListDirectory(folder).Files)
        {
            if (file.IsThisDirectory || file.IsParentDirectory || file.FileType == 'L') continue;
            if (file.IsDirectory)
            {
                if (recursive) foreach (var child in List(file.FullName, true)) yield return child;
            }
            else yield return new(file.FullName, file.Length, file.LastWriteTime);
        }
    }
    public IReadOnlyList<RemoteFolder> ListFolders(string folder)
    {
        Paths.ValidateRemote(folder);
        return session.ListDirectory(folder).Files
            .Where(f => f.IsDirectory && !f.IsThisDirectory && !f.IsParentDirectory && f.FileType != 'L')
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(f => new RemoteFolder(f.Name, f.FullName)).ToArray();
    }
    public RemoteFolder CreateFolder(string parent, string name)
    {
        var target = Paths.RemoteChild(parent, name);
        if (session.FileExists(target)) throw new IOException("A file or folder with that name already exists.");
        session.CreateDirectory(target);
        return new RemoteFolder(name, target);
    }
    public RemoteEntry Stat(string path)
    {
        var f = session.GetFileInfo(path); return new(path, f.Length, f.LastWriteTime);
    }
    public bool Exists(string path) => session.FileExists(path);
    public string? Hash(string path)
    {
        try { return Convert.ToHexString(session.CalculateFileChecksum("sha-256", path)); }
        catch (SessionRemoteException) { return null; }
    }
    public void Upload(string local, string remote) => session.PutFiles(local, RemotePath.EscapeOperationMask(remote), false, binary).Check();
    public void Download(string remote, string local) => session.GetFiles(RemotePath.EscapeFileMask(remote), local, false, binary).Check();
    public void Move(string source, string destination, bool overwrite = false)
    {
        // FTP RNTO cannot reliably replace an existing file. The caller has already verified the temporary upload.
        if (ftp && overwrite && Exists(destination)) Delete(destination);
        session.MoveFile(RemotePath.EscapeFileMask(source), RemotePath.EscapeOperationMask(destination));
    }
    public void Delete(string path) => session.RemoveFiles(RemotePath.EscapeFileMask(path)).Check();
    public void EnsureDirectory(string folder)
    {
        var current = "";
        foreach (var segment in folder.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current += "/" + segment;
            if (!session.FileExists(current)) session.CreateDirectory(current);
        }
    }
    public void Dispose() => session.Dispose();
}

public static class HostKeyTrust
{
    public static async Task<bool> EnsureAsync(Connection connection, Func<string, string, bool> accept,
        Func<Connection, string>? scan = null)
    {
        if (connection.Protocol != TransferProtocol.Sftp) return true;
        var fingerprint = await Task.Run(() => (scan ?? WinScpRemote.ScanHostKey)(connection));
        if (string.IsNullOrWhiteSpace(fingerprint)) throw new IOException("The server did not return an SSH host-key fingerprint.");
        var previous = connection.SshHostKey;
        if (previous.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Contains(fingerprint, StringComparer.Ordinal)) return true;
        if (!accept(previous, fingerprint)) return false;
        connection.SshHostKey = fingerprint;
        return true;
    }
}
