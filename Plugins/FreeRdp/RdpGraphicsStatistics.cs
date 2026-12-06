using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using SoulLink.Services;

namespace SoulLink.Plugins.FreeRdp;

internal sealed class RdpGraphicsStatistics : IDisposable
{
    internal const string EnvironmentKey = "SOULLINK_RDP_GFX_STATS_MAP";

    // Windows rdpgfx_main.c writes the layout below under an odd/even sequence.
    private const int CodecCount = 32;
    private const int CodecOffset = 88;
    private const int Size = CodecOffset + CodecCount * sizeof(long);
    private const long Schema = 0x534C00010158;
    private const long ReportIntervalMs = 10_000;
    private const uint DaclSecurityInformation = 4;

    private readonly MemoryMappedFile _mapping;
    private readonly MemoryMappedViewAccessor _view;
    private readonly string _session;
    private readonly object _gate = new();
    private int _processId;
    private long _nextReportAt;
    private long _lastSequence;
    private bool _idleReported;
    private bool _disposed;

    private RdpGraphicsStatistics(string session, string name, MemoryMappedFile mapping,
                                  MemoryMappedViewAccessor view)
    {
        _session = session;
        Name = name;
        _mapping = mapping;
        _view = view;
    }

    internal string Name { get; }

    internal static RdpGraphicsStatistics? TryCreate(string session)
    {
        string name = $"Local\\SoulLink.RdpGfx.{Guid.NewGuid():N}";
        MemoryMappedFile? mapping = null;
        try
        {
            mapping = MemoryMappedFile.CreateNew(name, Size);
            using var identity = WindowsIdentity.GetCurrent();
            var descriptor = new RawSecurityDescriptor($"D:P(A;;GA;;;{identity.User})");
            var permissions = new byte[descriptor.BinaryLength];
            descriptor.GetBinaryForm(permissions, 0);
            if (!SetKernelObjectSecurity(mapping.SafeMemoryMappedFileHandle, DaclSecurityInformation, permissions))
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            return new RdpGraphicsStatistics(session, name, mapping,
                mapping.CreateViewAccessor(0, Size, MemoryMappedFileAccess.Read));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            mapping?.Dispose();
            ApplicationLog.Write("RDP", $"FreeRDP 图形通道统计暂不可用 · {ex.GetType().Name}", session);
            return null;
        }
    }

    internal void AttachProcess(int processId) => Volatile.Write(ref _processId, processId);

    internal void Record(bool exiting = false)
    {
        long now = Environment.TickCount64;
        lock (_gate)
        {
            if (_disposed || (!exiting && now < _nextReportAt)) return;
            Span<ulong> bytes = stackalloc ulong[CodecCount];
            if (!TryRead(bytes, out var sample)) return;

            bool repeated = _lastSequence == sample.Sequence;
            if (repeated && (sample.Closed || (!exiting && _idleReported))) return;

            _lastSequence = sample.Sequence;
            _nextReportAt = now + ReportIntervalMs;
            _idleReported = repeated;
            long sinceSample = Math.Max(0, now - sample.ObservedAt);
            string lastGraphics = sample.LastGraphicsAt == 0 ? "尚未观察到"
                : FormattableString.Invariant($"{Math.Max(0, now - sample.LastGraphicsAt)} ms 前");
            string lastPdu = sample.LastPduAt == 0 ? "尚未观察到"
                : FormattableString.Invariant($"{Math.Max(0, now - sample.LastPduAt)} ms 前");
            string phase = sample.Closed ? "通道关闭" : exiting ? "进程退出前最后样本" : repeated ? "期间无新统计" : "通道采样";
            string details = FormattableString.Invariant(
                $"通道批次 {sample.Generation} · 最新统计事件距今 {sinceSample} ms · 最近收到图块或 EndFrame PDU {lastPdu} · 最近计入统计的图块或 EndFrame {lastGraphics} · 服务端已结束帧 {sample.FramesEnded} · 客户端当前待帧确认 {sample.AwaitingAck}");

            ApplicationLog.Write("RDP",
                $"FreeRDP 图形通道统计 · {phase} · {details} · SurfaceCommand 编码负载字节 {FormatCodecBytes(sample.CodecMask, bytes)}",
                _session);
        }
    }

    private bool TryRead(Span<ulong> bytes, out Sample sample)
    {
        sample = default;
        int expectedProcess = Volatile.Read(ref _processId);
        if (expectedProcess == 0 || _view.Capacity != Size) return false;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            long sequence = _view.ReadInt64(0);
            if (sequence <= 0 || (sequence & 1) != 0) continue;

            Thread.MemoryBarrier();
            long closed = _view.ReadInt64(48);
            var candidate = new Sample(sequence, _view.ReadInt64(8), _view.ReadInt64(16),
                _view.ReadUInt64(24), _view.ReadUInt64(32), _view.ReadUInt64(40),
                closed == 1, _view.ReadInt64(56), _view.ReadInt64(80));
            long publisher = _view.ReadInt64(64);
            long schema = _view.ReadInt64(72);
            for (int codec = 0; codec < bytes.Length; codec++)
            {
                if ((candidate.CodecMask & (1UL << codec)) != 0)
                    bytes[codec] = _view.ReadUInt64(CodecOffset + codec * sizeof(ulong));
            }
            Thread.MemoryBarrier();
            if (sequence != _view.ReadInt64(0)) continue;
            if (schema != Schema || publisher != expectedProcess || candidate.Generation <= 0
                || candidate.ObservedAt <= 0 || candidate.LastGraphicsAt < 0 || candidate.LastGraphicsAt > candidate.ObservedAt
                || candidate.LastPduAt < 0 || candidate.LastPduAt > candidate.ObservedAt
                || closed is < 0 or > 1 || candidate.AwaitingAck > uint.MaxValue
                || candidate.CodecMask > uint.MaxValue)
                return false;

            sample = candidate;
            return true;
        }
        return false;
    }

    private static string FormatCodecBytes(ulong codecMask, ReadOnlySpan<ulong> bytes)
    {
        if (codecMask == 0) return "尚未观察到编码图块";
        var totals = new List<string>();
        for (int codec = 0; codec < bytes.Length; codec++)
        {
            if ((codecMask & (1UL << codec)) == 0) continue;
            string id = "0x" + codec.ToString("X4", CultureInfo.InvariantCulture);
            string name = RdpNativeDiagnostics.FormatGraphicsCodec(id);
            string label = name == id ? id : $"{name} {id}";
            totals.Add(FormattableString.Invariant($"{label}={bytes[codec]}"));
        }
        return string.Join("，", totals);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _view.Dispose();
            _mapping.Dispose();
        }
    }

    private readonly record struct Sample(long Sequence, long Generation, long LastGraphicsAt,
        ulong FramesEnded, ulong AwaitingAck, ulong CodecMask, bool Closed, long ObservedAt, long LastPduAt);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetKernelObjectSecurity(SafeMemoryMappedFileHandle handle,
        uint securityInformation, byte[] securityDescriptor);
}
