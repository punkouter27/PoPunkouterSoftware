using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>Where the browser stands with the helper running on the owner's PC.</summary>
public enum LocalHelperState
{
    /// <summary>Not asked yet.</summary>
    Unknown,

    /// <summary>Nothing answers on 127.0.0.1:5050: the helper is not running, or this is not the PC.</summary>
    Offline,

    /// <summary>The helper answers but this browser has no (or a wrong) token.</summary>
    NeedsToken,

    /// <summary>Token accepted: the buttons that act on the PC work.</summary>
    Connected,
}

/// <summary>
/// Talks to <c>scripts/global/local_helper.py</c> on <c>http://127.0.0.1:5050</c>.
/// </summary>
/// <remarks>
/// The site runs in Azure and cannot reach the owner's PC, so everything that must happen
/// there (open a repo in VS Code, launch the GPU queue, send a job to the cloud GPU, refresh
/// the snapshot) goes from the browser straight to a helper on the same machine. The helper
/// only accepts this site's origin and a token the owner pastes once; the token lives in this
/// browser's localStorage (kept across tabs, owner's call 2026-11-28) and is never sent to the site. Away from the PC the helper is simply
/// <see cref="LocalHelperState.Offline"/> and the buttons are not shown.
/// </remarks>
public sealed class LocalHelperClient(BrowserStorageService storage) : IDisposable
{
    public const string BaseUrl = "http://127.0.0.1:5050";
    public const string TokenStorageKey = "po.localHelper.token";
    public const string TokenHeader = "X-Po-Helper-Token";

    private readonly HttpClient _http = new() { BaseAddress = new Uri(BaseUrl), Timeout = TimeSpan.FromMinutes(4) };
    private string? _token;
    private bool _tokenLoaded;

    public LocalHelperState State { get; private set; } = LocalHelperState.Unknown;

    /// <summary>The workspace folder the helper reported, once connected.</summary>
    public string? Workspace { get; private set; }

    public bool IsConnected => State == LocalHelperState.Connected;

    /// <summary>How long an unanswered ping is remembered across page loads (localStorage).</summary>
    public static readonly TimeSpan OfflineMemory = TimeSpan.FromMinutes(10);

    public const string OfflineUntilKey = "po.localHelper.offlineUntil";

    /// <summary>
    /// The quiet check a page makes on load: skipped while a recent ping found nothing, so reloading the PC-action
    /// pages with the helper stopped does not log a refused connection every time (UI audit 2026-12-01). The
    /// "try again" button calls <see cref="ConnectAsync"/>, which always pings.
    /// </summary>
    public async Task<LocalHelperState> AutoConnectAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        if (State != LocalHelperState.Unknown)
            return State;

        if (long.TryParse(await storage.GetStringAsync(OfflineUntilKey, ct), out var until) && now.ToUnixTimeMilliseconds() < until)
            return State = LocalHelperState.Offline;

        return await ConnectAsync(ct);
    }

    public async Task<LocalHelperState> ConnectAsync(CancellationToken ct = default)
    {
        var state = await PingAsync(ct);
        if (state == LocalHelperState.Offline)
            await storage.SetStringAsync(OfflineUntilKey, DateTimeOffset.UtcNow.Add(OfflineMemory).ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
        else
            await storage.RemoveAsync(OfflineUntilKey, ct);
        return state;
    }

    private async Task<LocalHelperState> PingAsync(CancellationToken ct)
    {
        await LoadTokenAsync();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/ping");
            AddToken(request);
            using var response = await _http.SendAsync(request, timeout.Token);
            var reply = response.IsSuccessStatusCode
                ? await response.Content.ReadFromJsonAsync(GlobalJsonContext.Default.LocalHelperResult, timeout.Token)
                : null;
            Workspace = reply is { Authorized: true } ? reply.Output : null;
            State = reply switch
            {
                { Ok: true, Authorized: true } => LocalHelperState.Connected,
                { Ok: true } => LocalHelperState.NeedsToken,
                _ => LocalHelperState.Offline,
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            State = LocalHelperState.Offline;
        }

        return State;
    }

    public async Task<LocalHelperState> SaveTokenAsync(string token, CancellationToken ct = default)
    {
        _token = token.Trim();
        _tokenLoaded = true;
        await storage.SetStringAsync(TokenStorageKey, _token, ct);
        return await ConnectAsync(ct);
    }

    public async Task ClearTokenAsync(CancellationToken ct = default)
    {
        _token = null;
        _tokenLoaded = true;
        Workspace = null;
        State = LocalHelperState.NeedsToken;
        await storage.RemoveAsync(TokenStorageKey, ct);
    }

    public async Task<LocalHelperResult> SendAsync(LocalHelperRequest request, CancellationToken ct = default)
    {
        await LoadTokenAsync();
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, "/api/action")
            {
                Content = JsonContent.Create(request, GlobalJsonContext.Default.LocalHelperRequest),
            };
            AddToken(message);
            using var response = await _http.SendAsync(message, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                State = LocalHelperState.NeedsToken;
                return new LocalHelperResult { Output = "This PC's helper did not accept the token. Paste it again." };
            }

            var reply = await response.Content.ReadFromJsonAsync(GlobalJsonContext.Default.LocalHelperResult, ct);
            return reply ?? new LocalHelperResult { Output = $"The helper answered {(int)response.StatusCode} with no body." };
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            State = LocalHelperState.Offline;
            return new LocalHelperResult
            {
                Output = "The helper on this PC is not answering. Start scripts\\global\\start_local_helper.bat and try again.",
            };
        }
    }

    private async Task LoadTokenAsync()
    {
        if (_tokenLoaded)
            return;

        _tokenLoaded = true;
        _token = await storage.GetStringAsync(TokenStorageKey);
    }

    private void AddToken(HttpRequestMessage request)
    {
        if (!string.IsNullOrWhiteSpace(_token))
            request.Headers.TryAddWithoutValidation(TokenHeader, _token);
    }

    public void Dispose() => _http.Dispose();
}
