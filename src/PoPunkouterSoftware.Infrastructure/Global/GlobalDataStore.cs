using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// Reads the GLOBAL snapshot the crawler in <c>scripts/global</c> writes to
/// <c>App_Data/global</c>, and assembles the responses behind <c>/api/global/*</c>.
/// </summary>
/// <remarks>
/// The directory is server-side only — deliberately under the content root, never the web
/// root — because it carries local paths, commit hashes and working-tree state. Every read
/// degrades: a missing, half-written or stale file yields an empty shape, never an exception,
/// so one failed crawl cannot take the pages down. Values are cached per file until its
/// timestamp or size changes, which is what lets a locally re-run crawl appear on reload.
/// </remarks>
public sealed partial class GlobalDataStore
{
    private static readonly string[] Stages = ["prototype", "playable", "polishing", "ready", "shipped"];

    private static readonly Dictionary<string, string> StageLabels = new(StringComparer.Ordinal)
    {
        ["prototype"] = "Prototype",
        ["playable"] = "Playable",
        ["polishing"] = "Polishing",
        ["ready"] = "Ready to ship",
        ["shipped"] = "Shipped",
    };

    private static readonly (string Key, string Label)[] Checks =
    [
        ("core_loop", "Core loop is fun and complete"),
        ("controls", "Controls / input feel right"),
        ("ui_polish", "UI polished (home corners, /diag, phone width)"),
        ("audio_fx", "Audio & FX in place"),
        ("perf", "Runs smoothly on the target (web / mobile / desktop)"),
        ("no_critical_bugs", "No known critical bugs"),
    ];

    private readonly string _dir;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="dataDirectory">Usually <c>App_Data/global</c> under the content root.</param>
    public GlobalDataStore(string dataDirectory) => _dir = dataDirectory;

    private sealed record CacheEntry(DateTime LastWriteUtc, long Length, object Value);

    // ─── Raw snapshot reads ─────────────────────────────────────────────────

    public GlobalSnapshotDto LoadFleet()
    {
        var fleet = Load("fleet.json", GlobalCrawlerJsonContext.Default.GlobalSnapshotDto, static () => new GlobalSnapshotDto());
        fleet.Repos ??= [];
        foreach (var (name, repo) in fleet.Repos)
            Normalize(repo, name);

        return fleet;
    }

    /// <summary>
    /// The crawl writes <c>null</c> for whole sections of a folder that is not a repo
    /// (<c>ci</c>, <c>docs</c>, <c>media</c>, <c>recent_commits</c>), and a JSON <c>null</c>
    /// overwrites a property initializer. Fill every one back in once, here, so no page and no
    /// aggregate has to null-check a section.
    /// </summary>
    private static void Normalize(GlobalRepoDto repo, string name)
    {
        repo.Name = string.IsNullOrEmpty(repo.Name) ? name : repo.Name;
        repo.Kind ??= "";

        repo.Git ??= new GlobalGitDto();
        repo.Git.DirtyFiles ??= [];
        repo.Git.RecentCommits ??= [];

        repo.Ci ??= new GlobalCiDto();
        repo.Ci.Workflows ??= [];
        if (repo.Ci.LatestRun is { } run)
            run.Recent ??= [];

        repo.Docs ??= new GlobalDocsDto();
        repo.Docs.Files ??= [];
        repo.Docs.Tests ??= [];

        repo.Media ??= new GlobalMediaDto();
        repo.Media.Newest ??= [];
        repo.Media.Showcase ??= [];

        repo.Onnx ??= [];
        repo.Mjcf ??= [];

        repo.Disk ??= new GlobalDiskDto();
        repo.Disk.Categories ??= [];
        repo.Disk.HeavyDirs ??= [];
    }

