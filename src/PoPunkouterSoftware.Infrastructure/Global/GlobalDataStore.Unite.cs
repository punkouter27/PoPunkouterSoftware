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

        unite.Creatures = OverlayCloud(unite.Creatures, CloudCreatures?.Current.Unite, c => c.Id, c => c.Cloud);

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

        gallery.Creatures = OverlayCloud(gallery.Creatures, CloudCreatures?.Current.Gallery, c => c.Id, c => c.Cloud);

        return gallery;
    }

    private static List<T> OverlayCloud<T>(List<T> current, IReadOnlyList<T>? cloud, Func<T, string> getId, Func<T, bool> isCloud)
    {
        if (cloud is { Count: > 0 })
        {
            var repo = current.Where(c => !isCloud(c)).ToList();
            var ids = repo.Select(getId).ToHashSet(StringComparer.Ordinal);
            return [.. repo, .. cloud.Where(c => !ids.Contains(getId(c)))];
        }

        return current.Any(isCloud) ? current.Where(c => !isCloud(c)).ToList() : current;
    }

    /// <summary>The gallery entry of the brain whose policy hash is <paramref name="sha256"/>, or null.</summary>
    public GlobalUniteGalleryBrainDto? FindGalleryBrain(string sha256) =>
        LoadUniteGallery().Creatures
            .SelectMany(c => c.Brains)
            .FirstOrDefault(b => string.Equals(b.PolicySha256, sha256, StringComparison.OrdinalIgnoreCase));


    // The crawl's own brain list for the cached brains.json: LoadBrains rebuilds Brains from it on every call, because a
    // canonical cloud index can hide crawl entries and the cached object must not lose them for good.
    private (GlobalBrainsDto Dto, List<GlobalStoreBrainDto> Crawl)? _crawlBrains;

    public GlobalBrainsDto LoadBrains()
    {
        var brains = Load("brains.json", GlobalCrawlerJsonContext.Default.GlobalBrainsDto, static () => new GlobalBrainsDto());
        var saved = _crawlBrains;
        List<GlobalStoreBrainDto> crawl;
        if (saved is { } s && ReferenceEquals(s.Dto, brains))
        {
            crawl = s.Crawl;
        }
        else
        {
            crawl = (brains.Brains ?? []).Where(b => b is not null && !string.IsNullOrEmpty(b.PolicySha256) && !b.Cloud).ToList();
            _crawlBrains = (brains, crawl);
        }
        brains.Brains = [.. crawl];

        // The cloud index is the one list of published brains (UniteCloudBrains): once canonical it decides which exist
        // (the crawl adds only details), and the brains it has that the deployed crawl lacks are added either way.
        if (CloudBrains is { } cloud)
        {
            var snapshot = cloud.Current;
            brains.Brains = [.. UniteCloudBrains.Existing(snapshot, brains.Brains, b => b.PolicySha256)];
            var known = brains.Brains.Select(b => b.PolicySha256).ToHashSet(StringComparer.Ordinal);
            brains.Brains.AddRange(snapshot.Brains.Where(b => !known.Contains(b.PolicySha256)));
        }

        foreach (var brain in brains.Brains)
        {
            brain.Name ??= "";
            brain.App ??= "";
            brain.Creature ??= "";
            brain.Status ??= "";
            brain.Files ??= [];
            brain.FailingCorners ??= [];
        }

        brains.Runs = (brains.Runs ?? []).Where(r => r is not null && !string.IsNullOrEmpty(r.PolicySha256)).ToList();
        foreach (var run in brains.Runs)
        {
            run.Path ??= "";
            run.Repo ??= "";
            run.Name ??= "";
            run.Creature ??= "";
            run.Tier ??= "";
            run.FailingCorners ??= [];
        }

        brains.Skills = (brains.Skills ?? []).Where(s => s is not null && !string.IsNullOrEmpty(s.Id)).ToList();
        foreach (var skill in brains.Skills)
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

        brains.TargetRepos = LoadFleet().Repos
            .Where(kv => kv.Value.Git.IsGit && kv.Key.StartsWith("Po", StringComparison.Ordinal))
            .Select(kv => kv.Key)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return brains;
    }

    /// <summary>
    /// UNITE adoption per repo (<c>unite_adoption.json</c>, crawler step <c>adoption</c>). JSON nulls from a
    /// half-written file are filled back in, nameless repos and id-less checks are dropped, and a repo without a
    /// class is shown as "not started" rather than guessed.
    /// </summary>
    public GlobalAdoptionDto LoadAdoption()
    {
        var adoption = Load("unite_adoption.json", GlobalCrawlerJsonContext.Default.GlobalAdoptionDto, static () => new GlobalAdoptionDto());
        adoption.Rules ??= "";
        adoption.Summary ??= new GlobalAdoptionSummaryDto();
        adoption.Checks = (adoption.Checks ?? []).Where(c => c is not null && !string.IsNullOrEmpty(c.Id)).ToList();
        foreach (var info in adoption.Checks)
        {
            info.Label = string.IsNullOrEmpty(info.Label) ? info.Id : info.Label;
            info.Part ??= "";
            info.Meaning ??= "";
        }

        adoption.Repos = (adoption.Repos ?? []).Where(r => r is not null && !string.IsNullOrEmpty(r.Name)).ToList();
        foreach (var repo in adoption.Repos)
        {
            repo.Class = string.IsNullOrEmpty(repo.Class) ? GlobalAdoptionClass.NotStarted : repo.Class;
            repo.Reason ??= "";
            repo.RlStack ??= "";
            repo.Brains ??= new GlobalAdoptionBrainsDto();
            repo.Checks = (repo.Checks ?? []).Where(c => c is not null && !string.IsNullOrEmpty(c.Id)).ToList();
            foreach (var check in repo.Checks)
            {
                check.Label = string.IsNullOrEmpty(check.Label) ? check.Id : check.Label;
                check.Part ??= "";
                check.Meaning ??= "";
                check.Detail ??= "";
                check.Extra = (check.Extra ?? []).Where(e => !string.IsNullOrEmpty(e)).ToList();
            }
        }

        return adoption;
    }

    /// <summary>"critic" for a value head (the old vault's rule: name holds critic/value, or a single action), else "policy".</summary>
    public static string BrainRole(GlobalBrainDto brain) =>
        brain.Name.Contains("critic", StringComparison.OrdinalIgnoreCase)
        || brain.Name.Contains("value", StringComparison.OrdinalIgnoreCase)
        || brain.Act == 1
            ? "critic"
            : "policy";
}
