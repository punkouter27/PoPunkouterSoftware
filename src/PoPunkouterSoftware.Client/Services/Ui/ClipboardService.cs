using Microsoft.JSInterop;
using Radzen;

namespace PoPunkouterSoftware.Client;

/// <summary>
/// Copies text through <c>copyToClipboard</c> (js/helpers.js), which resolves false instead of throwing
/// when the clipboard is unavailable (a non-secure origin, a denied permission). A JS interop failure
/// counts as "not copied" too, so a caller only ever branches on the bool and shows the text itself
/// when the copy did not happen.
/// </summary>
public sealed class ClipboardService(IJSRuntime js, NotificationService notifications)
{
    /// <summary>True when the text is on the clipboard.</summary>
    public async Task<bool> CopyAsync(string text)
    {
        try
        {
            return await js.InvokeAsync<bool>("copyToClipboard", text);
        }
        catch (JSException)
        {
            return false;
        }
    }

    /// <summary>Copies, then raises a success or an error toast with the given detail.</summary>
    public async Task<bool> CopyAndNotifyAsync(string text, string copiedDetail, string failedDetail)
    {
        var copied = await CopyAsync(text);
        if (copied)
            notifications.Notify(NotificationSeverity.Success, "Copied", copiedDetail);
        else
            notifications.Notify(NotificationSeverity.Error, "Copy failed", failedDetail);
        return copied;
    }
}
