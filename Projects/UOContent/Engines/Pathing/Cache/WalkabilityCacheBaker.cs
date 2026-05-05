using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Server.Logging;
using ZstdNet;

namespace Server.Engines.Pathing.Cache;

/// <summary>
/// In-process baker that produces precomputed <c>&lt;mapId&gt;.swb</c> static
/// walkability cache files. Callable from the live server (admin command,
/// auto-bake-on-boot) and from the bench fixture. Single source of truth for
/// the .swb format — paired with <see cref="PrecomputedCacheFile"/> on the read side.
/// </summary>
/// <remarks>
/// Thread-safety: the baker reads only stable tile data (Map.Tiles, TileData) and
/// writes to a caller-supplied output path. It is safe to invoke off the game
/// thread (e.g. from a Task.Run) as long as the live tile-data tables aren't
/// being mutated concurrently — which they never are after server boot.
/// </remarks>
public static class WalkabilityCacheBaker
{
    private static readonly ILogger logger = LogFactory.GetLogger(typeof(WalkabilityCacheBaker));

    // Format constants — must match PrecomputedCacheFile.
    private const uint Magic = PrecomputedCacheFile.ExpectedMagic;
    private const uint FormatVersion = PrecomputedCacheFile.SupportedVersion;
    private const int HeaderSize = PrecomputedCacheFile.HeaderSize;
    private const int IndexEntrySize = PrecomputedCacheFile.IndexEntrySize;
    private const int Tier2PayloadSize = PrecomputedCacheFile.Tier2PayloadSize;
    private const int Tier3PayloadSizeNoMultiZ = PrecomputedCacheFile.Tier3PayloadSizeNoMultiZ;
    private const int Tier3PayloadSizeWithMultiZ = PrecomputedCacheFile.Tier3PayloadSizeWithMultiZ;
    private const byte Tier0_UniformImpassable = PrecomputedCacheFile.Tier0_UniformImpassable;
    private const byte Tier1_UniformWalkableFlat = PrecomputedCacheFile.Tier1_UniformWalkableFlat;
    private const byte Tier2_SlopeOnlyLand = PrecomputedCacheFile.Tier2_SlopeOnlyLand;
    private const byte Tier3_FullPerCell = PrecomputedCacheFile.Tier3_FullPerCell;
    private const byte FlagHasAnyMultiZ = PrecomputedCacheFile.FlagHasAnyMultiZ;
    private const byte Compression_None = PrecomputedCacheFile.Compression_None;
    private const byte Compression_Zstd = PrecomputedCacheFile.Compression_Zstd;
    private const sbyte StrataSweepMin = PrecomputedCacheFile.StrataSweepMin;
    private const sbyte StrataSweepMax = 64;

    private const int ChunkSize = 16;
    private const int CellsPerChunk = 256;
    private const int PersonHeight = 16;
    private const int StepHeight = 2;
    private const int ZstdCompressionLevel = 3;

    /// <summary>
    /// Statistics returned by <see cref="BakeMap"/>. Useful for admin command output,
    /// boot-time logs, and bench validation.
    /// </summary>
    public readonly struct BakeResult
    {
        public int MapId { get; }
        public int TotalChunks { get; }
        public int Tier0Count { get; }
        public int Tier1Count { get; }
        public int Tier2Count { get; }
        public int Tier3Count { get; }
        public int Tier3WithMultiZCount { get; }
        public long FileSize { get; }
        public TimeSpan BakeTime { get; }
        public long Tier2RawTotal { get; }
        public long Tier2CompressedTotal { get; }
        public long Tier3RawTotal { get; }
        public long Tier3CompressedTotal { get; }

        internal BakeResult(
            int mapId, int totalChunks,
            int tier0, int tier1, int tier2, int tier3, int tier3MultiZ,
            long fileSize, TimeSpan bakeTime,
            long t2Raw, long t2Comp, long t3Raw, long t3Comp
        )
        {
            MapId = mapId;
            TotalChunks = totalChunks;
            Tier0Count = tier0;
            Tier1Count = tier1;
            Tier2Count = tier2;
            Tier3Count = tier3;
            Tier3WithMultiZCount = tier3MultiZ;
            FileSize = fileSize;
            BakeTime = bakeTime;
            Tier2RawTotal = t2Raw;
            Tier2CompressedTotal = t2Comp;
            Tier3RawTotal = t3Raw;
            Tier3CompressedTotal = t3Comp;
        }
    }

