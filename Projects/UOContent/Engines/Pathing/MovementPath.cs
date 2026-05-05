using System;
using System.Diagnostics;
using System.IO;
using Server.Engines.Pathing;
using Server.Engines.Pathing.Cache;
using Server.Items;
using Server.Logging;
using Server.Mobiles;
using Server.PathAlgorithms;
using Server.PathAlgorithms.BitmapAStar;
using Server.PathAlgorithms.FastAStar;
using Server.Spells;
using Server.Systems.FeatureFlags;
using Server.Targeting;

namespace Server
{
    public sealed class MovementPath
    {
        public MovementPath(Mobile m, Point3D goal)
        {
            var start = m.Location;
            var map = m.Map;

            Map = map;
            Start = start;
            Goal = goal;

            if (map == null || map == Map.Internal)
            {
                return;
            }

            if (Utility.InRange(start, goal, 1))
            {
                return;
            }

            try
            {
                var alg = OverrideAlgorithm ?? (PathfindingFeatureFlags.PathfindingUseBitmapAStar
                    ? BitmapAStarAlgorithm.Instance
                    : FastAStarAlgorithm.Instance);

                if (alg?.CheckCondition(m, map, start, goal) == true)
                {
                    Directions = alg.Find(m, map, start, goal);
                }

                if (PathfindRecorder.Enabled && m is BaseCreature bc)
                {
                    PathfindRecorder.RecordIfEnabled(
                        map.MapID,
                        start,
                        goal,
                        bc.CanSwim,
                        bc.CanFly,
                        bc.CanOpenDoors,
                        bc.CanMoveOverObstacles
                    );
                }
            }
            catch (Exception e)
            {
                Console.WriteLine("Warning: {0}: Pathing error from {1} to {2}", e.GetType().Name, start, goal);
            }
        }

        public Map Map { get; }

        public Point3D Start { get; }

        public Point3D Goal { get; }

        public Direction[] Directions { get; }

        public bool Success => Directions?.Length > 0;

        public static PathAlgorithm OverrideAlgorithm { get; set; }

        private static readonly ILogger logger = LogFactory.GetLogger(typeof(MovementPath));

        public static void Configure()
        {
            CommandSystem.Register("Path", AccessLevel.GameMaster, Path_OnCommand);
            PathfindRecorder.Configure();
            CacheEvictionTimer.Configure();
            LoadPrecomputedWalkabilityCaches();
        }

        /// <summary>
        /// Plan 2E.1.B — at server boot, look for pre-baked <c>&lt;mapId&gt;.swb</c> files
        /// in <c>&lt;BaseDirectory&gt;/Data/Pathfinding/</c> and register them with the
        /// runtime cache. Missing files are logged at info level and skipped — the
        /// runtime baker remains the canonical fallback.
        /// </summary>
        private static void LoadPrecomputedWalkabilityCaches()
        {
            var pathfindingDataDir = System.IO.Path.Combine(Core.BaseDirectory, "Data", "Pathfinding");
            if (!Directory.Exists(pathfindingDataDir))
            {
                logger.Information(
                    "No precomputed walkability cache directory at '{Dir}' — using runtime baker only.",
                    pathfindingDataDir
                );
                return;
            }

            var loaded = 0;
            foreach (var map in Map.AllMaps)
            {
                if (map == null || map == Map.Internal)
                {
                    continue;
                }

                var path = System.IO.Path.Combine(pathfindingDataDir, $"{map.MapID}.swb");
                if (!File.Exists(path))
                {
                    continue;
                }

                try
                {
                    StaticWalkabilityCache.Instance.LoadPrecomputed(map.MapID, path);
                    loaded++;
                }
                catch (Exception ex)
                {
                    logger.Warning(
                        ex,
                        "Failed to load precomputed walkability cache '{Path}' for map {MapId} — using runtime baker.",
                        path, map.MapID
                    );
                }
            }

            if (loaded == 0)
            {
                logger.Information(
                    "Found no <mapId>.swb files in '{Dir}' — using runtime baker only.",
                    pathfindingDataDir
                );
            }
        }

        [Usage("Path")]
        [Description("Draws a path from your current location to a targeted location.")]
        public static void Path_OnCommand(CommandEventArgs e)
        {
            e.Mobile.BeginTarget(-1, true, TargetFlags.None, Path_OnTarget);
            e.Mobile.SendMessage("Target a location and a path will be drawn there.");
        }

        private static void Path(Mobile from, IPoint3D p, PathAlgorithm alg, string name, int zOffset)
        {
            OverrideAlgorithm = alg;

            var watch = new Stopwatch();
            watch.Start();
            var path = new MovementPath(from, new Point3D(p));
            watch.Stop();

            if (!path.Success)
            {
                from.SendMessage($"{name} path failed: {watch.ElapsedMilliseconds}ms");
            }
            else
            {
                from.SendMessage($"{name} path success: {watch.ElapsedMilliseconds}ms");

                var x = from.X;
                var y = from.Y;
                var z = from.Z;

                WayPoint waypoint = null;

                for (var i = 0; i < path.Directions.Length; ++i)
                {
                    Movement.Movement.Offset(path.Directions[i], ref x, ref y);

                    waypoint = new WayPoint(waypoint);
                    waypoint.MoveToWorld(new Point3D(x, y, z + zOffset), from.Map);
                }
            }
        }

        public static void Path_OnTarget(Mobile from, object targeted)
        {
            if (targeted is not IPoint3D p)
            {
                return;
            }

            SpellHelper.GetSurfaceTop(ref p);

            Path(from, p, FastAStarAlgorithm.Instance, "Fast", 0);
            OverrideAlgorithm = null;
        }
    }
}
