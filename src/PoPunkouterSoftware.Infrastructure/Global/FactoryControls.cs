using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// The owner's switches for the UNITE factory, set on /global/factory (owner 2026-12-15: everything from the website,
/// no command line): pause or resume new training and answers to the factory's questions. Stored in
/// <c>controls.json</c> next to status.json; the factory reads it on every cycle.
/// </summary>
public static class FactoryControls
{
    public const string FileName = "controls.json";
    public const int MaxAnswer = 1000;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private static readonly (string ValueKey, string TimestampKey)[] TrackedFields =
    [
        ("paused", "paused_at"),
        ("auto_create", "auto_create_at"),
        ("devices", "devices_at"),
    ];

    private static string Dir(string repoRoot) => Path.Combine(repoRoot, "scripts", "global", ".local", "unite_factory");

    public sealed record Snapshot(bool Paused, IReadOnlyDictionary<string, string> Answers, IReadOnlyList<string>? Devices = null, bool AutoCreate = true);

    public static JsonObject ParseNode(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];
        try
        {
            return JsonNode.Parse(json) is JsonObject o ? o : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static Snapshot Parse(string? json) => Parse(ParseNode(json));

    public static Snapshot Parse(JsonObject node)
    {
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
        var autoCreate = node["auto_create"] is not JsonValue ac || !ac.TryGetValue<bool>(out var acVal) || acVal;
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
        return new Snapshot(paused, answers, devices, autoCreate);
    }

    public static void ApplyDevices(JsonObject node, IReadOnlyList<string> devices, DateTimeOffset now)
    {
        var arr = new JsonArray();
        foreach (var d in devices)
            arr.Add(d);
        node["devices"] = arr;
        node["devices_at"] = Stamp(now);
    }

    public static void ApplyPaused(JsonObject node, bool paused, DateTimeOffset now)
    {
        node["paused"] = paused;
        node["paused_at"] = Stamp(now);
    }

    public static void ApplyAutoCreate(JsonObject node, bool autoCreate, DateTimeOffset now)
    {
        node["auto_create"] = autoCreate;
        node["auto_create_at"] = Stamp(now);
    }

    public static void ApplyAnswer(JsonObject node, string requestId, string answer, DateTimeOffset now)
    {
        var all = node["answers"] as JsonObject ?? [];
        all[requestId] = new JsonObject { ["text"] = answer, ["at"] = Stamp(now) };
        node["answers"] = all;
    }

    /// <summary>
    /// Field-wise latest-timestamp-wins merge between two <c>controls.json</c> objects.
    /// <paramref name="primary"/> wins ties so a local mutation made just before syncing is preserved.
    /// </summary>
    public static JsonObject Merge(JsonObject primary, JsonObject incoming)
    {
        var merged = new JsonObject();

        foreach (var (valueKey, tsKey) in TrackedFields)
        {
            var hasPrimary = primary.TryGetPropertyValue(valueKey, out var pVal) && pVal is not null;
            var hasIncoming = incoming.TryGetPropertyValue(valueKey, out var iVal) && iVal is not null;
            if (!hasPrimary && !hasIncoming)
                continue;

            bool useIncoming;
            if (!hasPrimary)
                useIncoming = true;
            else if (!hasIncoming)
                useIncoming = false;
            else
                useIncoming = ParseTimestamp(incoming[tsKey]) > ParseTimestamp(primary[tsKey]);

            var winner = useIncoming ? incoming : primary;
            merged[valueKey] = winner[valueKey]?.DeepClone();
            if (winner.TryGetPropertyValue(tsKey, out var ts) && ts is not null)
                merged[tsKey] = ts.DeepClone();
        }

        var primaryAnswers = primary["answers"] as JsonObject;
        var incomingAnswers = incoming["answers"] as JsonObject;
        if (primaryAnswers is not null || incomingAnswers is not null)
        {
            var mergedAnswers = new JsonObject();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (primaryAnswers is not null)
            {
                foreach (var (id, _) in primaryAnswers)
                    ids.Add(id);
            }
            if (incomingAnswers is not null)
            {
                foreach (var (id, _) in incomingAnswers)
                    ids.Add(id);
            }

            foreach (var id in ids)
            {
                var pEntry = primaryAnswers?[id] as JsonObject;
                var iEntry = incomingAnswers?[id] as JsonObject;
                if (pEntry is null && iEntry is null)
                    continue;
                bool useIncoming;
                if (pEntry is null)
                    useIncoming = true;
                else if (iEntry is null)
                    useIncoming = false;
                else
                    useIncoming = ParseTimestamp(iEntry["at"]) > ParseTimestamp(pEntry["at"]);

                var chosen = useIncoming ? iEntry! : pEntry!;
                mergedAnswers[id] = chosen.DeepClone();
            }

            if (mergedAnswers.Count > 0)
                merged["answers"] = mergedAnswers;
        }

        return merged;
    }

    public static string Serialize(JsonObject node) => node.ToJsonString(Indented);

    public static JsonObject ReadNode(string repoRoot) => Load(repoRoot, FileName);

    public static void SaveNode(string repoRoot, JsonObject node) => Save(repoRoot, FileName, node);

    public static Snapshot Read(string repoRoot) => Parse(Load(repoRoot, FileName));

    public static void SetDevices(string repoRoot, IReadOnlyList<string> devices, DateTimeOffset now)
    {
        var node = Load(repoRoot, FileName);
        ApplyDevices(node, devices, now);
        Save(repoRoot, FileName, node);
    }

    public static void SetPaused(string repoRoot, bool paused, DateTimeOffset now)
    {
        var node = Load(repoRoot, FileName);
        ApplyPaused(node, paused, now);
        Save(repoRoot, FileName, node);
    }

    public static void SetAutoCreate(string repoRoot, bool autoCreate, DateTimeOffset now)
    {
        var node = Load(repoRoot, FileName);
        ApplyAutoCreate(node, autoCreate, now);
        Save(repoRoot, FileName, node);
    }

    /// <summary>Atomically pauses the queue and disables auto-creation in one write.</summary>
    public static void StopAll(string repoRoot, DateTimeOffset now)
    {
        var node = Load(repoRoot, FileName);
        ApplyPaused(node, true, now);
        ApplyAutoCreate(node, false, now);
        Save(repoRoot, FileName, node);
    }

    /// <summary>Atomically resumes queue processing and enables auto-creation in one write (GO).</summary>
    public static void StartGo(string repoRoot, DateTimeOffset now)
    {
        var node = Load(repoRoot, FileName);
        ApplyPaused(node, false, now);
        ApplyAutoCreate(node, true, now);
        Save(repoRoot, FileName, node);
    }

    /// <summary>Terminates an active factory cycle process recorded in <c>cycle.lock</c> and clears the lock file.</summary>
    public static bool TryStopCycleProcess(string repoRoot)
    {
        var lockPath = Path.Combine(Dir(repoRoot), "cycle.lock");
        if (!File.Exists(lockPath))
            return false;
        var killed = false;
        try
        {
            var rawPid = File.ReadAllText(lockPath).Trim();
            if (int.TryParse(rawPid, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) && pid > 0)
            {
                using var proc = System.Diagnostics.Process.GetProcessById(pid);
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(3000);
                    killed = true;
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            // Lock holder already exited or lock disappeared.
        }
        try
        {
            File.Delete(lockPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }
        return killed;
    }

    public static void SetAnswer(string repoRoot, string requestId, string answer, DateTimeOffset now)
    {
        var node = Load(repoRoot, FileName);
        ApplyAnswer(node, requestId, answer, now);
        Save(repoRoot, FileName, node);
    }

    private static DateTimeOffset ParseTimestamp(JsonNode? node) =>
        node is JsonValue v
        && v.TryGetValue<string>(out var s)
        && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : DateTimeOffset.MinValue;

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
