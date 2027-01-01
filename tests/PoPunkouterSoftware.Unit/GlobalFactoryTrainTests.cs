using PoPunkouterSoftware.Client;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Unit;

public sealed class GlobalFactoryTrainTests
{
    private static ComputeBackendStatusDto Backend(
        string id, int rank, bool enabled, bool available, bool selected = false) => new()
        {
            Id = id,
            Label = ComputeBackendIds.Label(id),
            ShortLabel = ComputeBackendIds.ShortLabel(id),
            SpeedRank = rank,
            Enabled = enabled,
            Available = available,
            Selected = selected,
        };

    [Fact]
    public void GlobalFactoryTrainTests_Group01()
    {
        Step.Run(nameof(ResolveTrainBackend_CloudViewPicksFastestEnabledWhenNoneLocallyAvailable),
            ResolveTrainBackend_CloudViewPicksFastestEnabledWhenNoneLocallyAvailable);
        Step.Run(nameof(ResolveTrainBackend_CloudViewReturnsNullWhenAllDisabled),
            ResolveTrainBackend_CloudViewReturnsNullWhenAllDisabled);
        Step.Run(nameof(ResolveTrainBackend_LocalViewRequiresSelectedBackend),
            ResolveTrainBackend_LocalViewRequiresSelectedBackend);
        Step.Run(nameof(ShouldDispatchViaFactory_HandlesColabAndCloudDispatch),
            ShouldDispatchViaFactory_HandlesColabAndCloudDispatch);
    }

    private static void ResolveTrainBackend_CloudViewPicksFastestEnabledWhenNoneLocallyAvailable()
    {
        var backends = new[]
        {
            Backend(ComputeBackendIds.GcpCpu, rank: 4, enabled: true, available: false),
            Backend(ComputeBackendIds.ColabGpu, rank: 1, enabled: true, available: false),
            Backend(ComputeBackendIds.GcpGpu, rank: 3, enabled: true, available: false),
        };

        var resolved = GlobalFactory.ResolveTrainBackend(backends, isCloudView: true);
        Assert.NotNull(resolved);
        Assert.Equal(ComputeBackendIds.ColabGpu, resolved!.Id);

        // When Colab is disabled, pick the next fastest enabled cloud backend (GCP GPU).
        backends[1].Enabled = false;
        var fallback = GlobalFactory.ResolveTrainBackend(backends, isCloudView: true);
        Assert.NotNull(fallback);
        Assert.Equal(ComputeBackendIds.GcpGpu, fallback!.Id);
    }

    private static void ResolveTrainBackend_CloudViewReturnsNullWhenAllDisabled()
    {
        var backends = new[]
        {
            Backend(ComputeBackendIds.ColabGpu, rank: 1, enabled: false, available: false),
            Backend(ComputeBackendIds.GcpGpu, rank: 3, enabled: false, available: false),
            Backend(ComputeBackendIds.GcpCpu, rank: 4, enabled: false, available: false),
        };

        Assert.Null(GlobalFactory.ResolveTrainBackend(backends, isCloudView: true));
    }

    private static void ResolveTrainBackend_LocalViewRequiresSelectedBackend()
    {
        var backends = new[]
        {
            Backend(ComputeBackendIds.ColabGpu, rank: 1, enabled: true, available: false),
            Backend(ComputeBackendIds.GcpCpu, rank: 4, enabled: true, available: false),
        };

        Assert.Null(GlobalFactory.ResolveTrainBackend(backends, isCloudView: false));

        backends[0].Available = true;
        backends[0].Selected = true;
        var selected = GlobalFactory.ResolveTrainBackend(backends, isCloudView: false);
        Assert.NotNull(selected);
        Assert.Equal(ComputeBackendIds.ColabGpu, selected!.Id);
    }

    private static void ShouldDispatchViaFactory_HandlesColabAndCloudDispatch()
    {
        var colab = Backend(ComputeBackendIds.ColabGpu, rank: 1, enabled: true, available: false);
        var gcpCpu = Backend(ComputeBackendIds.GcpCpu, rank: 4, enabled: true, available: false);

        Assert.True(GlobalFactory.ShouldDispatchViaFactory(colab, isCloudView: true, canTrainCloud: true));
        Assert.True(GlobalFactory.ShouldDispatchViaFactory(colab, isCloudView: false, canTrainCloud: true));
        Assert.True(GlobalFactory.ShouldDispatchViaFactory(gcpCpu, isCloudView: true, canTrainCloud: false));
        Assert.False(GlobalFactory.ShouldDispatchViaFactory(gcpCpu, isCloudView: true, canTrainCloud: true));
        Assert.False(GlobalFactory.ShouldDispatchViaFactory(gcpCpu, isCloudView: false, canTrainCloud: false));
    }
}
