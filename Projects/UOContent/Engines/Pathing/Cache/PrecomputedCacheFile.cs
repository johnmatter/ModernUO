using System;
using System.IO;
using Server.Logging;
using ZstdNet;

namespace Server.Engines.Pathing.Cache;

/// <summary>
/// Plan 2E.1.B — runtime loader for the offline-baked <c>&lt;mapId&gt;.swb</c> static
/// walkability cache files produced by <c>tools/BakeStaticWalkabilityCache</c>.
///
/// File format (v3, little-endian):
///   Header (48 bytes): magic="SWB\0", version=3, mapId, width (chunkX count),
///       height (chunkY count), tileDataHash, bakeTimestamp, chunkIndexOffset, reserved.
///   Chunk Index (6 bytes/entry, chunkX-major / chunkY-minor):
///       fileOffset (u32, 0 = "not in file" → caller falls back to runtime baker for
///         non-Tier-0; for Tier 0 the index entry alone is the record),
///       tier (u8, 0=uniform impassable, 1=uniform walkable, 2=slope-only land, 3=full per-cell),
///       flags (u8: bit 0 = HasAnyMultiZ on Tier 3).
///   Chunk Data (variable):
///       Tier 0 → no record.
///       Tier 1 → 10 bytes: uniformZ, uniformMask, uniformDestZ_N..NW (8 × sbyte).
///       Tier 2 → 2,561 bytes (v3): same layout as Tier 3 without the multi-Z bitmap.
///         BakedSourceZ[256], Mask[256], DestZN..NW (8 × 256), HasAnyMultiZ (1, always 0).
///         Loader blits straight in — no per-cell ComputeMaskAt at load time.
///       Tier 3 → 2,561 bytes (no multi-Z) or 2,593 bytes (with multi-Z) laid out as
///           BakedSourceZ[256], Mask[256], DestZN..NW (8 × 256), HasAnyMultiZ (1),
///           [if HasAnyMultiZ: MultiZCells[32]].
///
/// Index lookup: <c>fileOffsets[chunkX * height + chunkY]</c>.
///
/// v3 strict: v1/v2 files are rejected with a clear error. Re-bake required.
/// (v2 differed only in Tier 2's storage: 256 B landZ-only with per-cell re-bake at
/// load. v3 trades ~2.3 KB/Tier 2-chunk of disk for elimination of that re-bake.)
/// </summary>
public sealed class PrecomputedCacheFile : IDisposable
{
    private static readonly ILogger logger = LogFactory.GetLogger(typeof(PrecomputedCacheFile));

    public const uint ExpectedMagic = 0x53574200u; // "SWB\0"
    // v6 (2026-05-05): same byte layout as v5 but interval-based strata semantics.
    // Each entry's first byte is the inclusive upper bound (zEnd) of a contiguous-
    // same-answer source-Z run — implicit zStart is the previous entry's zEnd + 1
    // (or <see cref="StrataSweepMin"/> for the first entry). One entry per logical
    // answer (was ~25 entries/cell under v5's tolerance + gap-coverage encoding).
    // v5 files use the same 10-byte entry but with sourceZ semantics — incompatible.
    // v4 history: per-chunk zstd compression on Tier 2/3 records.
    public const uint SupportedVersion = 6u;

    /// <summary>
    /// v6: lower bound of the source-Z range covered by strata entries. Queries with
    /// <c>sourceZ &lt; StrataSweepMin</c> fall through to the slow path even on a
    /// strata-bearing cell. Must match the bake tool's StrataSweepMin constant.
    /// </summary>
    public const sbyte StrataSweepMin = -32;
    public const int HeaderSize = 48;
    public const int IndexEntrySize = 6;
    public const int Tier1PayloadSize = 10;
    // v4 raw payload sizes (post-decompress). Reader allocates scratch buffers from these.
    public const int Tier2PayloadSize = 2561;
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

    public const byte Compression_None = 0;
    public const byte Compression_Zstd = 1;

    private readonly FileStream _fs;
    private readonly object _readLock = new();
    private readonly uint[] _fileOffsets;
    private readonly byte[] _tiers;
    private readonly byte[] _indexFlags;
    private readonly byte _compression;

