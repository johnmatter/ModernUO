using System;
using System.IO;
using Server.Engines.Pathing.Cache;
using Xunit;

namespace Server.Tests.Pathfinding;

/// <summary>
/// Unit coverage for the in-process baker. Validates that a freshly baked file is
/// loadable by <see cref="PrecomputedCacheFile.Open"/>, that the header stamps the
/// live tile-data hash, that <see cref="PrecomputedCacheFile.TryReadTileDataHash"/>
/// reads it back, and that a sample chunk round-trips through bake → load → query
/// with the same answer the runtime baker would have produced.
/// </summary>
[Collection("Sequential Pathfinding Tests")]
public class WalkabilityCacheBakerTests : IDisposable
{
    private readonly string _scratchDir;

    public WalkabilityCacheBakerTests()
    {
        _scratchDir = Path.Combine(
            Path.GetTempPath(),
            "modernuo-baker-tests-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(_scratchDir);
    }

    public void Dispose()
    {
        StaticWalkabilityCache.Instance.UnloadAllPrecomputed();
        StaticWalkabilityCache.Instance.Clear();
        try
        {
            Directory.Delete(_scratchDir, recursive: true);
        }
        catch
        {
            // best effort
        }
    }

    [Fact]
    public void BakeMap_ProducesLoadableFile_WithLiveHashAndPositiveDimensions()
    {
        var path = Path.Combine(_scratchDir, "1.swb");

        var result = WalkabilityCacheBaker.BakeMap(mapId: 1, outputPath: path);

        Assert.True(File.Exists(path), $"Bake should produce {path}");
        Assert.True(result.FileSize > 0, "Bake reports a non-empty file size.");
        Assert.True(result.TotalChunks > 0, "Bake reports > 0 chunks for Trammel.");
        Assert.Equal(1, result.MapId);
        Assert.True(
            result.Tier0Count + result.Tier1Count + result.Tier2Count + result.Tier3Count
                == result.TotalChunks,
            "Tier counts sum to TotalChunks."
        );

        // Header reads back the same hash the bake stamped.
        var liveHash = PrecomputedCacheFile.ComputeLiveTileDataHash();
        var headerHash = PrecomputedCacheFile.TryReadTileDataHash(path);
        Assert.Equal(liveHash, headerHash);

        using var file = PrecomputedCacheFile.Open(path);
        Assert.Equal(1, file.MapId);
        Assert.Equal(liveHash, file.TileDataHash);
        Assert.True(file.ChunksX > 0 && file.ChunksY > 0);
    }

    [Fact]
    public void BakeMap_ChunkRoundTrip_MatchesRuntimeBaker()
    {
        // Bake the file, open it, query the same cell two ways: through the cache
        // (which resolves from the file) and directly via the runtime baker. Both
        // should produce the same mask for a default walker.
        var path = Path.Combine(_scratchDir, "1.swb");
        WalkabilityCacheBaker.BakeMap(mapId: 1, outputPath: path);

        // Pick a known well-behaved cell: the open Trammel countryside near Britain.
        // A handful of representative coordinates so we don't depend on a single
        // pathological tile.
        var sampleCells = new (int x, int y, sbyte z)[]
        {
            (1500, 1600, 10),
            (1496, 1628, 10),
            (1530, 1660, 10),
        };

        var cache = StaticWalkabilityCache.Instance;
        var map = Map.Maps[1];

        // File-loaded path:
        cache.UnloadAllPrecomputed();
        cache.Clear();
        cache.LoadPrecomputed(1, path);

        foreach (var (x, y, z) in sampleCells)
        {
            var fileOk = cache.TryGetMask(
                map, x, y, z,
                out var fileMask,
                out _, out _, out _, out _, out _, out _, out _, out _,
                out var fileHitKind
            );

            // Runtime-baker path:
            cache.UnloadAllPrecomputed();
            cache.Clear();
            var bakerOk = cache.TryGetMask(
                map, x, y, z,
                out var bakerMask,
                out _, out _, out _, out _, out _, out _, out _, out _,
                out var bakerHitKind
            );

            // Both paths either succeed with the same answer, or both fall through
            // (Fallthrough_MultiZ / Fallthrough_OffMap / Fallthrough_SourceZMismatch).
            Assert.Equal(bakerOk, fileOk);
            if (bakerOk && fileOk)
            {
                Assert.Equal(bakerMask, fileMask);
            }
            else
            {
                // Both paths agree the cell is fall-through; fine.
                Assert.NotEqual(CacheHitKind.Hit, fileHitKind);
                Assert.NotEqual(CacheHitKind.Hit, bakerHitKind);
            }

            // Restore file path for the next cell.
            cache.LoadPrecomputed(1, path);
        }
    }

    [Fact]
    public void BakeMap_AtomicRename_NoTempFileLingers()
    {
        var path = Path.Combine(_scratchDir, "1.swb");
        WalkabilityCacheBaker.BakeMap(mapId: 1, outputPath: path);

        Assert.True(File.Exists(path));
        Assert.False(File.Exists(path + ".tmp"),
            "Bake's tmp file should have been atomically renamed away by the time BakeMap returns.");
    }

    [Fact]
    public void BakeMap_TileDataHashOverride_AppearsInHeader()
    {
        // When a caller stamps a non-live hash (e.g. for a test or a pinned
        // content-update bundle), TryReadTileDataHash echoes it back and Open
        // would reject it on tile-data-mismatch — but the file is still well-formed.
        var path = Path.Combine(_scratchDir, "1.swb");
        const ulong CustomHash = 0xCAFEF00DDEADBEEFul;

        WalkabilityCacheBaker.BakeMap(mapId: 1, outputPath: path, tileDataHashOverride: CustomHash);

        Assert.Equal(CustomHash, PrecomputedCacheFile.TryReadTileDataHash(path));
    }

    [Fact]
    public void BakeMap_InvalidMapId_Throws()
    {
        var path = Path.Combine(_scratchDir, "bogus.swb");
        Assert.Throws<InvalidOperationException>(
            () => WalkabilityCacheBaker.BakeMap(mapId: 0x7F /* Internal */, outputPath: path)
        );
        Assert.False(File.Exists(path), "Failed bake should not leave a destination file behind.");
    }
}
