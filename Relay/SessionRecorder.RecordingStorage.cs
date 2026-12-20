using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using SoulLink.TaskEdit;

namespace SoulLink.Relay;

internal static partial class SessionRecorder
{
    private const long RecordingReserve = 5L * 1024 * 1024 * 1024;
    private static bool HasRecordingSpace(long availableBytes) => availableBytes >= RecordingReserve;
    private static bool CanWriteRecording(long availableBytes, long bytes)
        => HasRecordingSpace(availableBytes) && bytes >= 0 && bytes <= availableBytes - RecordingReserve;

    // Each persistent .h264 file starts at an IDR and can be read without the muxer.
    // Its .idx sidecar is a sequence of (UTC ticks: int64, byte count: int32), little endian.
    // The sidecar preserves real variable frame timing, including long gaps on a still desktop.
    private sealed class RecordingStorage : IDisposable
    {
        private readonly RecordingWindow _job;
        private readonly string _work;
        private readonly DriveInfo _drive;
        private readonly string _basename;
        private FileStream? _raw, _index;
        private int _parts;
        private DateTime _first, _last, _partStart;
        private long _lastCheck, _checkedBytes, _bytes, _budget;
        private bool _published;
        internal readonly string Target;
        internal int Count { get; private set; }

        internal RecordingStorage(RecordingWindow job)
        {
            _job = job;
            var root = Path.GetFullPath(CaptureRoot);
            _drive = new DriveInfo(Path.GetPathRoot(root)!);
            CheckSpace();
            string tag = Sanitize(job.UserTag).TrimEnd('.', ' ');
            string name = Sanitize(job.Name).TrimEnd('.', ' ');
            string folder = job.Anchor.ToLocalTime().ToString("yyyy-MM-dd-HHmmss-fff")
                + "-" + Guid.NewGuid().ToString("N")[..12] + (name.Length > 0 ? "-" + name : "");
            Target = Path.Combine(root, job.Continuous ? "持续录制" : "录制回放",
                tag.Length > 0 ? tag : "会话" + job.SessionId, folder);
            _basename = job.Continuous ? "recording" : "replay";
            _work = job.Continuous ? Target : Path.Combine(root, ".replay-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_work);
        }

        private void CheckSpace(long needed = 0)
        {
            long free = _drive.AvailableFreeSpace;
            if (!CanWriteRecording(free, needed))
                throw new IOException("剩余空间不足以保留 5 GiB 安全余量");
            _budget = free - RecordingReserve;
            _lastCheck = Environment.TickCount64;
            _checkedBytes = _bytes;
        }

        private string Part(int number) => Path.Combine(_work, $"part-{number:D4}");

        private FileStream OpenPart(string path) => new(path, FileMode.CreateNew, FileAccess.ReadWrite,
            _job.Continuous ? FileShare.Read : FileShare.None, 64 * 1024,
            _job.Continuous ? FileOptions.SequentialScan : FileOptions.DeleteOnClose);

        internal void OpenFirstSegment()
        {
            CheckSpace(128 * 1024);
            OpenSegment();
        }

        private void OpenSegment()
        {
            ClosePart();
            string part = Part(_parts + 1);
            _raw = OpenPart(part + ".h264");
            try { _index = OpenPart(part + ".idx"); }
            catch
            {
                ClosePart();
                TryDelete(part + ".h264");
                throw;
            }
            _parts++;
        }

        internal void Append(VideoFrame frame)
        {
            if (Count == 0 && !frame.KeyFrame) return;
            long needed = frame.Nal.Length + 12L;
            if (_budget < needed || Environment.TickCount64 - _lastCheck >= 1000 || _bytes - _checkedBytes >= 64L * 1024 * 1024)
            {
                _raw?.Flush();
                _index?.Flush();
                CheckSpace(needed + 128 * 1024);
            }
            _budget -= needed;
            if (Count == 0 || (_job.Continuous && frame.KeyFrame && (frame.At - _partStart).TotalMinutes >= 5))
            {
                if (Count != 0 || _parts == 0) OpenSegment();
                _partStart = frame.At;
            }
            _raw!.Write(frame.Nal);
            Span<byte> entry = stackalloc byte[12];
            BinaryPrimitives.WriteInt64LittleEndian(entry, frame.At.Ticks);
            BinaryPrimitives.WriteInt32LittleEndian(entry[8..], frame.Nal.Length);
            _index!.Write(entry);
            if (Count++ == 0) _first = frame.At;
            _last = frame.At;
            _bytes += frame.Nal.Length;
        }

        private void ClosePart()
        {
            try { _raw?.Dispose(); }
            finally { _index?.Dispose(); }
            _raw = _index = null;
        }

        internal void Seal()
        {
            if (_job.Continuous) ClosePart();
            else
            {
                _raw?.Flush();
                _index?.Flush();
            }
        }

        internal RecordingResult Export(CancellationToken ct)
        {
            var w = _job;
            if (Count == 0)
                return new(false, w.Reason + "，没有收到可封装的关键帧");
            if (!w.Continuous)
            {
                // Static desktops produce a keyframe every 1–5 seconds. A short replay can still
                // show that last picture, without accepting a stale buffer after a capture outage.
                if (_last < w.Anchor.AddSeconds(-Math.Max(w.BeforeSeconds, 5)))
                    return new(false, "指定时段内没有录像帧");
                if (w.RequestedSeconds > 0 && _last <= w.Anchor) return new(false, "触发后没有收到录像帧");
            }

            double before = Math.Max(0, (w.Anchor - _first).TotalSeconds);
            double after = Math.Max(0, (_last - w.Anchor).TotalSeconds);
            double duration = Math.Max(0, (_last - _first).TotalSeconds);
            // Hold the final still picture through the stop instant, but never invent a long outage.
            double hold = Math.Clamp((w.End - _last).TotalSeconds, 1.0 / w.Fps, 5);
            string output = Path.Combine(_work, _basename + ".mp4");
            string error = "";
            try
            {
                // The source segments still occupy disk until the MP4 has been committed.
                CheckSpace(_bytes + 16L * 1024 * 1024);
                Mux(output + ".tmp", duration + hold, ct);
                ct.ThrowIfCancellationRequested();
                File.Move(output + ".tmp", output);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                TryDelete(output + ".tmp");
                error = ex.Message;
                if (!w.Continuous)
                {
                    CheckSpace(_bytes + 128 * 1024);
                    _raw!.Position = 0;
                    using var raw = File.Open(Path.Combine(_work, "replay.h264"), FileMode.CreateNew, FileAccess.Write);
                    byte[] chunk = new byte[128 * 1024];
                    int read;
                    while ((read = _raw.Read(chunk)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (Environment.TickCount64 - _lastCheck >= 1000) CheckSpace(_raw.Length - raw.Position);
                        raw.Write(chunk, 0, read);
                    }
                }
                File.WriteAllText(Path.Combine(_work, "encode-error.txt"), error);
            }
            bool muxed = error.Length == 0;
            string timing = w.Continuous
                ? $"实际录制 {duration + hold:0.##} 秒（含前段 {before:0.##} 秒）"
                : $"实际前段 {before:0.##} 秒，后段 {after:0.##} 秒";
            string message = muxed ? $"已保存 {Count} 帧 → {_basename}.mp4，{timing}"
                : $"MP4 封装失败，已保留 {Count} 帧 H.264 原始流，{timing}：{error}";
            if (w.Continuous) message = w.Reason + "，" + message;

            File.WriteAllText(Path.Combine(_work, "meta.json"), JsonSerializer.Serialize(new
            {
                sessionId = w.SessionId, frames = Count, fps = w.Fps, size = $"{w.Width}x{w.Height}",
                codec = "H264", trigger = w.Name, triggeredAt = w.Anchor, savedAt = DateTime.Now,
                firstFrameAt = _first, lastFrameAt = _last, beforeSeconds = w.BeforeSeconds,
                afterSeconds = w.Continuous ? 0 : w.RequestedSeconds,
                maxSeconds = w.Continuous ? w.RequestedSeconds : 0,
                actualBeforeSeconds = before, actualAfterSeconds = after, durationSeconds = duration + hold,
                segments = _parts, stopReason = w.Reason, interrupted = w.Interrupted, muxed
            }));
            ct.ThrowIfCancellationRequested();
            if (w.Continuous)
            {
                if (muxed)
                    for (int part = 1; part <= _parts; part++)
                    {
                        TryDelete(Part(part) + ".h264");
                        TryDelete(Part(part) + ".idx");
                    }
            }
            else
            {
                ClosePart();
                Directory.CreateDirectory(Path.GetDirectoryName(Target)!);
                Directory.Move(_work, Target);
            }
            _published = true;
            return new(muxed && !w.Interrupted, message, Target, Count);
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); } catch { }
        }

