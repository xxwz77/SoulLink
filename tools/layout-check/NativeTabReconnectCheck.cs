using SoulLink.Services;
using Session = SoulLink.Services.RdpSessionOperation.Session;
using Stage = SoulLink.Services.RdpReconnectSession.Stage;

internal static class NativeTabReconnectCheck
{
    private static readonly SoulLinkNativeTarget Local = new("reconnect-check", "画面验收", "画面验收", "127.0.0.1", 3389, true);
    private static readonly Session Login = new(19, "S-1-5-21-123-456-789-1001", 123456, 2, "rdp-tcp#3", "Active");
    private static readonly Session Detached = Login with { State = "Disc", Station = "", Protocol = 0 };
    private static readonly Session Replacement = Login with { Id = 20, LogonTime = Login.LogonTime + 1 };

    internal static async Task RunAsync()
    {
        foreach (var (outcome, reason) in new[]
        {
            (NativeLoginOutcome.CpuPicturePresentationFailed, NativePictureRecoveryReason.PresentationFailed),
            (NativeLoginOutcome.CpuFirstPictureTimedOut, NativePictureRecoveryReason.FirstFrameTimeout)
        })
        {
            var provider = new Provider(Local, first: outcome);
            var tab = Start(provider, (_, _, _) => throw new InvalidOperationException("first-picture failure redialed"));
            var stopped = await WaitFor(tab, NativeTabState.PictureRecoveryStopped);
            Check(provider.Dials == 1 && provider.Credentials == 1 && provider.Retired == 1 &&
                stopped.PictureRecovery == reason && stopped.ReconnectRefusal != null,
                $"local Chinese CPU login attempts once after {reason} and retires the failed transport");
        }

        var remote = new Provider(Local with { Host = "rdp.example.invalid", LocalDelivery = false },
            first: NativeLoginOutcome.CpuPicturePresentationFailed);
        var remoteTab = Start(remote, (_, _, _) => throw new InvalidOperationException("remote dial touched local roster"));
        await WaitFor(remoteTab, NativeTabState.Stopped);
        Check(remote.Dials == 2 && remote.Credentials == 2, "remote first-picture recovery retains authorized retries");

        var transient = new Provider(Local, transientFirst: true);
        var transientTab = Start(transient, (_, expected, stage) => Evaluate([], expected, stage));
        await WaitFor(transientTab, NativeTabState.Stopped);
        Check(transient.Dials == 2 && transient.Credentials == 1, "a transient pre-credential failure can retry a cold local login");

        var reconnect = new Provider(Local, original: Login);
        int disconnectedChecks = 0;
        var reconnectTab = Start(reconnect, (_, expected, stage) =>
        {
            if (expected != Login) return default;
            return Evaluate(stage == Stage.Active ? [Login] : [Interlocked.Increment(ref disconnectedChecks) == 1 ? Login : Detached],
                expected, stage);
        });
        await WaitFor(reconnectTab, NativeTabState.Connected);
        reconnect.DropOriginal();
        await WaitFor(reconnectTab, NativeTabState.Stopped);
        Check(reconnect.Dials == 2 && reconnect.Credentials == 2 && disconnectedChecks == 3,
            "transport loss allows the unique original SID, session ID and logon time to reconnect after Windows detaches it");

        foreach (var expected in new Session?[] { Login, null })
        {
            var duplicate = new Provider(Local, original: expected, waitForDrop: true);
            var duplicateTab = Start(duplicate, (_, captured, stage) => Evaluate([Detached, Replacement], captured, stage));
            await WaitFor(duplicateTab, NativeTabState.Connected);
            duplicate.DropOriginal();
            var blocked = await WaitFor(duplicateTab, NativeTabState.ReconnectBlocked);
            Check(duplicate.Dials == 1 && duplicate.Credentials == 1 && blocked.ReconnectRefusal?.Contains("多个") == true,
                "same-SID Windows logins block a new dial even when the old transport has an exact session ID");
        }

        var raced = new Provider(Local, original: Login);
        var racedTab = Start(raced, (_, expected, stage) =>
            Evaluate(raced.Dials == 1 ? [Detached] : [Detached, Replacement], expected, stage));
        await WaitFor(racedTab, NativeTabState.Connected);
        raced.DropOriginal();
        await WaitFor(racedTab, NativeTabState.ReconnectBlocked);
        Check(raced.Dials == 2 && raced.Credentials == 1, "a duplicate created during peer verification withholds credentials");

        var replaced = new Provider(Local, original: Login, reconnected: Replacement);
        var replacedTab = Start(replaced, (_, expected, stage) => Evaluate(stage == Stage.Active ? [Login] : [Detached], expected, stage));
        await WaitFor(replacedTab, NativeTabState.Connected);
        replaced.DropOriginal();
        await WaitFor(replacedTab, NativeTabState.ReconnectBlocked);
        Check(replaced.Dials == 2 && replaced.Credentials == 2 && replaced.ConnectionDisposals == 2,
            "a different login proven by the new transport is closed without reporting recovery or redialing");
    }