    // Lazy-allocated on the first compressed read. Per-file (single-threaded server),
    // so a single Decompressor and a pair of scratch buffers suffice. Disposed in Dispose().
    private Decompressor _decompressor;
    private byte[] _compressedReadBuf;   // sized to fit the largest compressed chunk record
    private byte[] _decompressedBuf;     // sized to Tier3PayloadSizeWithMultiZ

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
        uint[] fileOffsets, byte[] tiers, byte[] indexFlags,
        byte compression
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
        _compression = compression;

        // _decompressedBuf is used by both compression modes (Compression_None reads
        // raw payload bytes directly into it; Compression_Zstd uses it as the unwrap
        // destination). Must match the bake tool's RawPayloadBufSize so we can decode
        // any record the bake produced — 64 KB. The bake tool throws if any cell exceeds
        // 255 strata entries, capping the per-cell contribution.
        const int MaxRawPayloadSize = 65536;
        _decompressedBuf = new byte[MaxRawPayloadSize];

        if (_compression == Compression_Zstd)
        {
            _decompressor = new Decompressor();
            _compressedReadBuf = new byte[Compressor.GetCompressBound(MaxRawPayloadSize)];
        }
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
            // v4: byte 0x2C = compression mode, bytes 0x2D-0x2F reserved.
            var compression = br.ReadByte();
            _ = br.ReadByte();
            _ = br.ReadByte();
            _ = br.ReadByte();

            if (compression != Compression_None && compression != Compression_Zstd)
            {
                throw new InvalidDataException(
                    $"Precomputed cache file '{path}' has unsupported compression mode {compression} " +
                    $"(expected 0=none or 1=zstd)."
                );
            }

