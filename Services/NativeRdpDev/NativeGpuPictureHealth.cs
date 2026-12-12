namespace SoulLink.Services;

internal readonly record struct NativeGpuPictureHealth(long PresentationStamp, long PolledStamp, long PresentedStamp,
    ulong PresentedSequence, ulong DecodedEpoch, bool NamedLoginObserved, bool Faulted);

internal enum NativeGpuFailureEvidence { None, CapabilityRejected, CodecParameters, DecodeOrCompose, DeviceRemoved, FailedHresult }

internal static class NativeGpuPicturePolicy
{
    // These reason values come from the pinned native GPU status ABI. Other reasons include normal channel closure and wait expiry.
    internal static NativeGpuFailureEvidence ReadFailure(uint abi, uint offer, uint expectedOffer, uint reason, uint hresult)
    {
        if (abi != 1 || offer != expectedOffer) return NativeGpuFailureEvidence.None;
        return reason switch
        {
            1 => NativeGpuFailureEvidence.CapabilityRejected,
            5 => NativeGpuFailureEvidence.CodecParameters,
            3 or 6 or 7 or 8 => NativeGpuFailureEvidence.DecodeOrCompose,
            9 => NativeGpuFailureEvidence.DeviceRemoved,
            _ => unchecked((int)hresult) < 0 ? NativeGpuFailureEvidence.FailedHresult : NativeGpuFailureEvidence.None,
        };
    }

    internal static string Codec(uint wire) => wire switch
    {
        0x08 => "clearcodec",
        0x09 => "progressive",
        0x0B => "avc420",
        0x0E => "avc444",
        0x0F => "avc444v2",
        _ => "unconfirmed",
    };
}

internal sealed class NativeGpuFirstPictureBudget
{
    private const long VisibleBudgetMs = 12000;
    private long _stamp, _started;

    internal bool Exceeded(long now, long polledStamp, bool namedLogin)
    {
        if (!namedLogin || polledStamp <= 0)
        {
            _stamp = 0;
            return false;
        }
        if (_stamp != polledStamp)
        {
            _stamp = polledStamp;
            _started = now;
        }
        return now - _started >= VisibleBudgetMs;
    }
}
