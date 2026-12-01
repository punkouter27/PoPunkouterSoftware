using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using PoPunkouterSoftware.Shared;
using Radzen;

namespace PoPunkouterSoftware.Client;

public partial class GlobalVault
{

    private const string LocalGoldKey = "po.global.vaultGold";

    private GlobalVaultDto? _vault;
    private bool _loading = true;
    private string? _error;
    private string? _output;
    private bool _busy;

    private string _tab = "brains";
    private string _search = "";
    private string _repo = "";
    private string _socket = "";
    private bool _policies = true;
    private bool _shipped = true;
    private bool _dedupe = true;
    private bool _goldOnly;

    /// <summary>UNITE brains first (UI audit 2026-12-01): training here is UNITE-only, so the rest is one click away.</summary>
    private bool _uniteOnly = true;
    private string _sortKey = "mtime";
    private int _sortDir = -1;

    private string _bodySearch = "";
    private string _bodyRepo = "";

    private string? _importRel;
    private string _importTarget = "";
    private bool _confirmImport;

    private List<string> _repos = [];
    private List<Choice> _repoChoices = [];
    private List<Choice> _socketChoices = [];
    private List<Choice> _bodyRepoChoices = [];

    private List<Choice> RepoChoices => _repoChoices;

    private List<Choice> SocketChoices => _socketChoices;

    private List<Choice> BodyRepoChoices => _bodyRepoChoices;

    // vault_gold.json as the snapshot has it, and this browser's changes on top (null = unstarred).
    private Dictionary<string, string> _serverGold = new(StringComparer.Ordinal);
    private Dictionary<string, string?> _localGold = new(StringComparer.Ordinal);
    private bool _goldUnpushed;

    private const string ShippedRule =
        "Shipped = outside training-output folders (runs, checkpoints, ckpt, results, wandb, outputs, archive, dist). "
        + "The RL summary counts shipped policies the same way; its History report counts every shipped .onnx, critics included.";

    private static readonly string UniteSocket = $"{GlobalUniteStatus.Obs} → {GlobalUniteStatus.Act}";

    private static bool IsPolicy(GlobalVaultBrainDto brain) => brain.Role != "critic";

    private List<GlobalSocketDto> SharedSockets => _vault!.Sockets.Where(s => s.Repos.Count > 1).ToList();

    private bool IsGold(string rel) =>
        _localGold.TryGetValue(rel, out var local) ? local is not null : _serverGold.ContainsKey(rel);

    private string? GoldNoteOf(string rel) =>
        _localGold.TryGetValue(rel, out var local) ? local : _serverGold.GetValueOrDefault(rel);

    private Dictionary<string, string> EffectiveGold()
    {
        var gold = new Dictionary<string, string>(_serverGold, StringComparer.Ordinal);
        foreach (var (rel, note) in _localGold)
        {
            if (note is null)
                gold.Remove(rel);
            else
                gold[rel] = note;
        }

        return gold;
    }