            if (chunkIndexOffset != HeaderSize)
            {
                throw new InvalidDataException(
                    $"Precomputed cache file '{path}' has chunkIndexOffset={chunkIndexOffset} " +
                    $"(expected {HeaderSize})."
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
                "Loaded precomputed cache: map={MapId} chunks={W}x{H} totalChunks={Total} tileDataHash=0x{Hash:X16} bakeTimestamp={Ts:O} compression={Compression} path={Path}",
                mapId, width, height, totalChunks, tileDataHash, new DateTime(bakeTimestamp, DateTimeKind.Utc),
                compression == Compression_Zstd ? "zstd" : "none", path
            );

            return new PrecomputedCacheFile(
                fs, path,
                mapId, width, height,
                tileDataHash, bakeTimestamp,
                fileOffsets, tiers, indexFlags,
                compression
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
    /// <summary>
    /// Returns the tile-data hash stamped into the .swb header at <paramref name="path"/>,
    /// or null if the file is missing, malformed, or has an unsupported version. Used by
    /// callers (admin command, bench fixture) to decide whether the file is fresh enough
    /// to keep or whether a re-bake is needed.
    /// </summary>
    public static ulong? TryReadTileDataHash(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var file = Open(path);
            return file.TileDataHash;
        }
        catch
        {
            return null;
        }
    }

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
    internal bool TryReadChunk(int chunkX, int chunkY, WalkabilityChunk into, Map map)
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
                    return ReadTier2(into, offset, chunkX, chunkY);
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

    private bool ReadTier2(WalkabilityChunk into, uint offset, int chunkX, int chunkY)
    {
        // Tier 2 = same per-cell record as Tier 3 minus the multi-Z bitmap. The
        // HasAnyMultiZ byte is always 0 by definition (Tier 2 ⇒ no multi-Z) but we
        // keep it in the payload for layout symmetry with Tier 3.
        if (!TryReadFullPerCellPayload(offset, Tier2PayloadSize, chunkX, chunkY, "Tier 2", out var payload))
        {
            return false;
        }
        UnpackFullPerCellPayload(into, payload, hasMultiZBitmap: false);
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

        if (!TryReadFullPerCellPayload(offset, payloadSize, chunkX, chunkY, "Tier 3", out var payload))
        {
            return false;
        }
        UnpackFullPerCellPayload(into, payload, hasMultiZBitmap);
        return true;
    }

    /// <summary>
    /// Reads a full-per-cell payload (Tier 2 or Tier 3) at the given offset and returns a
    /// span over the raw bytes. Handles both compression modes:
    /// <list type="bullet">
    ///   <item><description><c>Compression_None</c>: payload bytes are stored raw at <paramref name="offset"/>.</description></item>
    ///   <item><description><c>Compression_Zstd</c>: a u16 compressedSize prefix precedes the zstd-compressed payload at <paramref name="offset"/>.</description></item>
    /// </list>
    /// On success, <paramref name="payload"/> points into a per-file scratch buffer that is reused on the next call —
    /// callers must finish using it before the next ReadTier* call on this file.
    /// </summary>
    private bool TryReadFullPerCellPayload(
        uint offset, int payloadSize, int chunkX, int chunkY, string tierName,
        out ReadOnlySpan<byte> payload
    )
    {
        payload = default;
        if (offset == 0)
        {
            return false;
        }

        if (_compression == Compression_None)
        {
            if (offset + payloadSize > _fs.Length)
            {
                logger.Warning(
                    "{TierName} chunk record at offset {Offset} for ({Cx},{Cy}) overruns/missing in '{Path}'",
                    tierName, offset, chunkX, chunkY, Path
                );
                return false;
            }

            lock (_readLock)
            {
                _fs.Position = offset;
                _fs.ReadExactly(_decompressedBuf, 0, payloadSize);
            }
            payload = _decompressedBuf.AsSpan(0, payloadSize);
            return true;
        }

        // Compression_Zstd: u16 compressedSize + zstd-compressed payload.
        if (offset + sizeof(ushort) > _fs.Length)
        {
            logger.Warning(
                "{TierName} chunk size prefix at offset {Offset} for ({Cx},{Cy}) overruns file in '{Path}'",
                tierName, offset, chunkX, chunkY, Path
            );
            return false;
        }

        int compressedSize;
        int decompressedSize;
        lock (_readLock)
        {
            _fs.Position = offset;
            Span<byte> sizeBuf = stackalloc byte[sizeof(ushort)];
            _fs.ReadExactly(sizeBuf);
            compressedSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(sizeBuf);

            if (offset + sizeof(ushort) + compressedSize > _fs.Length)
            {
                logger.Warning(
                    "{TierName} compressed chunk record at offset {Offset} (size={Size}) for ({Cx},{Cy}) overruns file in '{Path}'",
                    tierName, offset, compressedSize, chunkX, chunkY, Path
                );
                return false;
            }
            if (compressedSize > _compressedReadBuf.Length)
            {
                logger.Warning(
                    "{TierName} compressed chunk record at offset {Offset} (size={Size}) for ({Cx},{Cy}) exceeds scratch buffer ({Buf}) in '{Path}'",
                    tierName, offset, compressedSize, chunkX, chunkY, _compressedReadBuf.Length, Path
                );
                return false;
            }

            _fs.ReadExactly(_compressedReadBuf, 0, compressedSize);
            decompressedSize = _decompressor.Unwrap(
                _compressedReadBuf.AsSpan(0, compressedSize),
                _decompressedBuf.AsSpan(),
                bufferSizePrecheck: false
            );
        }

        // v5 Tier 3 multi-Z payloads append a variable-size strata section, so the actual
        // decompressed size is >= the v4 base (payloadSize). Anything strictly smaller is
        // a corrupt record.
        if (decompressedSize < payloadSize)
        {
            logger.Warning(
                "{TierName} decompressed payload undersized at offset {Offset} for ({Cx},{Cy}): got {Got} expected ≥ {Exp} in '{Path}'",
                tierName, offset, chunkX, chunkY, decompressedSize, payloadSize, Path
            );
            return false;
        }

        payload = _decompressedBuf.AsSpan(0, decompressedSize);
        return true;
    }

    /// <summary>
    /// Decode the full-per-cell payload (raw bytes, post-decompression) into <paramref name="into"/>.
    /// Layout (v5):
    /// <list type="bullet">
    ///   <item>BakedSourceZ[256] + Mask[256] + DestZN..NW (8×256) + HasAnyMultiZ(1) — always present.</item>
    ///   <item>MultiZCells[32] — only if hasMultiZBitmap (Tier 3 with multi-Z).</item>
    ///   <item>v5 Z-strata section — appended after MultiZCells when hasMultiZBitmap. For each
    ///         multi-Z cell in ascending cellIndex order: <c>u8 entryCount</c> + N×10-byte entries
    ///         <c>(sourceZ: sbyte, mask: byte, destZs × 8: sbyte)</c>.</item>
    /// </list>
    /// </summary>
    private static void UnpackFullPerCellPayload(WalkabilityChunk into, ReadOnlySpan<byte> payload, bool hasMultiZBitmap)
    {
        var pos = 0;

        payload.Slice(pos, CellsPerChunk).CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsBytes(into.BakedSourceZ.AsSpan())); pos += CellsPerChunk;
        payload.Slice(pos, CellsPerChunk).CopyTo(into.Mask.AsSpan(0, CellsPerChunk));                                                pos += CellsPerChunk;
        payload.Slice(pos, CellsPerChunk).CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsBytes(into.DestZN.AsSpan()));        pos += CellsPerChunk;
        payload.Slice(pos, CellsPerChunk).CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsBytes(into.DestZNE.AsSpan()));       pos += CellsPerChunk;
        payload.Slice(pos, CellsPerChunk).CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsBytes(into.DestZE.AsSpan()));        pos += CellsPerChunk;
        payload.Slice(pos, CellsPerChunk).CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsBytes(into.DestZSE.AsSpan()));       pos += CellsPerChunk;
        payload.Slice(pos, CellsPerChunk).CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsBytes(into.DestZS.AsSpan()));        pos += CellsPerChunk;
        payload.Slice(pos, CellsPerChunk).CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsBytes(into.DestZSW.AsSpan()));       pos += CellsPerChunk;
        payload.Slice(pos, CellsPerChunk).CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsBytes(into.DestZW.AsSpan()));        pos += CellsPerChunk;
        payload.Slice(pos, CellsPerChunk).CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsBytes(into.DestZNW.AsSpan()));       pos += CellsPerChunk;

        into.HasAnyMultiZ = payload[pos] != 0; pos += 1;

        if (hasMultiZBitmap)
        {
            payload.Slice(pos, MultiZBytes).CopyTo(into.MultiZCells.AsSpan(0, MultiZBytes));
            pos += MultiZBytes;

            // v5: parse strata section if present. Synthetic v4-shape test files end here
            // (no strata bytes appended); leave Strata null in that case so the reader
            // gracefully degrades to source-Z guard fallthrough.
            if (pos < payload.Length)
            {
                var strataStart = pos;
                var offsets = into.StrataOffsetByCell ?? new int[CellsPerChunk];
                into.StrataOffsetByCell = offsets;
                for (var i = 0; i < CellsPerChunk; i++)
                {
                    offsets[i] = -1;
                }

                for (var cellIndex = 0; cellIndex < CellsPerChunk; cellIndex++)
                {
                    if ((into.MultiZCells[cellIndex >> 3] & (byte)(1 << (cellIndex & 7))) == 0)
                    {
                        continue;
                    }
                    offsets[cellIndex] = pos - strataStart;
                    var entryCount = payload[pos];
                    pos += 1 + entryCount * Tier4StrataEntrySize;
                }

                var strataLen = pos - strataStart;
                if (into.Strata == null || into.Strata.Length < strataLen)
                {
                    into.Strata = new byte[strataLen];
                }
                payload.Slice(strataStart, strataLen).CopyTo(into.Strata.AsSpan(0, strataLen));
            }
            else
            {
                into.Strata = null;
                into.StrataOffsetByCell = null;
            }
        }
        else
        {
            Array.Clear(into.MultiZCells, 0, MultiZBytes);
            into.Strata = null;
            into.StrataOffsetByCell = null;
        }
    }

    /// <summary>v5 strata entry size: sourceZ(1) + mask(1) + destZ × 8 = 10 bytes.</summary>
    public const int Tier4StrataEntrySize = 10;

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
        _decompressor?.Dispose();
        _fs.Dispose();
    }
}
