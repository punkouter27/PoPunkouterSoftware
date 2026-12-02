using System.Text.Json;
using Microsoft.Playwright;

namespace PoPunkouterSoftware.E2EUI;

/// <summary>
/// The training queue planner and the brain vault in a real browser. The local helper is a Playwright
/// route (as in GlobalUiTests), so nothing runs on the machine: these tests prove what the pages
/// send — job ids, hours and brain paths, never a command — and that the planner and stars work
/// without the helper too.
/// </summary>
public class GlobalStationUiTestsB : IAsyncLifetime
{
    private const string HelperToken = "browser-test-token-0123456789abcdef";
    private static readonly string BaseUrl = LiveApp.BaseUrl;
    private static readonly string[] IdAndHours = ["hours", "id"];

    private IPlaywright _pw = null!;
    private IBrowser _browser = null!;
    private readonly List<PlaywrightErrorGuard> _guards = [];
    private readonly List<JsonElement> _actions = [];

    public async Task InitializeAsync()
    {
        _pw = await Playwright.CreateAsync();
        _browser = await _pw.Chromium.LaunchAsync(new()
        {
            Headless = Environment.GetEnvironmentVariable("HEADED") != "1",
            Channel = Environment.GetEnvironmentVariable("BROWSER_CHANNEL"),
        });
    }

    public async Task DisposeAsync()
    {
        foreach (var guard in _guards)
            await guard.DisposeAsync();
        await _browser.DisposeAsync();
        _pw.Dispose();
    }

    private async Task<(IBrowserContext Context, IPage Page)> NewPageAsync(bool connected, int width = 1440, int height = 1000, bool isMobile = false)
    {
        var context = await _browser.NewContextAsync(new()
        {
            ViewportSize = new() { Width = width, Height = height },
            IsMobile = isMobile,
            HasTouch = isMobile,
            AcceptDownloads = true,
        });
        await GlobalPlaywrightHelper.RouteFakeUserAsync(context, BaseUrl);
        await GlobalPlaywrightHelper.StubLocalHelperAsync(context, HelperToken, connected, _actions);

        var page = await context.NewPageAsync();
        _guards.Add(PlaywrightErrorGuard.Watch(page));
        return (context, page);
    }