    private List<GlobalVaultBrainDto> VisibleBrains
    {
        get
        {
            IEnumerable<GlobalVaultBrainDto> brains = _vault!.Brains;
            if (_uniteOnly)
                brains = brains.Where(b => b.Unite != GlobalUniteStatus.None);
            if (_policies)
                brains = brains.Where(IsPolicy);
            if (_repo.Length > 0)
                brains = brains.Where(b => b.Repo == _repo);
            if (_socket.Length > 0)
                brains = brains.Where(b => b.Socket == _socket);
            if (_shipped)
                brains = brains.Where(b => b.Shipped);
            if (_goldOnly)
                brains = brains.Where(b => IsGold(b.Rel));
            if (!string.IsNullOrWhiteSpace(_search))
            {
                var q = _search.Trim();
                brains = brains.Where(b => $"{b.Name} {b.Repo} {b.Socket} {b.Sha1} {b.Rel}".Contains(q, StringComparison.OrdinalIgnoreCase));
            }

            brains = (_sortKey, _sortDir) switch
            {
                ("name", 1) => brains.OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase),
                ("name", _) => brains.OrderByDescending(b => b.Name, StringComparer.OrdinalIgnoreCase),
                ("repo", 1) => brains.OrderBy(b => b.Repo, StringComparer.OrdinalIgnoreCase),
                ("repo", _) => brains.OrderByDescending(b => b.Repo, StringComparer.OrdinalIgnoreCase),
                ("socket", 1) => brains.OrderBy(b => b.Obs ?? 0).ThenBy(b => b.Act ?? 0),
                ("socket", _) => brains.OrderByDescending(b => b.Obs ?? 0).ThenByDescending(b => b.Act ?? 0),
                ("kb", 1) => brains.OrderBy(b => b.Kb),
                ("kb", _) => brains.OrderByDescending(b => b.Kb),
                ("copies", 1) => brains.OrderBy(b => b.Copies),
                ("copies", _) => brains.OrderByDescending(b => b.Copies),
                (_, 1) => brains.OrderBy(b => b.Modified),
                _ => brains.OrderByDescending(b => b.Modified),
            };

            // Dedupe after sorting, so the copy that survives is the first in the chosen order.
            if (_dedupe)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                brains = brains.Where(b => string.IsNullOrEmpty(b.Sha1) || seen.Add(b.Sha1));
            }