    /// <summary>
    /// Bake a single map's walkability cache to <paramref name="outputPath"/>. The file
    /// is written atomically: bytes go to <c>outputPath + ".tmp"</c> first, then renamed
    /// over the destination on success. <paramref name="tileDataHashOverride"/> lets
    /// callers stamp a non-live hash for tests; production callers should pass null
    /// (the live <see cref="PrecomputedCacheFile.ComputeLiveTileDataHash"/> is used).
    /// </summary>
    public static BakeResult BakeMap(int mapId, string outputPath, ulong? tileDataHashOverride = null)
    {
        var map = Map.Maps[mapId];
        if (map == null || map == Map.Internal)
        {
            throw new InvalidOperationException($"Map id {mapId} is not registered.");
        }

        var tileDataHash = tileDataHashOverride ?? PrecomputedCacheFile.ComputeLiveTileDataHash();
        return BakeMap(map, outputPath, tileDataHash);
    }

    /// <summary>
    /// Map-typed overload. The path is written via "tmp + atomic rename" so a partially-
    /// written file never appears at the destination.
    /// </summary>
    public static BakeResult BakeMap(Map map, string outputPath, ulong tileDataHash)
    {
        if (map == null || map == Map.Internal)
        {
            throw new ArgumentException("Map cannot be null or Internal.", nameof(map));
        }

        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tempPath = outputPath + ".tmp";
        var result = WriteBake(map, tempPath, tileDataHash);

        // Atomic rename — File.Move with overwrite=true is atomic on Windows and POSIX.
        if (File.Exists(outputPath))
        {
            File.Delete(outputPath);
        }
        File.Move(tempPath, outputPath);

        return result;
    }

