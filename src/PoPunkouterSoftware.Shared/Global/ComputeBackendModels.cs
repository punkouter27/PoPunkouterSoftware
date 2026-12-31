namespace PoPunkouterSoftware.Shared;

/// <summary>Canonical IDs and speed rank (fastest first) for UNITE compute backends.</summary>
public static class ComputeBackendIds
{
    public const string LaptopGpu = "laptop_gpu";
    public const string ColabGpu = "colab_gpu";
    public const string GcpGpu = "gpu";
    public const string GcpCpu = "cpu";
    public const string LaptopCpu = "laptop_cpu";

    /// <summary>Fastest-first priority order used by the Dark Software Factory.</summary>
    public static readonly string[] Ordered = [ColabGpu, LaptopGpu, GcpGpu, GcpCpu, LaptopCpu];

    /// <summary>Cloud-only backends allowed when the Azure site is managing the Software Factory.</summary>
    public static readonly string[] CloudOnly = [ColabGpu, GcpGpu, GcpCpu];

    /// <summary>True for physical laptop backends (CPU/GPU) that must never be used when Azure manages the factory.</summary>
    public static bool IsLocal(string? id) =>
        string.Equals(id, LaptopGpu, StringComparison.OrdinalIgnoreCase)
        || string.Equals(id, LaptopCpu, StringComparison.OrdinalIgnoreCase);

    public static string Label(string id) => id switch
    {
        LaptopGpu => "This laptop (NVIDIA GPU)",
        ColabGpu => "Google Colab (GPU)",
        GcpGpu => "Google Cloud (GPU)",
        GcpCpu => "Google Cloud (Spot CPU)",
        LaptopCpu => "This laptop (CPU)",
        _ => id,
    };

    public static string ShortLabel(string id) => id switch
    {
        LaptopGpu => "Laptop GPU",
        ColabGpu => "Google Colab",
        GcpGpu => "GCP GPU",
        GcpCpu => "GCP CPU",
        LaptopCpu => "Laptop CPU",
        _ => id,
    };

    public static double DefaultCostPerHourUsd(string id) => id switch
    {
        GcpGpu => 0.35,
        GcpCpu => 0.08,
        _ => 0.0,
    };
}

/// <summary>Live availability and Dark Software Factory routing state for one training compute backend.</summary>
public sealed class ComputeBackendStatusDto
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string ShortLabel { get; set; } = "";
    public int SpeedRank { get; set; }
    public bool Available { get; set; }
    public bool Enabled { get; set; } = true;

    /// <summary>True for the single fastest backend that is both enabled and currently available.</summary>
    public bool Selected { get; set; }

    public string Reason { get; set; } = "";
    public string Hardware { get; set; } = "";
    public double CostPerHourUsd { get; set; }
}

/// <summary>Body of <c>POST /api/global/factory/devices</c>: enabled compute backends for the Dark Software Factory.</summary>
public sealed class FactoryDevicesRequest
{
    public List<string> Devices { get; set; } = [];
}

/// <summary>Live Google Colab Pro+/Ultra compute-unit balance and burn rate queried via <c>google-colab-cli</c>.</summary>
public sealed class ColabUsageDto
{
    public bool Installed { get; set; }
    public bool Authenticated { get; set; }
    public string? AuthMode { get; set; }
    public double? BalanceCu { get; set; }
    public double? RateCuPerHr { get; set; }
    public int? ActiveAssignments { get; set; }
    public DateTimeOffset? ProbedAt { get; set; }
    public string? LoginCommand { get; set; }
    public string? Error { get; set; }
}
