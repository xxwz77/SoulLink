using System;
using System.Buffers;
using System.IO;
using System.Runtime.CompilerServices;
using SoulLink.Models;

namespace SoulLink.Services;

public static partial class BgiDataCenter
{
    internal readonly record struct TaskLogBaseline(DateTime Day, long Offset, string Identity, string Fingerprint);
    private static readonly ConditionalWeakTable<FlowBgiRunReceipt, TaskCompletionReader> DispatchedTasks = new();

    internal static TaskLogBaseline ReadTaskLogBaseline(string exe, DateTime now)
    {
        string path = BgiDailyLogProbe.ExpectedPath(exe, now.Date);
        try
        {
            using var stream = OpenTaskLog(path);
            long offset = stream.Length;
            return new(now.Date, offset, BgiLogFileIdentity.Read(stream), BgiLogFileIdentity.Fingerprint(stream, offset));
        }
        catch (FileNotFoundException) { return new(now.Date, 0, "", ""); }
        catch (DirectoryNotFoundException) { return new(now.Date, 0, "", ""); }
    }

    internal static DateTime? ReadDispatchedTaskCompletion(FlowBgiRunReceipt receipt) =>
        DispatchedTasks.GetValue(receipt, static run => new(run)).Read(DateTime.Now);

    private static readonly ConditionalWeakTable<FlowBgiRunReceipt, TaskCompletionReader> WholeDragonTasks = new();
    internal static DateTime? ReadWholeDragonCompletion(FlowBgiRunReceipt receipt) =>
        WholeDragonTasks.GetValue(receipt, static run => new(run with { CompletionGroup = null })).Read(DateTime.Now);

    private static FileStream OpenTaskLog(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    // A confirmed dispatch has its own bounded cursor. It never rereads bytes preceding the
    // recorded launch when the log file is unchanged, and can recover by replaying from that
    // same baseline after the application restarts.
    private sealed class TaskCompletionReader
    {
        private const int Budget = 256 * 1024;
        private readonly FlowBgiRunReceipt _receipt;
        private readonly BgiLogReadCursor _cursor = new();
        private readonly BgiPublicTaskLog _parser;
        private BgiLogParser.Stream _stream = new();
        private DateTime _day;
        private string _identity, _fingerprint;
        private bool _invalid;

        internal TaskCompletionReader(FlowBgiRunReceipt receipt)
        {
            _receipt = receipt;
            _day = receipt.LogDay;
            _identity = receipt.LogIdentity;
            _fingerprint = receipt.LogFingerprint;
            _cursor.Reset(receipt.LogOffset);
            _parser = new(receipt.Pid, receipt.ProcessStartUtc, DateTime.Now, hasBeginning: true,
                receipt.OneDragon ? BgiActiveTaskKind.OneDragon : BgiActiveTaskKind.Group, receipt.TaskName, receipt.CompletionGroup);
        }

        internal DateTime? Read(DateTime now)
        {
            lock (_cursor)
            {
                if (_invalid || _parser.CompletedAt.HasValue) return _parser.CompletedAt;
                if (_day > now.Date || _day < now.Date.AddDays(-2)) return null;
                int left = Budget;
                while (_day <= now.Date && left > 0)
                {
                    string path = BgiDailyLogProbe.ExpectedPath(_receipt.Exe, _day);
                    try
                    {
                        using var stream = OpenTaskLog(path);
                        string identity = BgiLogFileIdentity.Read(stream);
                        // Do not combine lifecycle evidence from a replaced or truncated log.
                        if ((_identity.Length > 0 && _identity != identity) || stream.Length < _cursor.Offset ||
                            (_cursor.CommittedOffset > 0 && _fingerprint != BgiLogFileIdentity.Fingerprint(stream, _cursor.CommittedOffset)))
                        {
                            _invalid = true;
                            return null;
                        }
                        _identity = identity;
                        int length = (int)Math.Min(left, stream.Length - _cursor.Offset);
                        if (length > 0)
                        {
                            byte[] rented = ArrayPool<byte>.Shared.Rent(length);
                            try
                            {
                                string text = _cursor.Read(stream, rented, length);
                                if (text.Length > 0)
                                    _parser.Read(new BgiLogBatch(text, path, stream: _stream), path, _cursor.LastChunkOffset);
                                _fingerprint = BgiLogFileIdentity.Fingerprint(stream, _cursor.CommittedOffset);
                            }
                            finally { ArrayPool<byte>.Shared.Return(rented); }
                            if (_parser.CompletedAt is { } completed) return completed;
                            left -= length;
                        }
                        if (_cursor.Offset < stream.Length || _day == now.Date) break;
                    }
                    catch (FileNotFoundException) when (_identity.Length == 0) { }
                    catch (DirectoryNotFoundException) when (_identity.Length == 0) { }
                    catch (IOException) { return null; }
                    catch (UnauthorizedAccessException) { return null; }
                    if (_day == now.Date) break;
                    _day = _day.AddDays(1);
                    _identity = _fingerprint = "";
                    _cursor.Reset();
                    _stream = new();
                }
                return null;
            }
        }
    }
}
