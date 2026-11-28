namespace PoPunkouterSoftware.Client;

/// <summary>One point of a RadzenChart trend: when it was recorded and its value.</summary>
public sealed record TrendPoint(DateTime When, double Value);