    private static BakeResult WriteBake(Map map, string path, ulong tileDataHash)
    {
        var chunksX = map.Width >> 4;
        var chunksY = map.Height >> 4;
        var totalChunks = chunksX * chunksY;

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

        // Reusable 10-byte scratch for Tier 1 uniform record.
        var tier1Buf = new byte[10];

        // Compression scratch. Worst case: every multi-Z cell has many distinct strata.
        // Bounded above by 256 cells × 16 strata × 10 B + 2,593 B Tier 3 base ≈ 41 KB.
        // 64 KB headroom is safe; the bake throws if any cell exceeds 255 strata entries.
        const int RawPayloadBufSize = 65536;
        var rawPayloadBuf = new byte[RawPayloadBufSize];
        var compressBound = Compressor.GetCompressBound(RawPayloadBufSize);
        var compressedPayloadBuf = new byte[compressBound];
        using var compressOptions = new CompressionOptions(ZstdCompressionLevel);
        using var compressor = new Compressor(compressOptions);

        long tier2RawTotal = 0;
        long tier2CompressedTotal = 0;
        long tier3RawTotal = 0;
        long tier3CompressedTotal = 0;

        var indexBytes = totalChunks * IndexEntrySize;
        var headerPlusIndex = HeaderSize + indexBytes;

        // Initial size: header+index + a generous data budget so we avoid resize churn.
        // Trammel post-v6 tops out near 9 MB; oversize to 256 MB. Larger is handled by
        // BakeFileWriter's exponential growth.
        var initialSize = (long)Math.Max(256 * 1024 * 1024, headerPlusIndex + (1 << 20));

        using var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        using var writer = new BakeFileWriter(fs, initialSize);

        // Reserve header + index region — written at the end with real values.
        writer.Seek(headerPlusIndex, SeekOrigin.Begin);
        Debug.Assert(writer.Position == headerPlusIndex);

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

                // Tier 0: uniform impassable — index entry alone is the record.
                if (IsAllZeroMask(mask))
                {
                    tiers[indexSlot] = Tier0_UniformImpassable;
                    fileOffsets[indexSlot] = 0;
                    indexFlags[indexSlot] = 0;
                    tier0Count++;
                    continue;
                }

                // Tier 1: uniform walkable flat — 10 bytes.
                if (!hasAnyMultiZ && IsUniform(mask, bakedSourceZ, destZN, destZNE, destZE, destZSE, destZS, destZSW, destZW, destZNW))
                {
                    tiers[indexSlot] = Tier1_UniformWalkableFlat;
                    fileOffsets[indexSlot] = checked((uint)writer.Position);
                    indexFlags[indexSlot] = 0;
                    tier1Count++;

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

                // Tier 2: slope-only land (no walkable statics, no multi-Z) — full per-cell
                // record, zstd-compressed, with a u16 size prefix.
                if (!hasAnyMultiZ && !hasAnyWalkableStatic)
                {
                    tiers[indexSlot] = Tier2_SlopeOnlyLand;
                    fileOffsets[indexSlot] = checked((uint)writer.Position);
                    indexFlags[indexSlot] = 0;
                    tier2Count++;

                    var rawSize = FillFullPerCellPayload(
                        rawPayloadBuf,
                        bakedSourceZ, mask,
                        destZN, destZNE, destZE, destZSE, destZS, destZSW, destZW, destZNW,
                        hasAnyMultiZ: false,
                        multiZCells: null,
                        map: map, chunkBaseX: cx << 4, chunkBaseY: cy << 4
                    );
                    Debug.Assert(rawSize == Tier2PayloadSize);
                    tier2RawTotal += rawSize;

                    var compressedSize = compressor.Wrap(
                        rawPayloadBuf.AsSpan(0, rawSize),
                        compressedPayloadBuf.AsSpan()
                    );
                    tier2CompressedTotal += compressedSize;

                    writer.Write(checked((ushort)compressedSize));
                    writer.Write(compressedPayloadBuf.AsSpan(0, compressedSize));
                    continue;
                }

                // Tier 3: full per-cell record. With multi-Z, also includes the per-cell
                // strata section (interval-based, v6).
                tiers[indexSlot] = Tier3_FullPerCell;
                fileOffsets[indexSlot] = checked((uint)writer.Position);
                indexFlags[indexSlot] = (byte)(hasAnyMultiZ ? FlagHasAnyMultiZ : 0);
                tier3Count++;
                if (hasAnyMultiZ)
                {
                    tier3WithMultiZCount++;
                }

                var t3RawSize = FillFullPerCellPayload(
                    rawPayloadBuf,
                    bakedSourceZ, mask,
                    destZN, destZNE, destZE, destZSE, destZS, destZSW, destZW, destZNW,
                    hasAnyMultiZ, multiZCells,
                    map: map, chunkBaseX: cx << 4, chunkBaseY: cy << 4
                );
                Debug.Assert(hasAnyMultiZ
                    ? t3RawSize >= Tier3PayloadSizeWithMultiZ
                    : t3RawSize == Tier3PayloadSizeNoMultiZ);
                tier3RawTotal += t3RawSize;

                var t3CompressedSize = compressor.Wrap(
                    rawPayloadBuf.AsSpan(0, t3RawSize),
                    compressedPayloadBuf.AsSpan()
                );
                tier3CompressedTotal += t3CompressedSize;

                writer.Write(checked((ushort)t3CompressedSize));
                writer.Write(compressedPayloadBuf.AsSpan(0, t3CompressedSize));
            }
        }

        bakeSw.Stop();
        var dataEnd = writer.Position;

        // Rewrite header and index with real values.
        writer.Seek(0, SeekOrigin.Begin);
        WriteHeader(writer, map.MapID, chunksX, chunksY, tileDataHash, DateTime.UtcNow.Ticks, Compression_Zstd);
        WriteIndex(writer, fileOffsets, tiers, indexFlags);
        writer.Seek(dataEnd, SeekOrigin.Begin);
        writer.Flush();

