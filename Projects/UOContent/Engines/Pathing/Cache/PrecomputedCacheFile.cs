using System;
using System.IO;
using Server.Logging;

namespace Server.Engines.Pathing.Cache;

/// <summary>
/// Plan 2E.1.B — runtime loader for the offline-baked <c>&lt;mapId&gt;.swb</c> static
/// walkability cache files produced by <c>tools/BakeStaticWalkabilityCache</c>.
///
/// File format (v1, little-endian):
///   Header (48 bytes): magic="SWB\0", version, mapId, width (chunkX count),
///       height (chunkY count), tileDataHash, bakeTimestamp, chunkIndexOffset, reserved.
///   Chunk Index (6 bytes/entry, chunkX-major / chunkY-minor):
///       fileOffset (u32, 0 = "not in file" → caller falls back to runtime baker),
///       tier (u8, 0=uniform impassable, 3=full per-cell), flags (u8 reserved).
///   Chunk Data (variable):
///       Tier 0 → no record.
///       Tier 3 → 2,593 bytes laid out as
///           BakedSourceZ[256], Mask[256], DestZN..NW (8 × 256), MultiZCells[32], HasAnyMultiZ (1).
///
/// Index lookup: <c>fileOffsets[chunkX * height + chunkY]</c>.
///
/// v1 holds the entire index in memory (≈600 KB for Trammel: 100k chunks × 6 bytes)
/// so query-time lookups are pure memory reads + a single bounded file seek/read for
/// Tier 3 records. Tier 0 is detectable from the index alone with no I/O.
/// </summary>
internal sealed class PrecomputedCacheFile : IDisposable
{
    private static readonly ILogger logger = LogFactory.GetLogger(typeof(PrecomputedCacheFile));

    public const uint ExpectedMagic = 0x53574200u; // "SWB\0"
    public const uint SupportedVersion = 1u;
    public const int HeaderSize = 48;
    public const int IndexEntrySize = 6;
    public const int Tier3PayloadSize = 2593;
    private const int CellsPerChunk = 256;
    private const int MultiZBytes = 32;

    public const byte Tier0_UniformImpassable = 0;
    public const byte Tier3_FullPerCell = 3;

    private readonly FileStream _fs;
    private readonly object _readLock = new();
    private readonly uint[] _fileOffsets;
    private readonly byte[] _tiers;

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
        uint[] fileOffsets, byte[] tiers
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
                    $"Precomputed cache file '{path}' has unsupported version {version} (expected {SupportedVersion})."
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
                    $"(expected {HeaderSize} for v1 layout)."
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
            for (var i = 0; i < totalChunks; i++)
            {
                fileOffsets[i] = br.ReadUInt32();
                tiers[i] = br.ReadByte();
                _ = br.ReadByte(); // flags reserved
            }

            // tileDataHash=0 in v1 (bake tool does not compute it yet). Just log.
            if (tileDataHash != 0)
            {
                logger.Information(
                    "Precomputed cache file '{Path}' tileDataHash=0x{Hash:X16}", path, tileDataHash
                );
            }

            logger.Information(
                "Loaded precomputed cache: map={MapId} chunks={W}x{H} totalChunks={Total} bakeTimestamp={Ts:O} path={Path}",
                mapId, width, height, totalChunks, new DateTime(bakeTimestamp, DateTimeKind.Utc), path
            );

            return new PrecomputedCacheFile(
                fs, path,
                mapId, width, height,
                tileDataHash, bakeTimestamp,
                fileOffsets, tiers
            );
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    /// <summary>
    /// True when the file contains a Tier 0 (uniform impassable) record for this chunk.
    /// Caller can synthesize an all-zero <see cref="WalkabilityChunk"/> without an I/O hit.
    /// Returns false for any other state (Tier 3 record, "not in file", or out-of-range).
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
    /// Read a Tier 3 chunk record into <paramref name="into"/>. Returns false when
    /// the chunk is Tier 0 (caller must synthesize empty), or when the chunk has no
    /// record in the file (caller must run the baker), or when (chunkX, chunkY) is
    /// outside the file's chunk grid. Returns true only on a successful Tier 3 read.
    ///
    /// On a successful read, the destination chunk's mask, baked source-Z, all 8
    /// directional dest-Z arrays, multi-Z bitmap, and HasAnyMultiZ flag are populated.
    /// The caller is responsible for setting BuiltMultisVersion / LastTouchedTicks.
    /// </summary>
    public bool TryReadChunk(int chunkX, int chunkY, WalkabilityChunk into)
    {
        if (!TryGetIndex(chunkX, chunkY, out var slot))
        {
            return false;
        }

        var tier = _tiers[slot];
        var offset = _fileOffsets[slot];

        if (tier == Tier0_UniformImpassable)
        {
            return false;
        }

        if (tier != Tier3_FullPerCell)
        {
            return false;
        }

        if (offset == 0)
        {
            // Tier marked Tier 3 but no offset recorded — file is malformed, fall back.
            return false;
        }

        if (offset + Tier3PayloadSize > _fs.Length)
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
            ReadByteArray(br, into.MultiZCells, MultiZBytes);
            into.HasAnyMultiZ = br.ReadByte() != 0;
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
