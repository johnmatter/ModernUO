using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Server;
using Server.Engines.Pathing.Cache;
using Server.Items;
using Server.Misc;
using Server.Movement;

namespace BakeStaticWalkabilityCache;

/// <summary>
/// Plan 2E.1.A — offline bake tool that pre-computes <see cref="StaticWalkabilityCache"/>
/// chunks for one or more maps and writes them to a flat binary file
/// (<c>&lt;mapId&gt;.swb</c>). The file is intended to be streamed in at server boot to
/// eliminate the lazy-build cold-cache jitter (~727 µs/chunk) measured in Plan 2D.
///
/// v2 (Wave 1) additions: Tier 1 (uniform walkable flat) and Tier 2 (slope-only land,
/// no walkable statics) chunks, conditional MultiZ bitmap on Tier 3, populated
/// tileDataHash, all-maps default. Targets ~30–40 MB savings on Trammel.
/// </summary>
internal static class Program
{
    private const uint Magic = 0x53574200u; // "SWB\0"
    private const uint FormatVersion = 2u;
    private const int HeaderSize = 48;
    private const int IndexEntrySize = 6;
    private const int ChunkSize = 16;
    private const int CellsPerChunk = 256;
    private const int PersonHeight = 16;
    private const int StepHeight = 2;

    private const byte Tier0_UniformImpassable = 0;
    private const byte Tier1_UniformWalkableFlat = 1;
    private const byte Tier2_SlopeOnlyLand = 2;
    private const byte Tier3_FullPerCell = 3;

    // Index-entry flags (1 byte). Bit 0 = HasAnyMultiZ (Tier 3 only).
    private const byte FlagHasAnyMultiZ = 0x01;

