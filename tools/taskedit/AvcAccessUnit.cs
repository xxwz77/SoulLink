using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace SoulLink.TaskEdit;

// Agent v2 carries complete Annex-B access units. MP4 uses four-byte NAL lengths and avcC parameter sets.
internal sealed class AvcAccessUnit
{
    internal const int MaxBytes = 8 * 1024 * 1024;
    private const int MaxParameterSetBytes = 16 * 1024;
    private readonly List<(int Start, int Length)> _nals = new();
    private byte[] _sps, _pps;
    private SpsInfo _info;
    private int _ppsId, _ppsSpsId;
    private bool _started;

    internal byte[] Sps => _sps;
    internal byte[] Pps => _pps;
    internal int Width => _info.Width;
    internal int Height => _info.Height;
    internal int Chroma => _info.Chroma;
    internal int LumaBitsMinus8 => _info.LumaBitsMinus8;
    internal int ChromaBitsMinus8 => _info.ChromaBitsMinus8;
    internal string Codec => $"avc1.{_sps[1]:X2}{_sps[2]:X2}{_sps[3]:X2}";
    internal bool ConfigurationChanged { get; private set; }

#nullable enable annotations
    internal byte[]? Convert(ReadOnlySpan<byte> annexB, out bool key)
#nullable restore annotations
    {
        key = false;
        int bytes = 0, pictures = 0, referencedPps = -1;
        _nals.Clear();
        FindStart(annexB, 0, out int start);
        while (start < annexB.Length)
        {
            int end = FindStart(annexB, start + 1, out int next);
            while (end > start + 1 && annexB[end - 1] == 0) end--;
            var nal = annexB[start..end];
            int type = nal[0] & 31;
            if ((nal[0] & 0x80) != 0) throw Invalid();
            if (type is 7 or 8)
            {
                if (!ReadParameterSet(nal, type)) return null;
            }
            else if (type is 1 or 5 or 6)
            {
                if (type is 1 or 5)
                {
                    var slice = new Rbsp(nal[1..]);
                    slice.Unsigned(); // first_mb_in_slice
                    int sliceType = slice.Unsigned(9);
                    if (sliceType % 5 == 1) throw Invalid(); // Agent timestamps cannot represent reordered frames.
                    int ppsId = slice.Unsigned(255);
                    if (pictures++ != 0 && key != (type == 5)) throw Invalid();
                    if (referencedPps >= 0 && referencedPps != ppsId) throw Invalid();
                    referencedPps = ppsId;
                    key = type == 5;
                }
                bytes += 4 + nal.Length;
                if (bytes > MaxBytes || _nals.Count == 1024) throw Invalid();
                _nals.Add((start, nal.Length));
            }
            else if (type is 2 or 3 or 4 or 19 or 20 or 21) throw Invalid();
            start = next;
        }

        if (pictures == 0 || (!_started && !key)) return null;
        if (_sps == null || _pps == null || _info.Id != _ppsSpsId || referencedPps != _ppsId)
        {
            if (_started) throw Invalid();
            return null;
        }

        var sample = GC.AllocateUninitializedArray<byte>(bytes);
        int offset = 0;
        foreach (var (nalStart, length) in _nals)
        {
            BinaryPrimitives.WriteInt32BigEndian(sample.AsSpan(offset), length);
            annexB.Slice(nalStart, length).CopyTo(sample.AsSpan(offset + 4));
            offset += 4 + length;
        }
        _started = true;
        return sample;
    }

    private bool ReadParameterSet(ReadOnlySpan<byte> nal, int type)
    {
        if (nal.Length > MaxParameterSetBytes || nal.Length < (type == 7 ? 5 : 2)) throw Invalid();
        var current = type == 7 ? _sps : _pps;
        if (nal.SequenceEqual(current)) return true;
        if (_started)
        {
            ConfigurationChanged = true;
            return false;
        }

        if (type == 7)
        {
            _info = ReadSps(nal);
            _sps = nal.ToArray();
        }
        else
        {
            var pps = new Rbsp(nal[1..]);
            _ppsId = pps.Unsigned(255);
            _ppsSpsId = pps.Unsigned(31);
            _pps = nal.ToArray();
        }
        return true;
    }

    internal static bool HasExtendedProfile(int profile) =>
        profile is 44 or 83 or 86 or 100 or 110 or 118 or 122 or 128 or 134 or 135 or 138 or 139 or 144 or 244;

