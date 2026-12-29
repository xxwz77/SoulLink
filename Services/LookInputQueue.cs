using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services
{
    /// <summary>同一段连续位移可以合并，按钮和滚轮保留与位移的先后顺序。</summary>
    public sealed class LookInputQueue : IDisposable
    {
        private readonly Func<SessionInput> _input;
        private readonly Func<double> _sensitivity;
        private readonly Action<string>? _diagnostic;
        private readonly Lock _sync = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly SemaphoreSlim _wake = new(0, 1);
        private readonly Queue<Command> _commands = new();
        private readonly HashSet<string> _queuedDowns = new(StringComparer.OrdinalIgnoreCase);
        private long _dx, _dy;
        private bool _software;
        private int _queuedButtons;
        private bool _disposed;
        private long _buttonsSent, _movesSent;
        private int _moveFailures;
        internal int ConsecutiveMoveFailures => Volatile.Read(ref _moveFailures);

        private const int MaxQueuedButtons = 64;
        private readonly record struct Command(long Dx, long Dy, string? Button = null, bool Down = false, int Wheel = 0,
            Relay.LookPointerTarget? LookTarget = null, bool Software = false);

        public LookInputQueue(Func<SessionInput> input, Func<double> sensitivity, Action<string>? diagnostic = null,
            Task? previousCapture = null)
        {
            _input = input;
            _sensitivity = sensitivity;
            _diagnostic = diagnostic;
            Completion = Task.Run(() => WorkAsync(previousCapture));
        }

        public Task Completion { get; }

        public void EnqueueMove(int dx, int dy) => Move(dx, dy, false);
        internal void EnqueueSoftwareMove(int dx, int dy) => Move(dx, dy, true);

        private void Move(int dx, int dy, bool software)
        {
            lock (_sync)
            {
                if (_disposed) return;
                if (_software != software && (_dx != 0 || _dy != 0))
                {
                    // A real raw sample supersedes a still-pending software copy.
                    if (software) return;
                    _dx = _dy = 0;
                }
                _software = software;
                _dx += dx;
                _dy += dy;
                Wake();
            }
        }

        public void EnqueueButton(string button, bool down) => EnqueueButton(button, down, null);
        internal void EnqueueButton(string button, bool down, Relay.LookPointerTarget? target) =>
            Enqueue(new Command(0, 0, button, down, LookTarget: target));
        public void EnqueueWheel(int delta)
        {
            if (delta != 0) Enqueue(new Command(0, 0, Wheel: delta));
        }

        private void Enqueue(Command command)
        {
            lock (_sync)
            {
                if (_disposed) return;
                if (command.Button is { } button && !command.Down)
                {
                    // 每个已接收的 down 都保留对应 up，满载时也要松开按键。
                    if (!_queuedDowns.Remove(button)) return;
                }
                else if (_queuedButtons >= MaxQueuedButtons ||
                    (command.Button is { } pressed && !_queuedDowns.Add(pressed))) return;
                if (_dx != 0 || _dy != 0) _commands.Enqueue(TakeMove());
                _commands.Enqueue(command);
                _queuedButtons++;
                Wake();
            }
        }

        private void Wake()
        {
            if (_wake.CurrentCount == 0) _wake.Release();
        }

        private Command TakeMove()
        {
            var move = new Command(_dx, _dy, Software: _software);
            _dx = _dy = 0;
            return move;
        }

        private bool TryTake(out Command command)
        {
            lock (_sync)
            {
                if (_commands.TryDequeue(out command))
                {
                    if (command.Button != null || command.Wheel != 0) _queuedButtons--;
                    return true;
                }

                command = TakeMove();
                return command.Dx != 0 || command.Dy != 0;
            }
        }

        private async Task WorkAsync(Task? previousCapture)
        {
            SessionInput? input = null;
            var heldButtons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var token = _cts.Token;
            double remainderX = 0, remainderY = 0;
            bool lastSoftware = false;
            try
            {
                // 快速重新进入时，先等上次捕获释放按住的按钮。
                if (previousCapture != null) await previousCapture.ConfigureAwait(false);
                if (token.IsCancellationRequested) return;
                input = _input();

                while (true)
                {
                    await _wake.WaitAsync(token).ConfigureAwait(false);
                    while (!token.IsCancellationRequested && TryTake(out var command))
                    {
                        if (command.Button is { } button)
                        {
                            // 即使取消碰上正在写入的 down，最终也会补发释放。
                            if (command.Down) heldButtons.Add(button);
                            bool sent = await input.Relay.SendAsyncNoReply(
                                new { Cmd = command.Down ? "down" : "up", Button = button, command.LookTarget },
                                cancellationToken: token).ConfigureAwait(false);
                            if (!command.Down && !sent && !token.IsCancellationRequested)
                                sent = (await input.Relay.UpAsync(button).ConfigureAwait(false))?.Ok == true;
                            if (sent)
                            {
                                if (!command.Down) heldButtons.Remove(button);
                                Interlocked.Increment(ref _buttonsSent);
                            }
                        }
                        else if (command.Wheel != 0)
                        {
                            if (await input.Relay.SendAsyncNoReply(new { Cmd = "wheel", Delta = command.Wheel },
                                cancellationToken: token).ConfigureAwait(false)) Interlocked.Increment(ref _buttonsSent);
                        }
                        else
                        {
                            if (lastSoftware != command.Software) remainderX = remainderY = 0;
                            lastSoftware = command.Software;
                            double sensitivity = _sensitivity();
                            double x = command.Dx * sensitivity + remainderX;
                            double y = command.Dy * sensitivity + remainderY;
                            int dx = (int)Math.Round(x);
                            int dy = (int)Math.Round(y);
                            remainderX = x - dx;
                            remainderY = y - dy;
                            if (dx == 0 && dy == 0) continue;
                            bool sent = command.Software
                                ? input.Relay.SoftwareLookSupported && await input.Relay.SendAsyncNoReply(
                                    new { Cmd = "lookrel", Dx = dx, Dy = dy }, cancellationToken: token).ConfigureAwait(false)
                                : await input.LookRawNoReplyAsync(dx, dy, token).ConfigureAwait(false);
                            if (sent)
                            {
                                Volatile.Write(ref _moveFailures, 0);
                                Interlocked.Increment(ref _movesSent);
                            }
                            else if (!token.IsCancellationRequested) Interlocked.Increment(ref _moveFailures);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { _diagnostic?.Invoke("视角队列退出：" + ex.Message); }
            finally
            {
                try
                {
                    if (input?.Relay.IsConnected == true)
                    {
                        foreach (string button in heldButtons)
                            await input.Relay.SendAsyncNoReply(new { Cmd = "up", Button = button }, 250).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) { _diagnostic?.Invoke("视角队列释放按键失败：" + ex.Message); }
                finally
                {
                    lock (_sync) _disposed = true;
                    _wake.Dispose();
                    _cts.Dispose();
                }
            }
        }

        public (long buttons, long moves, int queued) Statistics
        {
            get
            {
                lock (_sync)
                    return (_buttonsSent, _movesSent, _commands.Count + (_dx != 0 || _dy != 0 ? 1 : 0));
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                _dx = _dy = 0;
                _commands.Clear();
                _queuedDowns.Clear();
                _queuedButtons = 0;
                _cts.Cancel();
            }
        }
    }
}
