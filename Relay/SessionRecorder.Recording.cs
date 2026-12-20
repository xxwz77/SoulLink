using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace SoulLink.Relay;

internal static partial class SessionRecorder
{
    private static readonly List<RecordingWindow> PendingRecordings = new();
    private static RecordingWindow? _startingContinuous, _continuous;
    private static RecordingSnapshot _lastRecording = new() { Ok = true };

    // Gate protects registration, deadlines and transitions. The writer owns all file handles.
    // NALs are immutable. A slow disk can only fill this job's queue, never hold up the encoder.
    private sealed class RecordingWindow
    {
        internal readonly Guid Id;
        internal readonly string Owner, UserTag, Name;
        internal readonly int SessionId, Width, Height, Fps, BeforeSeconds, RequestedSeconds;
        internal readonly DateTime Anchor;
        internal DateTime End;
        internal string Reason = "", Directory = "";
        internal bool Closed, Delayed, Interrupted;
        internal bool Continuous => Id != Guid.Empty;
        internal readonly TaskCompletionSource Drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Aborted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _deadline = new();
        private readonly Channel<VideoFrame> _future = Channel.CreateBounded<VideoFrame>(
            new BoundedChannelOptions(512) { SingleReader = true, AllowSynchronousContinuations = false });
        private const long MaxQueueBytes = 64L * 1024 * 1024;
        private long _queuedBytes;
        private VideoFrame[] _history;

        internal RecordingWindow(Guid id, string owner, string tag, string name, int before, int duration)
        {
            Id = id; Owner = owner; UserTag = tag; Name = name;
            SessionId = _sessionId; Width = _width; Height = _height; Fps = _fps;
            BeforeSeconds = before; RequestedSeconds = duration;
            Anchor = DateTime.UtcNow;
            End = Anchor.AddSeconds(duration);
            _history = before == 0 ? Array.Empty<VideoFrame>() : Ring.ToArray();
            PendingRecordings.Add(this);
            if (duration == 0) { Finish(""); return; }
            _deadline.Token.Register(() =>
            {
                lock (Gate) Finish(Delayed ? "延时停止" : "达到设定时长");
            });
            _deadline.CancelAfter(TimeSpan.FromSeconds(duration));
            _forceKeyFrame = true;
            LifecycleChanged.Set();
        }

        internal void Stop(int delaySeconds)
        {
            if (Closed) return;
            if (delaySeconds == 0) { Finish("已停止"); return; }
            if (Delayed) return; // Repeated requests cannot extend a pending stop.
            Delayed = true;
            var stop = DateTime.UtcNow.AddSeconds(delaySeconds);
            if (stop < End)
            {
                End = stop;
                _deadline.CancelAfter(TimeSpan.FromSeconds(delaySeconds));
            }
        }

        internal void Offer(VideoFrame frame)
        {
            if (Closed || frame.At > End || (BeforeSeconds == 0 && frame.At < Anchor)) return;
            if (Interlocked.Add(ref _queuedBytes, frame.Nal.Length) <= MaxQueueBytes && _future.Writer.TryWrite(frame))
                return;
            Interlocked.Add(ref _queuedBytes, -frame.Nal.Length);
            Interrupt("录像写入队列积压");
        }

        internal void Interrupt(string reason)
        {
            if (!Continuous && !Aborted.Task.IsCompleted)
            {
                Reason = reason;
                Aborted.TrySetResult();
            }
            if (Closed) return;
            Interrupted = true;
            Finish(reason);
        }

        internal void Finish(string reason)
        {
            if (Closed) return;
            Closed = true;
            Reason = reason;
            var now = DateTime.UtcNow;
            if (now < End) End = now;
            _future.Writer.TryComplete();
        }

        internal void WriteHistory(RecordingStorage storage, CancellationToken ct)
        {
            var frames = _history;
            _history = Array.Empty<VideoFrame>();
            if (frames.Length == 0) return;
            var start = Anchor.AddSeconds(-BeforeSeconds);
            int first = Array.FindLastIndex(frames, f => f.KeyFrame && f.At <= start);
            if (first < 0) first = Array.FindIndex(frames, f => f.KeyFrame && f.At <= Anchor);
            if (first < 0 && !Continuous) throw new InvalidOperationException("触发前的缓冲中没有可封装的关键帧");
            if (first < 0) return;
            for (int i = first; i < frames.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (Aborted.Task.IsCompleted) return;
                if (frames[i].At <= Anchor) storage.Append(frames[i]);
            }
        }