    private static SpsInfo ReadSps(ReadOnlySpan<byte> nal)
    {
        var bits = new Rbsp(nal[4..]);
        int id = bits.Unsigned(31), chroma = 1, lumaDepth = 0, chromaDepth = 0;
        bool separate = false;
        if (HasExtendedProfile(nal[1]))
        {
            chroma = bits.Unsigned(3);
            separate = chroma == 3 && bits.ReadBit();
            lumaDepth = bits.Unsigned(6);
            chromaDepth = bits.Unsigned(6);
            bits.ReadBit(); // qpprime_y_zero_transform_bypass_flag
            if (bits.ReadBit())
            {
                int count = chroma == 3 ? 12 : 8;
                for (int i = 0; i < count; i++)
                    if (bits.ReadBit()) SkipScalingList(ref bits, i < 6 ? 16 : 64);
            }
        }

        bits.Unsigned(12); // log2_max_frame_num_minus4
        int order = bits.Unsigned(2);
        if (order == 0) bits.Unsigned(12);
        if (order == 1)
        {
            bits.ReadBit();
            bits.Signed();
            bits.Signed();
            int count = bits.Unsigned(255);
            for (int i = 0; i < count; i++) bits.Signed();
        }
        bits.Unsigned(); // max_num_ref_frames
        bits.ReadBit(); // gaps_in_frame_num_value_allowed_flag
        int width = (bits.Unsigned(4095) + 1) * 16;
        int mapHeight = bits.Unsigned(4095) + 1;
        int frameFactor = bits.ReadBit() ? 1 : 2;
        if (frameFactor == 2) bits.ReadBit(); // mb_adaptive_frame_field_flag
        bits.ReadBit(); // direct_8x8_inference_flag
        int height = mapHeight * 16 * frameFactor;
        if (bits.ReadBit())
        {
            int cropChroma = separate ? 0 : chroma;
            int cropX = cropChroma is 1 or 2 ? 2 : 1;
            int cropY = cropChroma == 1 ? 2 : 1;
            width -= (bits.Unsigned(65535) + bits.Unsigned(65535)) * cropX;
            height -= (bits.Unsigned(65535) + bits.Unsigned(65535)) * cropY * frameFactor;
        }
        if (width is <= 0 or > ushort.MaxValue || height is <= 0 or > ushort.MaxValue) throw Invalid();
        return new(id, width, height, chroma, lumaDepth, chromaDepth);
    }

    private static void SkipScalingList(ref Rbsp bits, int count)
    {
        int last = 8, next = 8;
        for (int i = 0; i < count; i++)
        {
            if (next != 0) next = (last + bits.Signed()) & 255;
            if (next != 0) last = next;
        }
    }

    private static int FindStart(ReadOnlySpan<byte> data, int offset, out int payload)
    {
        int prefix = data[offset..].IndexOf("\0\0\u0001"u8);
        if (prefix < 0) return payload = data.Length;
        prefix += offset;
        payload = prefix + 3;
        return prefix > offset && data[prefix - 1] == 0 ? prefix - 1 : prefix;
    }

    private static InvalidDataException Invalid() => new("Invalid or unsupported Agent H.264 access unit.");

    private readonly record struct SpsInfo(int Id, int Width, int Height, int Chroma, int LumaBitsMinus8, int ChromaBitsMinus8);

    private ref struct Rbsp(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _offset, _remaining, _zeroBytes;
        private byte _value;

        internal bool ReadBit()
        {
            if (_remaining == 0)
            {
                if (_offset == _data.Length) throw Invalid();
                _value = _data[_offset++];
                if (_zeroBytes == 2 && _value == 3)
                {
                    if (_offset == _data.Length || _data[_offset] > 3) throw Invalid();
                    _zeroBytes = 0;
                    _value = _data[_offset++];
                }
                _zeroBytes = _value == 0 ? _zeroBytes + 1 : 0;
                _remaining = 8;
            }
            return (_value & (1 << --_remaining)) != 0;
        }

        internal int Unsigned(int max = int.MaxValue)
        {
            int zeros = 0;
            while (!ReadBit()) if (++zeros > 30) throw Invalid();
            int remainder = 0;
            for (int i = 0; i < zeros; i++) remainder = (remainder << 1) | (ReadBit() ? 1 : 0);
            int value = (1 << zeros) - 1 + remainder;
            if (value > max) throw Invalid();
            return value;
        }

        internal int Signed()
        {
            int code = Unsigned();
            return (code & 1) == 0 ? -(code / 2) : (code + 1) / 2;
        }
    }
}
