using System.Text.Json;

namespace FtpUploader;

public sealed record ActivityLogEntry(DateTimeOffset? Time, string Level, string Profile, string Message)
{
    public static ActivityLogEntry Parse(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException("Expected a log object.");
            string Get(string key) => root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
            var time = DateTimeOffset.TryParse(Get("time"), out var parsed) ? parsed : (DateTimeOffset?)null;
            return new(time, Get("level"), Get("profile"), Get("message"));
        }
        catch (JsonException)
        {
            return new(null, "Warning", "", "Unreadable log entry: " + line);
        }
    }
}
