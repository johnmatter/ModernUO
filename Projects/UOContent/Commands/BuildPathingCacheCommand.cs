using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Server.Engines.Pathing.Cache;
using Server.Logging;

namespace Server.Commands;

/// <summary>
/// Admin command that bakes the precomputed walkability cache files used by
/// <see cref="StaticWalkabilityCache"/> at runtime. Runs the bake on a background
/// thread (the work is read-only on tile data, so it doesn't touch game-loop state),
/// writes to a temp file with an atomic rename, then hot-reloads the cache so live
/// pathfinds start using the fresh file immediately.
/// </summary>
public static class BuildPathingCacheCommand
{
    private static readonly ILogger logger = LogFactory.GetLogger(typeof(BuildPathingCacheCommand));

    // Single-bake-at-a-time guard so an operator double-typing the command doesn't
    // queue up parallel bakes on the same map. Using Interlocked + an int rather
    // than a lock keeps the game-loop interaction lock-free.
    private static int _bakeInProgress;

    public static void Configure()
    {
        CommandSystem.Register("BuildPathingCache", AccessLevel.Administrator, OnCommand);
    }

    [Usage("BuildPathingCache [mapId]")]
    [Description(
        "Bake the precomputed walkability cache for one map (or all real maps if mapId is omitted). " +
        "Runs in the background — the game loop continues to serve players while the bake runs. " +
        "When a bake completes, the cache hot-reloads so subsequent pathfinds use the fresh file."
    )]
    private static void OnCommand(CommandEventArgs e)
    {
        if (Interlocked.CompareExchange(ref _bakeInProgress, 1, 0) != 0)
        {
            e.Mobile.SendMessage("A pathing-cache bake is already in progress; please wait for it to finish.");
            return;
        }

        var mapIds = ParseMapIds(e);
        if (mapIds.Length == 0)
        {
            Interlocked.Exchange(ref _bakeInProgress, 0);
            e.Mobile.SendMessage("No maps to bake (specify a mapId or run with no argument for all real maps).");
            return;
        }

        var outDir = Path.Combine(Core.BaseDirectory, "Data", "Pathfinding");
        Directory.CreateDirectory(outDir);

        var caller = e.Mobile;
        e.Mobile.SendMessage($"Building pathing cache for {mapIds.Length} map(s) in the background — see server log for progress.");

        // Background task: bake each map sequentially. Sending messages back to the
        // operator from the background thread is intentional — Mobile.SendMessage
        // queues a packet, which is thread-safe-enough for our purposes; if a stricter
        // guarantee is needed in the future, route through Core.LoopContext.Post.
        Task.Run(() => RunBake(mapIds, outDir, caller));
    }

    private static int[] ParseMapIds(CommandEventArgs e)
    {
        if (e.Arguments.Length == 0)
        {
            // All real maps (skip Internal at 0x7F and any unregistered slots).
            var ids = new System.Collections.Generic.List<int>();
            for (var i = 0; i < Map.Maps.Length; i++)
            {
                var map = Map.Maps[i];
                if (map == null || map == Map.Internal)
                {
                    continue;
                }
                if (i == 0x7F)
                {
                    continue;
                }
                ids.Add(i);
            }
            return ids.ToArray();
        }

        if (int.TryParse(e.Arguments[0], out var mapId)
            && mapId >= 0 && mapId < Map.Maps.Length
            && Map.Maps[mapId] != null && Map.Maps[mapId] != Map.Internal)
        {
            return new[] { mapId };
        }

        e.Mobile.SendMessage($"Invalid mapId '{e.Arguments[0]}'. Pass a number or omit to bake every real map.");
        return Array.Empty<int>();
    }

    private static void RunBake(int[] mapIds, string outDir, Mobile caller)
    {
        try
        {
            foreach (var mapId in mapIds)
            {
                var map = Map.Maps[mapId];
                var path = Path.Combine(outDir, $"{mapId}.swb");

                logger.Information("BuildPathingCache: starting map {MapId} ({MapName}) → {Path}", mapId, map.Name, path);
                caller?.SendMessage($"Bake started: map {mapId} ({map.Name})");

                var result = WalkabilityCacheBaker.BakeMap(mapId, path);

                logger.Information(
                    "BuildPathingCache: map {MapId} done — {Bytes:N0} bytes ({MB:F2} MB), {Time:F2}s, " +
                    "tiers t0={T0:N0} t1={T1:N0} t2={T2:N0} t3={T3:N0} (multi-Z {T3MZ:N0})",
                    mapId, result.FileSize, result.FileSize / 1024.0 / 1024.0, result.BakeTime.TotalSeconds,
                    result.Tier0Count, result.Tier1Count, result.Tier2Count, result.Tier3Count, result.Tier3WithMultiZCount
                );
                caller?.SendMessage(
                    $"Bake complete: map {mapId} — {result.FileSize / 1024.0 / 1024.0:F2} MB in {result.BakeTime.TotalSeconds:F1}s. Hot-reloading…"
                );

                // Hot-reload onto the cache so the live game starts using the new file.
                // This swaps the registered PrecomputedCacheFile reference; the old
                // instance's FileStream is disposed via cache.LoadPrecomputed.
                var cache = StaticWalkabilityCache.Instance;
                if (cache.TryLoadPrecomputed(mapId, path))
                {
                    caller?.SendMessage($"Hot-reload OK: map {mapId} now serving from the fresh file.");
                }
                else
                {
                    caller?.SendMessage($"Hot-reload failed for map {mapId}: see server log. Bake file is on disk; restart will pick it up.");
                }
            }
        }
        catch (Exception ex)
        {
            logger.Error(ex, "BuildPathingCache failed");
            caller?.SendMessage($"Bake failed: {ex.Message}. See server log.");
        }
        finally
        {
            Interlocked.Exchange(ref _bakeInProgress, 0);
        }
    }
}