        internal async Task DrainAsync(RecordingStorage storage, CancellationToken ct)
        {
            WriteHistory(storage, ct);
            await foreach (var frame in _future.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                Interlocked.Add(ref _queuedBytes, -frame.Nal.Length);
                if (Aborted.Task.IsCompleted) return;
                storage.Append(frame);
            }
        }

        internal void StopAfterWriteFailure(string reason)
        {
            lock (Gate)
            {
                Finish(reason);
                Interrupted = true;
                Reason = reason;
            }
            while (_future.Reader.TryRead(out _)) { }
        }

        internal void Release()
        {
            _deadline.Dispose();
            Drained.TrySetResult();
        }
    }

    internal readonly record struct RecordingResult(bool Ok, string Message, string Directory = "", int Frames = 0);

    private static string? CheckRecording(int sessionId, int before)
    {
        if (!_recordRequested || sessionId != _sessionId) return "当前会话未开启录像";
        if (before > _keepSeconds) return $"前段不能超过循环缓存的 {_keepSeconds} 秒";
        if (_latest == null || _publishedCaptureGeneration != _captureSwapGeneration || _captureSwitchRequested)
            return "正在等待录像首帧，请稍后再试";
        return null;
    }

    internal static Task<RecordingResult> SaveRecordingAsync(string userTag, string trigger,
        int beforeSeconds, int afterSeconds, int sessionId, Task exportAuthorized, CancellationToken ct)
    {
        lock (Gate)
        {
            if (beforeSeconds is < 1 or > 600 || afterSeconds is < 0 or > 600)
                return Task.FromResult(new RecordingResult(false, "录像时长超出范围"));
            if (CheckRecording(sessionId, beforeSeconds) is string error)
                return Task.FromResult(new RecordingResult(false, error));
            var window = new RecordingWindow(Guid.Empty, "", userTag, trigger, beforeSeconds, afterSeconds);
            return Task.Run(() => WriteRecordingAsync(window, exportAuthorized, ct));
        }
    }

    internal static RecordingSnapshot StartContinuous(Guid recordingId, string owner, string userTag,
        string name, int beforeSeconds, int maxSeconds, int sessionId)
    {
        RecordingWindow window;
        lock (Gate)
        {
            if (recordingId == Guid.Empty || string.IsNullOrWhiteSpace(owner) ||
                beforeSeconds is < 0 or > 600 || maxSeconds is < 1 or > 86400)
                return new() { Message = "持续录制参数无效" };
            if (CheckRecording(sessionId, beforeSeconds) is string error)
                return new() { Message = error };
            if (_startingContinuous != null) return new() { Message = "正在准备持续录制" };
            if (_continuous != null || _lastRecording.RecordingId == recordingId)
            {
                var status = RecordingStatus(sessionId);
                if (status.RecordingId == recordingId && status.Owner == owner) return status;
                return new() { Message = "已有持续录制任务，请先停止并等待保存完成" };
            }
            // Pin the trigger and start queueing frames now, but acknowledge only after both
            // segment handles are open. Directory probes and file creation must not hold Gate.
            window = new RecordingWindow(recordingId, owner, userTag, name, beforeSeconds, maxSeconds);
            _startingContinuous = window;
        }
        RecordingStorage? storage = null;
        bool accepted = false;
        try
        {
            storage = new RecordingStorage(window);
            storage.OpenFirstSegment();
            lock (Gate)
            {
                if (window.Closed) return new() { Message = "启动录制已中断：" + window.Reason };
                if (CheckRecording(sessionId, beforeSeconds) is string error) return new() { Message = error };
                window.Directory = storage.Target;
                _ = Task.Run(() => WriteRecordingAsync(window, Task.CompletedTask, CancellationToken.None, storage));
                _startingContinuous = null;
                _continuous = window;
                accepted = true;
                return RecordingStatus(sessionId);
            }
        }
        catch (Exception ex) { return new() { Message = "无法启动持续录制：" + ex.Message }; }
        finally
        {
            if (!accepted)
            {
                lock (Gate)
                {
                    window.Finish("启动失败");
                    PendingRecordings.Remove(window);
                    _startingContinuous = null;
                }
                storage?.Dispose();
                window.Release();
            }
        }
    }

