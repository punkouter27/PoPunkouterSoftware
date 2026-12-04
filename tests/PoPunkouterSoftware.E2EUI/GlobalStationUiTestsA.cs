using System.Text.Json;
using Microsoft.Playwright;

namespace PoPunkouterSoftware.E2EUI;

/// <summary>
/// Fleet Health, Briefing, Disk and Lessons, ported from GLOBAL's station pages, in a real browser.
/// The local helper is a Playwright route (as in <see cref="GlobalUiTests"/>), so nothing ever runs
/// on the machine: "connected" answers like the helper, "offline" answers that no helper is there.
/// </summary>
public class GlobalStationUiTestsA : IAsyncLifetime
{
    private const string HelperToken = "browser-test-token-0123456789abcdef";
    private const string Workspace = @"C:\work\_CODEMATT";
    private static readonly string BaseUrl = LiveApp.BaseUrl;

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

    private async Task<IPage> NewPageAsync(bool connected, int width = 1440, int height = 1000, bool isMobile = false)
    {
        var page = await _browser.NewPageAsync(new()
        {
            ViewportSize = new() { Width = width, Height = height },
            IsMobile = isMobile,
            HasTouch = isMobile,
            Permissions = ["clipboard-read", "clipboard-write"],
        });
        await GlobalPlaywrightHelper.RouteFakeUserAsync(page, BaseUrl);
        await GlobalPlaywrightHelper.StubLocalHelperAsync(page, HelperToken, connected, _actions, offlineWhenDisconnected: true, workspace: Workspace);

        _guards.Add(PlaywrightErrorGuard.Watch(page));
        return page;
    }