            return brains.ToList();
        }
    }

    private List<GlobalVaultModelDto> VisibleModels
    {
        get
        {
            IEnumerable<GlobalVaultModelDto> models = _vault!.Models;
            if (_bodyRepo.Length > 0)
                models = models.Where(m => m.Repo == _bodyRepo);
            if (!string.IsNullOrWhiteSpace(_bodySearch))
            {
                var q = _bodySearch.Trim();
                models = models.Where(m => $"{m.Model} {m.Name} {m.Rel}".Contains(q, StringComparison.OrdinalIgnoreCase));
            }

            return models.ToList();
        }
    }
    private static readonly Dictionary<string, string> SortColumns = new(StringComparer.Ordinal)
    {
        ["Brain"] = "name",
        ["Repo"] = "repo",
        ["Interface"] = "socket",
        ["KB"] = "kb",
        ["Updated"] = "mtime",
        ["Copies"] = "copies",
    };

    private void OnBrainHeader(DataGridCellRenderEventArgs<GlobalVaultBrainDto> args)
    {
        if (args.Column?.Title is { } title && SortColumns.TryGetValue(title, out var key))
            args.Attributes["aria-sort"] = _sortKey == key ? (_sortDir == 1 ? "ascending" : "descending") : "none";
    }

    private void Sort(string key)
    {
        _sortDir = _sortKey == key ? -_sortDir : -1;
        _sortKey = key;
    }

    private void PickSocket(string socket)
    {
        _tab = "brains";
        _socket = _socket == socket ? "" : socket;
    }

    private static string InRepo(string rel)
    {
        var slash = rel.IndexOf('/', StringComparison.Ordinal);
        return slash < 0 ? rel : rel[(slash + 1)..];
    }

    private static string Folder(string rel)
    {
        var parts = rel.Split('/');
        return parts.Length <= 2 ? "" : string.Join('/', parts[1..^1]);
    }

    // ─── stars ─────────────────────────────────────────────────────────────────

    private async Task ToggleStar(string rel)
    {
        _localGold[rel] = IsGold(rel)
            ? null
            : $"starred {DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";

        if (!Helper.IsConnected)
        {
            await SaveLocalGoldAsync();
            return;
        }

        _busy = true;
        try
        {
            var reply = await Helper.SendAsync(new LocalHelperRequest { Action = "save_config", Arg = "vault_gold", Data = GoldJson(EffectiveGold()) });
            if (reply.Ok)
            {
                // The PC's file now holds every star: fold them into the baseline.
                _serverGold = EffectiveGold();
                _localGold.Clear();
                _goldUnpushed = true;
                await SaveLocalGoldAsync();
            }
            else
            {
                await SaveLocalGoldAsync();
            }

            _output = reply.Output;
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task PushGold()
    {
        _busy = true;
        _output = "Working…";
        try
        {
            var reply = await Helper.SendAsync(new LocalHelperRequest { Action = "refresh", Push = true, NoCrawl = true });
            _output = reply.Output;
            if (reply.Ok)
                _goldUnpushed = false;
        }
        finally
        {
            _busy = false;
        }
    }

    private static JsonElement GoldJson(Dictionary<string, string> gold)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteStartObject("gold");
            foreach (var (rel, note) in gold.OrderBy(g => g.Key, StringComparer.Ordinal))
                w.WriteString(rel, note);
            w.WriteEndObject();
            w.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(stream.ToArray());
        return doc.RootElement.Clone();
    }

    private Task SaveLocalGoldAsync() =>
        Storage.SetJsonAsync(LocalGoldKey, new GlobalVaultGoldLocalDto { Gold = _localGold }, GlobalJsonContext.Default.GlobalVaultGoldLocalDto);

    private async Task LoadLocalGoldAsync()
    {
        var saved = await Storage.GetJsonAsync(LocalGoldKey, GlobalJsonContext.Default.GlobalVaultGoldLocalDto);
        _localGold = saved?.Gold is { } gold
            ? new Dictionary<string, string?>(gold, StringComparer.Ordinal)
            : new(StringComparer.Ordinal);
    }

    // ─── import ────────────────────────────────────────────────────────────────

    private void OpenImport(string rel)
    {
        _importRel = rel;
        _confirmImport = false;
        _output = null;
    }

    private async Task Import(bool dry)
    {
        if (_importRel is not { } rel || _importTarget.Length == 0)
            return;

        _confirmImport = false;
        _busy = true;
        _output = "Working…";
        try
        {
            _output = (await Helper.SendAsync(new LocalHelperRequest { Action = "vault_import", Brain = rel, Target = _importTarget, Dry = dry })).Output;
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task CopyImport(string rel)
    {
        var command = $"python scripts\\global\\vault_import.py \"{rel}\" <TargetRepo> --dry-run";
        var copied = await Clipboard.CopyAsync(command);

        _output = copied
            ? $"Copied. Run it from the PoPunkouterSoftware folder with a target repo, then without --dry-run to copy:\n{command}"
            : $"Copy failed. The command:\n{command}";
    }

    protected override async Task OnInitializedAsync()
    {
        // ?repo=PoBox (from the RL summary) opens the grid on that repo.
        var match = System.Text.RegularExpressions.Regex.Match(new Uri(Nav.Uri).Query, @"[?&]repo=([^&]+)");
        var wanted = match.Success ? Uri.UnescapeDataString(match.Groups[1].Value) : "";
        await LoadAsync();
        if (wanted.Length > 0 && _repos.Contains(wanted, StringComparer.Ordinal))
        {
            _repo = wanted;
            _uniteOnly = false; // a repo link means "that repo's brains", whatever their interface
        }
    }

    /// <summary>Loads the page's data; the error banner's Retry calls it again.</summary>
    private async Task LoadAsync()
    {
        _loading = true;
        _error = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            _vault = await Api.GetGlobalVaultAsync(cts.Token);
            if (_vault is not null)
            {
                _repos = _vault.Brains.Select(b => b.Repo).Distinct().Order(StringComparer.OrdinalIgnoreCase).ToList();
                _repoChoices = [new("", "All repos"), .. _repos.Select(r => new Choice(r, r))];
                _socketChoices = [new("", "All interfaces"), .. _vault.Sockets.Select(s => new Choice(s.Socket, $"{s.Socket} ({s.Count})"))];
                _bodyRepoChoices =
                [
                    new("", "All repos"),
                    .. _vault.Models.Select(m => m.Repo).Distinct().Order(StringComparer.OrdinalIgnoreCase).Select(r => new Choice(r, r)),
                ];
                _serverGold = _vault.Brains.Where(b => b.Gold)
                    .GroupBy(b => b.Rel, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.First().GoldNote ?? "starred", StringComparer.Ordinal);
            }

            await LoadLocalGoldAsync();
        }
        catch (Exception ex)
        {
            _error = FriendlyError.Describe(ex);
        }
        finally
        {
            _loading = false;
        }
    }
}
