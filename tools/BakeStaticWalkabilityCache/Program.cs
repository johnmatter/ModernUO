using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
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
/// </summary>
internal static class Program
{
    private const uint Magic = 0x53574200u; // "SWB\0"
    private const uint FormatVersion = 1u;
    private const int HeaderSize = 48;
    private const int IndexEntrySize = 6;
    private const int ChunkSize = 16;
    private const int CellsPerChunk = 256;
    private const int PersonHeight = 16;
    private const int StepHeight = 2;

    private const byte Tier0_UniformImpassable = 0;
    private const byte Tier1_UniformWalkableFlat = 1;
    private const byte Tier3_FullPerCell = 3;

    private static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            PrintUsage();
            return 1;
        }

        var dataDir = args[0];
        var outDir = args[1];
        var mapIds = ParseMapIds(args, defaultValue: new[] { 1 });

        if (!Directory.Exists(dataDir))
        {
            Console.Error.WriteLine($"ERROR: data directory does not exist: {dataDir}");
            return 2;
        }

        Directory.CreateDirectory(outDir);

        Console.WriteLine($"BakeStaticWalkabilityCache — Plan 2E.1.A v{FormatVersion}");
        Console.WriteLine($"  Data directory : {dataDir}");
        Console.WriteLine($"  Output         : {Path.GetFullPath(outDir)}");
        Console.WriteLine($"  Maps to bake   : {string.Join(",", mapIds)}");
        Console.WriteLine();

        BootstrapServer(dataDir);

        var totalSw = Stopwatch.StartNew();
        var anyFailed = false;

        foreach (var mapId in mapIds)
        {
            try
            {
                BakeMap(mapId, outDir);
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

    private static void PrintUsage()
    {
        Console.WriteLine("Usage: BakeStaticWalkabilityCache <dataDir> <outDir> [--maps <id[,id...]>]");
        Console.WriteLine();
        Console.WriteLine("  dataDir  Path to UO client files (tiledata.mul, mapN.mul/uop, etc.)");
        Console.WriteLine("  outDir   Directory to write <mapId>.swb files into");
        Console.WriteLine("  --maps   Optional comma list of map ids. Default: 1 (Trammel)");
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

    private static void BakeMap(int mapId, string outDir)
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
        var tier3Count = 0;
        var dataBytesWritten = 0L;

        // Index is `chunkX * chunksY + chunkY` -> (fileOffset, tier, flags).
        var fileOffsets = new uint[totalChunks];
        var tiers = new byte[totalChunks];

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

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        using var bw = new BinaryWriter(fs);

        // Reserve header (48 bytes) and index region by writing zeros — we'll seek back
        // and rewrite the header at the end, and rewrite the index with real offsets.
        var indexBytes = totalChunks * IndexEntrySize;
        var headerPlusIndex = HeaderSize + indexBytes;
        bw.Write(new byte[headerPlusIndex]);
        Debug.Assert(fs.Position == headerPlusIndex);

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
                    multiZCells, out var hasAnyMultiZ
                );

                var indexSlot = cx * chunksY + cy;

                if (IsAllZeroMask(mask))
                {
                    // Tier 0 — uniform impassable. Index entry alone encodes everything;
                    // no chunk data record is appended. fileOffset stays 0 to signal
                    // "no record".
                    tiers[indexSlot] = Tier0_UniformImpassable;
                    fileOffsets[indexSlot] = 0;
                    tier0Count++;
                    continue;
                }

                // Tier 3 — full per-cell record.
                tiers[indexSlot] = Tier3_FullPerCell;
                fileOffsets[indexSlot] = checked((uint)fs.Position);
                tier3Count++;

                // Layout: BakedSourceZ[256], Mask[256], DestZN..NW (8 * 256), MultiZCells[32], HasAnyMultiZ (1 byte pad).
                // ~2,593 bytes per Tier 3 chunk.
                WriteSbyteArray(bw, bakedSourceZ);
                bw.Write(mask, 0, CellsPerChunk);
                WriteSbyteArray(bw, destZN);
                WriteSbyteArray(bw, destZNE);
                WriteSbyteArray(bw, destZE);
                WriteSbyteArray(bw, destZSE);
                WriteSbyteArray(bw, destZS);
                WriteSbyteArray(bw, destZSW);
                WriteSbyteArray(bw, destZW);
                WriteSbyteArray(bw, destZNW);
                bw.Write(multiZCells, 0, multiZCells.Length);
                bw.Write((byte)(hasAnyMultiZ ? 1 : 0));

                dataBytesWritten = fs.Position - headerPlusIndex;
            }

            var pct = (int)(((cx + 1) * 100L) / chunksX);
            if (pct != lastReportedPercent && (pct % 5 == 0 || cx == chunksX - 1))
            {
                lastReportedPercent = pct;
                Console.WriteLine($"    ...{pct,3}% (chunkX {cx + 1}/{chunksX}, tier0={tier0Count:N0}, tier3={tier3Count:N0})");
            }
        }

        bakeSw.Stop();
        var dataEnd = fs.Position;

        // Rewrite header and index with real values.
        fs.Position = 0;
        WriteHeader(bw, mapId, chunksX, chunksY, tileDataHash: 0, bakeTimestamp: DateTime.UtcNow.Ticks);
        WriteIndex(bw, fileOffsets, tiers);

        fs.Flush();
        var totalBytes = dataEnd;

        Console.WriteLine();
        Console.WriteLine($"  Map {mapId} done:");
        Console.WriteLine($"    Total chunks      : {totalChunks:N0}");
        Console.WriteLine($"    Tier 0 (uniform)  : {tier0Count:N0} ({(100.0 * tier0Count / totalChunks):F1}%)");
        Console.WriteLine($"    Tier 3 (per-cell) : {tier3Count:N0} ({(100.0 * tier3Count / totalChunks):F1}%)");
        Console.WriteLine($"    File size         : {totalBytes:N0} bytes ({(totalBytes / 1024.0 / 1024.0):F2} MB)");
        Console.WriteLine($"    Bake time         : {bakeSw.Elapsed.TotalSeconds:F2}s ({(bakeSw.Elapsed.TotalMilliseconds / totalChunks):F2} ms/chunk)");
        Console.WriteLine();
    }

    /// <summary>
    /// Replicates StaticWalkabilityCache.BuildChunk for a single 16x16 chunk, writing the
    /// per-cell results into the provided scratch buffers.
    /// </summary>
    private static void BakeOneChunk(
        Map map, int chunkX, int chunkY,
        byte[] mask, sbyte[] bakedSourceZ,
        sbyte[] destZN, sbyte[] destZNE, sbyte[] destZE, sbyte[] destZSE,
        sbyte[] destZS, sbyte[] destZSW, sbyte[] destZW, sbyte[] destZNW,
        byte[] multiZCells, out bool hasAnyMultiZ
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
        hasAnyMultiZ = false;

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
            }
        }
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

    private static void WriteHeader(
        BinaryWriter bw, int mapId, int chunksX, int chunksY, ulong tileDataHash, long bakeTimestamp
    )
    {
        bw.Write(Magic);                          // 4
        bw.Write(FormatVersion);                  // 4
        bw.Write((uint)mapId);                    // 4
        bw.Write((uint)chunksX);                  // 4
        bw.Write((uint)chunksY);                  // 4
        bw.Write(tileDataHash);                   // 8
        bw.Write((ulong)bakeTimestamp);           // 8
        bw.Write((ulong)HeaderSize);              // 8 (chunkIndexOffset)
        // total = 44 bytes; pad to 48 for alignment
        bw.Write(0u);                             // 4 reserved -> 48
    }

    private static void WriteIndex(BinaryWriter bw, uint[] fileOffsets, byte[] tiers)
    {
        for (var i = 0; i < fileOffsets.Length; i++)
        {
            bw.Write(fileOffsets[i]);             // 4
            bw.Write(tiers[i]);                   // 1
            bw.Write((byte)0);                    // 1 flags reserved
        }
    }

    private static void WriteSbyteArray(BinaryWriter bw, sbyte[] data)
    {
        for (var i = 0; i < data.Length; i++)
        {
            bw.Write(data[i]);
        }
    }
}
