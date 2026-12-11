using System;

namespace SoulLink.Services;

// One wake observation per exact connection attempt. An idle desktop with a
// valid picture has no deadline. Only a confirmed stop/resume opens a window.
internal sealed class NativePictureRecoveryWatch
{
    private const long WakeBudgetMilliseconds = 8_000;
    private (long Generation, int Attempt) _owner;
    private bool _needsFreshFrame, _reported;
    private ulong _presentedBeforeResume;
    private long _expectedStamp, _waitingSince;

    internal bool IsWaiting(NativeTabStatus status, long stamp) =>
        _owner == (status.Generation, status.Attempt) && _expectedStamp == stamp && stamp > 0 &&
        _needsFreshFrame && !_reported;

    internal bool TimedOut(NativeTabStatus status, long stamp) =>
        _owner == (status.Generation, status.Attempt) && _expectedStamp == stamp && stamp > 0 &&
        _needsFreshFrame && _reported;

    internal bool Observe(NativeTabStatus status, long presentationStamp, long presentedStamp, ulong presentedSequence,
        bool canShowPicture, bool suspendedOutput, bool resumingOutput, long now)
    {
        var owner = (status.Generation, status.Attempt);
        if (_owner != owner || status.State != NativeTabState.Connected)
        {
            _owner = owner;
            _needsFreshFrame = false;
            _reported = false;
            _presentedBeforeResume = 0;
            _expectedStamp = 0;
        }
        if (status.State != NativeTabState.Connected) return false;

        if ((suspendedOutput || resumingOutput) && !_needsFreshFrame)
        {
            _needsFreshFrame = true;
            _presentedBeforeResume = presentedSequence;
            _reported = false;
        }
        if (_needsFreshFrame && !suspendedOutput && !resumingOutput && presentationStamp > 0 &&
            presentedStamp == presentationStamp && presentedSequence > _presentedBeforeResume)
            _needsFreshFrame = false;

        if (!_needsFreshFrame || !canShowPicture || presentationStamp <= 0)
        {
            _expectedStamp = 0;
            return false;
        }
        if (_expectedStamp != presentationStamp)
        {
            _expectedStamp = presentationStamp;
            _waitingSince = now;
            _reported = false;
            return false;
        }
        if (_reported || now - _waitingSince < WakeBudgetMilliseconds) return false;
        _reported = true;
        return true;
    }
}
