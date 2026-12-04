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

        return gallery;
    }

    /// <summary>The gallery entry of the brain whose policy hash is <paramref name="sha256"/>, or null.</summary>
    public GlobalUniteGalleryBrainDto? FindGalleryBrain(string sha256) =>
        LoadUniteGallery().Creatures
            .SelectMany(c => c.Brains)
            .FirstOrDefault(b => string.Equals(b.PolicySha256, sha256, StringComparison.OrdinalIgnoreCase));


    public GlobalBrainsDto LoadBrains()
    {
        var brains = Load("brains.json", GlobalCrawlerJsonContext.Default.GlobalBrainsDto, static () => new GlobalBrainsDto());
        brains.Brains = (brains.Brains ?? []).Where(b => b is not null && !string.IsNullOrEmpty(b.PolicySha256)).ToList();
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

    /// <summary>The generated RL reports, by the name the API takes. Nothing else is ever served.</summary>

    public GlobalVaultDto LoadVault()
    {
        var fleet = LoadFleet();
        var gold = Load(Path.Combine("config", "vault_gold.json"), GlobalCrawlerJsonContext.Default.GlobalVaultGoldFileDto,
            static () => new GlobalVaultGoldFileDto()).Gold ?? [];

        var published = LoadUnite().Brains;
        var brains = new List<GlobalVaultBrainDto>();
        var models = new List<GlobalVaultModelDto>();
        var repos = fleet.Repos.Values.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();

        // As the old vault: copies by content, and which repos run a POLICY on each socket.
        var shaCount = repos.SelectMany(r => r.Onnx)
            .Where(b => b.Sha1 is { Length: > 0 })
            .GroupBy(b => b.Sha1!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var socketRepos = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var repo in repos)
        {
            foreach (var b in repo.Onnx.Where(b => b.Obs is > 0 && b.Act is > 0 && BrainRole(b) == "policy"))
            {
                var socket = Socket(b.Obs, b.Act);
                if (!socketRepos.TryGetValue(socket, out var set))
                    socketRepos[socket] = set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                set.Add(repo.Name);
            }
        }

        foreach (var repo in repos)
        {
            foreach (var b in repo.Onnx)
            {
                var note = GoldNote(gold, b.Rel) ?? GoldNote(gold, b.Name)
                    ?? (b.Sha1 is { Length: > 0 } sha ? GoldNote(gold, sha) : null);
                var socket = Socket(b.Obs, b.Act);
                brains.Add(new GlobalVaultBrainDto
                {
                    Repo = repo.Name,
                    Name = b.Name,
                    Rel = b.Rel,
                    Kb = b.Kb,
                    Shipped = b.Shipped,
                    Gold = note is not null,
                    GoldNote = note,
                    Obs = b.Obs,
                    Act = b.Act,
                    Socket = socket,
                    Modified = DateTimeOffset.FromUnixTimeSeconds(b.Mtime),
                    Sha1 = b.Sha1,
                    Opset = b.Opset,
                    Role = BrainRole(b),
                    Stack = repo.RlStack,
                    Copies = b.Sha1 is { Length: > 0 } s1 && shaCount.TryGetValue(s1, out var copies) ? copies : 1,
                    Fits = socketRepos.TryGetValue(socket, out var fits)
                        ? fits.Where(r => !string.Equals(r, repo.Name, StringComparison.OrdinalIgnoreCase)).ToList()
                        : [],
                    Io = BrainIo(b),
                    Url = GitHubFileUrl(repo, b.Rel),
                    Unite = GlobalUniteStatus.Of(repo.Name, b.Name, b.Obs, b.Act, published),
                });
            }

            foreach (var m in repo.Mjcf)
            {
                models.Add(new GlobalVaultModelDto
                {
                    Repo = repo.Name,
                    Name = m.Name,
                    Rel = m.Rel,
                    Model = m.Model,
                    Bodies = m.Bodies,
                    Joints = m.Joints,
                    Actuators = m.Actuators,
                    Timestep = m.Timestep,
                    FreeJoints = m.FreeJoints,
                    Url = GitHubFileUrl(repo, m.Rel),
                });
            }
        }

        var sockets = brains
            .GroupBy(b => new { b.Socket, Obs = b.Obs ?? 0, Act = b.Act ?? 0 })
            .Select(g => new GlobalSocketDto
            {
                Socket = g.Key.Socket,
                Obs = g.Key.Obs,
                Act = g.Key.Act,
                Count = g.Count(),
                Repos = socketRepos.TryGetValue(g.Key.Socket, out var set) ? set.ToList() : [],
            })
            .OrderByDescending(s => s.Repos.Count)
            .ThenByDescending(s => s.Count)
            .ThenBy(s => s.Socket, StringComparer.Ordinal)
            .ToList();

        return new GlobalVaultDto
        {
            BrainCount = brains.Count,
            GoldCount = brains.Count(b => b.Gold),
            ModelCount = models.Count,
            Sockets = sockets,
            Brains = brains
                .OrderBy(b => b.Repo, StringComparer.OrdinalIgnoreCase)
                .ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            Models = models,
        };
    }

    /// <summary>"critic" for a value head (the old vault's rule: name holds critic/value, or a single action), else "policy".</summary>
    public static string BrainRole(GlobalBrainDto brain) =>
        brain.Name.Contains("critic", StringComparison.OrdinalIgnoreCase)
        || brain.Name.Contains("value", StringComparison.OrdinalIgnoreCase)
        || brain.Act == 1
            ? "critic"
            : "policy";

    /// <summary>A vault_gold.json entry's note, or null when the path is not starred (false, null or absent).</summary>
    private static string? GoldNote(Dictionary<string, JsonElement> gold, string key)
    {
        if (!gold.TryGetValue(key, out var value))
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.True => "starred",
            JsonValueKind.String => value.GetString() is { Length: > 0 } note ? note : "starred",
            _ => null,
        };
    }

    /// <summary>"obs [batch, 103] → actions [batch, 21], value [batch, 1]" from the crawler's [name, dims] pairs.</summary>
    private static string? BrainIo(GlobalBrainDto brain)
    {
        static string Dim(JsonElement d) => d.ValueKind == JsonValueKind.String ? d.GetString() ?? "" : d.ToString();

        static string Side(List<JsonElement> tensors) => string.Join(", ", tensors.Select(t =>
        {
            if (t.ValueKind != JsonValueKind.Array || t.GetArrayLength() == 0)
                return t.ToString();

            var name = Dim(t[0]);
            var dims = t.GetArrayLength() > 1 && t[1].ValueKind == JsonValueKind.Array
                ? $" [{string.Join(", ", t[1].EnumerateArray().Select(Dim))}]"
                : "";
            return name + dims;
        }));

        return brain.Inputs.Count == 0 && brain.Outputs.Count == 0
            ? null
            : $"{Side(brain.Inputs)} → {Side(brain.Outputs)}";
    }

    /// <summary>Workspace-relative path (<c>PoBox/Assets/x.onnx</c>) → the file on GitHub, or null without a remote.</summary>
    public static string? GitHubFileUrl(GlobalRepoDto repo, string rel)
    {
        var slug = repo.Git.Slug is { Length: > 0 } s
            ? s
            : repo.Git.Remote?.Trim().TrimEnd('/')
                .Replace("https://github.com/", "", StringComparison.OrdinalIgnoreCase)
                .Replace(".git", "", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(slug) || slug.Contains(':', StringComparison.Ordinal))
            return null;

        var inRepo = rel.StartsWith(repo.Name + "/", StringComparison.OrdinalIgnoreCase) ? rel[(repo.Name.Length + 1)..] : rel;
        return $"https://github.com/{slug}/blob/HEAD/{string.Join('/', inRepo.Split('/').Select(Uri.EscapeDataString))}";
    }

}