        public void Dispose()
        {
            try { ClosePart(); } catch { }
            if (_published) return;
            if (_job.Continuous && Count == 0 && _parts == 1)
            {
                TryDelete(Part(1) + ".h264");
                TryDelete(Part(1) + ".idx");
            }
            TryDelete(Path.Combine(_work, _basename + ".mp4.tmp"));
            if (!_job.Continuous)
                foreach (var name in new[] { "replay.mp4", "replay.h264", "encode-error.txt", "meta.json" })
                    TryDelete(Path.Combine(_work, name));
            // Never delete a nonempty recovery folder, including a partially written last segment.
            try { Directory.Delete(_work); } catch { }
        }

        // Stream the sidecars and Annex-B files in order. Reuse the web player's AVC parser and
        // ISO BMFF writer. At most one small fragment and one lookahead sample are held in memory.
        private void Mux(string path, double seconds, CancellationToken ct)
        {
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024);
            var avc = new AvcAccessUnit();
            var samples = new List<FragmentedMp4.Sample>();
            long previous = 0, fragmentStart = 0;
            int payload = 0, frames = 0;
            uint sequence = 0;
            byte[]? pending = null;
            bool pendingKey = false;
            const int scale = FragmentedMp4.Timescale;
            byte[] buffer = Array.Empty<byte>();
            Span<byte> entry = stackalloc byte[12];
            for (int part = 1; part <= _parts; part++)
            {
                using var rawFile = _job.Continuous ? File.OpenRead(Part(part) + ".h264") : null;
                using var idxFile = _job.Continuous ? File.OpenRead(Part(part) + ".idx") : null;
                var raw = rawFile ?? _raw!;
                var idx = idxFile ?? _index!;
                raw.Position = idx.Position = 0;
                while (idx.Position < idx.Length)
                {
                    ct.ThrowIfCancellationRequested();
                    idx.ReadExactly(entry);
                    long ticks = BinaryPrimitives.ReadInt64LittleEndian(entry);
                    int length = BinaryPrimitives.ReadInt32LittleEndian(entry[8..]);
                    if (length is <= 0 or > AvcAccessUnit.MaxBytes)
                        throw new InvalidDataException("录像帧长度无效");
                    if (buffer.Length < length) buffer = GC.AllocateUninitializedArray<byte>(length);
                    raw.ReadExactly(buffer.AsSpan(0, length));
                    var data = avc.Convert(buffer.AsSpan(0, length), out bool key)
                        ?? throw new InvalidDataException("H.264 关键帧参数缺失或发生变化");
                    if (frames++ == 0) output.Write(FragmentedMp4.Initialization(avc));
                    else
                    {
                        long pts = (long)Math.Round((ticks - _first.Ticks) * (double)scale / TimeSpan.TicksPerSecond);
                        Emit(Math.Max(previous + 1, pts), key);
                    }
                    pending = data;
                    pendingKey = key;
                }
                if (raw.Position != raw.Length) throw new InvalidDataException("录像索引与分段不匹配");
            }
            if (frames != Count) throw new InvalidDataException("录像帧数与索引不匹配");
            Emit(Math.Max(previous + 1, (long)Math.Round(seconds * scale)), true);
            output.Flush(true);

            void Emit(long next, bool flush)
            {
                samples.Add(new(pending!, checked((uint)(next - previous)), pendingKey));
                payload += pending!.Length;
                previous = next;
                if (!flush && samples.Count < 240 && payload < 4 * 1024 * 1024) return;
                byte[] header = FragmentedMp4.FragmentHeader(++sequence, (ulong)fragmentStart, samples, payload);
                long needed = payload + header.Length + 256L * 1024;
                if (_budget < needed || Environment.TickCount64 - _lastCheck >= 1000) CheckSpace(needed);
                _budget -= payload + header.Length;
                output.Write(header);
                foreach (var sample in samples) output.Write(sample.Data);
                fragmentStart = next;
                samples.Clear();
                payload = 0;
            }
        }
    }
}
