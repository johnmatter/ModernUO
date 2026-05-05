using System;
using System.IO;
using Server.Logging;

namespace Server.Engines.Pathing.Cache;

/// <summary>
/// Plan 2E.1.B — runtime loader for the offline-baked <c>&lt;mapId&gt;.swb</c> static
/// walkability cache files produced by <c>tools/BakeStaticWalkabilityCache</c>.
///
/// File format (v2, little-endian):
///   Header (48 bytes): magic="SWB\0", version=2, mapId, width (chunkX count),
///       height (chunkY count), tileDataHash, bakeTimestamp, chunkIndexOffset, reserved.
///   Chunk Index (6 bytes/entry, chunkX-major / chunkY-minor):
///       fileOffset (u32, 0 = "not in file" → caller falls back to runtime baker for
///         non-Tier-0; for Tier 0 the index entry alone is the record),
///       tier (u8, 0=uniform impassable, 1=uniform walkable, 2=slope-only land, 3=full per-cell),
///       flags (u8: bit 0 = HasAnyMultiZ on Tier 3).
///   Chunk Data (variable):
///       Tier 0 → no record.
///       Tier 1 → 10 bytes: uniformZ, uniformMask, uniformDestZ_N..NW (8 × sbyte).
///       Tier 2 → 256 bytes: landZ[256] (sbyte). At load time we re-run the static baker per
///         cell using the stored landZ as a hint. Cost: ~50 µs/chunk on first read.
///       Tier 3 → 2,561 bytes (no multi-Z) or 2,593 bytes (with multi-Z) laid out as
///           BakedSourceZ[256], Mask[256], DestZN..NW (8 × 256), HasAnyMultiZ (1),
///           [if HasAnyMultiZ: MultiZCells[32]].
///
/// Index lookup: <c>fileOffsets[chunkX * height + chunkY]</c>.
///
/// v2 strict: v1 files (which lack tileDataHash and the conditional MultiZ section)
/// are rejected with a clear error. Re-bake required.
/// </summary>
internal sealed class PrecomputedCacheFile : IDisposable
{
    private static readonly ILogger logger = LogFactory.GetLogger(typeof(PrecomputedCacheFile));

    public const uint ExpectedMagic = 0x53574200u; // "SWB\0"
    public const uint SupportedVersion = 2u;
    public const int HeaderSize = 48;
    public const int IndexEntrySize = 6;
    public const int Tier1PayloadSize = 10;
    public const int Tier2PayloadSize = 256;
    public const int Tier3PayloadSizeNoMultiZ = 2561;
    public const int Tier3PayloadSizeWithMultiZ = 2593;
    private const int CellsPerChunk = 256;
    private const int ChunkSize = 16;
    private const int MultiZBytes = 32;

    public const byte Tier0_UniformImpassable = 0;
    public const byte Tier1_UniformWalkableFlat = 1;
    public const byte Tier2_SlopeOnlyLand = 2;
    public const byte Tier3_FullPerCell = 3;

    public const byte FlagHasAnyMultiZ = 0x01;

    private readonly FileStream _fs;
    private readonly object _readLock = new();
    private readonly uint[] _fileOffsets;
    private readonly byte[] _tiers;
    private readonly byte[] _indexFlags;

    public int MapId { get; }
    public int ChunksX { get; }
    public int ChunksY { get; }
    public ulong TileDataHash { get; }
    public long BakeTimestampUtcTicks { get; }
    public string Path { get; }

    private PrecomputedCacheFile(
        FileStream fs, string path,
        int mapId, int chunksX, int chunksY,
        ulong tileDataHash, long bakeTimestampUtcTicks,
        uint[] fileOffsets, byte[] tiers, byte[] indexFlags
    )
    {
        _fs = fs;
        Path = path;
        MapId = mapId;
        ChunksX = chunksX;
        ChunksY = chunksY;
        TileDataHash = tileDataHash;
        BakeTimestampUtcTicks = bakeTimestampUtcTicks;
        _fileOffsets = fileOffsets;
        _tiers = tiers;
        _indexFlags = indexFlags;
    }

    /// <summary>
    /// Opens and parses the header + chunk index of a <c>.swb</c> file. Throws
    /// <see cref="InvalidDataException"/> on malformed magic, unsupported version,
    /// or short-read of the header/index. The returned instance owns the underlying
    /// FileStream and must be disposed.
    /// </summary>
    public static PrecomputedCacheFile Open(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Precomputed cache file not found.", path);
        }

