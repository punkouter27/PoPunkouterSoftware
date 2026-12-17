using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// The owner's switches for the UNITE factory, set on /global/factory (owner 2026-12-15: everything from the website,
/// no command line): pause or resume new training, answers to the factory's questions, and items put on hold. Stored in
/// <c>controls.json</c> next to status.json; the factory reads it on every cycle.
/// </summary>
public static class FactoryControls
{
    public const string FileName = "controls.json";
    public const int MaxAnswer = 1000;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private static string Dir(string repoRoot) => Path.Combine(repoRoot, "scripts", "global", ".local", "unite_factory");

    public sealed record Snapshot(bool Paused, IReadOnlyDictionary<string, string> Answers, IReadOnlyList<string>? Devices = null)
    {
        /// <summary>Work ids on hold: listed on the Training page, never started.</summary>
        public IReadOnlyList<string> Held { get; init; } = [];
    }

    public static Snapshot Read(string repoRoot)
    {
        var node = Load(repoRoot, FileName);
        var answers = new Dictionary<string, string>(StringComparer.Ordinal);
        if (node["answers"] is JsonObject all)
        {
            foreach (var (id, value) in all)
            {
                if (value is JsonObject a && a["text"] is JsonValue t && t.TryGetValue<string>(out var text) && text.Length > 0)
                    answers[id] = text;
            }
        }
        var paused = node["paused"] is JsonValue p && p.TryGetValue<bool>(out var b) && b;
        List<string>? devices = null;
        if (node["devices"] is JsonArray arr)
        {
            devices = [];
            foreach (var item in arr)
            {
                if (item is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                    devices.Add(s);
            }
        }
        var held = node["held"] is JsonArray h
            ? h.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).OfType<string>().Distinct(StringComparer.Ordinal).ToList()
            : [];
        return new Snapshot(paused, answers, devices) { Held = held };
    }

    /// <summary>Puts one work item on hold (the factory never starts it) or takes it off.</summary>
    public static void SetHeld(string repoRoot, string workId, bool held, DateTimeOffset now)
    {
        var node = Load(repoRoot, FileName);
        var ids = Read(repoRoot).Held.Where(i => i != workId).ToList();
        if (held)
            ids.Add(workId);
        var arr = new JsonArray();
        foreach (var id in ids)
            arr.Add(id);
        node["held"] = arr;
        node["held_at"] = Stamp(now);
        Save(repoRoot, FileName, node);
    }

    public static void SetDevices(string repoRoot, IReadOnlyList<string> devices, DateTimeOffset now)
    {
        var node = Load(repoRoot, FileName);
        var arr = new JsonArray();
        foreach (var d in devices)
            arr.Add(d);
        node["devices"] = arr;
        node["devices_at"] = Stamp(now);
        Save(repoRoot, FileName, node);
    }

    public static void SetPaused(string repoRoot, bool paused, DateTimeOffset now)
    {
        var node = Load(repoRoot, FileName);
        node["paused"] = paused;
        node["paused_at"] = Stamp(now);
        Save(repoRoot, FileName, node);
    }

    public static void SetAnswer(string repoRoot, string requestId, string answer, DateTimeOffset now)
    {
        var node = Load(repoRoot, FileName);
        var all = node["answers"] as JsonObject ?? [];
        all[requestId] = new JsonObject { ["text"] = answer, ["at"] = Stamp(now) };
        node["answers"] = all;
        Save(repoRoot, FileName, node);
    }

    /// <summary>True while a factory cycle holds its lock (the factory drops a lock older than 3 hours).</summary>
    public static bool IsCycleRunning(string repoRoot, DateTimeOffset now)
    {
        var lockFile = new FileInfo(Path.Combine(Dir(repoRoot), "cycle.lock"));
        return lockFile.Exists && now - lockFile.LastWriteTimeUtc < TimeSpan.FromHours(3);
    }

    /// <summary>The Python the factory last ran with (status.json factory.python), so a check runs the same way.</summary>
    public static string? PythonPath(string repoRoot)
    {
        try
        {
            var path = Path.Combine(repoRoot, FactoryStatusReader.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
                return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("factory", out var f) && f.ValueKind == JsonValueKind.Object
                && f.TryGetProperty("python", out var py) && py.ValueKind == JsonValueKind.String
                && py.GetString() is { Length: > 0 } exe && File.Exists(exe) ? exe : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static string Stamp(DateTimeOffset now) => now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    /// <summary>One of the site's own files in the factory's folder (also characters.json); empty when missing or unreadable.</summary>
    internal static JsonObject Load(string repoRoot, string fileName)
    {
        try
        {
            var path = Path.Combine(Dir(repoRoot), fileName);
            return File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject o ? o : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    /// <summary>Atomic: a temp file, then replace.</summary>
    internal static void Save(string repoRoot, string fileName, JsonObject node)
    {
        var path = Path.Combine(Dir(repoRoot), fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, node.ToJsonString(Indented));
        File.Move(temp, path, overwrite: true);
    }
}