        return new BakeResult(
            map.MapID, totalChunks,
            tier0Count, tier1Count, tier2Count, tier3Count, tier3WithMultiZCount,
            dataEnd, bakeSw.Elapsed,
            tier2RawTotal, tier2CompressedTotal, tier3RawTotal, tier3CompressedTotal
        );
    }

    /// <summary>
    /// Compute mask + 8 destZs + multi-Z bitmap for one 16x16 chunk.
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

                // Mark a cell multi-Z if it has any second walkable surface — broader than
                // the older CountReachableSurfaces heuristic. The strata sweep handles cells
                // marked here; cells whose strata sweep finds a single answer pay only ~11 B.
                if (CountAllWalkableSurfaces(map, x, y) > 1)
                {
                    multiZCells[cell >> 3] |= (byte)(1 << (cell & 7));
                    hasAnyMultiZ = true;
                }

                if (!hasAnyWalkableStatic && CellHasWalkableStatic(map, x, y))
                {
                    hasAnyWalkableStatic = true;
                }
            }
        }
    }

    private static int CountAllWalkableSurfaces(Map map, int x, int y)
    {
        var count = 0;
        var landTile = map.Tiles.GetLandTile(x, y);
        var landFlags = TileData.LandTable[landTile.ID & TileData.MaxLandValue].Flags;
        if (!landTile.Ignored && (landFlags & TileFlag.Impassable) == 0)
        {
            count++;
        }
        foreach (var tile in map.Tiles.GetStaticAndMultiTiles(x, y))
        {
            var data = TileData.ItemTable[tile.ID & TileData.MaxItemValue];
            if (data.Surface && !data.Impassable)
            {
                count++;
            }
        }
        return count;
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

    private static int FillFullPerCellPayload(
        byte[] dst,
        sbyte[] bakedSourceZ, byte[] mask,
        sbyte[] destZN, sbyte[] destZNE, sbyte[] destZE, sbyte[] destZSE,
        sbyte[] destZS, sbyte[] destZSW, sbyte[] destZW, sbyte[] destZNW,
        bool hasAnyMultiZ, byte[] multiZCells,
        Map map, int chunkBaseX, int chunkBaseY
    )
    {
        var span = dst.AsSpan();
        var pos = 0;

        MemoryMarshal.AsBytes(bakedSourceZ.AsSpan()).CopyTo(span.Slice(pos)); pos += CellsPerChunk;
        mask.AsSpan(0, CellsPerChunk).CopyTo(span.Slice(pos));                pos += CellsPerChunk;
        MemoryMarshal.AsBytes(destZN.AsSpan()).CopyTo(span.Slice(pos));       pos += CellsPerChunk;
        MemoryMarshal.AsBytes(destZNE.AsSpan()).CopyTo(span.Slice(pos));      pos += CellsPerChunk;
        MemoryMarshal.AsBytes(destZE.AsSpan()).CopyTo(span.Slice(pos));       pos += CellsPerChunk;
        MemoryMarshal.AsBytes(destZSE.AsSpan()).CopyTo(span.Slice(pos));      pos += CellsPerChunk;
        MemoryMarshal.AsBytes(destZS.AsSpan()).CopyTo(span.Slice(pos));       pos += CellsPerChunk;
        MemoryMarshal.AsBytes(destZSW.AsSpan()).CopyTo(span.Slice(pos));      pos += CellsPerChunk;
        MemoryMarshal.AsBytes(destZW.AsSpan()).CopyTo(span.Slice(pos));       pos += CellsPerChunk;
        MemoryMarshal.AsBytes(destZNW.AsSpan()).CopyTo(span.Slice(pos));      pos += CellsPerChunk;

        span[pos] = (byte)(hasAnyMultiZ ? 1 : 0);                             pos += 1;

        if (hasAnyMultiZ)
        {
            multiZCells.AsSpan(0, 32).CopyTo(span.Slice(pos));                pos += 32;

            // Per-cell Z-strata section. For each cell whose multi-Z bit is set,
            // emit u8 entryCount + N × (zEnd, mask, 8 destZs).
            for (var cellIndex = 0; cellIndex < CellsPerChunk; cellIndex++)
            {
                if ((multiZCells[cellIndex >> 3] & (byte)(1 << (cellIndex & 7))) == 0)
                {
                    continue;
                }
                var cellX = chunkBaseX + (cellIndex & 0xF);
                var cellY = chunkBaseY + (cellIndex >> 4);
                pos += EnumerateAndSerializeStrata(map, cellX, cellY, span.Slice(pos));
            }
        }

        return pos;
    }

    // Reusable strata scratch — interval-based (zEnd is the inclusive upper bound of a
    // contiguous-same-answer run). Cleared at the start of each call.
    private static readonly List<(sbyte zEnd, byte mask, sbyte dN, sbyte dNE, sbyte dE, sbyte dSE, sbyte dS, sbyte dSW, sbyte dW, sbyte dNW)> _strataScratch = new();

    /// <summary>
    /// Enumerate the walkability answers a multi-Z cell produces as the creature's source-Z
    /// varies, and serialise them as interval entries. Each entry's zEnd is the upper bound
    /// (inclusive) of a contiguous-same-answer run; implicit zStart is previous.zEnd + 1
    /// (or <see cref="StrataSweepMin"/> for the first entry). Layout:
    /// <c>u8 entryCount + N × (zEnd: sbyte, mask: byte, destZ × 8: sbyte) = 1 + 10N bytes</c>.
    /// </summary>
    private static int EnumerateAndSerializeStrata(Map map, int x, int y, Span<byte> dst)
    {
        _strataScratch.Clear();

        var hasRun = false;
        sbyte runEndZ = 0;
        byte runMask = 0;
        sbyte runN = 0, runNE = 0, runE = 0, runSE = 0, runS = 0, runSW = 0, runW = 0, runNW = 0;

        for (sbyte z = StrataSweepMin; z <= StrataSweepMax; z++)
        {
            var result = StaticWalkabilityBaker.ComputeMaskAt(map, x, y, z);

            if (!hasRun)
            {
                hasRun = true;
                runMask = result.Mask;
                runN = result.DestZ_N; runNE = result.DestZ_NE;
                runE = result.DestZ_E; runSE = result.DestZ_SE;
                runS = result.DestZ_S; runSW = result.DestZ_SW;
                runW = result.DestZ_W; runNW = result.DestZ_NW;
                runEndZ = z;
                continue;
            }

            var sameAnswer = result.Mask == runMask
                && result.DestZ_N == runN  && result.DestZ_NE == runNE
                && result.DestZ_E == runE  && result.DestZ_SE == runSE
                && result.DestZ_S == runS  && result.DestZ_SW == runSW
                && result.DestZ_W == runW  && result.DestZ_NW == runNW;

            if (!sameAnswer)
            {
                _strataScratch.Add((runEndZ, runMask, runN, runNE, runE, runSE, runS, runSW, runW, runNW));
                runMask = result.Mask;
                runN = result.DestZ_N; runNE = result.DestZ_NE;
                runE = result.DestZ_E; runSE = result.DestZ_SE;
                runS = result.DestZ_S; runSW = result.DestZ_SW;
                runW = result.DestZ_W; runNW = result.DestZ_NW;
            }
            runEndZ = z;
        }

        if (hasRun)
        {
            _strataScratch.Add((runEndZ, runMask, runN, runNE, runE, runSE, runS, runSW, runW, runNW));
        }

        if (_strataScratch.Count > 255)
        {
            throw new InvalidOperationException(
                $"Cell ({x},{y}) produced {_strataScratch.Count} distinct strata runs — exceeds u8 cap."
            );
        }

        var pos = 0;
        dst[pos++] = (byte)_strataScratch.Count;
        foreach (var e in _strataScratch)
        {
            dst[pos++] = (byte)e.zEnd;
            dst[pos++] = e.mask;
            dst[pos++] = (byte)e.dN;
            dst[pos++] = (byte)e.dNE;
            dst[pos++] = (byte)e.dE;
            dst[pos++] = (byte)e.dSE;
            dst[pos++] = (byte)e.dS;
            dst[pos++] = (byte)e.dSW;
            dst[pos++] = (byte)e.dW;
            dst[pos++] = (byte)e.dNW;
        }
        return pos;
    }

    private static void WriteHeader(
        BakeFileWriter writer, int mapId, int chunksX, int chunksY, ulong tileDataHash, long bakeTimestamp,
        byte compression
    )
    {
        writer.Write(Magic);
        writer.Write(FormatVersion);
        writer.Write((uint)mapId);
        writer.Write((uint)chunksX);
        writer.Write((uint)chunksY);
        writer.Write(tileDataHash);
        writer.Write((ulong)bakeTimestamp);
        writer.Write((ulong)HeaderSize);
        writer.Write(compression);
        writer.Write((byte)0);
        writer.Write((byte)0);
        writer.Write((byte)0);
    }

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
