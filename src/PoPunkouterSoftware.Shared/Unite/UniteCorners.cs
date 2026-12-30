namespace PoPunkouterSoftware.Shared;

/// <summary>
/// Canonical two-tier UNITE evaluation corner definitions:
/// physical Unitree R1 (<c>unitree_r1_a5</c>) requires all 10 real-Earth corners;
/// non-R1 virtual/game models require 5 game-world corners and attempt the other 5 real-Earth corners as optional
/// (non-blocking for Complete).
/// </summary>
public static class UniteCorners
{
    public static readonly IReadOnlyList<string> VirtualMandatoryOrder =
        ["nominal", "friction_lo", "push", "slope", "rough"];

    public static readonly IReadOnlyList<string> VirtualOptionalOrder =
        ["friction_hi", "payload_hi", "motor_weak", "latency_max", "sensor_noise"];

    private static readonly HashSet<string> VirtualMandatorySet = new(VirtualMandatoryOrder, StringComparer.Ordinal);
    private static readonly HashSet<string> VirtualOptionalSet = new(VirtualOptionalOrder, StringComparer.Ordinal);

    public static bool IsPhysicalRobot(string? creature) =>
        string.IsNullOrWhiteSpace(creature)
        || string.Equals(creature, UniteCreatures.R1, StringComparison.OrdinalIgnoreCase);

    public static bool IsVirtualOptionalCorner(string? creature, string cornerKey, string? postureOrSkill = null)
    {
        if (IsPhysicalRobot(creature))
            return false;
        var posture = postureOrSkill is "gantry" or "supine" ? postureOrSkill : UnitePostures.Of(postureOrSkill);
        if (posture is "gantry" or "supine")
            return false;
        return VirtualOptionalSet.Contains(cornerKey);
    }

    /// <summary>
    /// Splits evaluated corners into <c>Mandatory</c> (gating Complete/U8) and <c>Optional</c> (tried for non-R1
    /// models, never blocking Complete).
    /// </summary>
    public static (List<KeyValuePair<string, bool>> Mandatory, List<KeyValuePair<string, bool>> Optional) Split(
        string? creature, IReadOnlyDictionary<string, bool> corners, string? postureOrSkill = null)
    {
        if (corners.Count == 0)
            return ([], []);

        var isPhysical = IsPhysicalRobot(creature);
        var posture = postureOrSkill is "gantry" or "supine" ? postureOrSkill : UnitePostures.Of(postureOrSkill);
        var hasStandardMandatory = !isPhysical && posture is not ("gantry" or "supine")
            && corners.Keys.Any(VirtualMandatorySet.Contains);

        if (!hasStandardMandatory)
        {
            return (
                corners.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList(),
                []);
        }

        var mandatory = new List<KeyValuePair<string, bool>>();
        var optional = new List<KeyValuePair<string, bool>>();
        foreach (var kv in corners)
        {
            if (VirtualOptionalSet.Contains(kv.Key))
                optional.Add(kv);
            else
                mandatory.Add(kv);
        }

        mandatory.Sort((a, b) => OrderIndex(VirtualMandatoryOrder, a.Key).CompareTo(OrderIndex(VirtualMandatoryOrder, b.Key)));
        optional.Sort((a, b) => OrderIndex(VirtualOptionalOrder, a.Key).CompareTo(OrderIndex(VirtualOptionalOrder, b.Key)));
        return (mandatory, optional);
    }

    public static bool AllMandatoryPassed(string? creature, IReadOnlyDictionary<string, bool> corners, string? postureOrSkill = null)
    {
        var (mandatory, _) = Split(creature, corners, postureOrSkill);
        return mandatory.Count > 0 && mandatory.All(kv => kv.Value);
    }

    private static int OrderIndex(IReadOnlyList<string> order, string key)
    {
        for (var i = 0; i < order.Count; i++)
        {
            if (string.Equals(order[i], key, StringComparison.Ordinal))
                return i;
        }
        return order.Count;
    }
}