    private static RdpReconnectSession.Review Evaluate(Session?[] roster, Session? expected, Stage stage) =>
        RdpReconnectSession.Evaluate(roster, Login.OwnerSid, expected?.Id ?? 0, 1, stage, expected);

    private static NativeTabLifecycle Start(Provider provider,
        Func<SoulLinkNativeTarget, Session?, Stage, RdpReconnectSession.Review> inspect)
    {
        var tab = new NativeTabLifecycle(provider, new(), provider.Target, () => true, () => true,
            (_, _) => Task.CompletedTask, inspect);
        Check(tab.TryStart(NativeTabIntent.Auto), "start authorized native tab fixture");
        return tab;
    }

    private static async Task<NativeTabStatus> WaitFor(NativeTabLifecycle tab, NativeTabState state)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (tab.ReadStatus() is var status && status.State != state)
        {
            if (deadline.IsCancellationRequested)
                throw new InvalidOperationException($"Expected {state}. Observed {status.State} at attempt {status.Attempt}.");
            await Task.Delay(10);
        }
        return tab.ReadStatus();
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
        Console.WriteLine("PASS " + description);
    }

    private sealed class Provider(SoulLinkNativeTarget target, NativeLoginOutcome first = NativeLoginOutcome.Authenticated,
        Session? original = null, Session? reconnected = null, bool transientFirst = false, bool waitForDrop = false)
        : IVerifiedNativeTabProvider
    {
        private readonly NativeTabApproval _approval = new(target, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            new string('a', 64), true, new(1920, 1080));
        private readonly TaskCompletionSource<NativeTabDisconnect> _originalEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _dials, _credentials, _retired, _connectionDisposals;

        internal SoulLinkNativeTarget Target => target;
        internal int Dials => Volatile.Read(ref _dials);
        internal int Credentials => Volatile.Read(ref _credentials);
        internal int Retired => Volatile.Read(ref _retired);
        internal int ConnectionDisposals => Volatile.Read(ref _connectionDisposals);
        internal void DropOriginal() => _originalEnd.SetResult(NativeTabDisconnect.TransportLost);

        public NativeTabApproval? ReadApproval(SoulLinkNativeTarget exact) => exact == target ? _approval : null;
        public Task<NativePeerOpen> VerifyPeerAsync(NativeTabApproval exact, CancellationToken ct)
        {
            int number = Interlocked.Increment(ref _dials);
            return Task.FromResult(transientFirst && number == 1 ? new NativePeerOpen(NativePeerOutcome.TransientBeforeCredential) :
                new NativePeerOpen(NativePeerOutcome.Verified, new Stream(this, new(exact, Guid.NewGuid(), exact.PeerSha256), number)));
        }

        public Task<INativeRdpCredentialTicket?> LeaseSavedAfterVerificationAsync(IVerifiedNativeRdpStream stream,
            NativePeerProof exact, Func<bool> current, CancellationToken ct) =>
            Task.FromResult<INativeRdpCredentialTicket?>(current() && stream.Proof == exact ? new Ticket(exact) : null);

        private NativeSavedLogin LoginWith(NativePeerProof proof, int dial)
        {
            Interlocked.Increment(ref _credentials);
            if (dial == 1 && first != NativeLoginOutcome.Authenticated) return new(first);
            var disconnected = dial == 1 && (original != null || waitForDrop)
                ? _originalEnd.Task : Task.FromResult(NativeTabDisconnect.Ended);
            return new(NativeLoginOutcome.Authenticated, new Connection(this, proof, disconnected, dial == 1 ? original : reconnected));
        }

        private sealed class Ticket(NativePeerProof proof) : INativeRdpCredentialTicket
        {
            public NativePeerProof Binding => proof;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class Stream(Provider provider, NativePeerProof proof, int dial) : IVerifiedNativeRdpStream
        {
            public NativePeerProof Proof => proof;
            public Task<NativeSavedLogin> AuthenticateSavedAsync(INativeRdpCredentialTicket ticket, Func<bool> current,
                CancellationToken ct) => Task.FromResult(current() && ticket.Binding == proof ? provider.LoginWith(proof, dial) : default);
            public ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref provider._retired);
                return ValueTask.CompletedTask;
            }
        }

        private sealed class Connection(Provider provider, NativePeerProof proof, Task<NativeTabDisconnect> disconnected, Session? session)
            : INativeRdpConnection
        {
            public NativePeerProof Binding => proof;
            public DevRdpRasterSize? NegotiatedSize => proof.Approval.Requested;
            public Task<NativeTabDisconnect> Disconnected => disconnected;
            public Session? WindowsReconnectLogin => session;
            public ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref provider._connectionDisposals);
                return ValueTask.CompletedTask;
            }
        }
    }
}