    private static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            PrintUsage();
            return 1;
        }

        var dataDir = args[0];
        var outDir = args[1];

        if (!Directory.Exists(dataDir))
        {
            Console.Error.WriteLine($"ERROR: data directory does not exist: {dataDir}");
            return 2;
        }

        Directory.CreateDirectory(outDir);

        Console.WriteLine($"BakeStaticWalkabilityCache — Plan 2E.1.A v{FormatVersion}");
        Console.WriteLine($"  Data directory : {dataDir}");
        Console.WriteLine($"  Output         : {Path.GetFullPath(outDir)}");

        BootstrapServer(dataDir);

        // Default to ALL real maps (skip null and Internal at 0x7F). Caller can override.
        var mapIds = ParseMapIds(args, defaultValue: DiscoverAllMapIds());
        Console.WriteLine($"  Maps to bake   : {string.Join(",", mapIds)}");
        Console.WriteLine();

        // Compute tile-data hash once for the live game. All baked files for this run
        // get stamped with the same hash; the runtime loader rejects files whose hash
        // does not match the live game's hash.
        var tileDataHash = ComputeTileDataHash();
        Console.WriteLine($"  TileDataHash   : 0x{tileDataHash:X16}");
        Console.WriteLine();

        var totalSw = Stopwatch.StartNew();
        var anyFailed = false;

        foreach (var mapId in mapIds)
        {
            try
            {
                BakeMap(mapId, outDir, tileDataHash);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"ERROR baking map {mapId}: {ex}");
                anyFailed = true;
            }
        }

        totalSw.Stop();
        Console.WriteLine();
        Console.WriteLine($"All maps complete in {totalSw.Elapsed.TotalSeconds:F2}s.");

        return anyFailed ? 3 : 0;
    }

    private static int[] ParseMapIds(string[] args, int[] defaultValue)
    {
        for (var i = 2; i < args.Length; i++)
        {
            if (args[i] == "--maps" && i + 1 < args.Length)
            {
                var parts = args[i + 1].Split(',', StringSplitOptions.RemoveEmptyEntries);
                var ids = new int[parts.Length];
                for (var j = 0; j < parts.Length; j++)
                {
                    if (!int.TryParse(parts[j].Trim(), out ids[j]))
                    {
                        throw new ArgumentException($"Invalid map id in --maps: '{parts[j]}'");
                    }
                }
                return ids;
            }
        }

        return defaultValue;
    }

    /// <summary>
    /// Default bake set: every registered, non-internal map that has tile data backing.
    /// Map.Maps[0x7F] is the Internal map and is always skipped.
    /// </summary>
    private static int[] DiscoverAllMapIds()
    {
        var ids = new List<int>();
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
            // Sanity-skip maps with no map files on disk (GetLandTile returns ID 0).
            try
            {
                var tile = map.Tiles.GetLandTile(map.Width / 2, map.Height / 2);
                if (tile.ID == 0)
                {
                    Console.WriteLine($"  Skipping map {i} ({map.Name}) — no tile data on disk.");
                    continue;
                }
            }
            catch
            {
                Console.WriteLine($"  Skipping map {i} ({map.Name}) — tile read failed.");
                continue;
            }
            ids.Add(i);
        }
        return ids.ToArray();
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Usage: BakeStaticWalkabilityCache <dataDir> <outDir> [--maps <id[,id...]>]");
        Console.WriteLine();
        Console.WriteLine("  dataDir  Path to UO client files (tiledata.mul, mapN.mul/uop, etc.)");
        Console.WriteLine("  outDir   Directory to write <mapId>.swb files into");
        Console.WriteLine("  --maps   Optional comma list of map ids. Default: every registered non-Internal map.");
    }

    private static void BootstrapServer(string dataDir)
    {
        // Mirror PathfindingTestFixture / UOContentFixture bootstrap: enough world-state
        // setup to have Map.Maps[i].Tiles populated and TileData.LandTable/ItemTable filled.
        Core.ApplicationAssembly = Assembly.GetExecutingAssembly();
        Core.LoopContext = new EventLoopContext();
        Core.Expansion = Expansion.EJ;

        // SkillsInfo.Configure() reads <Core.BaseDirectory>/Data/skills.json. By default
        // Core.BaseDirectory derives from ApplicationAssembly.Location which here points
        // at the tool's bin directory — there's no Data folder there. Redirect at the
        // existing in-repo Distribution folder, which is the canonical home for skills.json
        // (and Data/bodyTable.cfg etc.). Override via reflection rather than copying GBs
        // of content into the tool's bin dir.
        OverrideBaseDirectoryToDistribution();

        ServerConfiguration.Load(true);
        ServerConfiguration.AssemblyDirectories.Add(Core.BaseDirectory);
        ServerConfiguration.AssemblyDirectories.Add(Path.Combine(Core.BaseDirectory, "Assemblies"));
        ServerConfiguration.DataDirectories.Add(dataDir);

        AssemblyHandler.LoadAssemblies(new[] { "Server.dll", "UOContent.dll" });

        SkillsInfo.Configure();
        Server.Network.NetState.Configure();
        ConfigureMapDefinitions();

        // World.Configure / Timer.Init / RaceDefinitions / MovementImpl are needed for
        // anything that touches mobiles or item state, but for offline static-walkability
        // baking we only need: (1) map definitions registered, (2) TileMatrix readable from
        // the data directory, (3) TileData.LandTable/ItemTable populated. World.Load is
        // explicitly SKIPPED — we don't want to deserialize the live server's Saves
        // directory (saves can be on a different schema, plus Backpack/etc. require a
        // configured DecayScheduler that we don't need for baking anyway).
        Timer.Init(0);
        MovementImpl.Configure();

        // TileData's static cctor short-circuits when running outside a normal server
        // start — see PathfindingTestFixture.ForceLoadTileData. Force-load via reflection
        // so LandTable / ItemTable flags are populated.
        ForceLoadTileData();

        // Sanity check: Trammel's tiles must be readable.
        var trammel = Map.Maps[1];
        if (trammel == null)
        {
            throw new InvalidOperationException(
                "Trammel (mapId=1) was not registered. Check TestMapDefinitions."
            );
        }
        var tile = trammel.Tiles.GetLandTile(1500, 1600);
        if (tile.ID == 0)
        {
            throw new InvalidOperationException(
                $"Trammel tile data did not load — GetLandTile(1500,1600) returned ID 0. " +
                $"Verify map1*.mul (or map1LegacyMUL.uop) exists in the data directory."
            );
        }
    }

    /// <summary>
    /// Inlined replica of Server.Tests.Maps.TestMapDefinitions — we don't reference the
    /// test project from this tool. Keeps the bake tool's dependency graph at just
    /// Server.csproj + UOContent.csproj.
    /// </summary>
    private static void ConfigureMapDefinitions()
    {
        RegisterMap(0, 0, 0, 7168, 4096, 4, "Felucca", MapRules.FeluccaRules);
        RegisterMap(1, 1, 1, 7168, 4096, 0, "Trammel", MapRules.TrammelRules);
        RegisterMap(2, 2, 2, 2304, 1600, 1, "Ilshenar", MapRules.TrammelRules);
        RegisterMap(3, 3, 3, 2560, 2048, 1, "Malas", MapRules.TrammelRules);
        RegisterMap(4, 4, 4, 1448, 1448, 1, "Tokuno", MapRules.TrammelRules);
        RegisterMap(5, 5, 5, 1280, 4096, 1, "TerMur", MapRules.TrammelRules);
        RegisterMap(0x7F, 0x7F, 0x7F, Map.SectorSize, Map.SectorSize, 1, "Internal", MapRules.Internal);
    }

    private static void RegisterMap(
        int mapIndex, int mapID, int fileIndex,
        int width, int height, int season, string name, MapRules rules
    )
    {
        var newMap = new Map(mapID, mapIndex, fileIndex, width, height, season, name, rules);
        Map.Maps[mapIndex] = newMap;
        Map.AllMaps.Add(newMap);
    }

    private static void OverrideBaseDirectoryToDistribution()
    {
        // Walk up from the tool's bin dir to the repo root, then point at <repo>/Distribution.
        var exeDir = AppContext.BaseDirectory;
        var dir = new DirectoryInfo(exeDir);
        while (dir != null
               && !File.Exists(Path.Combine(dir.FullName, "ModernUO.slnx"))
               && !File.Exists(Path.Combine(dir.FullName, "ModernUO.sln")))
        {
            dir = dir.Parent;
        }
        if (dir == null)
        {
            throw new InvalidOperationException(
                $"Could not locate ModernUO.slnx/.sln walking up from {exeDir}. " +
                "Run the tool from inside the ModernUO repo."
            );
        }
        var distribution = Path.Combine(dir.FullName, "Distribution");
        if (!Directory.Exists(distribution))
        {
            throw new InvalidOperationException(
                $"Distribution directory not found at {distribution}. " +
                "The Server project's OutDir typically populates it during a Release build."
            );
        }

        // Core._baseDirectory is private; set it via reflection so the
        // Core.BaseDirectory getter sees it as already-cached.
        var field = typeof(Core).GetField(
            "_baseDirectory",
            BindingFlags.Static | BindingFlags.NonPublic
        );
        if (field == null)
        {
            throw new InvalidOperationException("Core._baseDirectory not found via reflection.");
        }
        field.SetValue(null, distribution);

        Console.WriteLine($"  BaseDirectory  : {distribution}");
    }

    private static void ForceLoadTileData()
    {
        var loadMethod = typeof(TileData).GetMethod(
            "Load",
            BindingFlags.Static | BindingFlags.NonPublic
        );
        if (loadMethod == null)
        {
            throw new InvalidOperationException("TileData.Load not found via reflection.");
        }
        loadMethod.Invoke(null, null);
    }

    /// <summary>
    /// Stable hash of TileData.LandTable + ItemTable Flags. Runtime loader compares
    /// this against the live game's identically computed hash; mismatch ⇒ skip the
    /// file and fall back to the runtime baker. FNV-1a 64-bit over the flag bytes
    /// in fixed (Land then Item, ascending index) order.
    /// </summary>
    public static ulong ComputeTileDataHash()
    {
        const ulong Fnv64Offset = 0xCBF29CE484222325ul;
        const ulong Fnv64Prime  = 0x00000100000001B3ul;

        var hash = Fnv64Offset;

        for (var i = 0; i < TileData.LandTable.Length; i++)
        {
            var flags = (ulong)TileData.LandTable[i].Flags;
            for (var b = 0; b < 8; b++)
            {
                hash ^= (flags >> (b * 8)) & 0xFFul;
                hash *= Fnv64Prime;
            }
        }

        for (var i = 0; i < TileData.ItemTable.Length; i++)
        {
            var flags = (ulong)TileData.ItemTable[i].Flags;
            for (var b = 0; b < 8; b++)
            {
                hash ^= (flags >> (b * 8)) & 0xFFul;
                hash *= Fnv64Prime;
            }
        }

        return hash;
    }

    private static void BakeMap(int mapId, string outDir, ulong tileDataHash)
    {
        var map = Map.Maps[mapId];
        if (map == null || map == Map.Internal)
        {
            throw new InvalidOperationException($"Map id {mapId} is not registered.");
        }

        var chunksX = map.Width >> 4;
        var chunksY = map.Height >> 4;
        var totalChunks = chunksX * chunksY;

        Console.WriteLine($"=== Map {mapId} ({map.Name}) — {map.Width}x{map.Height}, {chunksX}x{chunksY} chunks ({totalChunks:N0} total) ===");

        var path = Path.Combine(outDir, $"{mapId}.swb");
        Console.WriteLine($"  Writing : {path}");

        var bakeSw = Stopwatch.StartNew();
        var tier0Count = 0;
        var tier1Count = 0;
        var tier2Count = 0;
        var tier3Count = 0;
        var tier3WithMultiZCount = 0;

        // Index is `chunkX * chunksY + chunkY` -> (fileOffset, tier, flags).
        var fileOffsets = new uint[totalChunks];
        var tiers = new byte[totalChunks];
        var indexFlags = new byte[totalChunks];

        // Per-cell scratch buffers, reused across every chunk.
        var mask = new byte[CellsPerChunk];
        var bakedSourceZ = new sbyte[CellsPerChunk];
        var destZN = new sbyte[CellsPerChunk];
        var destZNE = new sbyte[CellsPerChunk];
        var destZE = new sbyte[CellsPerChunk];
        var destZSE = new sbyte[CellsPerChunk];
        var destZS = new sbyte[CellsPerChunk];
        var destZSW = new sbyte[CellsPerChunk];
        var destZW = new sbyte[CellsPerChunk];
        var destZNW = new sbyte[CellsPerChunk];
        var multiZCells = new byte[32];
        var landZ = new sbyte[CellsPerChunk];

        // Reusable 10-byte scratch for Tier 1 uniform record (z + mask + 8 destZ).
        // Hoisted out of the chunk loop to keep CA2014 quiet.
        var tier1Buf = new byte[10];

        // MemoryMappedFile-backed FileStream must be opened ReadWrite. The bake writer
        // resizes (via FileStream.SetLength) as it grows and truncates back to the
        // exact byte count on Dispose, so the on-disk file matches BinaryWriter output.
        var indexBytes = totalChunks * IndexEntrySize;
        var headerPlusIndex = HeaderSize + indexBytes;

        // Initial size: header+index + a generous data budget so we avoid resize churn
        // during the chunk loop. Trammel post-v2 tops out near 37 MB; oversize to 256 MB.
        // Anything larger gets handled by EnsureCapacity's exponential growth.
        var initialSize = (long)Math.Max(256 * 1024 * 1024, headerPlusIndex + (1 << 20));

        using var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        using var writer = new BakeFileWriter(fs, initialSize);

        // Reserve header (48 bytes) and index region by advancing past them — we'll
        // seek back and rewrite the header + index with real offsets at the end.
        writer.Seek(headerPlusIndex, SeekOrigin.Begin);
        Debug.Assert(writer.Position == headerPlusIndex);

        var lastReportedPercent = -1;

        for (var cx = 0; cx < chunksX; cx++)
        {
            for (var cy = 0; cy < chunksY; cy++)
            {
                BakeOneChunk(
                    map, cx, cy,
                    mask, bakedSourceZ,
                    destZN, destZNE, destZE, destZSE,
                    destZS, destZSW, destZW, destZNW,
                    multiZCells, landZ,
                    out var hasAnyMultiZ, out var hasAnyWalkableStatic
                );

                var indexSlot = cx * chunksY + cy;

                // ── Tier 0: uniform impassable ────────────────────────────────────
                if (IsAllZeroMask(mask))
                {
                    tiers[indexSlot] = Tier0_UniformImpassable;
                    fileOffsets[indexSlot] = 0;
                    indexFlags[indexSlot] = 0;
                    tier0Count++;
                    continue;
                }

                // ── Tier 1: uniform walkable flat ─────────────────────────────────
                // All 256 cells share BakedSourceZ + Mask + 8 DestZ values, no multi-Z.
                if (!hasAnyMultiZ && IsUniform(mask, bakedSourceZ, destZN, destZNE, destZE, destZSE, destZS, destZSW, destZW, destZNW))
                {
                    tiers[indexSlot] = Tier1_UniformWalkableFlat;
                    fileOffsets[indexSlot] = checked((uint)writer.Position);
                    indexFlags[indexSlot] = 0;
                    tier1Count++;

                    // Layout: uniformZ (sbyte) + uniformMask (byte) + uniformDestZ × 8 = 10 bytes
                    tier1Buf[0] = (byte)bakedSourceZ[0];
                    tier1Buf[1] = mask[0];
                    tier1Buf[2] = (byte)destZN[0];
                    tier1Buf[3] = (byte)destZNE[0];
                    tier1Buf[4] = (byte)destZE[0];
                    tier1Buf[5] = (byte)destZSE[0];
                    tier1Buf[6] = (byte)destZS[0];
                    tier1Buf[7] = (byte)destZSW[0];
                    tier1Buf[8] = (byte)destZW[0];
                    tier1Buf[9] = (byte)destZNW[0];
                    writer.Write(tier1Buf.AsSpan());
                    continue;
                }

                // ── Tier 2: slope-only land (no walkable statics, no multi-Z) ─────
                // Mask varies by land slope but no statics drive walkability. Replay
                // at load time by re-running the baker per cell with the stored landZ.
                if (!hasAnyMultiZ && !hasAnyWalkableStatic)
                {
                    tiers[indexSlot] = Tier2_SlopeOnlyLand;
                    fileOffsets[indexSlot] = checked((uint)writer.Position);
                    indexFlags[indexSlot] = 0;
                    tier2Count++;

                    // Layout: landZ[256] = 256 bytes
                    writer.Write(MemoryMarshal.AsBytes(landZ.AsSpan()));
                    continue;
                }

                // ── Tier 3: full per-cell record ──────────────────────────────────
                tiers[indexSlot] = Tier3_FullPerCell;
                fileOffsets[indexSlot] = checked((uint)writer.Position);
                indexFlags[indexSlot] = (byte)(hasAnyMultiZ ? FlagHasAnyMultiZ : 0);
                tier3Count++;
                if (hasAnyMultiZ)
                {
                    tier3WithMultiZCount++;
                }

                // Layout (no multi-Z): BakedSourceZ[256], Mask[256], DestZN..NW (8 * 256), HasAnyMultiZ (1) = 2,561 bytes
                // Layout (multi-Z):    + MultiZCells[32]                                                  = 2,593 bytes
                writer.Write(MemoryMarshal.AsBytes(bakedSourceZ.AsSpan()));
                writer.Write(mask.AsSpan(0, CellsPerChunk));
                writer.Write(MemoryMarshal.AsBytes(destZN.AsSpan()));
                writer.Write(MemoryMarshal.AsBytes(destZNE.AsSpan()));
                writer.Write(MemoryMarshal.AsBytes(destZE.AsSpan()));
                writer.Write(MemoryMarshal.AsBytes(destZSE.AsSpan()));
                writer.Write(MemoryMarshal.AsBytes(destZS.AsSpan()));
                writer.Write(MemoryMarshal.AsBytes(destZSW.AsSpan()));
                writer.Write(MemoryMarshal.AsBytes(destZW.AsSpan()));
                writer.Write(MemoryMarshal.AsBytes(destZNW.AsSpan()));
                writer.Write((byte)(hasAnyMultiZ ? 1 : 0));
                if (hasAnyMultiZ)
                {
                    writer.Write(multiZCells.AsSpan(0, multiZCells.Length));
                }
            }

            var pct = (int)(((cx + 1) * 100L) / chunksX);
            if (pct != lastReportedPercent && (pct % 5 == 0 || cx == chunksX - 1))
            {
                lastReportedPercent = pct;
                Console.WriteLine($"    ...{pct,3}% (chunkX {cx + 1}/{chunksX}, t0={tier0Count:N0} t1={tier1Count:N0} t2={tier2Count:N0} t3={tier3Count:N0})");
            }
        }

        bakeSw.Stop();
        var dataEnd = writer.Position;

        // Rewrite header and index with real values. Build the index in a single
        // contiguous byte buffer (6 bytes × N entries) so we get one bulk Write
        // instead of 3 Write calls × N entries.
        writer.Seek(0, SeekOrigin.Begin);
        WriteHeader(writer, mapId, chunksX, chunksY, tileDataHash, bakeTimestamp: DateTime.UtcNow.Ticks);
        WriteIndex(writer, fileOffsets, tiers, indexFlags);

        // Move position back to the end of data so Dispose truncates to the right size.
        writer.Seek(dataEnd, SeekOrigin.Begin);
        writer.Flush();
        var totalBytes = dataEnd;

        Console.WriteLine();
        Console.WriteLine($"  Map {mapId} done:");
        Console.WriteLine($"    Total chunks         : {totalChunks:N0}");
        Console.WriteLine($"    Tier 0 (uni. impass) : {tier0Count:N0} ({(100.0 * tier0Count / totalChunks):F1}%)");
        Console.WriteLine($"    Tier 1 (uni. walk)   : {tier1Count:N0} ({(100.0 * tier1Count / totalChunks):F1}%)");
        Console.WriteLine($"    Tier 2 (slope-only)  : {tier2Count:N0} ({(100.0 * tier2Count / totalChunks):F1}%)");
        Console.WriteLine($"    Tier 3 (per-cell)    : {tier3Count:N0} ({(100.0 * tier3Count / totalChunks):F1}%)");
        Console.WriteLine($"      └ with multi-Z     : {tier3WithMultiZCount:N0} ({(tier3Count == 0 ? 0.0 : 100.0 * tier3WithMultiZCount / tier3Count):F1}% of Tier 3)");
        Console.WriteLine($"    File size            : {totalBytes:N0} bytes ({(totalBytes / 1024.0 / 1024.0):F2} MB)");
        Console.WriteLine($"    Bake time            : {bakeSw.Elapsed.TotalSeconds:F2}s ({(bakeSw.Elapsed.TotalMilliseconds / totalChunks):F2} ms/chunk)");
        Console.WriteLine();
    }

    /// <summary>
    /// Replicates StaticWalkabilityCache.BuildChunk for a single 16x16 chunk, writing the
    /// per-cell results into the provided scratch buffers. Also captures landZ per cell
    /// (for Tier 2 encoding) and tracks whether ANY cell's chosen surface came from a
    /// walkable static (vs land-only).
    /// </summary>
    private static void BakeOneChunk(
        Map map, int chunkX, int chunkY,
        byte[] mask, sbyte[] bakedSourceZ,
        sbyte[] destZN, sbyte[] destZNE, sbyte[] destZE, sbyte[] destZSE,
        sbyte[] destZS, sbyte[] destZSW, sbyte[] destZW, sbyte[] destZNW,
        byte[] multiZCells, sbyte[] landZ,
        out bool hasAnyMultiZ, out bool hasAnyWalkableStatic
    )
    {
        Array.Clear(mask, 0, CellsPerChunk);
        Array.Clear(bakedSourceZ, 0, CellsPerChunk);
        Array.Clear(destZN, 0, CellsPerChunk);
        Array.Clear(destZNE, 0, CellsPerChunk);
        Array.Clear(destZE, 0, CellsPerChunk);
        Array.Clear(destZSE, 0, CellsPerChunk);
        Array.Clear(destZS, 0, CellsPerChunk);
        Array.Clear(destZSW, 0, CellsPerChunk);
        Array.Clear(destZW, 0, CellsPerChunk);
        Array.Clear(destZNW, 0, CellsPerChunk);
        Array.Clear(multiZCells, 0, multiZCells.Length);
        Array.Clear(landZ, 0, CellsPerChunk);
        hasAnyMultiZ = false;
        hasAnyWalkableStatic = false;

        var baseX = chunkX << 4;
        var baseY = chunkY << 4;

        for (var dy = 0; dy < ChunkSize; dy++)
        {
            for (var dx = 0; dx < ChunkSize; dx++)
            {
                var x = baseX + dx;
                var y = baseY + dy;
                var cell = (dy << 4) | dx;

                map.GetAverageZ(x, y, out _, out var avgZ, out _);
                landZ[cell] = (sbyte)avgZ;

                var standingZ = (sbyte)StaticWalkabilityBaker.ComputeStandingZ(map, x, y, avgZ);

                var result = StaticWalkabilityBaker.ComputeMaskAt(map, x, y, standingZ);

                mask[cell] = result.Mask;
                bakedSourceZ[cell] = standingZ;
                destZN[cell]  = result.DestZ_N;
                destZNE[cell] = result.DestZ_NE;
                destZE[cell]  = result.DestZ_E;
                destZSE[cell] = result.DestZ_SE;
                destZS[cell]  = result.DestZ_S;
                destZSW[cell] = result.DestZ_SW;
                destZW[cell]  = result.DestZ_W;
                destZNW[cell] = result.DestZ_NW;

                if (CountReachableSurfaces(map, x, y, standingZ) > 1)
                {
                    multiZCells[cell >> 3] |= (byte)(1 << (cell & 7));
                    hasAnyMultiZ = true;
                }

                // Tier 2 detection signal: any walkable, surface, non-impassable static
                // tile present at this cell that creates a candidate surface for the
                // walker disqualifies the chunk from being "slope-only land".
                if (!hasAnyWalkableStatic && CellHasWalkableStatic(map, x, y))
                {
                    hasAnyWalkableStatic = true;
                }
            }
        }
    }

    private static bool CellHasWalkableStatic(Map map, int x, int y)
    {
        foreach (var tile in map.Tiles.GetStaticAndMultiTiles(x, y))
        {
            var data = TileData.ItemTable[tile.ID & TileData.MaxItemValue];
            if (data.Surface && !data.Impassable)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Local replica of <see cref="StaticWalkabilityCache.CountReachableSurfaces"/> so the
    /// bake tool stays decoupled from the cache's internals (no need to add InternalsVisibleTo).
    /// </summary>
    private static int CountReachableSurfaces(Map map, int x, int y, sbyte sourceZ)
    {
        var startTop = sourceZ + PersonHeight;
        var stepTop = startTop + StepHeight;
        var count = 0;

        foreach (var tile in map.Tiles.GetStaticAndMultiTiles(x, y))
        {
            var data = TileData.ItemTable[tile.ID & TileData.MaxItemValue];
            if (!data.Surface || data.Impassable)
            {
                continue;
            }

            var itemZ = tile.Z;
            var itemTop = data.Bridge ? itemZ : itemZ + data.Height;

            if (stepTop < itemTop)
            {
                continue;
            }

            if (sourceZ + PersonHeight > itemZ && itemZ + data.Height > sourceZ)
            {
                count++;
            }
        }

        var landTile = map.Tiles.GetLandTile(x, y);
        var landFlags = TileData.LandTable[landTile.ID & TileData.MaxLandValue].Flags;
        if (!landTile.Ignored && (landFlags & TileFlag.Impassable) == 0)
        {
            map.GetAverageZ(x, y, out var landZ, out _, out var landTop);
            if (stepTop >= landZ && sourceZ + PersonHeight > landZ && landTop > sourceZ)
            {
                count++;
            }
        }

        return count;
    }

    private static bool IsAllZeroMask(byte[] mask)
    {
        for (var i = 0; i < mask.Length; i++)
        {
            if (mask[i] != 0)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// True when the chunk has uniform mask, BakedSourceZ, and all 8 DestZ arrays
    /// (Tier 1 candidate). Caller MUST also confirm <c>!hasAnyMultiZ</c>.
    /// </summary>
    private static bool IsUniform(
        byte[] mask, sbyte[] bakedSourceZ,
        sbyte[] destZN, sbyte[] destZNE, sbyte[] destZE, sbyte[] destZSE,
        sbyte[] destZS, sbyte[] destZSW, sbyte[] destZW, sbyte[] destZNW
    )
    {
        var m0 = mask[0];
        var z0 = bakedSourceZ[0];
        var dN = destZN[0];
        var dNE = destZNE[0];
        var dE = destZE[0];
        var dSE = destZSE[0];
        var dS = destZS[0];
        var dSW = destZSW[0];
        var dW = destZW[0];
        var dNW = destZNW[0];

        for (var i = 1; i < CellsPerChunk; i++)
        {
            if (mask[i] != m0
                || bakedSourceZ[i] != z0
                || destZN[i] != dN
                || destZNE[i] != dNE
                || destZE[i] != dE
                || destZSE[i] != dSE
                || destZS[i] != dS
                || destZSW[i] != dSW
                || destZW[i] != dW
                || destZNW[i] != dNW)
            {
                return false;
            }
        }
        return true;
    }

    private static void WriteHeader(
        BakeFileWriter writer, int mapId, int chunksX, int chunksY, ulong tileDataHash, long bakeTimestamp
    )
    {
        writer.Write(Magic);                          // 4
        writer.Write(FormatVersion);                  // 4
        writer.Write((uint)mapId);                    // 4
        writer.Write((uint)chunksX);                  // 4
        writer.Write((uint)chunksY);                  // 4
        writer.Write(tileDataHash);                   // 8
        writer.Write((ulong)bakeTimestamp);           // 8
        writer.Write((ulong)HeaderSize);              // 8 (chunkIndexOffset)
        // total = 44 bytes; pad to 48 for alignment
        writer.Write(0u);                             // 4 reserved -> 48
    }

    /// <summary>
    /// Bulk-builds the chunk index in a single contiguous byte buffer (6 bytes ×
    /// N entries) and writes it in one span call. For Trammel that's ~115K entries —
    /// avoiding per-entry calls saves ~345K individual writes.
    /// </summary>
    private static void WriteIndex(BakeFileWriter writer, uint[] fileOffsets, byte[] tiers, byte[] indexFlags)
    {
        var entryCount = fileOffsets.Length;
        var buf = new byte[entryCount * IndexEntrySize];
        var span = buf.AsSpan();

        for (var i = 0; i < entryCount; i++)
        {
            var offset = i * IndexEntrySize;
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset, 4), fileOffsets[i]);
            span[offset + 4] = tiers[i];
            span[offset + 5] = indexFlags[i];
        }

        writer.Write(span);
    }
}
