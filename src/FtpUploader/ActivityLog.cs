using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace FtpUploader;

public sealed class ActivityLog(string directory)
{
    readonly object gate = new();
    public event Action<string>? Written;
    public void Write(string level, string message, string profile = "", bool persistent = false)
    {
        var line = JsonSerializer.Serialize(new { time = DateTimeOffset.Now, level, profile, message });
        lock (gate)
        {
            var folder = Path.Combine(directory, "logs"); Directory.CreateDirectory(folder);
            File.AppendAllText(Path.Combine(folder, $"activity-{DateTime.Now:yyyy-MM-dd}.jsonl"), line + Environment.NewLine);
            foreach (var file in Directory.EnumerateFiles(folder, "activity-*.jsonl"))
                if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-30)) File.Delete(file);
        }
        Written?.Invoke(line);
        if (persistent)
        {
            try { EventLog.WriteEntry(ProductIdentity.EventSource, message, level == "Error" ? EventLogEntryType.Error : EventLogEntryType.Information, level == "Error" ? 1001 : 1002); }
            catch (Exception e) when (e is System.Security.SecurityException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                lock (gate) File.AppendAllText(Path.Combine(directory, "logs", $"activity-{DateTime.Now:yyyy-MM-dd}.jsonl"),
                    JsonSerializer.Serialize(new { time = DateTimeOffset.Now, level = "Warning", message = "Event Log write failed. Register the FTP Uploader event source using the installation script." }) + Environment.NewLine);
            }
        }
    }
}
