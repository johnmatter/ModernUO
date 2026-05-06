namespace Server.Systems.FeatureFlags;

/// <summary>
/// Static boolean flag controlling whether <see cref="Server.Movement.MovementImpl"/>
/// substitutes a cache answer for a clean default-walker hit before falling through to
/// the slow path. Default OFF — when off, CheckMovement does a single load and a
/// branch-not-taken before going straight to the slow path. Toggle on to engage the
/// cache integration on the slow-path side; default-walker pathfinds via
/// <see cref="Server.PathAlgorithms.BitmapAStarAlgorithm"/> always use the cache
/// regardless of this flag.
/// </summary>
public static class PathfindingFeatureFlags
{
    public static bool PathfindingCacheUseForMovement { get; set; }
}
