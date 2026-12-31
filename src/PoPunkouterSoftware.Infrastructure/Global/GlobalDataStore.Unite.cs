using System.Collections.Concurrent;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

public sealed partial class GlobalDataStore
{
    public GlobalUniteDto LoadUnite()
    {
        var unite = Load("unite.json", GlobalJsonContext.Default.GlobalUniteDto, static () => new GlobalUniteDto());
        unite.Rules ??= new GlobalUniteRulesDto();
        unite.Rules.Markdown ??= "";
        unite.Documents ??= [];
        unite.Creatures ??= [];
        unite.Brains ??= [];
        foreach (var creature in unite.Creatures)
            creature.Files ??= [];

        unite.Creatures = OverlayCloudUnite(unite.Creatures, CloudCreatures?.Current.Unite, _deletedModels);

        // The brain list comes from the store index (brains.json, rewritten on every publish) rather than unite.json's
        // copy, which only the 07:00 crawl refreshes: otherwise /global/unite said "0 brains in the store" all day
        // after a publish while /global/brains listed them. The crawl's copy stays the fallback when the index is empty.
        var store = LoadBrains().Brains;
        if (store.Count > 0)
        {
            unite.Brains = store.Select(b => new GlobalUniteBrainDto
            {
                Name = b.Name,
                App = b.App,
                Creature = b.Creature,
                Skill = b.Skill,
                Status = b.Status,
                Portable = b.Portable,
                Scope = b.Scope,
                Ready = b.Ready,
                Published = b.Published,
                File = b.Files.FirstOrDefault(f => f.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)),
                ContractMajor = b.ContractMajor,
            }).ToList();
        }