        // Open with Read share so a running server's other processes (e.g. a hot-replace
        // bake re-run) can read the file too. We never write to it from the runtime.
        var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        try
        {
            using var br = new BinaryReader(fs, System.Text.Encoding.UTF8, leaveOpen: true);

            if (fs.Length < HeaderSize)
            {
                throw new InvalidDataException(
                    $"Precomputed cache file '{path}' is shorter than header ({fs.Length} < {HeaderSize})."
                );
            }

            var magic = br.ReadUInt32();
            if (magic != ExpectedMagic)
            {
                throw new InvalidDataException(
                    $"Precomputed cache file '{path}' has bad magic 0x{magic:X8} (expected 0x{ExpectedMagic:X8})."
                );
            }

            var version = br.ReadUInt32();
            if (version != SupportedVersion)
            {
                throw new InvalidDataException(
                    $"Precomputed cache file '{path}' has unsupported version {version} (expected {SupportedVersion}). " +
                    $"Re-run tools/BakeStaticWalkabilityCache to regenerate the file in the v{SupportedVersion} format."
                );
            }

            var mapId = checked((int)br.ReadUInt32());
            var width = checked((int)br.ReadUInt32());
            var height = checked((int)br.ReadUInt32());
            var tileDataHash = br.ReadUInt64();
            var bakeTimestamp = unchecked((long)br.ReadUInt64());
            var chunkIndexOffset = br.ReadUInt64();
            _ = br.ReadUInt32(); // reserved tail of header

            if (chunkIndexOffset != HeaderSize)
            {
                throw new InvalidDataException(
                    $"Precomputed cache file '{path}' has chunkIndexOffset={chunkIndexOffset} " +
                    $"(expected {HeaderSize} for v2 layout)."
                );
            }

            if (width <= 0 || height <= 0 || (long)width * height > int.MaxValue / IndexEntrySize)
            {
                throw new InvalidDataException(
                    $"Precomputed cache file '{path}' has invalid chunk dimensions {width}x{height}."
                );
            }

            var totalChunks = width * height;
            var indexBytes = (long)totalChunks * IndexEntrySize;
            if (fs.Length < HeaderSize + indexBytes)
            {
                throw new InvalidDataException(
                    $"Precomputed cache file '{path}' is shorter than header+index ({fs.Length} < {HeaderSize + indexBytes})."
                );
            }

            var fileOffsets = new uint[totalChunks];
            var tiers = new byte[totalChunks];
            var indexFlags = new byte[totalChunks];
            for (var i = 0; i < totalChunks; i++)
            {
                fileOffsets[i] = br.ReadUInt32();
                tiers[i] = br.ReadByte();
                indexFlags[i] = br.ReadByte();
            }

            logger.Information(
                "Loaded precomputed cache: map={MapId} chunks={W}x{H} totalChunks={Total} tileDataHash=0x{Hash:X16} bakeTimestamp={Ts:O} path={Path}",
                mapId, width, height, totalChunks, tileDataHash, new DateTime(bakeTimestamp, DateTimeKind.Utc), path
            );

            return new PrecomputedCacheFile(
                fs, path,
                mapId, width, height,
                tileDataHash, bakeTimestamp,
                fileOffsets, tiers, indexFlags
            );
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Compute the same FNV-1a 64-bit hash over TileData.LandTable + ItemTable Flags as
    /// the bake tool. Used by the cache loader to detect a tile-data mismatch between
    /// the baked file and the running game (different client patch level, etc.).
    /// </summary>
    public static ulong ComputeLiveTileDataHash()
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

    /// <summary>
    /// True when the file contains a Tier 0 (uniform impassable) record for this chunk.
    /// Caller can synthesize an all-zero <see cref="WalkabilityChunk"/> without an I/O hit.
    /// Returns false for any other state (Tier 1/2/3 record, "not in file", or out-of-range).
    /// </summary>
    public bool IsTier0(int chunkX, int chunkY)
    {
        if (!TryGetIndex(chunkX, chunkY, out var slot))
        {
            return false;
        }
        return _tiers[slot] == Tier0_UniformImpassable;
    }

    /// <summary>
    /// True when the file's index says the given chunk has no record on disk
    /// (fileOffset=0 AND tier!=Tier0). Caller should fall back to the runtime baker.
    /// </summary>
    public bool IsNotInFile(int chunkX, int chunkY)
    {
        if (!TryGetIndex(chunkX, chunkY, out var slot))
        {
            return true;
        }
        // Tier 0 is encoded as fileOffset=0 + tier=0 (no record needed). That is "in the file
        // logically", so distinguish: out-of-bounds OR (offset=0 AND tier!=0) ⇒ not in file.
        return _fileOffsets[slot] == 0 && _tiers[slot] != Tier0_UniformImpassable;
    }

    /// <summary>
    /// Read a chunk record into <paramref name="into"/>. Dispatches by tier:
    ///   - Tier 0 → returns false (caller synthesizes empty).
    ///   - Tier 1 → expands the 10-byte uniform record across all 256 cells.
    ///   - Tier 2 → reads landZ[256] and re-runs <see cref="StaticWalkabilityBaker"/>
    ///     for each cell using <paramref name="map"/> as the live tile source.
    ///   - Tier 3 → reads either 2,561 bytes (no multi-Z) or 2,593 bytes per the
    ///     index <c>FlagHasAnyMultiZ</c> bit.
    /// Returns true only on a successful read; out-of-bounds, Tier 0, missing record,
    /// or read failure all return false (caller falls back to the runtime baker).
    ///
    /// Tier 2 needs the live <see cref="Map"/> to consult adjacent tiles for corner-cut
    /// behavior at chunk edges. The chunkX/chunkY parameters identify which chunk
    /// in the live map this record describes.
    /// </summary>
    public bool TryReadChunk(int chunkX, int chunkY, WalkabilityChunk into, Map map)
    {
        if (!TryGetIndex(chunkX, chunkY, out var slot))
        {
            return false;
        }

        var tier = _tiers[slot];
        var offset = _fileOffsets[slot];
        var flags = _indexFlags[slot];

        switch (tier)
        {
            case Tier0_UniformImpassable:
                {
                    return false;
                }
            case Tier1_UniformWalkableFlat:
                {
                    return ReadTier1(into, offset);
                }
            case Tier2_SlopeOnlyLand:
                {
                    return ReadTier2(into, offset, map, chunkX, chunkY);
                }
            case Tier3_FullPerCell:
                {
                    return ReadTier3(into, offset, flags, chunkX, chunkY);
                }
            default:
                {
                    logger.Warning(
                        "Unknown tier {Tier} at chunk ({Cx},{Cy}) in '{Path}'",
                        tier, chunkX, chunkY, Path
                    );
                    return false;
                }
        }
    }

    private bool ReadTier1(WalkabilityChunk into, uint offset)
    {
        if (offset == 0 || offset + Tier1PayloadSize > _fs.Length)
        {
            logger.Warning("Tier 1 chunk record at offset {Offset} overruns/missing in '{Path}'", offset, Path);
            return false;
        }

        sbyte uniformZ;
        byte uniformMask;
        sbyte dN, dNE, dE, dSE, dS, dSW, dW, dNW;

        lock (_readLock)
        {
            _fs.Position = offset;
            using var br = new BinaryReader(_fs, System.Text.Encoding.UTF8, leaveOpen: true);
            uniformZ = br.ReadSByte();
            uniformMask = br.ReadByte();
            dN = br.ReadSByte();
            dNE = br.ReadSByte();
            dE = br.ReadSByte();
            dSE = br.ReadSByte();
            dS = br.ReadSByte();
            dSW = br.ReadSByte();
            dW = br.ReadSByte();
            dNW = br.ReadSByte();
        }

        for (var i = 0; i < CellsPerChunk; i++)
        {
            into.BakedSourceZ[i] = uniformZ;
            into.Mask[i] = uniformMask;
            into.DestZN[i]  = dN;
            into.DestZNE[i] = dNE;
            into.DestZE[i]  = dE;
            into.DestZSE[i] = dSE;
            into.DestZS[i]  = dS;
            into.DestZSW[i] = dSW;
            into.DestZW[i]  = dW;
            into.DestZNW[i] = dNW;
        }
        Array.Clear(into.MultiZCells, 0, into.MultiZCells.Length);
        into.HasAnyMultiZ = false;

        return true;
    }

    private bool ReadTier2(WalkabilityChunk into, uint offset, Map map, int chunkX, int chunkY)
    {
        if (map == null)
        {
            logger.Warning(
                "Tier 2 chunk ({Cx},{Cy}) requires a live Map for re-bake but none was supplied (path='{Path}').",
                chunkX, chunkY, Path
            );
            return false;
        }
        if (offset == 0 || offset + Tier2PayloadSize > _fs.Length)
        {
            logger.Warning("Tier 2 chunk record at offset {Offset} overruns/missing in '{Path}'", offset, Path);
            return false;
        }

        var landZ = new sbyte[CellsPerChunk];
        lock (_readLock)
        {
            _fs.Position = offset;
            using var br = new BinaryReader(_fs, System.Text.Encoding.UTF8, leaveOpen: true);
            for (var i = 0; i < CellsPerChunk; i++)
            {
                landZ[i] = br.ReadSByte();
            }
        }

        // Re-bake each cell. We trust the bake-tool's classification that this chunk
        // has no walkable statics and no multi-Z, so the per-cell baker call here
        // produces exactly the answer the runtime baker would have produced — but
        // we save the disk space by not storing the 8 destZ arrays + mask explicitly.
        var baseX = chunkX << 4;
        var baseY = chunkY << 4;

        for (var dy = 0; dy < ChunkSize; dy++)
        {
            for (var dx = 0; dx < ChunkSize; dx++)
            {
                var x = baseX + dx;
                var y = baseY + dy;
                var cell = (dy << 4) | dx;

                var standingZ = (sbyte)StaticWalkabilityBaker.ComputeStandingZ(map, x, y, landZ[cell]);
                var result = StaticWalkabilityBaker.ComputeMaskAt(map, x, y, standingZ);

                into.Mask[cell] = result.Mask;
                into.BakedSourceZ[cell] = standingZ;
                into.DestZN[cell]  = result.DestZ_N;
                into.DestZNE[cell] = result.DestZ_NE;
                into.DestZE[cell]  = result.DestZ_E;
                into.DestZSE[cell] = result.DestZ_SE;
                into.DestZS[cell]  = result.DestZ_S;
                into.DestZSW[cell] = result.DestZ_SW;
                into.DestZW[cell]  = result.DestZ_W;
                into.DestZNW[cell] = result.DestZ_NW;
            }
        }

        Array.Clear(into.MultiZCells, 0, into.MultiZCells.Length);
        into.HasAnyMultiZ = false;
        return true;
    }

    private bool ReadTier3(WalkabilityChunk into, uint offset, byte flags, int chunkX, int chunkY)
    {
        if (offset == 0)
        {
            // Tier marked Tier 3 but no offset recorded — file is malformed, fall back.
            return false;
        }

        var hasMultiZBitmap = (flags & FlagHasAnyMultiZ) != 0;
        var payloadSize = hasMultiZBitmap ? Tier3PayloadSizeWithMultiZ : Tier3PayloadSizeNoMultiZ;

        if (offset + payloadSize > _fs.Length)
        {
            logger.Warning(
                "Tier 3 chunk record at offset {Offset} for ({Cx},{Cy}) overruns file length {Len} in '{Path}'",
                offset, chunkX, chunkY, _fs.Length, Path
            );
            return false;
        }

        // Single-threaded server, but Open keeps a long-lived FileStream and tests run
        // concurrently in the same process. A short lock around the seek+read is cheap
        // (μs) and keeps semantics safe under any future caller pattern.
        lock (_readLock)
        {
            _fs.Position = offset;
            using var br = new BinaryReader(_fs, System.Text.Encoding.UTF8, leaveOpen: true);

            ReadSbyteArray(br, into.BakedSourceZ, CellsPerChunk);
            ReadByteArray(br, into.Mask, CellsPerChunk);
            ReadSbyteArray(br, into.DestZN, CellsPerChunk);
            ReadSbyteArray(br, into.DestZNE, CellsPerChunk);
            ReadSbyteArray(br, into.DestZE, CellsPerChunk);
            ReadSbyteArray(br, into.DestZSE, CellsPerChunk);
            ReadSbyteArray(br, into.DestZS, CellsPerChunk);
            ReadSbyteArray(br, into.DestZSW, CellsPerChunk);
            ReadSbyteArray(br, into.DestZW, CellsPerChunk);
            ReadSbyteArray(br, into.DestZNW, CellsPerChunk);
            into.HasAnyMultiZ = br.ReadByte() != 0;
            if (hasMultiZBitmap)
            {
                ReadByteArray(br, into.MultiZCells, MultiZBytes);
            }
            else
            {
                Array.Clear(into.MultiZCells, 0, MultiZBytes);
            }
        }

        return true;
    }

    private bool TryGetIndex(int chunkX, int chunkY, out int slot)
    {
        if ((uint)chunkX >= (uint)ChunksX || (uint)chunkY >= (uint)ChunksY)
        {
            slot = 0;
            return false;
        }
        slot = chunkX * ChunksY + chunkY;
        return true;
    }

    private static void ReadByteArray(BinaryReader br, byte[] dst, int count)
    {
        var read = 0;
        while (read < count)
        {
            var n = br.Read(dst, read, count - read);
            if (n <= 0)
            {
                throw new EndOfStreamException(
                    $"Short read on byte array (got {read}/{count})."
                );
            }
            read += n;
        }
    }

    private static void ReadSbyteArray(BinaryReader br, sbyte[] dst, int count)
    {
        for (var i = 0; i < count; i++)
        {
            dst[i] = br.ReadSByte();
        }
    }

    public void Dispose()
    {
        _fs.Dispose();
    }
}
