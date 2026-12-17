using Microsoft.JSInterop;

namespace PoPunkouterSoftware.Client;

/// <summary>
/// Trim-safe wrapper around browser <c>localStorage</c>. Swallows <see cref="JSException"/> so
/// callers never fail when storage is blocked or unavailable (private mode, sandboxed contexts).
/// </summary>
public sealed class BrowserStorageService(IJSRuntime js)
{
    public async Task<string?> GetStringAsync(string key, CancellationToken ct = default)
    {
        try
        {
            return await js.InvokeAsync<string?>("localStorage.getItem", ct, key);
        }
        catch (JSException)
        {
            return null;
        }
    }

    public async Task SetStringAsync(string key, string value, CancellationToken ct = default)
    {
        try
        {
            await js.InvokeVoidAsync("localStorage.setItem", ct, key, value);
        }
        catch (JSException)
        {
            // Storage blocked: the in-memory value still works until reload.
        }
    }

    public async Task RemoveAsync(string key, CancellationToken ct = default)
    {
        try
        {
            await js.InvokeVoidAsync("localStorage.removeItem", ct, key);
        }
        catch (JSException)
        {
            // Ignore when storage is blocked.
        }
    }
}
