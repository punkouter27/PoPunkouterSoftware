namespace PoPunkouterSoftware.Api;

/// <summary>Delete a model: the one model route left now that UNITE is the Unitree R1 only (no model is made on the site).</summary>
internal static class ModelDeleteEndpoints
{
    internal static WebApplication MapModelDeleteEndpoints(this WebApplication app)
    {
        var models = app.MapGroup("/api/global/models").WithTags("Global").RequireAuthorization();

        // Delete model (owner, 2026-12-08): on the PC only (models are repo files), never the Unitree R1. Its
        // behaviours and their runs go with it; deployed published brains stay in the brain store. See TrainingWiper.
        models.MapDelete("/{id}", async (string id, bool? force, TrainingWiper wiper, CancellationToken ct) =>
                GlobalBehaviourEndpoints.ToResult(await wiper.DeleteModelAsync(id, force == true, ct)))
            .WithName("DeleteGlobalModel")
            .RequireSameOrigin();

        return app;
    }
}
