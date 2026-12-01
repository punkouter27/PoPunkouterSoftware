namespace PoPunkouterSoftware.Api;

/// <summary>Where one cloud run stands: a <c>SessionStates</c> value, whether its checkpoint is in the bucket, and why.</summary>
public sealed record CloudRunProbe(string State, bool HasCheckpoint, string? Note);
