using Microsoft.Playwright;

namespace PoPunkouterSoftware.E2EUI;

/// <summary>
/// Driving Radzen form controls, which render no native <c>&lt;select&gt;</c>: a RadzenDropDown is a
/// <c>.rz-dropdown</c> whose label shows the chosen text and whose items open in a popup.
/// </summary>
internal static class RadzenUi
{
    /// <summary>Opens <paramref name="dropdown"/> and picks the visible item whose whole text is <paramref name="text"/>.</summary>
    public static async Task PickAsync(IPage page, ILocator dropdown, string text)
    {
        await dropdown.ClickAsync();
        await VisibleItems(page)
            .Filter(new() { HasTextRegex = new System.Text.RegularExpressions.Regex($@"^\s*{System.Text.RegularExpressions.Regex.Escape(text)}\s*$") })
            .First.ClickAsync();
    }

    /// <summary>Opens <paramref name="dropdown"/> and picks the item at <paramref name="index"/> (0 = first item).</summary>
    public static async Task PickAsync(IPage page, ILocator dropdown, int index)
    {
        await dropdown.ClickAsync();
        await VisibleItems(page).Nth(index).ClickAsync();
    }

    /// <summary>The visible items of whichever dropdown popup is open.</summary>
    public static ILocator VisibleItems(IPage page) => page.Locator(".rz-dropdown-panel .rz-dropdown-item:visible");

    /// <summary>The text the dropdown shows for its current value.</summary>
    public static ILocator Label(ILocator dropdown) => dropdown.Locator(".rz-dropdown-label");
}
