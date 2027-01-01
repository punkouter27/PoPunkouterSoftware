using Microsoft.JSInterop;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Client;

public partial class ModelImportPanel
{
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_previewDirty || _preview is null || _job is not null)
            return;
        _previewDirty = false;
        try
        {
            _previewModule ??= await Js.InvokeAsync<IJSObjectReference>("import", _stop.Token, "./js/unite/unite-preview.js");
            if (_previewViewerId == 0)
                _previewViewerId = await _previewModule.InvokeAsync<int>("mount", _stop.Token, _previewCanvas, _preview);
            else
                await _previewModule.InvokeVoidAsync("update", _stop.Token, _previewViewerId, _preview);
        }
        catch (Exception ex) when (ex is JSException or OperationCanceledException or ObjectDisposedException)
        {
            // Headless or WebGL-less browsers still show the stats & XML; don't block saving.
        }
    }

    private void ApplyExample(ExamplePrompt ex)
    {
        _prompt = ex.Prompt;
        _motionMode = ex.MotionMode;
        _genKind = ex.Kind;
        _problem = null;
    }

    private (string Category, bool? Actuated) ResolveMotionHint() => _motionMode switch
    {
        "motorized_creature" => ("creature", true),
        "articulated_object" => ("object", true),
        "rigid_object" => ("object", false),
        _ => ("auto", null),
    };

    private string? _referenceImageDataUrl;
    private string? _referenceImageName;

    private async Task OnReferenceImageSelectedAsync(Microsoft.AspNetCore.Components.Forms.InputFileChangeEventArgs e)
    {
        var file = e.File;
        if (file is null)
        {
            _referenceImageDataUrl = null;
            _referenceImageName = null;
            return;
        }
        const long maxBytes = 4 * 1024 * 1024;
        if (file.Size > maxBytes)
        {
            _problem = "Reference image must be 4 MB or smaller (PNG, JPEG, or WebP).";
            return;
        }
        await using var stream = file.OpenReadStream(maxBytes, _stop.Token);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, _stop.Token);
        var mime = string.IsNullOrWhiteSpace(file.ContentType) ? "image/png" : file.ContentType;
        _referenceImageDataUrl = $"data:{mime};base64,{Convert.ToBase64String(ms.ToArray())}";
        _referenceImageName = file.Name;
        _problem = null;
    }

    /// <summary>Primary submit in Describe it (AI): generates the 3D model and immediately saves &amp; trains in one shot.</summary>
    private async Task GeneratePreviewAsync()
    {
        if (await GeneratePreviewCoreAsync())
            await SaveCustomModelAsync();
    }

    /// <summary>Optional "Preview first" flow when the user wants to inspect or refine the 3D rig before saving.</summary>
    private Task GeneratePreviewOnlyAsync() => GeneratePreviewCoreAsync();

    private async Task<bool> GeneratePreviewCoreAsync()
    {
        _problem = null;
        if (string.IsNullOrWhiteSpace(_prompt) || _prompt.Trim().Length < 3)
        {
            _problem = "Describe the creature or object you want to build (at least 3 characters).";
            return false;
        }
        var (cat, actuated) = ResolveMotionHint();
        return await RunPreviewCallAsync(() => Api.GenerateModelPrimitiveAsync(new ModelGenerateRequest
        {
            Prompt = _prompt.Trim(),
            Category = cat,
            Kind = _genKind,
            Actuated = actuated,
            ImageDataUrl = _referenceImageDataUrl,
        }, _stop.Token), updateId: true);
    }

    private async Task RefinePreviewAsync()
    {
        if (_preview is null || string.IsNullOrWhiteSpace(_feedback))
            return;
        _problem = null;
        var (cat, actuated) = ResolveMotionHint();
        var applied = _feedback.Trim();
        var ok = await RunPreviewCallAsync(() => Api.GenerateModelPrimitiveAsync(new ModelGenerateRequest
        {
            Prompt = string.IsNullOrWhiteSpace(_prompt) ? _preview.Description : _prompt.Trim(),
            Id = ModelPrimitives.IsValidModelId(_id) ? _id : null,
            Category = cat,
            Kind = _genKind,
            Actuated = actuated,
            PreviousMjcf = _preview.Mjcf,
            Feedback = applied,
        }, _stop.Token), updateId: false);
        if (ok)
            _feedback = "";
    }

    private async Task PreviewPresetAsync()
    {
        _problem = null;
        await RunPreviewCallAsync(() => Api.PreviewModelPresetAsync(new ModelPreviewPresetRequest
        {
            Kind = _primitiveKind,
            Segments = _segments,
            Legs = _legs,
            Armrests = _armrests,
            Doors = _doors,
            Passive = _passive,
        }, _stop.Token), updateId: string.IsNullOrWhiteSpace(_id));
    }

    private async Task<bool> RunPreviewCallAsync(Func<Task<(ModelGeneratePreviewDto? Preview, string? Problem)>> call, bool updateId)
    {
        _previewBusy = true;
        try
        {
            var (preview, problem) = await call();
            if (preview is null)
            {
                _problem = problem ?? "Could not build a 3D preview.";
                return false;
            }
            _preview = preview;
            if (updateId && !string.IsNullOrWhiteSpace(preview.SuggestedId))
                _id = preview.SuggestedId;
            _previewDirty = true;
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException)
        {
            _problem = $"Preview request failed: {FriendlyError.Describe(ex)}";
            return false;
        }
        finally
        {
            _previewBusy = false;
        }
    }

    private async Task SaveCustomModelAsync()
    {
        _problem = null;
        if (_preview is null)
            return;
        if (!ModelPrimitives.IsValidModelId(_id))
        {
            IdProblem("spider8 or oak_chair");
            return;
        }
        var mjcf = _preview.Mjcf;
        _busy = true;
        try
        {
            var (job, problem) = await Api.StartCustomModelPrimitiveAsync(new ModelCustomCreateRequest
            {
                Id = _id.Trim(),
                Kind = _preview.Kind,
                Category = _preview.Category,
                Description = string.IsNullOrWhiteSpace(_prompt) ? _preview.Description : _prompt.Trim(),
                Mjcf = mjcf,
                AiModel = _preview.Model,
                GenerateMesh = _generateMesh,
                Force = true,
            }, _stop.Token);
            if (job is null)
            {
                Refused(problem);
                return;
            }
            await DisposePreviewViewerAsync();
            await FollowAsync(job);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException)
        {
            _problem = $"Could not save the model: {FriendlyError.Describe(ex)}";
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task DisposePreviewViewerAsync()
    {
        if (_previewModule is not null && _previewViewerId > 0)
        {
            var id = _previewViewerId;
            _previewViewerId = 0;
            try { await _previewModule.InvokeVoidAsync("dispose", id); }
            catch (Exception ex) when (ex is JSException or ObjectDisposedException or InvalidOperationException) { }
        }
    }
}
