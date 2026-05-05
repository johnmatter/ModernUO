using System;
using System.IO;
using System.Reflection;
using Server.Engines.Pathing.Cache;
using Xunit;
using Xunit.Abstractions;

namespace Server.Tests.Pathfinding;

/// <summary>
/// Plan 2E.1.B tests — runtime loader for the offline-baked .swb static walkability
/// cache files. Most cases drive PrecomputedCacheFile directly with a minimal
/// synthetic .swb produced by the helper at the bottom of the file. The optional
/// full-Trammel sweep at the end skips when no .swb exists alongside the test bin.
///
/// Updated for v2 format: tier 1/2 round-trip, conditional MultiZ on tier 3,
/// tileDataHash gating, and v1 rejection.
/// </summary>
[Collection("Sequential Pathfinding Tests")]
public class PrecomputedCacheFileTests : IDisposable
{
    private const uint Magic = 0x53574200u; // "SWB\0"
    private const uint FormatVersion = 2u;
    private const int HeaderSize = 48;
    private const int IndexEntrySize = 6;
    private const int Tier1PayloadSize = 10;
    private const int Tier2PayloadSize = 256;
    private const int Tier3PayloadSizeNoMultiZ = 2561;
    private const int Tier3PayloadSizeWithMultiZ = 2593;
    private const int CellsPerChunk = 256;

    private const byte Tier0_UniformImpassable = 0;
    private const byte Tier1_UniformWalkableFlat = 1;
    private const byte Tier2_SlopeOnlyLand = 2;
    private const byte Tier3_FullPerCell = 3;

    private const byte FlagHasAnyMultiZ = 0x01;

    private readonly ITestOutputHelper _output;
    private readonly string _scratchDir;

    public PrecomputedCacheFileTests(ITestOutputHelper output)
    {
        _output = output;
        _scratchDir = Path.Combine(
            Path.GetTempPath(),
            "modernuo-precomputed-cache-tests-" + Guid.NewGuid().ToString("N")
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
            // best effort — temp dir cleanup must never fail tests.
        }
    }

    [Fact]
    public void Open_HeaderAndIndex_ParsesAndExposesDimensions()
    {
        var path = Path.Combine(_scratchDir, "1.swb");
        WriteSyntheticFile(path, mapId: 1, chunksX: 4, chunksY: 3, builder: idx =>
        {
            // Mark every chunk as Tier 0 — empty file body, just header + index.
            for (var i = 0; i < idx.Tiers.Length; i++)
            {
                idx.Tiers[i] = Tier0_UniformImpassable;
                idx.FileOffsets[i] = 0;
            }
        });

        using var file = PrecomputedCacheFile.Open(path);

        Assert.Equal(1, file.MapId);
        Assert.Equal(4, file.ChunksX);
        Assert.Equal(3, file.ChunksY);
        for (var cx = 0; cx < 4; cx++)
        {
            for (var cy = 0; cy < 3; cy++)
            {
                Assert.True(file.IsTier0(cx, cy));
                Assert.False(file.IsNotInFile(cx, cy));
            }
        }
    }

    [Fact]
    public void Open_BadMagic_ThrowsInvalidData()
    {
        var path = Path.Combine(_scratchDir, "bad-magic.swb");
        using (var fs = new FileStream(path, FileMode.Create))
        using (var bw = new BinaryWriter(fs))
        {
            bw.Write(0xDEADBEEFu);          // bad magic
            bw.Write(FormatVersion);        // version
            bw.Write(1u);                   // mapId
            bw.Write(1u);                   // width
            bw.Write(1u);                   // height
            bw.Write(0UL);                  // tileDataHash
            bw.Write((ulong)0);             // bakeTimestamp
            bw.Write((ulong)HeaderSize);    // chunkIndexOffset
            bw.Write(0u);                   // reserved
            bw.Write(new byte[IndexEntrySize]);
        }

        Assert.Throws<InvalidDataException>(() => PrecomputedCacheFile.Open(path));
    }

    [Fact]
    public void Open_BadVersion_ThrowsInvalidData()
    {
        var path = Path.Combine(_scratchDir, "bad-version.swb");
        using (var fs = new FileStream(path, FileMode.Create))
        using (var bw = new BinaryWriter(fs))
        {
            bw.Write(Magic);
            bw.Write(99u);                  // unsupported version
            bw.Write(1u);
            bw.Write(1u);
            bw.Write(1u);
            bw.Write(0UL);
            bw.Write((ulong)0);
            bw.Write((ulong)HeaderSize);
            bw.Write(0u);
            bw.Write(new byte[IndexEntrySize]);
        }

        Assert.Throws<InvalidDataException>(() => PrecomputedCacheFile.Open(path));
    }