    internal static RecordingSnapshot StopContinuous(Guid recordingId, string owner, int delaySeconds, int sessionId)
    {
        lock (Gate)
        {
            if (sessionId != _sessionId || recordingId == Guid.Empty || string.IsNullOrWhiteSpace(owner)
                || delaySeconds is < 0 or > 600)
                return new() { Message = "停止录制参数无效" };
            var status = RecordingStatus(sessionId);
            if (status.RecordingId != recordingId || status.Owner != owner)
                return new() { Message = "录制任务或发起者不匹配" };
            _continuous?.Stop(delaySeconds);
            return RecordingStatus(sessionId);
        }
    }

    internal static void EndContinuousOnDisconnect(int sessionId)
    {
        lock (Gate)
        {
            if (_startingContinuous?.SessionId == sessionId) _startingContinuous.Interrupt("代理连接已断开");
            if (_continuous?.SessionId == sessionId) _continuous.Interrupt("代理连接已断开");
        }
    }

    internal static RecordingSnapshot RecordingStatus(int sessionId)
    {
        lock (Gate)
        {
            if (sessionId != _sessionId)
                return _sessionId == 0 && !_recordRequested && _continuous == null
                    ? new() { Ok = true, KeepSeconds = _keepSeconds }
                    : new() { Message = "会话不匹配" };
            var w = _continuous;
            var status = w == null ? _lastRecording : new RecordingSnapshot
            {
                Ok = true, RecordingId = w.Id, Owner = w.Owner, Name = w.Name, StartedUtc = w.Anchor,
                Directory = w.Directory,
                State = w.Closed ? "finalizing" : w.Delayed ? "stopping" : "recording",
                Message = w.Closed ? "正在保存录像" : w.Delayed ? "等待延时停止" : "正在持续录制"
            };
            var oldest = _leadingKey ?? (HistoryKeys.TryPeek(out var key) ? key : null);
            int buffered = !_recordRequested || oldest == null || _latest == null ? 0 :
                Math.Clamp((int)(_latest.At - oldest.At).TotalSeconds, 0, _keepSeconds);
            return status with { BufferEnabled = _recordRequested, KeepSeconds = _keepSeconds, BufferedSeconds = buffered };
        }
    }

    private static async Task<RecordingResult> WriteRecordingAsync(RecordingWindow w, Task authorized,
        CancellationToken ct, RecordingStorage? storage = null)
    {
        RecordingResult result;
        try
        {
            ct.ThrowIfCancellationRequested();
            // An immediate replay has no future frames. Wait for permission before any disk work.
            if (w.RequestedSeconds == 0)
                await Task.WhenAny(authorized, w.Aborted.Task).WaitAsync(ct).ConfigureAwait(false);
            if (w.Aborted.Task.IsCompleted) return new(false, w.Reason + "，录像已取消");
            if (w.RequestedSeconds == 0) await authorized.ConfigureAwait(false);

            storage ??= new RecordingStorage(w);
            try { await w.DrainAsync(storage, ct).ConfigureAwait(false); }
            catch (IOException ex) when (w.Continuous && storage.Count != 0)
            {
                // Keep the completed prefix even if the drive filled or the next part could not open.
                w.StopAfterWriteFailure(ex.Message);
            }
            storage.Seal();
            if (w.Continuous) w.Drained.TrySetResult();
            else
            {
                // Temporary files are delete-on-close. Only an authorized job may publish a folder.
                await Task.WhenAny(authorized, w.Aborted.Task).WaitAsync(ct).ConfigureAwait(false);
                lock (Gate)
                {
                    if (w.Aborted.Task.IsCompleted) return new(false, w.Reason + "，录像已取消");
                    PendingRecordings.Remove(w);
                }
                await authorized.ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            result = storage.Export(ct);
        }
        catch (OperationCanceledException) { result = new(false, "保存录像已取消或超时"); }
        catch (Exception ex)
        {
            result = new(false, "保存录像失败：" + ex.Message,
                w.Continuous ? w.Directory : "", storage?.Count ?? 0);
        }
        finally
        {
            storage?.Dispose();
            lock (Gate)
            {
                w.Finish("已结束");
                PendingRecordings.Remove(w);
            }
            w.Release();
        }
        if (w.Continuous)
        {
            lock (Gate)
            {
                _lastRecording = new()
                {
                    Ok = result.Ok, RecordingId = w.Id, Owner = w.Owner, Name = w.Name, StartedUtc = w.Anchor,
                    State = result.Ok ? "completed" : "failed", Message = result.Message, Directory = result.Directory
                };
                _continuous = null;
            }
        }
        return result;
    }
}
