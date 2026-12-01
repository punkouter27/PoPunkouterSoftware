using Microsoft.JSInterop;

namespace PoPunkouterSoftware.Client;

/// <summary>
/// Guarded JS interop helpers so transient browser errors, navigation teardowns, or
/// blocked contexts never crash the Blazor error boundary or leave unobserved tasks.
/// </summary>
internal static class SafeJsInterop
{
    public static async Task<bool> TryInvokeVoidAsync(IJSRuntime js, string identifier, params object?[] args)
    {
        try
        {
            await js.InvokeVoidAsync(identifier, args);
            return true;
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or TaskCanceledException or ObjectDisposedException)
        {
            return false;
        }
    }

    public static async Task<bool> TryInvokeVoidAsync(IJSObjectReference? module, string identifier, params object?[] args)
    {
        if (module is null)
            return false;

        try
        {
            await module.InvokeVoidAsync(identifier, args);
            return true;
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or TaskCanceledException or ObjectDisposedException)
        {
            return false;
        }
    }
}
