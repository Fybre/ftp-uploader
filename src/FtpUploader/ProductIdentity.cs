using System.IO;
using Microsoft.Win32;

namespace FtpUploader;

public static class ProductIdentity
{
    public const string DisplayName = "FTP Uploader";
    public const string EventSource = "FTP Uploader";
    public const string ServiceName = "ftp-uploader";
    public static string RegisteredServiceName
    {
        get
        {
            using var current = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\ftp-uploader");
            if (current != null) return ServiceName;
            using var legacy = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\FolderRelay");
            return legacy != null ? "FolderRelay" : ServiceName;
        }
    }
    public static string DefaultDataDirectory => DataDirectoryFor(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
    public static string DataDirectoryFor(string commonData)
    {
        var legacy = Path.Combine(commonData, "FolderRelay");
        return File.Exists(Path.Combine(legacy, "configuration.json")) || File.Exists(Path.Combine(legacy, "state.db"))
            ? legacy : Path.Combine(commonData, "ftp-uploader");
    }
}