    private static async Task CaptureAsync(IPage page, string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), "popunkoutersoftware-e2eui-shots");
        Directory.CreateDirectory(dir);
        await page.ScreenshotAsync(new() { Path = Path.Combine(dir, name), FullPage = false });
    }

    private static async Task<int> SidewaysOverflowAsync(IPage page) =>
        await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");

    private static void SendsNoCommands(JsonElement sent)
    {
        var raw = sent.GetRawText();
        raw.Should().NotContain("\"command\"", "the helper takes every command from its own catalog");
        raw.Should().NotContain("\"cwd\"");
    }

    // ─── Training queue ──────────────────────────────────────────────────────────

    private async Task Queue_Planner_WorksWithoutTheHelper_PersistsAndDownloads()
    {
        var (context, page) = await NewPageAsync(connected: false);
        // "Start on this PC…" follows the server's localTrainingAvailable (this app on the PC, beside the repo's
        // run_gpu_queue.ps1), not the helper: a dev server on the PC really can start training. Pin it to "cannot" so
        // this test means the same on a dev server and on a temp publish.
        await page.RouteAsync("**/api/global/queue", async route =>
        {
            var resp = await route.FetchAsync();
            var body = (await resp.TextAsync()).Replace("\"localTrainingAvailable\":true", "\"localTrainingAvailable\":false");
            await route.FulfillAsync(new() { Status = 200, ContentType = "application/json", Body = body });
        });
        await page.GotoAsync($"{BaseUrl}/global/queue", new() { WaitUntil = WaitUntilState.NetworkIdle });

        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Jobs on this PC" })).ToBeVisibleAsync(new() { Timeout = 40_000 });
        // Simplified after the UI audit (2026-12-01): no top-10 ranking, no tiles, no running-training table
        // (that is on Progress now); tonight's queue is folded until it has jobs.
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Level = 1 })).ToHaveTextAsync("Training queue");
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Running training" })).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator(".queue-urg")).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator("main .global-kpis")).ToHaveCountAsync(0);
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Past queue runs" })).ToBeVisibleAsync();

        var adds = page.Locator(".queue-catalog button.queue-add");
        await adds.First.ClickAsync();
        await adds.Nth(await adds.CountAsync() > 1 ? 1 : 0).ClickAsync();
        var items = page.Locator(".queue-item");
        await Assertions.Expect(items).ToHaveCountAsync(2);
        await Assertions.Expect(page.Locator(".queue-eta")).ToContainTextAsync("ends around");

        var secondName = await items.Nth(1).Locator(".queue-item-name strong").InnerTextAsync();
        await items.Nth(1).GetByRole(AriaRole.Button, new() { NameRegex = new("^Move .* up$") }).ClickAsync();
        (await items.Nth(0).Locator(".queue-item-name strong").InnerTextAsync()).Should().EndWith(secondName[3..]);

        await items.Nth(0).Locator(".rz-numeric input").FillAsync("2.5");
        await items.Nth(0).Locator(".rz-numeric input").PressAsync("Tab");

        var download = await page.RunAndWaitForDownloadAsync(() =>
            page.GetByRole(AriaRole.Button, new() { Name = "Download queue JSON" }).ClickAsync());
        download.SuggestedFilename.Should().Be("tonight.json");
        var file = Path.Combine(Path.GetTempPath(), $"po-queue-{Guid.NewGuid():N}.json");
        await download.SaveAsAsync(file);
        using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(file)))
        {
            var jobs = doc.RootElement.GetProperty("jobs").EnumerateArray().ToList();
            jobs.Should().HaveCount(2);
            jobs[0].GetProperty("hours").GetDouble().Should().Be(2.5);
            jobs[0].GetProperty("command").GetString().Should().NotBeNullOrEmpty("the downloaded file is what run_gpu_queue.ps1 reads");
            doc.RootElement.GetProperty("cool_temp").GetInt32().Should().Be(70);
        }

        File.Delete(file);

        // This PC cannot train (pinned above): nothing to start, and nothing was sent.
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Start on this PC…" })).ToHaveCountAsync(0);
        _actions.Should().BeEmpty();

        // The plan survives a reload (localStorage), and ✕ removes an item.
        await page.ReloadAsync(new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page.Locator(".queue-item")).ToHaveCountAsync(2, new() { Timeout = 40_000 });
        await page.Locator(".queue-item").Nth(1).GetByRole(AriaRole.Button, new() { NameRegex = new("^Remove ") }).ClickAsync();
        await Assertions.Expect(page.Locator(".queue-item")).ToHaveCountAsync(1);
        await CaptureAsync(page, "global-queue-planner-desktop.png");
        (await SidewaysOverflowAsync(page)).Should().BeLessThanOrEqualTo(1);
        await context.CloseAsync();
    }

    private async Task Queue_Connected_SaveAndLaunchSendOnlyIdsAndHours()
    {
        var (context, page) = await NewPageAsync(connected: true);
        await page.RouteAsync("**/api/global/queue", async route =>
        {
            var resp = await route.FetchAsync();
            var body = (await resp.TextAsync()).Replace("\"localTrainingAvailable\":false", "\"localTrainingAvailable\":true");
            await route.FulfillAsync(new() { Status = 200, ContentType = "application/json", Body = body });
        });
        await page.RouteAsync("**/api/global/train/local", async route =>
        {
            _actions.Add(JsonDocument.Parse(route.Request.PostData ?? "{}").RootElement.Clone());
            await route.FulfillAsync(new()
            {
                Status = 200,
                ContentType = "application/json",
                Body = """{"ok": true, "output": "helper reply: done"}""",
            });
        });
        await page.GotoAsync($"{BaseUrl}/global/queue", new() { WaitUntil = WaitUntilState.NetworkIdle });

        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Save on this PC" })).ToBeVisibleAsync(new() { Timeout = 40_000 });
        var adds = page.Locator(".queue-catalog button.queue-add");
        await adds.First.ClickAsync();
        await adds.Nth(await adds.CountAsync() > 2 ? 2 : 0).ClickAsync();

        await page.GetByRole(AriaRole.Button, new() { Name = "Save on this PC" }).ClickAsync();
        await Assertions.Expect(page.Locator(".global-output")).ToContainTextAsync("helper reply: done");
        var save = _actions.Should().ContainSingle().Subject;
        save.GetProperty("saveOnly").GetBoolean().Should().BeTrue();
        save.GetProperty("jobs").GetArrayLength().Should().Be(2);
        SendsNoCommands(save);

        await page.GetByRole(AriaRole.Button, new() { Name = "Start on this PC…" }).ClickAsync();
        _actions.Should().HaveCount(1, "arming the confirmation sends nothing");
        await page.GetByRole(AriaRole.Button, new() { NameRegex = new("^Yes, start 2 job") }).ClickAsync();
        await Assertions.Expect(page.Locator(".global-output")).ToContainTextAsync("helper reply: done");

        var launch = _actions[^1];
        launch.GetProperty("saveOnly").GetBoolean().Should().BeFalse();
        launch.TryGetProperty("dry", out var dry).Should().BeTrue();
        dry.GetBoolean().Should().BeFalse();
        launch.GetProperty("name").GetString().Should().Be("tonight");
        launch.GetProperty("coolTemp").GetInt32().Should().Be(70);
        launch.GetProperty("jobs").EnumerateArray().Should().OnlyContain(j =>
            j.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).SequenceEqual(IdAndHours));
        SendsNoCommands(launch);
        await context.CloseAsync();
    }

    private async Task Phone_NoSidewaysScroll(string path)
    {
        var (context, page) = await NewPageAsync(connected: true, 390, 844, isMobile: true);
        await page.GotoAsync($"{BaseUrl}{path}", new() { WaitUntil = WaitUntilState.NetworkIdle });

        var ready = path.EndsWith("queue", StringComparison.Ordinal) ? ".queue-catalog" : ".app-kpi";
        await Assertions.Expect(page.Locator(ready).First).ToBeVisibleAsync(new() { Timeout = 40_000 });
        if (path.EndsWith("queue", StringComparison.Ordinal))
            await page.Locator(".queue-catalog button.queue-add").First.ClickAsync();
        (await SidewaysOverflowAsync(page)).Should().BeLessThanOrEqualTo(1, $"{path} must not scroll sideways on a phone");
        await CaptureAsync(page, $"global-{path.Split('/')[^1]}-mobile.png");
        await context.CloseAsync();
    }

    // ─── Brain vault ───────────────────────────────────────────────────────────

    private async Task Vault_SocketCardsFilter_AndBodiesTabLists()
    {
        var (context, page) = await NewPageAsync(connected: false);
        await page.GotoAsync($"{BaseUrl}/global/vault", new() { WaitUntil = WaitUntilState.NetworkIdle });

        var rows = page.Locator(".vault-table tbody tr");
        await Assertions.Expect(rows.First).ToBeVisibleAsync(new() { Timeout = 40_000 });
        (await page.Locator(".app-kpi").CountAsync()).Should().Be(4);
        // UNITE brains first (UI audit 2026-12-01); the socket cards below need every brain.
        var uniteTags = await page.Locator(".vault-table tbody tr .global-tag").AllInnerTextsAsync();
        uniteTags.Should().NotBeEmpty().And.OnlyContain(t => t == "UNITE portable" || t == "UNITE dev");
        await page.GetByText("All brains", new() { Exact = true }).ClickAsync();
        await Assertions.Expect(page.Locator(".vault-table thead", new() { HasText = "UNITE" })).ToHaveCountAsync(1);
        var tags = await page.Locator(".vault-table tbody tr .global-tag").AllInnerTextsAsync();
        tags.Should().NotBeEmpty().And.OnlyContain(t => t == "UNITE portable" || t == "UNITE dev" || t == "Not UNITE");
        var before = await rows.CountAsync();

        var card = page.Locator(".vault-sockcard").First;
        await Assertions.Expect(card).ToBeVisibleAsync();
        var socket = (await card.Locator(".vault-sock").InnerTextAsync()).Trim();
        await card.ClickAsync();
        await Assertions.Expect(RadzenUi.Label(page.Locator(".vault-socket"))).ToContainTextAsync(socket);
        var sockets = await page.Locator(".vault-table tbody tr .vault-sock").AllInnerTextsAsync();
        sockets.Should().NotBeEmpty().And.OnlyContain(s => s.Trim() == socket);
        (await rows.CountAsync()).Should().BeLessThanOrEqualTo(before);
        await CaptureAsync(page, "global-vault-desktop.png");

        // Critics are hidden until "policies only" (under "More filters") is cleared.
        await RadzenUi.PickAsync(page, page.Locator(".vault-socket"), "All interfaces");
        var policiesOnly = await rows.CountAsync();
        await page.Locator(".vault-more summary").ClickAsync();
        await page.Locator("label[for='vault-policies']").ClickAsync();
        (await rows.CountAsync()).Should().BeGreaterThanOrEqualTo(policiesOnly);

        await page.GetByRole(AriaRole.Tab, new() { Name = "Bodies (MJCF)" }).ClickAsync();
        await Assertions.Expect(page.Locator(".vault-bodies")).ToHaveCountAsync(1);
        await page.GetByLabel("Search bodies").FillAsync("g1");
        await Assertions.Expect(page.Locator("tbody tr").First).ToBeVisibleAsync();
        await context.CloseAsync();
    }

    private async Task Vault_OpensFilteredToTheRepoTheRlSummaryLinked()
    {
        var (context, page) = await NewPageAsync(connected: false);
        await page.GotoAsync($"{BaseUrl}/global/vault?repo=PoBox", new() { WaitUntil = WaitUntilState.NetworkIdle });

        var rows = page.Locator(".vault-table tbody tr");
        await Assertions.Expect(rows.First).ToBeVisibleAsync(new() { Timeout = 40_000 });
        await Assertions.Expect(RadzenUi.Label(page.Locator(".vault-repo"))).ToContainTextAsync("PoBox");
        await context.CloseAsync();
    }

    private async Task Vault_WithoutTheHelper_StarsStayInTheBrowser()
    {
        var (context, page) = await NewPageAsync(connected: false);
        await page.GotoAsync($"{BaseUrl}/global/vault", new() { WaitUntil = WaitUntilState.NetworkIdle });

        var star = page.Locator(".vault-table tbody tr").First.Locator(".vault-star");
        await Assertions.Expect(star).ToBeVisibleAsync(new() { Timeout = 40_000 });
        var label = await star.GetAttributeAsync("aria-label");
        await star.ClickAsync();
        await Assertions.Expect(page.Locator($".vault-star[aria-label='{label}']")).ToHaveAttributeAsync("aria-pressed", "true");
        // Without the helper, Import… offers the command to copy instead of a target repo.
        await page.Locator(".vault-table tbody tr").First.GetByRole(AriaRole.Button, new() { NameRegex = new("^Import ") }).ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Copy the import command" })).ToBeVisibleAsync();
        _actions.Should().BeEmpty();

        await page.ReloadAsync(new() { WaitUntil = WaitUntilState.NetworkIdle });
        await Assertions.Expect(page.Locator($".vault-star[aria-label='{label}']")).ToHaveAttributeAsync("aria-pressed", "true", new() { Timeout = 40_000 });
        await context.CloseAsync();
    }

    private async Task Vault_Connected_StarSavesGoldAndImportSendsThePathOnly()
    {
        var (context, page) = await NewPageAsync(connected: true);
        await page.GotoAsync($"{BaseUrl}/global/vault", new() { WaitUntil = WaitUntilState.NetworkIdle });

        await Assertions.Expect(page.GetByText("This PC is connected")).ToBeVisibleAsync(new() { Timeout = 40_000 });
        var firstRow = page.Locator(".vault-table tbody tr").First;
        var rel = await firstRow.Locator("td").Nth(1).Locator("[title]").First.GetAttributeAsync("title");
        rel.Should().NotBeNullOrEmpty();

        await firstRow.Locator(".vault-star").ClickAsync();
        await Assertions.Expect(page.Locator(".global-output")).ToContainTextAsync("helper reply: done");
        var save = _actions.Should().ContainSingle().Subject;
        save.GetProperty("action").GetString().Should().Be("save_config");
        save.GetProperty("arg").GetString().Should().Be("vault_gold");
        save.GetProperty("data").GetProperty("gold").TryGetProperty(rel!, out _).Should().BeTrue();

        await page.GetByRole(AriaRole.Button, new() { Name = "Push to the live site" }).ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Push to the live site" })).ToHaveCountAsync(0);
        var push = _actions[^1];
        push.GetProperty("action").GetString().Should().Be("refresh");
        push.GetProperty("push").GetBoolean().Should().BeTrue();
        push.GetProperty("noCrawl").GetBoolean().Should().BeTrue();

        await firstRow.GetByRole(AriaRole.Button, new() { NameRegex = new("^Import ") }).ClickAsync();
        var target = page.Locator(".vault-import .vault-import-target");
        await RadzenUi.PickAsync(page, target, 0);
        var targetRepo = (await RadzenUi.Label(target).InnerTextAsync()).Trim();
        await page.GetByRole(AriaRole.Button, new() { Name = "Check fit (copies nothing)" }).ClickAsync();
        await Assertions.Expect(page.Locator(".global-output")).ToContainTextAsync("helper reply: done");

        var check = _actions[^1];
        check.GetProperty("action").GetString().Should().Be("vault_import");
        check.GetProperty("brain").GetString().Should().Be(rel);
        check.GetProperty("target").GetString().Should().Be(targetRepo);
        check.GetProperty("dry").GetBoolean().Should().BeTrue();
        SendsNoCommands(check);

        // A real copy takes a second, explicit click.
        var count = _actions.Count;
        await page.GetByRole(AriaRole.Button, new() { Name = "Copy…" }).ClickAsync();
        _actions.Should().HaveCount(count);
        await page.GetByRole(AriaRole.Button, new() { Name = $"Yes, copy it into {targetRepo}" }).ClickAsync();
        await Assertions.Expect(page.Locator(".global-output")).ToContainTextAsync("helper reply: done");
        _actions[^1].GetProperty("dry").GetBoolean().Should().BeFalse();
        await context.CloseAsync();
    }

    // ─── Brain store ───────────────────────────────────────────────────────────

    private async Task Brains_Phone_BacklogAndStore_FetchSendsShaAndRepoOnly()
    {
        var (context, page) = await NewPageAsync(connected: true, 390, 844, isMobile: true);
        await page.GotoAsync($"{BaseUrl}/global/brains", new() { WaitUntil = WaitUntilState.NetworkIdle });

        await Assertions.Expect(page.GetByText("This PC is connected")).ToBeVisibleAsync(new() { Timeout = 40_000 });
        // The R1 skills list moved to Behaviours (UI audit 2026-12-01): the store comes first.
        await Assertions.Expect(page.Locator(".brains-skill")).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator(".brains-brain").First).ToBeVisibleAsync(new() { Timeout = 40_000 });
        await Assertions.Expect(RadzenUi.Label(page.Locator(".brains-select"))).ToContainTextAsync("unitree_r1_a5");

        var brain = page.Locator(".brains-brain").Filter(new() { Has = page.GetByRole(AriaRole.Button, new() { NameRegex = new("^Copy .+ into a repo$") }) }).First;
        var sha = await brain.Locator(".global-mono[title]").GetAttributeAsync("title");
        sha.Should().MatchRegex("^[0-9a-f]{64}$");
        await brain.GetByRole(AriaRole.Button, new() { NameRegex = new("^Copy .+ into a repo$") }).ClickAsync();
        await RadzenUi.PickAsync(page, page.Locator(".brains-target"), 0);
        var targetRepo = (await RadzenUi.Label(page.Locator(".brains-target")).InnerTextAsync()).Trim();
        (await SidewaysOverflowAsync(page)).Should().BeLessThanOrEqualTo(1, "/global/brains must not scroll sideways on a phone");
        await CaptureAsync(page, "global-brains-mobile.png");

        await page.GetByRole(AriaRole.Button, new() { Name = "Check (copies nothing)" }).ClickAsync();
        await Assertions.Expect(page.Locator(".global-output")).ToContainTextAsync("helper reply: done");
        var check = _actions[^1];
        check.GetProperty("action").GetString().Should().Be("brain_fetch");
        check.GetProperty("brain").GetString().Should().Be(sha);
        check.GetProperty("target").GetString().Should().Be(targetRepo);
        check.GetProperty("dry").GetBoolean().Should().BeTrue();
        check.TryGetProperty("dest", out _).Should().BeFalse("the helper fixes the destination");
        SendsNoCommands(check);

        // A real fetch takes a second, explicit click.
        var count = _actions.Count;
        await page.GetByRole(AriaRole.Button, new() { Name = "Copy…" }).ClickAsync();
        _actions.Should().HaveCount(count);
        await page.GetByRole(AriaRole.Button, new() { Name = $"Yes, fetch it into {targetRepo}/unite_brains" }).ClickAsync();
        await Assertions.Expect(page.Locator(".global-output")).ToContainTextAsync("helper reply: done");
        _actions[^1].GetProperty("dry").GetBoolean().Should().BeFalse();
        await context.CloseAsync();
    }

    [LiveAppFact]
    public async Task GlobalStationUiTestsB_Group01()
    {
        await Step.RunAsync("Queue_Planner_WorksWithoutTheHelper_PersistsAndDownloads", () => Queue_Planner_WorksWithoutTheHelper_PersistsAndDownloads());
        _actions.Clear();
        await Step.RunAsync("Queue_Connected_SaveAndLaunchSendOnlyIdsAndHours", () => Queue_Connected_SaveAndLaunchSendOnlyIdsAndHours());
        _actions.Clear();
        await Step.RunAsync("Phone_NoSidewaysScroll", () => Phone_NoSidewaysScroll("/global/queue"));
        _actions.Clear();
        await Step.RunAsync("Phone_NoSidewaysScroll", () => Phone_NoSidewaysScroll("/global/vault"));
    }

    [LiveAppFact]
    public async Task GlobalStationUiTestsB_Group02()
    {
        await Step.RunAsync("Vault_SocketCardsFilter_AndBodiesTabLists", () => Vault_SocketCardsFilter_AndBodiesTabLists());
        _actions.Clear();
        await Step.RunAsync("Vault_OpensFilteredToTheRepoTheRlSummaryLinked", () => Vault_OpensFilteredToTheRepoTheRlSummaryLinked());
        _actions.Clear();
        await Step.RunAsync("Vault_WithoutTheHelper_StarsStayInTheBrowser", () => Vault_WithoutTheHelper_StarsStayInTheBrowser());
    }

    [LiveAppFact]
    public async Task GlobalStationUiTestsB_Group03()
    {
        await Step.RunAsync("Vault_Connected_StarSavesGoldAndImportSendsThePathOnly", () => Vault_Connected_StarSavesGoldAndImportSendsThePathOnly());
        _actions.Clear();
        await Step.RunAsync("Brains_Phone_BacklogAndStore_FetchSendsShaAndRepoOnly", () => Brains_Phone_BacklogAndStore_FetchSendsShaAndRepoOnly());
    }

}