    private static async Task CaptureAsync(IPage page, string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), "popunkoutersoftware-e2eui-shots");
        Directory.CreateDirectory(dir);
        await page.ScreenshotAsync(new() { Path = Path.Combine(dir, name), FullPage = false });
    }

    private static async Task AssertNoSidewaysScrollAsync(IPage page, string label)
    {
        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeLessThanOrEqualTo(1, $"the page must not scroll sideways at {label}");
    }

    // ─── Fleet Health ────────────────────────────────────────────────────────

    private async Task Fleet_ShowsAlertsKpisFeedAndUncommittedFiles(string label, int width, int height, bool isMobile)
    {
        var page = await NewPageAsync(connected: false, width, height, isMobile);
        await page.GotoAsync($"{BaseUrl}/global/fleet", new() { WaitUntil = WaitUntilState.NetworkIdle });

        // Four actionable tiles; disk lives on Disk only.
        await Assertions.Expect(page.GetByText("repos with unpushed commits")).ToBeVisibleAsync(new() { Timeout = 40_000 });
        await Assertions.Expect(page.Locator(".global-kpis .app-kpi")).ToHaveCountAsync(4);
        await Assertions.Expect(page.GetByText("on disk (all folders)")).ToHaveCountAsync(0);
        // Branch, uncommitted count and commit activity share the Git column; on a phone Git, Last commit and Tests hide
        // (is-secondary) so Repo, Alerts and CI fit without sideways scrolling.
        var secondary = new[] { "Git", "Last commit", "Tests" };
        foreach (var header in new[] { "Alerts", "CI (latest)" })
            await Assertions.Expect(page.GetByRole(AriaRole.Columnheader, new() { Name = header, Exact = true })).ToBeVisibleAsync();
        foreach (var header in secondary)
        {
            var cell = page.GetByRole(AriaRole.Columnheader, new() { Name = header, Exact = true });
            if (isMobile)
                await Assertions.Expect(cell).ToBeHiddenAsync();
            else
                await Assertions.Expect(cell).ToBeVisibleAsync();
        }
        await Assertions.Expect(page.GetByRole(AriaRole.Columnheader, new() { Name = "Disk", Exact = true })).ToHaveCountAsync(0);

        // The commit feed is What changed's job; Fleet links there.
        await Assertions.Expect(page.GetByText("Latest commits across the fleet")).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator("main a[href='/global/briefing']", new() { HasText = "What changed" }).First).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Uncommitted files" })).ToBeVisibleAsync();

        // Without the helper each row offers a copyable "code <path>" instead of the PC buttons.
        // (a desktop action: on a phone there is no VS Code to open it in)
        var copy = page.GetByRole(AriaRole.Button, new() { Name = "Copy VS Code command" }).First;
        if (isMobile)
            await Assertions.Expect(copy).ToBeHiddenAsync();
        else
            await Assertions.Expect(copy).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Code", Exact = true })).ToHaveCountAsync(0);

        var all = await page.Locator(".fleet-table tbody tr").CountAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "RL games", Exact = true }).ClickAsync();
        var rl = await page.Locator(".fleet-table tbody tr").CountAsync();
        rl.Should().BeGreaterThan(0).And.BeLessThan(all);

        await page.GetByRole(AriaRole.Button, new() { Name = "Needs attention" }).ClickAsync();
        var flagged = page.Locator(".fleet-table tbody tr");
        (await flagged.CountAsync()).Should().BeGreaterThan(0);
        (await flagged.Locator("text=all clear").CountAsync()).Should().Be(0, "every row under Needs attention has something to look at");

        await AssertNoSidewaysScrollAsync(page, label);
        await CaptureAsync(page, $"global-fleet-{label}.png");
    }

    private async Task Fleet_CopyFallback_UsesTheWorkspacePathWhenTheHelperIsConnected()
    {
        var page = await NewPageAsync(connected: true);
        await page.GotoAsync($"{BaseUrl}/global/fleet", new() { WaitUntil = WaitUntilState.NetworkIdle });

        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Code", Exact = true }).First).ToBeVisibleAsync(new() { Timeout = 40_000 });
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Copy VS Code command" })).ToHaveCountAsync(0);
        await page.GetByRole(AriaRole.Button, new() { Name = "Code", Exact = true }).First.ClickAsync();
        await Assertions.Expect(page.Locator(".global-output")).ToContainTextAsync("helper reply: done");
        var sent = _actions.Should().ContainSingle().Subject;
        sent.GetProperty("action").GetString().Should().Be("open_vscode");
        sent.GetProperty("repo").GetString().Should().StartWith("Po");
    }

    // ─── Briefing ────────────────────────────────────────────────────────────

    private async Task Briefing_ShowsEverySectionOfTheOldMorningBriefing(string label, int width, int height, bool isMobile)
    {
        var page = await NewPageAsync(connected: false, width, height, isMobile);
        await page.GotoAsync($"{BaseUrl}/global/briefing", new() { WaitUntil = WaitUntilState.NetworkIdle });

        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "What changed?" })).ToBeVisibleAsync(new() { Timeout = 40_000 });
        foreach (var heading in new[] { "New brains", "RL training totals", "Other changes", "Commits" })
            await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = heading, Exact = true })).ToBeVisibleAsync();
        foreach (var kpi in new[] { "new commits", "new or changed .onnx brains" })
            await Assertions.Expect(page.GetByText(kpi, new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByText("CI failing now").First).ToBeVisibleAsync();

        // The queue runs are GPU Queue's grid; the briefing only counts the period's runs and links there.
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Overnight queue runs", Exact = true })).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator(".brief-queue a[href='/global/queue']")).ToBeVisibleAsync();

        await AssertNoSidewaysScrollAsync(page, label);
        await CaptureAsync(page, $"global-briefing-{label}.png");
    }

    // ─── Disk ────────────────────────────────────────────────────────────────

    private async Task Disk_DrawsStackedBarsTrendAndFiltersHeavyFolders(string label, int width, int height, bool isMobile)
    {
        var page = await NewPageAsync(connected: false, width, height, isMobile);
        await page.GotoAsync($"{BaseUrl}/global/disk", new() { WaitUntil = WaitUntilState.NetworkIdle });

        await Assertions.Expect(page.GetByText("safe to reclaim (rebuilt automatically)")).ToBeVisibleAsync(new() { Timeout = 40_000 });
        (await page.Locator(".disk-row").CountAsync()).Should().BeGreaterThan(5);
        (await page.Locator(".disk-seg").CountAsync()).Should().BeGreaterThan(10);
        (await page.Locator(".disk-legend li").CountAsync()).Should().Be(8);
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Total over time" })).ToBeVisibleAsync();

        await page.GetByText("Show as a table").ClickAsync();
        await Assertions.Expect(page.Locator(".disk-details table")).ToBeVisibleAsync();

        await page.GetByRole(AriaRole.Button, new() { Name = "Safe", Exact = true }).ClickAsync();
        var badges = await page.Locator(".disk-heavy tbody td .rz-badge").AllInnerTextsAsync();
        badges.Should().NotBeEmpty().And.OnlyContain(b => b.Contains("Safe — rebuilt automatically"));

        await AssertNoSidewaysScrollAsync(page, label);
        await CaptureAsync(page, $"global-disk-{label}.png");
    }

    private async Task Disk_CopyCommand_PutsAFullPathCommandOnTheClipboardAndDeletesNothing()
    {
        var page = await NewPageAsync(connected: true);
        await page.GotoAsync($"{BaseUrl}/global/disk", new() { WaitUntil = WaitUntilState.NetworkIdle });

        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Copy command" }).First).ToBeVisibleAsync(new() { Timeout = 40_000 });
        await page.GetByRole(AriaRole.Button, new() { Name = "Safe", Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Copy command" }).First.ClickAsync();

        await Assertions.Expect(page.GetByText("Nothing has been deleted")).ToBeVisibleAsync();
        var clipboard = await page.EvaluateAsync<string>("() => navigator.clipboard.readText()");
        clipboard.Should().StartWith("Remove-Item -LiteralPath \"" + Workspace + "\\");
        _actions.Should().BeEmpty("copying a command never calls the helper");
    }

    // ─── Lessons ─────────────────────────────────────────────────────────────

    private async Task Lessons_TagsFilterTogether_AndSourcesLinkToGitHub()
    {
        var page = await NewPageAsync(connected: false);
        await page.GotoAsync($"{BaseUrl}/global/lessons", new() { WaitUntil = WaitUntilState.NetworkIdle });

        var items = page.Locator(".global-list > li");
        await Assertions.Expect(items.First).ToBeVisibleAsync(new() { Timeout = 40_000 });
        (await page.Locator(".global-list a[href^='https://github.com/']").CountAsync()).Should().BeGreaterThan(0);

        var count = page.Locator(".global-toolbar .global-count").First;
        var before = await count.InnerTextAsync();
        await page.Locator(".lessons-tag-fold summary").ClickAsync(); // tags are folded since the UI audit (2026-12-01)
        await page.Locator(".lessons-tag").First.ClickAsync();
        await Assertions.Expect(count).Not.ToHaveTextAsync(before);
        await Assertions.Expect(page.Locator(".lessons-tag.is-on")).ToHaveCountAsync(1);
        await CaptureAsync(page, "global-lessons-desktop.png");
    }

    private async Task Lessons_HashPrefillsRepoAndSearch()
    {
        var page = await NewPageAsync(connected: false);
        await page.GotoAsync($"{BaseUrl}/global/lessons#repo=PoBox&q=onnx", new() { WaitUntil = WaitUntilState.NetworkIdle });

        await Assertions.Expect(page.Locator("input[type=search]")).ToHaveValueAsync("onnx", new() { Timeout = 40_000 });
        await Assertions.Expect(RadzenUi.Label(page.Locator(".lessons-repo"))).ToContainTextAsync("PoBox");
        var metas = await page.Locator(".global-list > li .meta").AllInnerTextsAsync();
        metas.Should().NotBeEmpty().And.OnlyContain(m => m.Contains("PoBox"));
    }

    [LiveAppFact]
    public async Task GlobalStationUiTestsA_Group01()
    {
        await Step.RunAsync("Fleet_ShowsAlertsKpisFeedAndUncommittedFiles", () => Fleet_ShowsAlertsKpisFeedAndUncommittedFiles("desktop", 1440, 1000, false));
        _actions.Clear();
        await Step.RunAsync("Fleet_ShowsAlertsKpisFeedAndUncommittedFiles", () => Fleet_ShowsAlertsKpisFeedAndUncommittedFiles("mobile", 390, 844, true));
        _actions.Clear();
        await Step.RunAsync("Fleet_CopyFallback_UsesTheWorkspacePathWhenTheHelperIsConnected", () => Fleet_CopyFallback_UsesTheWorkspacePathWhenTheHelperIsConnected());
        _actions.Clear();
        await Step.RunAsync("Briefing_ShowsEverySectionOfTheOldMorningBriefing", () => Briefing_ShowsEverySectionOfTheOldMorningBriefing("desktop", 1440, 1000, false));
        _actions.Clear();
        await Step.RunAsync("Briefing_ShowsEverySectionOfTheOldMorningBriefing", () => Briefing_ShowsEverySectionOfTheOldMorningBriefing("mobile", 390, 844, true));
    }

    [LiveAppFact]
    public async Task GlobalStationUiTestsA_Group02()
    {
        await Step.RunAsync("Disk_DrawsStackedBarsTrendAndFiltersHeavyFolders", () => Disk_DrawsStackedBarsTrendAndFiltersHeavyFolders("desktop", 1440, 1000, false));
        _actions.Clear();
        await Step.RunAsync("Disk_DrawsStackedBarsTrendAndFiltersHeavyFolders", () => Disk_DrawsStackedBarsTrendAndFiltersHeavyFolders("mobile", 390, 844, true));
        _actions.Clear();
        await Step.RunAsync("Disk_CopyCommand_PutsAFullPathCommandOnTheClipboardAndDeletesNothing", () => Disk_CopyCommand_PutsAFullPathCommandOnTheClipboardAndDeletesNothing());
    }

    [LiveAppFact]
    public async Task GlobalStationUiTestsA_Group03()
    {
        await Step.RunAsync("Lessons_TagsFilterTogether_AndSourcesLinkToGitHub", () => Lessons_TagsFilterTogether_AndSourcesLinkToGitHub());
        _actions.Clear();
        await Step.RunAsync("Lessons_HashPrefillsRepoAndSearch", () => Lessons_HashPrefillsRepoAndSearch());
    }

}
