using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed record ComputeRequest(string Kind, WorldPoint? Prior = null, string? Hash = null, string? Avatar = null,
    int NodeCount = 0, OverviewSearch? Overview = null);
internal sealed record ComputeReply(bool Available = false, MapTransform? Match = null, string? Name = null,
    SeatWaypoint[]? Route = null, MapPack.Block? Catalog = null, bool CanSearchOverview = false);

// Each session worker owns exactly one job. Never mix compute traffic with the
// cancellation/rendezvous pipe. Only normalized image data and bounded route
// geometry are sent to the coordinator.
internal sealed class SharedCompute : IDisposable
{
    private readonly NamedPipeClientStream pipe;
    private readonly CancellationToken lifetime;
    private readonly SemaphoreSlim turn = new(1, 1);
    internal static SharedCompute? Current { get; set; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    private SharedCompute(NamedPipeClientStream pipe, CancellationToken lifetime)
        => (this.pipe, this.lifetime) = (pipe, lifetime);

    internal static async Task<SharedCompute> ConnectAsync(CoordinatorTicket ticket, CancellationToken ct)
    {
        const string prefix = "SoulLinkShared-";
        if (ticket.Pid <= 0 || ticket.Endpoint == null || !ticket.Endpoint.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(ticket.Endpoint.AsSpan(prefix.Length), "N", out _)) throw new InvalidDataException();
        var channel = new NamedPipeClientStream(".", ticket.Endpoint, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            await channel.ConnectAsync(limit.Token).ConfigureAwait(false);
            if (!GetNamedPipeServerProcessId(channel.SafePipeHandle, out uint pid) || pid != ticket.Pid)
                throw new UnauthorizedAccessException();
            if (await Wire.Read<Signal>(channel, limit.Token).ConfigureAwait(false) != new Signal("shared-v1"))
                throw new InvalidDataException();
            return new SharedCompute(channel, ct);
        }
        catch { channel.Dispose(); throw; }
    }

    internal IMapFeatures? TryGlobal(string points, string descriptors)
    {
        var response = Call(new("prepare", Hash: points + descriptors));
        // Older coordinators may acknowledge prepare without confirming identity.
        return response.Available && response.Name == points + descriptors ? new RemoteMap(this, 256, response.CanSearchOverview) : null;
    }

    internal IMapFeatures Map(int layer)
    {
        bool overview = layer == 256 && Call(new("prepare")).CanSearchOverview;
        return new RemoteMap(this, layer, overview);
    }

    internal MapPack.Block? OpenReviewedMap(SeatWaypoint[] nodes, CancellationToken ct)
    {
        var packet = ReviewedMapGeometry.Encode(nodes);
        return Call(new("reviewed-map-open", NodeCount: packet.Length / ReviewedMapGeometry.RecordLength), payload: packet, requestCancellation: ct).Catalog;
    }

    internal IMapFeatures ReviewedMap(string fallbackRoot) => new ReviewedRemoteMap(this, fallbackRoot);

    private sealed class ReviewedRemoteMap(SharedCompute client, string fallbackRoot) : IMapFeatures
    {
        private SeatMapFeatures? fallback;

        public bool ContainsFeatures(WorldPoint at)
        {
            if (fallback != null) return fallback.ContainsFeatures(at);
            try { return client.Call(new("reviewed-map-contains", at)).Available; }
            catch (Exception error) when (CanFallback(error)) { return UseFallback().ContainsFeatures(at); }
        }

        public MapTransform? Locate(Mat gray, Mat? mask, WorldPoint? prior)
        {
            if (fallback != null) return fallback.Locate(gray, mask, prior);
            var kind = (gray.Width, gray.Height) switch
            {
                (212, 212) => "reviewed-map-mini",
                (424, 424) => "reviewed-map-mini2",
                _ => throw new InvalidDataException()
            };
            if (prior == null || mask == null || mask.Size() != gray.Size()) throw new InvalidDataException();
            try { return client.Call(new(kind, prior), gray, mask).Match; }
            catch (Exception error) when (CanFallback(error)) { return UseFallback().Locate(gray, mask, prior); }
        }

        private bool CanFallback(Exception error) => !client.lifetime.IsCancellationRequested &&
            (MapPack.IsUnavailable(error) || error is OperationCanceledException);

        private SeatMapFeatures UseFallback()
        {
            if (ReferenceEquals(Current, client)) Current = null;
            return fallback ??= new SeatMapFeatures(fallbackRoot, 2048);
        }

        public void Dispose() => fallback?.Dispose();
    }

    private sealed class RemoteMap(SharedCompute client, int layer, bool overview) : IMapFeatures
    {
        public MapTransform? LocateOverview(Mat gray, Mat mask, OverviewSearch search)
        {
            if (layer != 256 || !search.Valid || gray.Size() != new Size(480, 270) || mask.Size() != gray.Size() ||
                gray.Type() != MatType.CV_8UC1 || mask.Type() != MatType.CV_8UC1) throw new InvalidDataException();
            // Older coordinators accept only the original global request and close the pipe on unknown kinds.
            if (!overview) return search.AllowGlobal ? Locate(gray, mask, null) : null;
            return client.Call(new("overview", Overview: search), gray, mask).Match;
        }

        public bool ContainsFeatures(WorldPoint at) => client.Call(new("contains", at)).Available;
        public MapTransform? Locate(Mat gray, Mat? mask, WorldPoint? prior)
        {
            var kind = (layer, gray.Width, gray.Height) switch
            {
                (256, 480, 270) => "global",
                (2048, 212, 212) => "mini",
                (2048, 424, 424) => "mini2",
                _ => throw new InvalidDataException()
            };
            if (mask == null || mask.Size() != gray.Size()) throw new InvalidDataException();
            return client.Call(new(kind, prior), gray, mask).Match;
        }
        public void Dispose() { }
    }

    internal string? Portrait(Mat side) => Call(new("portrait"), side).Name;
    internal SeatWaypoint[] Route(string hash, string avatar) =>
        Call(new("route", Hash: hash, Avatar: avatar)).Route ?? throw new InvalidDataException();

    private ComputeReply Call(ComputeRequest request, Mat? image = null, Mat? mask = null,
        ReadOnlyMemory<byte> payload = default, CancellationToken requestCancellation = default)
    {
        turn.Wait(lifetime);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(lifetime, requestCancellation);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            var ct = limit.Token;
            Wire.Write(pipe, request, ct).GetAwaiter().GetResult();
            if (!payload.IsEmpty) pipe.WriteAsync(payload, ct).AsTask().GetAwaiter().GetResult();
            if (image != null) Send(image, ct);
            if (mask != null) Send(mask, ct);
            return Wire.Read<ComputeReply>(pipe, ct).GetAwaiter().GetResult();
        }
        catch
        {
            // A partial message permanently invalidates this channel. Never replay a game action.
            pipe.Dispose();
            throw;
        }
        finally { turn.Release(); }
    }

    private void Send(Mat image, CancellationToken ct)
    {
        using var contiguous = image.IsContinuous() ? null : image.Clone();
        var source = contiguous ?? image;
        int size = checked((int)(source.Total() * source.ElemSize()));
        byte[] bytes = System.Buffers.ArrayPool<byte>.Shared.Rent(size);
        try
        {
            Marshal.Copy(source.Data, bytes, 0, size);
            pipe.WriteAsync(bytes.AsMemory(0, size), ct).AsTask().GetAwaiter().GetResult();
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(bytes); }
    }

    public void Dispose() => pipe.Dispose();
}