        return unite;
    }

    /// <summary>Training speed per machine and run (<c>speed.json</c>, written by build_global_data.py --only speed).</summary>
    public GlobalSpeedDto LoadSpeed()
    {
        var speed = Load("speed.json", GlobalJsonContext.Default.GlobalSpeedDto, static () => new GlobalSpeedDto());
        speed.Places ??= [];
        speed.Runs ??= [];
        return speed;
    }

    /// <summary>The UNITE gallery index (<c>unite_gallery/gallery.json</c>, written by scripts/global/unite_gallery.py).</summary>
    public GlobalUniteGalleryDto LoadUniteGallery()
    {
        var gallery = Load(Path.Combine("unite_gallery", "gallery.json"), GlobalJsonContext.Default.GlobalUniteGalleryDto,
            static () => new GlobalUniteGalleryDto());
        gallery.Creatures ??= [];
        gallery.Corners ??= [];
        gallery.NoiseStd ??= [];
        foreach (var creature in gallery.Creatures)
        {
            creature.Files ??= [];
            creature.Brains ??= [];
            creature.Termination ??= new GlobalUniteTerminationDto();
        }

        gallery.Creatures = OverlayCloudGallery(gallery.Creatures, CloudCreatures?.Current.Gallery, _deletedModels);

        return gallery;
    }

    private static List<GlobalCreatureDto> OverlayCloudUnite(List<GlobalCreatureDto> current, IReadOnlyList<GlobalCreatureDto>? cloud,
        ConcurrentDictionary<string, byte> deletedModels)
    {
        var repo = current.Where(c => !c.Cloud && !deletedModels.ContainsKey(c.Id)).ToList();
        if (cloud is not { Count: > 0 })
            return repo;

        var byId = cloud.ToDictionary(c => c.Id, StringComparer.Ordinal);
        foreach (var entry in repo)
        {
            if (!byId.TryGetValue(entry.Id, out var ov))
                continue;
            if (ov.Skinned is { Count: > 0 })
            {
                entry.Skinned ??= [];
                foreach (var s in ov.Skinned)
                {
                    if (!entry.Skinned.Contains(s, StringComparer.Ordinal))
                        entry.Skinned.Add(s);
                }
            }
            if (ov.Files is { Count: > 0 })
            {
                entry.Files ??= [];
                foreach (var kv in ov.Files)
                {
                    if (kv.Key is "skin.glb" or "source.blend" or "skin_meta.json" or "mesh_spec.json")
                        entry.Files[kv.Key] = kv.Value;
                }
            }
        }

        var repoIds = repo.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        return [.. repo, .. cloud.Where(c => !repoIds.Contains(c.Id))];
    }

    private static List<GlobalUniteGalleryCreatureDto> OverlayCloudGallery(List<GlobalUniteGalleryCreatureDto> current,
        IReadOnlyList<GlobalUniteGalleryCreatureDto>? cloud, ConcurrentDictionary<string, byte> deletedModels)
    {
        var repo = current.Where(c => !c.Cloud && !deletedModels.ContainsKey(c.Id)).ToList();
        if (cloud is not { Count: > 0 })
            return repo;

        var byId = cloud.ToDictionary(c => c.Id, StringComparer.Ordinal);
        foreach (var entry in repo)
        {
            if (!byId.TryGetValue(entry.Id, out var ov))
                continue;
            if (!string.IsNullOrWhiteSpace(ov.Skin))
                entry.Skin = ov.Skin;
            if (!string.IsNullOrWhiteSpace(ov.MeshGif))
                entry.MeshGif = ov.MeshGif;
            if (ov.Files is { Count: > 0 })
            {
                entry.Files ??= [];
                if (ov.Files.Contains("skin.glb", StringComparer.Ordinal) && !entry.Files.Contains("skin.glb", StringComparer.Ordinal))
                    entry.Files.Add("skin.glb");
            }
        }

        var repoIds = repo.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        return [.. repo, .. cloud.Where(c => !repoIds.Contains(c.Id))];
    }

    /// <summary>The gallery entry of the brain whose policy hash is <paramref name="sha256"/>, or null.</summary>
    public GlobalUniteGalleryBrainDto? FindGalleryBrain(string sha256) =>
        LoadUniteGallery().Creatures
            .SelectMany(c => c.Brains)
            .FirstOrDefault(b => string.Equals(b.PolicySha256, sha256, StringComparison.OrdinalIgnoreCase));


    // The crawl's own brain list for the cached brains.json: LoadBrains rebuilds Brains from it on every call, because a
    // canonical cloud index can hide crawl entries and the cached object must not lose them for good.
    private readonly Lock _crawlBrainsLock = new();
    private (GlobalBrainsDto Dto, List<GlobalStoreBrainDto> Crawl)? _crawlBrains;

    public GlobalBrainsDto LoadBrains()
    {
        var brains = Load("brains.json", GlobalCrawlerJsonContext.Default.GlobalBrainsDto, static () => new GlobalBrainsDto());
        List<GlobalStoreBrainDto> crawl;
        lock (_crawlBrainsLock)
        {
            if (_crawlBrains is { } s && ReferenceEquals(s.Dto, brains))
            {
                crawl = s.Crawl;
            }
            else
            {
                crawl = (brains.Brains ?? []).Where(b => b is not null && !string.IsNullOrEmpty(b.PolicySha256) && !b.Cloud).ToList();
                _crawlBrains = (brains, crawl);
            }
        }

        List<GlobalStoreBrainDto> list = [.. crawl];

        // The cloud index is the one list of published brains (UniteCloudBrains): once canonical it decides which exist
        // (the crawl adds only details), and the brains it has that the deployed crawl lacks are added either way.
        if (CloudBrains is { } cloud)
        {
            var snapshot = cloud.Current;
            var existing = UniteCloudBrains.Existing(snapshot, list, b => b.PolicySha256).ToList();
            var known = existing.Select(b => b.PolicySha256).ToHashSet(StringComparer.Ordinal);
            list = [.. existing, .. snapshot.Brains.Where(b => !known.Contains(b.PolicySha256))];
        }

        foreach (var brain in list)
        {
            brain.Name ??= "";
            brain.App ??= "";
            brain.Creature ??= "";
            brain.Status ??= "";
            brain.Files ??= [];
            brain.FailingCorners ??= [];
        }

        var runs = (brains.Runs ?? []).Where(r => r is not null && !string.IsNullOrEmpty(r.PolicySha256)).ToList();
        foreach (var run in runs)
        {
            run.Path ??= "";
            run.Repo ??= "";
            run.Name ??= "";
            run.Creature ??= "";
            run.Tier ??= "";
            run.FailingCorners ??= [];
        }

        var skills = (brains.Skills ?? []).Where(s => s is not null && !string.IsNullOrEmpty(s.Id)).ToList();
        foreach (var skill in skills)
        {
            skill.Creature ??= "";
            skill.Skill ??= "";
            skill.Title = string.IsNullOrEmpty(skill.Title) ? skill.Skill : skill.Title;
            skill.Description ??= "";
            skill.Status = string.IsNullOrEmpty(skill.Status) ? "none" : skill.Status;
            skill.NextAction ??= "";
            skill.Jobs = (skill.Jobs ?? []).Where(j => j is not null && !string.IsNullOrEmpty(j.Id)).ToList();
            if (skill.Best is { } best)
                best.FailingCorners ??= [];
        }

        brains.Brains = list;
        brains.Runs = runs;
        brains.Skills = skills;

        brains.TargetRepos = LoadFleet().Repos
            .Where(kv => kv.Value.Git.IsGit && kv.Key.StartsWith("Po", StringComparison.Ordinal))
            .Select(kv => kv.Key)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return brains;
    }

    /// <summary>"critic" for a value head (the old vault's rule: name holds critic/value, or a single action), else "policy".</summary>
    public static string BrainRole(GlobalBrainDto brain) =>
        brain.Name.Contains("critic", StringComparison.OrdinalIgnoreCase)
        || brain.Name.Contains("value", StringComparison.OrdinalIgnoreCase)
        || brain.Act == 1
            ? "critic"
            : "policy";
}
