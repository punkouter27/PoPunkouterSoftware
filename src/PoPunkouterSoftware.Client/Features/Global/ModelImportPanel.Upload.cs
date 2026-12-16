using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.JSInterop;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

/// <summary>The mesh upload itself: the browser sends the file (js/unite/mesh-upload.js says why), this follows it.</summary>
public partial class ModelImportPanel
{
    private sealed record UploadReply(int Status, string Body);

    private InputFile? _input;
    private IJSObjectReference? _uploadModule;
    private DotNetObjectReference<ModelImportPanel>? _self;

    /// <summary>Whole percent sent; null when nothing is being uploaded.</summary>
    private int? _sentPercent;

    /// <summary>Called by mesh-upload.js, once per whole percent.</summary>
    [JSInvokable]
    public void OnUploadProgress(int percent)
    {
        if (_sentPercent is null)
            return;
        _sentPercent = percent;
        StateHasChanged();
    }

    /// <summary>Sends the chosen file and starts the import; a refusal comes back as (null, reason).</summary>
    private async Task<(ModelImportJobDto? Job, string? Problem)> UploadAsync()
    {
        _uploadModule ??= await Js.InvokeAsync<IJSObjectReference>("import", _stop.Token, "./js/unite/mesh-upload.js");
        _self ??= DotNetObjectReference.Create(this);
        _sentPercent = 0;
        try
        {
            // The token is the only limit (no timeout): a big mesh on a slow line takes a while. Closing the form stops it.
            var reply = await _uploadModule.InvokeAsync<UploadReply>("send", _stop.Token,
                _input?.Element, "/api/global/models/import", ModelImportFields.File, UploadFields(), _self);
            if (reply.Status == -1)
                return (null, "Choose the mesh file again.");
            if (reply.Status == 0)
                return (null, "The upload stopped: the connection dropped, or the file was moved or changed. Choose the file again and retry.");
            using var resp = new HttpResponseMessage((HttpStatusCode)reply.Status) { Content = new StringContent(reply.Body) };
            if (resp.IsSuccessStatusCode)
                return (JsonSerializer.Deserialize(reply.Body, GlobalJsonContext.Default.ModelImportJobDto), null);
            return (null, await ProblemDetailsParser.TryReadDetailAsync(resp, _stop.Token) ?? $"The upload failed ({reply.Status}).");
        }
        finally
        {
            _sentPercent = null;
        }
    }

    private Dictionary<string, string> UploadFields()
    {
        var fields = new Dictionary<string, string>
        {
            [ModelImportFields.Id] = _id,
            [ModelImportFields.Convention] = _convention,
            [ModelImportFields.Forward] = _forward,
        };
        if (_force)
            fields[ModelImportFields.Force] = "true";
        if (_neutralPose)
            fields[ModelImportFields.NeutralPose] = "true";
        if (CanHandOver && _train)
            fields[ModelImportFields.Train] = "true";
        if (CanHandOver && _request is { Id.Length: > 0 } request)
            fields[ModelImportFields.Request] = request.Id;
        if (_heightM is { } h)
            fields[ModelImportFields.HeightM] = h.ToString(CultureInfo.InvariantCulture);
        if (_massKg is { } m)
            fields[ModelImportFields.MassKg] = m.ToString(CultureInfo.InvariantCulture);
        return fields;
    }

    private async Task DisposeUploadAsync()
    {
        if (_uploadModule is not null)
        {
            try
            {
                await _uploadModule.InvokeVoidAsync("cancel");
                await _uploadModule.DisposeAsync();
            }
            catch (Exception ex) when (ex is JSException or ObjectDisposedException) { }
        }
        _self?.Dispose();
    }
}
