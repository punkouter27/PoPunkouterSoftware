namespace PoPunkouterSoftware.Infrastructure;

/// <summary>How a <see cref="UniteBehaviourStore"/> read or write ended; the endpoint maps each to one status code.</summary>
public enum UniteBehaviourWrite
{
    /// <summary>Done (200 / 201).</summary>
    Ok,

    /// <summary>The id is taken, or the row changed since it was read (409).</summary>
    Conflict,

    /// <summary>No such behaviour (404).</summary>
    Missing,

    /// <summary>The table cannot be reached (503): nothing was saved.</summary>
    Unavailable,
}