    /// <summary>Every repo in the crawl, ordered by name, with <see cref="GlobalRepoDto.Name"/> set.</summary>
    public GlobalFleetDto LoadFleetView()
    {
        var fleet = LoadFleet();
        return new GlobalFleetDto
        {
            Generated = fleet.Generated,
            Stamp = fleet.Stamp,
            UsedGh = fleet.UsedGh,
            Repos = fleet.Repos
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => kv.Value)
                .ToList(),
        };
    }


    /// <summary>The standards prose the crawl copied from <c>docs/global-standards</c>.</summary>
    public GlobalStandardsDto LoadStandards()
    {
        var standards = Load("standards.json", GlobalCrawlerJsonContext.Default.GlobalStandardsDto,
            static () => new GlobalStandardsDto());
        standards.Documents ??= [];
        return standards;
    }

    public List<GlobalLessonDto> LoadLessons()
    {
        var harvested = Load("lessons.json", GlobalCrawlerJsonContext.Default.GlobalLessonsFileDto,
            static () => new GlobalLessonsFileDto()).Lessons ?? [];
        var manual = Load(Path.Combine("config", "lessons_manual.json"), GlobalCrawlerJsonContext.Default.GlobalLessonsFileDto,
            static () => new GlobalLessonsFileDto()).Lessons ?? [];

        foreach (var lesson in harvested)
        {
            lesson.Repos ??= [];
            lesson.Tags ??= [];
            lesson.Sources ??= [];
        }

        if (manual.Count == 0)
            return harvested;

        // Manual entries are the owner's own; a duplicate of a harvested bullet is dropped.
        var seen = harvested.Select(l => l.Text.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var merged = new List<GlobalLessonDto>(harvested);
        for (var i = 0; i < manual.Count; i++)
        {
            var m = manual[i];
            if (string.IsNullOrWhiteSpace(m.Text) || !seen.Add(m.Text.Trim()))
                continue;

            var repo = string.IsNullOrWhiteSpace(m.Repo) ? "fleet" : m.Repo;
            merged.Add(new GlobalLessonDto
            {
                Id = $"manual{i}",
                Repo = repo,
                Repos = [repo],
                File = m.File,
                Line = m.Line,
                Heading = string.IsNullOrWhiteSpace(m.Heading) ? "Manual entry" : m.Heading,
                Kind = string.IsNullOrWhiteSpace(m.Kind) ? "trap" : m.Kind,
                Text = m.Text,
                Tags = m.Tags,
                Manual = true,
            });
        }

        return merged;
    }

    public List<GlobalTimelineEntryDto> LoadStationTimeline()
    {
        var entries = LoadJsonLines(Path.Combine("history", "station_timeline.jsonl"),
            GlobalCrawlerJsonContext.Default.GlobalTimelineEntryDto);
        foreach (var entry in entries)
        {
            entry.Repos ??= [];
            foreach (var repo in entry.Repos.Values)
            {
                repo.Cats ??= [];
                repo.OnnxShas ??= [];
            }
        }

        return entries;
    }



    // ─── Helpers ────────────────────────────────────────────────────────────

    private static Dictionary<string, string> TypicalStacks() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["PoBasketballUnreal"] = "Unreal + MuJoCo",
        ["PoRaceUnreal"] = "Unreal + MuJoCo",
        ["PoRobotTrain"] = "Unreal + MuJoCo",
        ["PoSlapUnreal"] = "Unreal + MuJoCo",
        ["PoBox"] = "Unity + MuJoCo",
        ["PoHillKing"] = "Unity + MuJoCo",
        ["PoOlympic"] = "Unity + MuJoCo",
        ["PoFootball"] = "Unity ML-Agents",
        ["PoSoccer"] = "Unity ML-Agents",
        ["PoSumo"] = "Unity ML-Agents",
    };

    /// <summary><c>owner/repo</c> from the crawl's slug or its GitHub remote, or null.</summary>
    private static string? SlugOf(GlobalRepoDto? repo)
    {
        if (repo is null)
            return null;
        if (repo.Git.Slug is { Length: > 0 } slug)
            return slug;

        var remote = repo.Git.Remote?.Trim().TrimEnd('/');
        const string prefix = "https://github.com/";
        if (remote is null || !remote.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;

        var path = remote[prefix.Length..];
        return path.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? path[..^4] : path;
    }

    private static string Socket(int? obs, int? act) =>
        obs is > 0 && act is > 0 ? $"{obs} → {act}" : "unknown";

    private static string Truncate(string value, int length) =>
        value.Length <= length ? value : string.Concat(value.AsSpan(0, length), "…");

    public static string FormatBytes(long bytes)
    {
        double value = Math.Abs(bytes);
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit <= 1 ? $"{value:0} {units[unit]}" : $"{value:0.0} {units[unit]}";
    }

    private T Load<T>(string relativePath, JsonTypeInfo<T> typeInfo, Func<T> fallback)
    {
        var path = Path.Combine(_dir, relativePath);
        var info = new FileInfo(path);
        if (!info.Exists)
            return fallback();

        if (_cache.TryGetValue(relativePath, out var hit)
            && hit.LastWriteUtc == info.LastWriteTimeUtc
            && hit.Length == info.Length
            && hit.Value is T cached)
        {
            return cached;
        }

        try
        {
            using var stream = File.OpenRead(path);
            var value = JsonSerializer.Deserialize(stream, typeInfo);
            if (value is null)
                return fallback();

            _cache[relativePath] = new CacheEntry(info.LastWriteTimeUtc, info.Length, value);
            return value;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return fallback();
        }
    }

    private List<T> LoadJsonLines<T>(string relativePath, JsonTypeInfo<T> typeInfo)
    {
        var path = Path.Combine(_dir, relativePath);
        var info = new FileInfo(path);
        if (!info.Exists)
            return [];

        if (_cache.TryGetValue(relativePath, out var hit)
            && hit.LastWriteUtc == info.LastWriteTimeUtc
            && hit.Length == info.Length
            && hit.Value is List<T> cached)
        {
            return cached;
        }

        var items = new List<T>();
        try
        {
            foreach (var line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                var item = JsonSerializer.Deserialize(line, typeInfo);
                if (item is not null)
                    items.Add(item);
            }

            _cache[relativePath] = new CacheEntry(info.LastWriteTimeUtc, info.Length, items);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return items;
        }

        return items;
    }
}
