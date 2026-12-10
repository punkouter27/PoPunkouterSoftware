using Azure.Core;
using Azure.Storage.Blobs;
using Azure.Storage.Sas;
using PoPunkouterSoftware.Infrastructure;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Hands an uploaded rigged mesh to the UNITE tools service (phase 5, owner 2026-12-09): the site saves it in the blob
/// container <c>uploads</c> on its own account (where it is already Storage Blob Data Contributor), gives the service
/// a read-only, https-only link to that one blob for an hour, and deletes it when the import ends. The service never
/// gets a role on the site's account and the site never sends 200 MB through a JSON body.
/// </summary>
public sealed class UniteUploadStaging(IConfiguration config, TokenCredential credential, ILogger<UniteUploadStaging> logger)
{
    public const string ContainerName = "uploads";
    public static readonly TimeSpan LinkLifetime = TimeSpan.FromHours(1);

    private BlobServiceClient? _service;

    /// <summary>True when the site's own blob endpoint is configured (Azure); false in tests and without Azure.</summary>
    public bool IsAvailable => Endpoint() is not null;

    /// <summary>Saves <paramref name="content"/> as <c>uploads/&lt;job&gt;/&lt;file&gt;</c>; returns the blob name and its signed link.</summary>
    public async Task<(string Blob, Uri Link)> StageAsync(string jobId, string fileName, Stream content, CancellationToken ct)
    {
        var service = Service() ?? throw new InvalidOperationException("The site's blob endpoint is not configured.");
        var container = service.GetBlobContainerClient(ContainerName);
        await container.CreateIfNotExistsAsync(cancellationToken: ct);
        var name = $"{jobId}/{fileName}";
        var blob = container.GetBlobClient(name);
        await blob.UploadAsync(content, overwrite: true, ct);

        var now = DateTimeOffset.UtcNow;
        var key = (await service.GetUserDelegationKeyAsync(now.AddMinutes(-5), now.Add(LinkLifetime), ct)).Value;
        var sas = new BlobSasBuilder
        {
            BlobContainerName = ContainerName,
            BlobName = name,
            Resource = "b",
            StartsOn = now.AddMinutes(-5),
            ExpiresOn = now.Add(LinkLifetime),
            Protocol = SasProtocol.Https,
        };
        sas.SetPermissions(BlobSasPermissions.Read);
        return (name, new BlobUriBuilder(blob.Uri) { Sas = sas.ToSasQueryParameters(key, service.AccountName) }.ToUri());
    }

    /// <summary>Deletes a staged upload; best effort (the import already ran).</summary>
    public async Task DeleteAsync(string blob)
    {
        try
        {
            if (Service() is { } service)
                await service.GetBlobContainerClient(ContainerName).DeleteBlobIfExistsAsync(blob);
        }
        catch (Exception ex) when (ex is Azure.RequestFailedException or Azure.Identity.AuthenticationFailedException)
        {
            logger.LogWarning(ex, "Could not delete the staged upload {Blob}", blob);
        }
    }

    private BlobServiceClient? Service() =>
        _service ??= Endpoint() is { } endpoint ? new BlobServiceClient(endpoint, credential) : null;

    private Uri? Endpoint() =>
        config["AzureBlobStorage:Endpoint"] is { Length: > 0 } e && !TableClientProvider.IsLocalEmulator(e) ? new Uri(e) : null;
}