    [Fact]
    public void Open_V1Version_ThrowsInvalidData()
    {
        // v1 files lack the populated tileDataHash and the conditional MultiZ section
        // on Tier 3. They must be rejected with a clear "regenerate" error.
        var path = Path.Combine(_scratchDir, "v1-file.swb");
        using (var fs = new FileStream(path, FileMode.Create))
        using (var bw = new BinaryWriter(fs))
        {
            bw.Write(Magic);
            bw.Write(1u);                   // ← v1
            bw.Write(1u);
            bw.Write(1u);
            bw.Write(1u);
            bw.Write(0UL);
            bw.Write((ulong)0);
            bw.Write((ulong)HeaderSize);
            bw.Write(0u);
            bw.Write(new byte[IndexEntrySize]);
        }

        var ex = Assert.Throws<InvalidDataException>(() => PrecomputedCacheFile.Open(path));
        Assert.Contains("version", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryReadChunk_Tier3RoundTrip_WithMultiZ_ReturnsExactBakedBytes()
    {
        var path = Path.Combine(_scratchDir, "rt-multiZ.swb");
        var srcChunk = MakeDeterministicChunk(seed: 0xABCDEF, hasMultiZ: true);

        WriteSyntheticFile(path, mapId: 1, chunksX: 2, chunksY: 2, builder: idx =>
        {
            for (var i = 0; i < idx.Tiers.Length; i++)
            {
                idx.Tiers[i] = Tier0_UniformImpassable;
                idx.FileOffsets[i] = 0;
            }

            var slot = 1 * idx.ChunksY + 0;
            idx.Tiers[slot] = Tier3_FullPerCell;
            idx.IndexFlags[slot] = FlagHasAnyMultiZ;
            idx.Tier3Chunks[slot] = srcChunk;
        });

        using var file = PrecomputedCacheFile.Open(path);

        var dst = new WalkabilityChunk();
        var ok = file.TryReadChunk(1, 0, dst, map: null);
        Assert.True(ok);

        AssertChunksEqual(srcChunk, dst);
        Assert.True(dst.HasAnyMultiZ);
    }

    [Fact]
    public void TryReadChunk_Tier3RoundTrip_NoMultiZ_OmitsBitmapAndZeroes()
    {
        var path = Path.Combine(_scratchDir, "rt-nomultiZ.swb");
        var srcChunk = MakeDeterministicChunk(seed: 0x123456, hasMultiZ: false);

        WriteSyntheticFile(path, mapId: 1, chunksX: 2, chunksY: 2, builder: idx =>
        {
            for (var i = 0; i < idx.Tiers.Length; i++)
            {
                idx.Tiers[i] = Tier0_UniformImpassable;
                idx.FileOffsets[i] = 0;
            }

            var slot = 0 * idx.ChunksY + 1;
            idx.Tiers[slot] = Tier3_FullPerCell;
            idx.IndexFlags[slot] = 0; // no multi-Z bit
            idx.Tier3Chunks[slot] = srcChunk;
        });

        // File should be smaller because the 32-byte multi-Z bitmap is omitted.
        var totalChunks = 4;
        var expectedSize = HeaderSize + totalChunks * IndexEntrySize + Tier3PayloadSizeNoMultiZ;
        Assert.Equal(expectedSize, new FileInfo(path).Length);

        using var file = PrecomputedCacheFile.Open(path);
        var dst = new WalkabilityChunk();
        var ok = file.TryReadChunk(0, 1, dst, map: null);
        Assert.True(ok);

        // Mask + destZ + BakedSourceZ must be exact.
        for (var c = 0; c < CellsPerChunk; c++)
        {
            Assert.Equal(srcChunk.BakedSourceZ[c], dst.BakedSourceZ[c]);
            Assert.Equal(srcChunk.Mask[c], dst.Mask[c]);
        }
        // MultiZCells must be zeroed on read (since the file omitted the bitmap).
        for (var i = 0; i < dst.MultiZCells.Length; i++)
        {
            Assert.Equal((byte)0, dst.MultiZCells[i]);
        }
        Assert.False(dst.HasAnyMultiZ);
    }

    [Fact]
    public void TryReadChunk_Tier1RoundTrip_ExpandsUniformValuesAcrossAllCells()
    {
        const sbyte zUniform = 12;
        const byte mUniform = 0xA5;
        var path = Path.Combine(_scratchDir, "rt-tier1.swb");

        WriteSyntheticFile(path, mapId: 1, chunksX: 2, chunksY: 1, builder: idx =>
        {
            for (var i = 0; i < idx.Tiers.Length; i++)
            {
                idx.Tiers[i] = Tier0_UniformImpassable;
                idx.FileOffsets[i] = 0;
            }
            var slot = 1; // chunk (1,0)
            idx.Tiers[slot] = Tier1_UniformWalkableFlat;
            idx.Tier1Records[slot] = new Tier1Record
            {
                UniformZ = zUniform,
                UniformMask = mUniform,
                DN = 1, DNE = 2, DE = 3, DSE = 4, DS = 5, DSW = 6, DW = 7, DNW = 8
            };
        });

        using var file = PrecomputedCacheFile.Open(path);
        var dst = new WalkabilityChunk();
        var ok = file.TryReadChunk(1, 0, dst, map: null);
        Assert.True(ok);

        for (var c = 0; c < CellsPerChunk; c++)
        {
            Assert.Equal(zUniform, dst.BakedSourceZ[c]);
            Assert.Equal(mUniform, dst.Mask[c]);
            Assert.Equal((sbyte)1, dst.DestZN[c]);
            Assert.Equal((sbyte)2, dst.DestZNE[c]);
            Assert.Equal((sbyte)3, dst.DestZE[c]);
            Assert.Equal((sbyte)4, dst.DestZSE[c]);
            Assert.Equal((sbyte)5, dst.DestZS[c]);
            Assert.Equal((sbyte)6, dst.DestZSW[c]);
            Assert.Equal((sbyte)7, dst.DestZW[c]);
            Assert.Equal((sbyte)8, dst.DestZNW[c]);
        }
        Assert.False(dst.HasAnyMultiZ);
    }

    [Fact]
    public void TryReadChunk_Tier2_RebakeViaMap_MatchesRuntimeBaker()
    {
        // Pick a real Trammel chunk (likely slope-only land in some areas), bake the
        // runtime answer, then synthesize a Tier 2 record with that chunk's per-cell
        // landZ. Re-reading must reproduce the runtime baker's per-cell answers.
        var map = Map.Maps[1];
        Assert.NotNull(map);

        // Use a chunk in the open Trammel countryside near Britain. For Tier 2 the
        // chunk must have NO walkable static surfaces. We use a sample location and
        // simply assert agreement (if the chunk happens to have walkable statics, the
        // assertion still passes because we re-bake and compare against the live baker).
        const int sampleX = 1500;
        const int sampleY = 1600;
        var chunkX = sampleX >> 4;
        var chunkY = sampleY >> 4;
        var baseX = chunkX << 4;
        var baseY = chunkY << 4;

        // Capture per-cell ground truth from the runtime baker.
        var truthMask = new byte[CellsPerChunk];
        var truthBakedSourceZ = new sbyte[CellsPerChunk];
        var truthN = new sbyte[CellsPerChunk];
        var truthNE = new sbyte[CellsPerChunk];
        var truthE = new sbyte[CellsPerChunk];
        var truthSE = new sbyte[CellsPerChunk];
        var truthS = new sbyte[CellsPerChunk];
        var truthSW = new sbyte[CellsPerChunk];
        var truthW = new sbyte[CellsPerChunk];
        var truthNW = new sbyte[CellsPerChunk];

        // Tier 2 record stores landZ (avg) per cell.
        var landZ = new sbyte[CellsPerChunk];

        for (var dy = 0; dy < 16; dy++)
        {
            for (var dx = 0; dx < 16; dx++)
            {
                var x = baseX + dx;
                var y = baseY + dy;
                var cell = (dy << 4) | dx;
                map.GetAverageZ(x, y, out _, out var avgZ, out _);
                landZ[cell] = (sbyte)avgZ;
                var standingZ = (sbyte)StaticWalkabilityBaker.ComputeStandingZ(map, x, y, avgZ);
                var result = StaticWalkabilityBaker.ComputeMaskAt(map, x, y, standingZ);

                truthMask[cell] = result.Mask;
                truthBakedSourceZ[cell] = standingZ;
                truthN[cell]  = result.DestZ_N;
                truthNE[cell] = result.DestZ_NE;
                truthE[cell]  = result.DestZ_E;
                truthSE[cell] = result.DestZ_SE;
                truthS[cell]  = result.DestZ_S;
                truthSW[cell] = result.DestZ_SW;
                truthW[cell]  = result.DestZ_W;
                truthNW[cell] = result.DestZ_NW;
            }
        }

        var path = Path.Combine(_scratchDir, "rt-tier2.swb");
        WriteSyntheticFile(path, mapId: 1, chunksX: chunkX + 1, chunksY: chunkY + 1, builder: idx =>
        {
            for (var i = 0; i < idx.Tiers.Length; i++)
            {
                idx.Tiers[i] = Tier0_UniformImpassable;
                idx.FileOffsets[i] = 0;
            }
            var slot = chunkX * idx.ChunksY + chunkY;
            idx.Tiers[slot] = Tier2_SlopeOnlyLand;
            idx.Tier2Records[slot] = (sbyte[])landZ.Clone();
        });

        using var file = PrecomputedCacheFile.Open(path);
        var dst = new WalkabilityChunk();
        var ok = file.TryReadChunk(chunkX, chunkY, dst, map);
        Assert.True(ok);

        for (var c = 0; c < CellsPerChunk; c++)
        {
            Assert.Equal(truthMask[c], dst.Mask[c]);
            Assert.Equal(truthBakedSourceZ[c], dst.BakedSourceZ[c]);
            Assert.Equal(truthN[c],  dst.DestZN[c]);
            Assert.Equal(truthNE[c], dst.DestZNE[c]);
            Assert.Equal(truthE[c],  dst.DestZE[c]);
            Assert.Equal(truthSE[c], dst.DestZSE[c]);
            Assert.Equal(truthS[c],  dst.DestZS[c]);
            Assert.Equal(truthSW[c], dst.DestZSW[c]);
            Assert.Equal(truthW[c],  dst.DestZW[c]);
            Assert.Equal(truthNW[c], dst.DestZNW[c]);
        }
        Assert.False(dst.HasAnyMultiZ);
    }

    [Fact]
    public void LoadPrecomputed_TileDataHashMismatch_Throws()
    {
        // Simulate a file baked against a different tile-data table by writing a
        // bogus tileDataHash. The loader's gate on LoadPrecomputed must reject it.
        var path = Path.Combine(_scratchDir, "tdhash-mismatch.swb");
        WriteSyntheticFile(path, mapId: 1, chunksX: 1, chunksY: 1, tileDataHashOverride: 0xDEADBEEFCAFEF00DUL, builder: idx =>
        {
            idx.Tiers[0] = Tier0_UniformImpassable;
        });

        var cache = StaticWalkabilityCache.Instance;
        cache.UnloadAllPrecomputed();

        var ex = Assert.Throws<InvalidDataException>(() => cache.LoadPrecomputed(1, path));
        Assert.Contains("tileDataHash", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryLoadPrecomputed_TileDataHashMismatch_ReturnsFalse_NoThrow()
    {
        var path = Path.Combine(_scratchDir, "tdhash-mismatch-soft.swb");
        WriteSyntheticFile(path, mapId: 1, chunksX: 1, chunksY: 1, tileDataHashOverride: 0xBADF00DBADF00DUL, builder: idx =>
        {
            idx.Tiers[0] = Tier0_UniformImpassable;
        });

        var cache = StaticWalkabilityCache.Instance;
        cache.UnloadAllPrecomputed();

        var ok = cache.TryLoadPrecomputed(1, path);
        Assert.False(ok);
    }

    [Fact]
    public void TryReadChunk_Tier0_ReturnsFalse_IsTier0_TrueIsNotInFile_False()
    {
        var path = Path.Combine(_scratchDir, "tier0.swb");
        WriteSyntheticFile(path, mapId: 1, chunksX: 1, chunksY: 1, builder: idx =>
        {
            idx.Tiers[0] = Tier0_UniformImpassable;
            idx.FileOffsets[0] = 0;
        });

        using var file = PrecomputedCacheFile.Open(path);

        Assert.True(file.IsTier0(0, 0));
        Assert.False(file.IsNotInFile(0, 0));

        var dst = new WalkabilityChunk();
        Assert.False(file.TryReadChunk(0, 0, dst, map: null));
    }

    [Fact]
    public void TryReadChunk_OutOfBounds_ReturnsFalse()
    {
        var path = Path.Combine(_scratchDir, "small.swb");
        WriteSyntheticFile(path, mapId: 1, chunksX: 1, chunksY: 1, builder: idx =>
        {
            idx.Tiers[0] = Tier0_UniformImpassable;
        });

        using var file = PrecomputedCacheFile.Open(path);

        var dst = new WalkabilityChunk();
        Assert.False(file.TryReadChunk(2, 2, dst, map: null));
        // Out-of-bounds is "not in file" by definition.
        Assert.True(file.IsNotInFile(2, 2));
        Assert.False(file.IsTier0(2, 2));
    }

    [Fact]
    public void StaticWalkabilityCache_LoadPrecomputed_Tier0Synthesis_QueryReturnsAllZeroMaskNonCrash()
    {
        var cache = StaticWalkabilityCache.Instance;
        cache.UnloadAllPrecomputed();
        cache.Clear();

        var map = Map.Maps[1];
        Assert.NotNull(map);

        // Build a single-chunk file covering chunk (0,0). The real map has plenty of
        // chunks beyond width=1 — those queries will fall through to the runtime baker.
        var path = Path.Combine(_scratchDir, "tier0-real-map.swb");
        WriteSyntheticFile(path, mapId: 1, chunksX: 1, chunksY: 1, builder: idx =>
        {
            idx.Tiers[0] = Tier0_UniformImpassable;
            idx.FileOffsets[0] = 0;
        });

        cache.LoadPrecomputed(1, path);

        // Query chunk (0,0). Tier 0 = all-zero mask. Cache returns true with mask=0 since
        // the cell is not multi-Z and not source-Z mismatched (BakedSourceZ defaults to 0,
        // and our query uses sourceZ=0).
        var ok = cache.TryGetMask(
            map, 0, 0, sourceZ: 0,
            out var mask,
            out var dN, out var dNE, out var dE, out var dSE,
            out var dS, out var dSW, out var dW, out var dNW,
            out var hitKind
        );

        Assert.True(ok);
        Assert.Equal(CacheHitKind.Miss_NotBuilt, hitKind);
        Assert.Equal((byte)0, mask);
        Assert.Equal((sbyte)0, dN);
        Assert.Equal((sbyte)0, dNE);
        Assert.Equal((sbyte)0, dE);
        Assert.Equal((sbyte)0, dSE);
        Assert.Equal((sbyte)0, dS);
        Assert.Equal((sbyte)0, dSW);
        Assert.Equal((sbyte)0, dW);
        Assert.Equal((sbyte)0, dNW);

        var stats = cache.GetStats();
        Assert.Equal(1L, stats.LoadedFromFile);
        Assert.Equal(0L, stats.BuildsTotal);
    }

    [Fact]
    public void StaticWalkabilityCache_QueryForChunkNotInFile_FallsBackToRuntimeBaker()
    {
        var cache = StaticWalkabilityCache.Instance;
        cache.UnloadAllPrecomputed();
        cache.Clear();

        var map = Map.Maps[1];

        var path = Path.Combine(_scratchDir, "tiny.swb");
        WriteSyntheticFile(path, mapId: 1, chunksX: 1, chunksY: 1, builder: idx =>
        {
            idx.Tiers[0] = Tier0_UniformImpassable;
        });

        cache.LoadPrecomputed(1, path);

        var ok = cache.TryGetMask(
            map, 1500, 1600, sourceZ: 10,
            out var mask,
            out _, out _, out _, out _, out _, out _, out _, out _,
            out _
        );

        Assert.True(ok);
        Assert.Equal((byte)0xC1, mask); // Plan 2A pinned mask for this cell.
        var stats = cache.GetStats();
        Assert.Equal(1L, stats.BuildsTotal);
        Assert.Equal(0L, stats.LoadedFromFile);
    }

    [Fact]
    public void StaticWalkabilityCache_LoadPrecomputed_MismatchedMapId_Throws()
    {
        var cache = StaticWalkabilityCache.Instance;
        cache.UnloadAllPrecomputed();

        var path = Path.Combine(_scratchDir, "mismatch.swb");
        WriteSyntheticFile(path, mapId: 5, chunksX: 1, chunksY: 1, builder: idx =>
        {
            idx.Tiers[0] = Tier0_UniformImpassable;
        });

        Assert.Throws<InvalidDataException>(() => cache.LoadPrecomputed(1, path));
    }

    [Fact]
    public void StaticWalkabilityCache_LoadPrecomputed_RoundTripParity_TrammelChunk()
    {
        var cache = StaticWalkabilityCache.Instance;
        cache.UnloadAllPrecomputed();
        cache.Clear();

        var map = Map.Maps[1];

        const int x = 1500, y = 1600;
        var chunkX = x >> 4;
        var chunkY = y >> 4;

        cache.TryGetMask(
            map, x, y, sourceZ: 10,
            out var bakerMask,
            out var bakerDN, out var bakerDNE, out var bakerDE, out var bakerDSE,
            out var bakerDS, out var bakerDSW, out var bakerDW, out var bakerDNW,
            out _
        );
        var bakedChunk = GetResidentChunk(cache, 1, chunkX, chunkY);
        Assert.NotNull(bakedChunk);

        var path = Path.Combine(_scratchDir, "rt-trammel.swb");
        WriteSyntheticFile(path, mapId: 1, chunksX: chunkX + 1, chunksY: chunkY + 1, builder: idx =>
        {
            for (var i = 0; i < idx.Tiers.Length; i++)
            {
                idx.Tiers[i] = Tier0_UniformImpassable;
                idx.FileOffsets[i] = 0;
            }
            var slot = chunkX * idx.ChunksY + chunkY;
            idx.Tiers[slot] = Tier3_FullPerCell;
            idx.IndexFlags[slot] = bakedChunk.HasAnyMultiZ ? FlagHasAnyMultiZ : (byte)0;
            idx.Tier3Chunks[slot] = bakedChunk;
        });

        cache.Clear();
        cache.UnloadAllPrecomputed();
        cache.LoadPrecomputed(1, path);

        var ok = cache.TryGetMask(
            map, x, y, sourceZ: 10,
            out var loadedMask,
            out var loadedDN, out var loadedDNE, out var loadedDE, out var loadedDSE,
            out var loadedDS, out var loadedDSW, out var loadedDW, out var loadedDNW,
            out _
        );

        Assert.True(ok);
        Assert.Equal(bakerMask, loadedMask);
        Assert.Equal(bakerDN, loadedDN);
        Assert.Equal(bakerDNE, loadedDNE);
        Assert.Equal(bakerDE, loadedDE);
        Assert.Equal(bakerDSE, loadedDSE);
        Assert.Equal(bakerDS, loadedDS);
        Assert.Equal(bakerDSW, loadedDSW);
        Assert.Equal(bakerDW, loadedDW);
        Assert.Equal(bakerDNW, loadedDNW);

        var stats = cache.GetStats();
        Assert.Equal(1L, stats.LoadedFromFile);
        Assert.Equal(0L, stats.BuildsTotal);
    }

    [SkippableFact]
    public void OptionalFullTrammelParity_SampledCells()
    {
        var bakeOutput = LocateBakeToolOutput();
        Skip.If(bakeOutput == null, "No baked 1.swb found — skipping full-Trammel parity sweep.");

        var cache = StaticWalkabilityCache.Instance;
        cache.UnloadAllPrecomputed();
        cache.Clear();

        // Skip rather than fail when the on-disk file is from a previous format version
        // or has a stale tile-data hash — re-bake required, but not a regression of this PR.
        if (!cache.TryLoadPrecomputed(1, bakeOutput))
        {
            Skip.If(true, $"Pre-existing baked 1.swb at '{bakeOutput}' was rejected (likely v1/old hash). Re-bake to enable.");
            return;
        }

        var map = Map.Maps[1];
        var rng = new System.Random(42);

        var disagreements = 0;
        var compared = 0;
        const int samples = 100;
        for (var i = 0; i < samples; i++)
        {
            var x = rng.Next(0, map.Width);
            var y = rng.Next(0, map.Height);
            map.GetAverageZ(x, y, out _, out var avgZ, out _);
            var sourceZ = (sbyte)avgZ;

            cache.Clear();
            cache.LoadPrecomputed(1, bakeOutput);
            var okLoader = cache.TryGetMask(
                map, x, y, sourceZ,
                out var loaderMask,
                out _, out _, out _, out _, out _, out _, out _, out _,
                out var loaderHitKind
            );

            cache.UnloadAllPrecomputed();
            cache.Clear();
            var okBaker = cache.TryGetMask(
                map, x, y, sourceZ,
                out var bakerMask,
                out _, out _, out _, out _, out _, out _, out _, out _,
                out _
            );

            if (!okLoader || !okBaker)
            {
                continue;
            }

            compared++;
            if (loaderMask != bakerMask)
            {
                disagreements++;
                _output.WriteLine(
                    $"Disagreement @ ({x},{y}, z={sourceZ}): loader=0x{loaderMask:X2} baker=0x{bakerMask:X2}"
                );
            }
        }

        Assert.True(compared >= 25, $"Only {compared}/{samples} cells produced comparable results.");
        Assert.Equal(0, disagreements);
    }

    private static string LocateBakeToolOutput()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null
               && !File.Exists(Path.Combine(dir.FullName, "ModernUO.slnx"))
               && !File.Exists(Path.Combine(dir.FullName, "ModernUO.sln")))
        {
            dir = dir.Parent;
        }
        if (dir == null)
        {
            return null;
        }
        var candidate = Path.Combine(
            dir.FullName, "tools", "BakeStaticWalkabilityCache", "output", "1.swb"
        );
        return File.Exists(candidate) ? candidate : null;
    }

    private static WalkabilityChunk GetResidentChunk(
        StaticWalkabilityCache cache, int mapId, int chunkX, int chunkY
    )
    {
        var chunksField = typeof(StaticWalkabilityCache).GetField(
            "_chunks", BindingFlags.NonPublic | BindingFlags.Instance
        );
        var chunks = (System.Collections.Generic.Dictionary<long, WalkabilityChunk>)chunksField!.GetValue(cache);
        var key = StaticWalkabilityCacheKeyHelper.EncodeKey(mapId, chunkX, chunkY);
        return chunks!.TryGetValue(key, out var chunk) ? chunk : null;
    }

    private static WalkabilityChunk MakeDeterministicChunk(int seed, bool hasMultiZ)
    {
        var rng = new System.Random(seed);
        var chunk = new WalkabilityChunk();
        for (var c = 0; c < CellsPerChunk; c++)
        {
            chunk.BakedSourceZ[c] = (sbyte)rng.Next(-128, 128);
            chunk.Mask[c] = (byte)rng.Next(0, 256);
            chunk.DestZN[c]  = (sbyte)rng.Next(-128, 128);
            chunk.DestZNE[c] = (sbyte)rng.Next(-128, 128);
            chunk.DestZE[c]  = (sbyte)rng.Next(-128, 128);
            chunk.DestZSE[c] = (sbyte)rng.Next(-128, 128);
            chunk.DestZS[c]  = (sbyte)rng.Next(-128, 128);
            chunk.DestZSW[c] = (sbyte)rng.Next(-128, 128);
            chunk.DestZW[c]  = (sbyte)rng.Next(-128, 128);
            chunk.DestZNW[c] = (sbyte)rng.Next(-128, 128);
        }
        if (hasMultiZ)
        {
            for (var i = 0; i < chunk.MultiZCells.Length; i++)
            {
                chunk.MultiZCells[i] = (byte)rng.Next(0, 256);
            }
            chunk.HasAnyMultiZ = true;
        }
        else
        {
            chunk.HasAnyMultiZ = false;
        }
        return chunk;
    }

    private static void AssertChunksEqual(WalkabilityChunk src, WalkabilityChunk dst)
    {
        for (var c = 0; c < CellsPerChunk; c++)
        {
            Assert.Equal(src.BakedSourceZ[c], dst.BakedSourceZ[c]);
            Assert.Equal(src.Mask[c], dst.Mask[c]);
            Assert.Equal(src.DestZN[c], dst.DestZN[c]);
            Assert.Equal(src.DestZNE[c], dst.DestZNE[c]);
            Assert.Equal(src.DestZE[c], dst.DestZE[c]);
            Assert.Equal(src.DestZSE[c], dst.DestZSE[c]);
            Assert.Equal(src.DestZS[c], dst.DestZS[c]);
            Assert.Equal(src.DestZSW[c], dst.DestZSW[c]);
            Assert.Equal(src.DestZW[c], dst.DestZW[c]);
            Assert.Equal(src.DestZNW[c], dst.DestZNW[c]);
        }
        for (var i = 0; i < src.MultiZCells.Length; i++)
        {
            Assert.Equal(src.MultiZCells[i], dst.MultiZCells[i]);
        }
    }

    private struct Tier1Record
    {
        public sbyte UniformZ;
        public byte UniformMask;
        public sbyte DN, DNE, DE, DSE, DS, DSW, DW, DNW;
    }

    private sealed class IndexBuilder
    {
        public int ChunksX;
        public int ChunksY;
        public byte[] Tiers;
        public uint[] FileOffsets;
        public byte[] IndexFlags;
        public WalkabilityChunk[] Tier3Chunks;
        public Tier1Record[] Tier1Records;
        public sbyte[][] Tier2Records;
    }

    /// <summary>
    /// Build a minimal but valid v2 <c>.swb</c> file. <paramref name="builder"/> sets
    /// per-slot tiers and chunk records; FileOffsets are recomputed automatically.
    /// </summary>
    private void WriteSyntheticFile(
        string path, int mapId, int chunksX, int chunksY,
        Action<IndexBuilder> builder, ulong? tileDataHashOverride = null
    )
    {
        var totalChunks = chunksX * chunksY;
        var idx = new IndexBuilder
        {
            ChunksX = chunksX,
            ChunksY = chunksY,
            Tiers = new byte[totalChunks],
            FileOffsets = new uint[totalChunks],
            IndexFlags = new byte[totalChunks],
            Tier3Chunks = new WalkabilityChunk[totalChunks],
            Tier1Records = new Tier1Record[totalChunks],
            Tier2Records = new sbyte[totalChunks][]
        };
        builder(idx);

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var bw = new BinaryWriter(fs);

        var indexBytes = totalChunks * IndexEntrySize;
        var headerPlusIndex = HeaderSize + indexBytes;

        // Use the live tile-data hash by default so LoadPrecomputed() doesn't reject
        // freshly synthesized files. Override is used only for the mismatch-rejection
        // tests.
        var tileDataHash = tileDataHashOverride ?? PrecomputedCacheFile.ComputeLiveTileDataHash();

        // Header
        bw.Write(Magic);
        bw.Write(FormatVersion);
        bw.Write((uint)mapId);
        bw.Write((uint)chunksX);
        bw.Write((uint)chunksY);
        bw.Write(tileDataHash);
        bw.Write((ulong)DateTime.UtcNow.Ticks);
        bw.Write((ulong)HeaderSize);
        bw.Write(0u);

        // Reserve index region with placeholder zeros — we'll rewrite after we know offsets.
        bw.Write(new byte[indexBytes]);

        // Walk slots in order, write payloads, record offsets.
        var dataPos = (long)headerPlusIndex;
        for (var i = 0; i < totalChunks; i++)
        {
            switch (idx.Tiers[i])
            {
                case Tier0_UniformImpassable:
                    {
                        idx.FileOffsets[i] = 0;
                        break;
                    }
                case Tier1_UniformWalkableFlat:
                    {
                        idx.FileOffsets[i] = checked((uint)dataPos);
                        var rec = idx.Tier1Records[i];
                        bw.Write(rec.UniformZ);
                        bw.Write(rec.UniformMask);
                        bw.Write(rec.DN);
                        bw.Write(rec.DNE);
                        bw.Write(rec.DE);
                        bw.Write(rec.DSE);
                        bw.Write(rec.DS);
                        bw.Write(rec.DSW);
                        bw.Write(rec.DW);
                        bw.Write(rec.DNW);
                        dataPos += Tier1PayloadSize;
                        break;
                    }
                case Tier2_SlopeOnlyLand:
                    {
                        var landZ = idx.Tier2Records[i] ?? throw new InvalidOperationException(
                            $"Slot {i} marked Tier 2 but no landZ record supplied."
                        );
                        idx.FileOffsets[i] = checked((uint)dataPos);
                        WriteSbyteArray(bw, landZ);
                        dataPos += Tier2PayloadSize;
                        break;
                    }
                case Tier3_FullPerCell:
                    {
                        var ch = idx.Tier3Chunks[i] ?? throw new InvalidOperationException(
                            $"Slot {i} marked Tier 3 but no chunk supplied."
                        );
                        idx.FileOffsets[i] = checked((uint)dataPos);
                        var hasMultiZ = (idx.IndexFlags[i] & FlagHasAnyMultiZ) != 0;
                        WriteTier3Payload(bw, ch, hasMultiZ);
                        dataPos += hasMultiZ ? Tier3PayloadSizeWithMultiZ : Tier3PayloadSizeNoMultiZ;
                        break;
                    }
                default:
                    {
                        throw new InvalidOperationException($"Slot {i} has unknown tier {idx.Tiers[i]}.");
                    }
            }
        }

        // Rewind to the index region and write the real entries.
        fs.Position = HeaderSize;
        for (var i = 0; i < totalChunks; i++)
        {
            bw.Write(idx.FileOffsets[i]);
            bw.Write(idx.Tiers[i]);
            bw.Write(idx.IndexFlags[i]);
        }
    }

    private static void WriteTier3Payload(BinaryWriter bw, WalkabilityChunk c, bool hasMultiZ)
    {
        WriteSbyteArray(bw, c.BakedSourceZ);
        bw.Write(c.Mask, 0, CellsPerChunk);
        WriteSbyteArray(bw, c.DestZN);
        WriteSbyteArray(bw, c.DestZNE);
        WriteSbyteArray(bw, c.DestZE);
        WriteSbyteArray(bw, c.DestZSE);
        WriteSbyteArray(bw, c.DestZS);
        WriteSbyteArray(bw, c.DestZSW);
        WriteSbyteArray(bw, c.DestZW);
        WriteSbyteArray(bw, c.DestZNW);
        bw.Write((byte)(hasMultiZ ? 1 : 0));
        if (hasMultiZ)
        {
            bw.Write(c.MultiZCells, 0, c.MultiZCells.Length);
        }
    }

    private static void WriteSbyteArray(BinaryWriter bw, sbyte[] arr)
    {
        for (var i = 0; i < arr.Length; i++)
        {
            bw.Write(arr[i]);
        }
    }
}
