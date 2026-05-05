/*************************************************************************
 * ModernUO                                                              *
 * Copyright 2019-2026 - ModernUO Development Team                       *
 * Email: hi@modernuo.com                                                *
 * File: BakeFileWriter.cs                                               *
 *                                                                       *
 * This program is free software: you can redistribute it and/or modify  *
 * it under the terms of the GNU General Public License as published by  *
 * the Free Software Foundation, either version 3 of the License, or     *
 * (at your option) any later version.                                   *
 *                                                                       *
 * You should have received a copy of the GNU General Public License     *
 * along with this program.  If not, see <http://www.gnu.org/licenses/>. *
 *************************************************************************/

// Tool-local clone of Server/Serialization/MemoryMapFileWriter.cs, stripped of
// IGenericWriter and the bake-tool-irrelevant overloads (string, decimal, Serial,
// Type, DateTime, TimeSpan, IPAddress, generic Write<T>, EncodedInt, type tracking).
// Pulled in to give the offline bake tool span-based bulk writes for the
// ~2,592 sbyte/byte-array entries per Tier-3 chunk.

using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;

namespace BakeStaticWalkabilityCache;

public unsafe class BakeFileWriter : IDisposable
{
    private readonly FileStream _fileStream;
    private MemoryMappedFile _mmf;
    private MemoryMappedViewAccessor _accessor;
    private byte* _ptr;
    private long _position;
    private long _size;

    public BakeFileWriter(FileStream fileStream, long initialSize)
    {
        _fileStream = fileStream;
        _size = Math.Max(initialSize, 1024);

        ResizeMemoryMappedFile(initialSize);
    }

    public long Position => _position;

    public FileStream FileStream => _fileStream;

    private void ResizeMemoryMappedFile(long newSize)
    {
        _accessor?.SafeMemoryMappedViewHandle.ReleasePointer();
        _accessor?.Dispose();
        _mmf?.Dispose();

        // Do the actual resizing
        _fileStream.SetLength(newSize);

        _mmf = MemoryMappedFile.CreateFromFile(_fileStream, null, newSize, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
        _accessor = _mmf.CreateViewAccessor();
        _accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref _ptr);
    }

    private void EnsureCapacity(long bytesToWrite)
    {
        var shouldResize = false;
        while (_position + bytesToWrite > _size)
        {
            // Don't double forever, eventually we want to have a maximum, like 256MB at a time or something
            _size += Math.Min(_size, 1024 * 1024 * 256);
            shouldResize = true;
        }

        if (shouldResize)
        {
            ResizeMemoryMappedFile(_size);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(byte[] bytes) => Write(bytes.AsSpan());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(byte[] bytes, int offset, int count) => Write(bytes.AsSpan(offset, count));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(ReadOnlySpan<byte> bytes)
    {
        var byteCount = bytes.Length;
        EnsureCapacity(byteCount);

        bytes.CopyTo(new Span<byte>(_ptr + _position, byteCount));
        _position += byteCount;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public virtual long Seek(long offset, SeekOrigin origin)
    {
        switch (origin)
        {
            case SeekOrigin.Begin:
                {
                    if (offset > _size)
                    {
                        EnsureCapacity(offset);
                    }

                    _position = offset;
                    break;
                }
            case SeekOrigin.Current:
                {
                    EnsureCapacity(offset);
                    _position += offset;
                    break;
                }
            case SeekOrigin.End:
                {
                    if (_position + offset > _size)
                    {
                        EnsureCapacity(offset);
                    }

                    _position = _size + offset;

                    if (_position < 0)
                    {
                        Dispose();
                        throw new InvalidOperationException("Seek before start of file");
                    }
                    break;
                }
        }

        return _position;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(long value)
    {
        EnsureCapacity(sizeof(long));
        BinaryPrimitives.WriteInt64LittleEndian(new Span<byte>(_ptr + _position, sizeof(long)), value);
        _position += sizeof(long);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(ulong value)
    {
        EnsureCapacity(sizeof(ulong));
        BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(_ptr + _position, sizeof(ulong)), value);
        _position += sizeof(ulong);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(int value)
    {
        EnsureCapacity(sizeof(int));
        BinaryPrimitives.WriteInt32LittleEndian(new Span<byte>(_ptr + _position, sizeof(int)), value);
        _position += sizeof(int);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(uint value)
    {
        EnsureCapacity(sizeof(uint));
        BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(_ptr + _position, sizeof(uint)), value);
        _position += sizeof(uint);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(short value)
    {
        EnsureCapacity(sizeof(short));
        BinaryPrimitives.WriteInt16LittleEndian(new Span<byte>(_ptr + _position, sizeof(short)), value);
        _position += sizeof(short);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(ushort value)
    {
        EnsureCapacity(sizeof(ushort));
        BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(_ptr + _position, sizeof(ushort)), value);
        _position += sizeof(ushort);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(byte value)
    {
        EnsureCapacity(1);
        *(_ptr + _position++) = value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(sbyte value) => Write((byte)value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(bool value) => Write(*(byte*)&value);

    public void Flush()
    {
        _accessor?.Flush();
    }

    private void Dispose(bool disposing)
    {
        if (disposing)
        {
            _accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            _accessor.Dispose();
            _mmf.Dispose();

            // Truncate the file
            _fileStream.SetLength(_position);
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    ~BakeFileWriter()
    {
        Dispose(false);
    }
}
