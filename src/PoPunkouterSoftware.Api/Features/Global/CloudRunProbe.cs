namespace PoPunkouterSoftware.Api;

/// <summary>
/// Where one run stands: a <c>SessionStates</c> value, whether its checkpoint exists, and why. <paramref name="At"/> is
/// when it reached that state, when the files say so (the card's time for a finished run), so a run found long after
/// it ended keeps its real end time.
/// </summary>
public sealed record CloudRunProbe(string State, bool HasCheckpoint, string? Note, DateTimeOffset? At = null);
