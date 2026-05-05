namespace Server.Systems.FeatureFlags;

/// <summary>
/// Static boolean flags for pathfinding cache integration. Default OFF — when both
/// flags are off, MovementImpl.CheckMovement is unaffected (single load + branch-not-taken).
///
/// PathfindingCacheShadow:           query the cache and record hits/misses/divergences
///                                   without affecting movement decisions.
/// PathfindingCacheUseForMovement:   substitute the cache answer when it returns a clean
///                                   default-walker hit; fall through to slow path otherwise.
/// PathfindingUseBitmapAStar:        when true, MovementPath uses BitmapAStarAlgorithm
///                                   (cache-direct A*) instead of FastAStarAlgorithm
///                                   (slow-path per-successor). Plan 2D — defaults OFF.
/// </summary>
public static class PathfindingFeatureFlags
{
    public static bool PathfindingCacheShadow { get; set; }
    public static bool PathfindingCacheUseForMovement { get; set; }

    /// <summary>
    /// When true, MovementPath uses BitmapAStarAlgorithm (cache-direct A*) instead of
    /// FastAStarAlgorithm (slow-path per-successor). Plan 2D — defaults OFF.
    /// </summary>
    public static bool PathfindingUseBitmapAStar { get; set; }
}
