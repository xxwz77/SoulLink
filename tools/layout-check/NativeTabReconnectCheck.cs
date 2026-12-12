using System.Collections.Concurrent;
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
        await CheckGraphicsFallbackAsync();
        foreach (var intent in new[] { NativeTabIntent.Manual, NativeTabIntent.Auto })
        {
            var existing = new Provider(Local with { Host = "127.0.0.2" });
            var guarded = Start(existing, (_, expected, stage) => Evaluate([Detached, Replacement], expected, stage), intent);
            var result = await WaitFor(guarded, NativeTabState.ReconnectBlocked);
            Check(existing.Dials == 0 && existing.Credentials == 0 && result.ReconnectRefusal?.Contains("多个") == true,
                $"{intent} refuses ambiguous local sessions before opening the worker");
        }
        var reused = new Provider(Local);
        var reusedTab = Start(reused, (_, expected, stage) =>
            Evaluate(stage == Stage.Active ? [Login] : [Detached], expected, stage), NativeTabIntent.Manual);
        await WaitFor(reusedTab, NativeTabState.Stopped);
        Check(reused.Dials == 1 && reused.Credentials == 1, "a unique disconnected login can be resumed once");

        var detaching = Login with { State = "Conn", Station = "", Protocol = 0 };
        foreach (var intent in new[] { NativeTabIntent.Manual, NativeTabIntent.Auto })
        {
            var settling = new Provider(Local);
            int before = 0, after = 0;
            var waiting = Start(settling, (_, expected, stage) =>
            {
                if (stage == Stage.Active) return Evaluate([Login], expected, stage);
                int sample = settling.Dials == 0 ? ++before : ++after;
                // Two 125 ms intervals cover the observed ~184 ms disconnect race.
                if (sample == 1) return Evaluate([detaching], expected, stage);
                if (sample == 2) return default;
                return Evaluate([Detached], expected, stage);
            }, intent);
            await WaitFor(waiting, NativeTabState.Stopped);
            Check(before == 3 && after == 3 && settling.Dials == 1 && settling.Credentials == 1,
                $"{intent} waits through disconnect before dial and before authentication, with one login");
        }

        var swapped = new Provider(Local);
        int reads = 0;
        var swappedTab = Start(swapped, (_, expected, stage) =>
            Evaluate([++reads == 1 ? detaching : Detached with { LogonTime = Login.LogonTime + 1 }], expected, stage));
        await WaitFor(swappedTab, NativeTabState.ReconnectBlocked);
        Check(swapped.Dials == 0 && swapped.Credentials == 0, "a changed login during the transition is never dialed");

        foreach (int missingRead in new[] { 1, 2 })
        {
            var unavailable = new Provider(Local);
            int unavailableReads = 0;
            var unavailableTab = Start(unavailable, (_, expected, stage) =>
                Evaluate(Interlocked.Increment(ref unavailableReads) == missingRead ? null : [], expected, stage), NativeTabIntent.Manual);
            await WaitFor(unavailableTab, NativeTabState.Stopped);
            Check(unavailable.Dials == 1 && unavailable.Credentials == 1 && unavailableReads == 3,
                $"manual first connection can follow an unavailable roster at check {missingRead} once both checks confirm there is no login");
        }

        var vanished = new Provider(Local);
        int uncertain = 0;
        var vanishedTab = Start(vanished, (_, expected, stage) =>
            Evaluate(++uncertain == 1 ? [null] : [], expected, stage));
        await WaitFor(vanishedTab, NativeTabState.ReconnectBlocked);
        Check(vanished.Dials == 0 && vanished.Credentials == 0, "an unverified candidate cannot silently disappear into a cold login");

        var changed = new Provider(Local);
        var changedTab = Start(changed, (_, expected, stage) =>
            Evaluate(changed.Dials == 0 ? [] : [Detached], expected, stage));
        await WaitFor(changedTab, NativeTabState.ReconnectBlocked);
        Check(changed.Dials == 1 && changed.Credentials == 0, "new login during first peer check prevents a second login");

        foreach (var intent in new[] { NativeTabIntent.Manual, NativeTabIntent.Auto })
        {
            foreach (var (status, expectedState) in new (uint, NativeTabState)[]
            {
                (0x305, NativeTabState.InitialNegotiationFailed),
                (0x30e, NativeTabState.NegotiationRejectedByServer),
                (0x30f, NativeTabState.UnexpectedDataBeforeTls),
                (0x310, NativeTabState.NlaProtocolRequired)
            })
            {
                var loginOutcome = NativeRdpInitialNegotiation.ReadLoginOutcome(status);
                var openingFailure = NativeRdpInitialNegotiation.ReadPeerOutcome(loginOutcome);
                var preTls = new Provider(Local, openingFailure: openingFailure);
                var failed = Start(preTls, (_, expected, stage) => Evaluate([], expected, stage), intent);
                await WaitFor(failed, expectedState);
                Check(preTls.Dials == 1 && preTls.Credentials == 0 &&
                    NativeRdpInitialNegotiation.ReadMessage(expectedState) is not null,
                    $"{intent} reports 0x{status:X} without a credential or retry");
            }
        }

        foreach (var (outcome, reason) in new[]
        {
            (NativeLoginOutcome.PicturePresentationFailed, NativePictureRecoveryReason.PresentationFailed),
            (NativeLoginOutcome.FirstPictureTimedOut, NativePictureRecoveryReason.FirstFrameTimeout),
            (NativeLoginOutcome.CpuPicturePresentationFailed, NativePictureRecoveryReason.PresentationFailed),
            (NativeLoginOutcome.CpuFirstPictureTimedOut, NativePictureRecoveryReason.FirstFrameTimeout)
        })
        {
            var provider = new Provider(Local, first: outcome);
            var tab = Start(provider, (_, expected, stage) => Evaluate([], expected, stage));
            var stopped = await WaitFor(tab, NativeTabState.PictureRecoveryStopped);
            Check(provider.Dials == 1 && provider.Credentials == 1 && provider.Retired == 1 &&
                stopped.PictureRecovery == reason && stopped.ReconnectRefusal != null,
                $"local login attempts once after {outcome} and retires the failed transport");
        }

        var lost = new Provider(Local, waitForDrop: true);
        var lostTab = Start(lost, (_, expected, stage) => Evaluate([], expected, stage));
        await WaitFor(lostTab, NativeTabState.Connected);
        lost.DropOriginal(NativeTabDisconnect.PicturePresentationFailed);
        await WaitFor(lostTab, NativeTabState.PictureRecoveryStopped);
        Check(lost.Dials == 1 && lost.Credentials == 1, "no picture redial without a verified Windows identity");

        var remote = new Provider(Local with { Host = "rdp.example.invalid", LocalDelivery = false },
            first: NativeLoginOutcome.CpuPicturePresentationFailed);
        var remoteTab = Start(remote, (_, _, _) => throw new InvalidOperationException("remote dial touched local roster"));
        await WaitFor(remoteTab, NativeTabState.Stopped);
        Check(remote.Dials == 2 && remote.Credentials == 2, "remote first-picture recovery retains authorized retries");

        var transient = new Provider(Local, transientFirst: true);
        var transientTab = Start(transient, (_, expected, stage) => Evaluate([], expected, stage));
        await WaitFor(transientTab, NativeTabState.Stopped);
        Check(transient.Dials == 2 && transient.Credentials == 1, "a transient pre-credential failure can retry a cold local login");

        var transientExisting = new Provider(Local, transientFirst: true);
        var transientExistingTab = Start(transientExisting, (_, expected, stage) => Evaluate([Login], expected, stage), NativeTabIntent.Manual);
        await WaitFor(transientExistingTab, NativeTabState.Stopped);
        Check(transientExisting.Dials == 2 && transientExisting.Credentials == 1,
            "a failed peer opening does not require an existing authorized login to disconnect before retry");

        var transientReplaced = new Provider(Local, transientFirst: true);
        var transientReplacedTab = Start(transientReplaced, (_, expected, stage) =>
            Evaluate(transientReplaced.Dials == 0 ? [Login] : [Replacement], expected, stage), NativeTabIntent.Manual);
        await WaitFor(transientReplacedTab, NativeTabState.ReconnectBlocked);
        Check(transientReplaced.Dials == 1 && transientReplaced.Credentials == 0,
            "a failed peer opening keeps the original SID, session and logon time pinned across a retry");

        var reconnect = new Provider(Local, original: Login);
        int disconnectedChecks = 0;
        var reconnectTab = Start(reconnect, (_, expected, stage) =>
        {
            if (stage == Stage.Automatic) return Evaluate([], expected, stage);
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
            var duplicateTab = Start(duplicate, (_, captured, stage) => Evaluate(duplicate.Credentials == 0 ? [] : [Detached, Replacement], captured, stage));
            await WaitFor(duplicateTab, NativeTabState.Connected);
            duplicate.DropOriginal();
            var blocked = await WaitFor(duplicateTab, NativeTabState.ReconnectBlocked);
            Check(duplicate.Dials == 1 && duplicate.Credentials == 1 && blocked.ReconnectRefusal?.Contains("多个") == true,
                "same-SID Windows logins block a new dial even when the old transport has an exact session ID");
        }

        var raced = new Provider(Local, original: Login);
        var racedTab = Start(raced, (_, expected, stage) =>
            Evaluate(raced.Credentials == 0 ? [] : raced.Dials == 1 ? [Detached] : [Detached, Replacement], expected, stage));
        await WaitFor(racedTab, NativeTabState.Connected);
        raced.DropOriginal();
        await WaitFor(racedTab, NativeTabState.ReconnectBlocked);
        Check(raced.Dials == 2 && raced.Credentials == 1, "a duplicate created during peer verification withholds credentials");

        var replaced = new Provider(Local, original: Login, reconnected: Replacement);
        var replacedTab = Start(replaced, (_, expected, stage) => Evaluate(stage == Stage.Automatic ? [] : stage == Stage.Active ? [Login] : [Detached], expected, stage));
        await WaitFor(replacedTab, NativeTabState.Connected);
        replaced.DropOriginal();
        await WaitFor(replacedTab, NativeTabState.ReconnectBlocked);
        Check(replaced.Dials == 2 && replaced.Credentials == 2 && replaced.ConnectionDisposals == 2,
            "a different login proven by the new transport is closed without reporting recovery or redialing");

        var finishDisposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var draining = new Provider(Local, waitForDrop: true, finishDisposal: finishDisposal.Task);
        var closingTab = Start(draining, (_, expected, stage) => Evaluate([], expected, stage));
        await WaitFor(closingTab, NativeTabState.Connected);
        Check(!await closingTab.StopAsync(TimeSpan.FromMilliseconds(20)),
            "manual reconnect retains a bounded wait for its old transport");
        var retirement = closingTab.RetireAsync();
        Check(ReferenceEquals(retirement, closingTab.RetireAsync()) && !retirement.IsCompleted && draining.Retired == 0,
            "concurrent exit requests share the retirement of an already-closing transport");
        finishDisposal.SetResult();
        await retirement.WaitAsync(TimeSpan.FromSeconds(5));
        Check(draining.ConnectionDisposals == 1 && draining.Retired == 1 && draining.Dials == 1,
            "final retirement waits for both the connection and its underlying stream without redialing");
    }

    private static async Task CheckGraphicsFallbackAsync()
    {
        NativeLoginOutcome decodeError = NativeLoginOutcome.GraphicsDecodeFailure;
        NativeLoginOutcome ready = NativeLoginOutcome.Authenticated;
        foreach (var intent in new[] { NativeTabIntent.Manual, NativeTabIntent.Auto })
        foreach (bool existing in new[] { false, true })
        {
            bool background = intent == NativeTabIntent.Auto;
            var provider = new Provider(Local, reconnected: Login, permitUnattended: background,
                graphicsOutcomes: [decodeError, decodeError, ready]);
            bool waitingForDisconnect = true;
            var tab = Start(provider, (_, expected, stage) =>
            {
                if (stage == Stage.Disconnected && (expected == null || !RdpReconnectSession.SameLogin(expected, Login)))
                    throw new InvalidOperationException("Fallback disconnect check must pin the exact Windows login.");
                if (stage == Stage.Disconnected && waitingForDisconnect)
                {
                    waitingForDisconnect = false;
                    provider.Trace.Enqueue($"wts:still-active:{provider.Dials}");
                    return Evaluate([Login], expected, stage);
                }
                return InspectGraphics(provider, expected, stage, existing);
            }, intent, allowAuto: background);
            await WaitFor(tab, NativeTabState.Stopped);
            string scope = $"{intent} with {(existing ? "existing" : "new")} Windows login";
            Check(provider.GraphicsSequences == 1 && provider.GraphicsAdvances == 2 && provider.Dials == 3 &&
                provider.Credentials == 3 && provider.Retired == 3, $"{scope} follows one finite graphics sequence");
            CheckTrace(provider, $"{scope} starts with the preferred graphics mode and verifies every fallback before leasing credentials",
                "verify:1:0", "lease:1:0", "authenticate:1:0", "wts:Capture:1", "wts:still-active:1", "wts:Disconnected:1",
                "verify:2:1", "wts:Disconnected:2", "lease:2:1", "authenticate:2:1", "wts:Capture:2",
                "wts:Disconnected:2", "verify:3:2", "wts:Disconnected:3", "lease:3:2", "authenticate:3:2");
        }

        var exhausted = new Provider(Local, graphicsOutcomes: [decodeError]);
        var exhaustedTab = Start(exhausted, (_, expected, stage) => InspectGraphics(exhausted, expected, stage));
        await WaitFor(exhaustedTab, NativeTabState.PictureRecoveryStopped);
        Check(exhausted.Dials == 1 && exhausted.Credentials == 1 && exhausted.Retired == 1,
            "graphics fallback stops after the last supported mode");

        foreach (bool afterPeer in new[] { false, true })
        {
            var changed = new Provider(Local, graphicsOutcomes: [decodeError, ready]);
            var replacement = afterPeer ? Detached with { LogonTime = Detached.LogonTime + 1 } : Replacement with { State = "Disc" };
            var changedTab = Start(changed, (_, expected, stage) =>
            {
                if (stage == Stage.Disconnected && (!afterPeer || changed.Dials == 2))
                    return Evaluate([replacement], expected, stage);
                return InspectGraphics(changed, expected, stage);
            });
            await WaitFor(changedTab, NativeTabState.ReconnectBlocked);
            Check(changed.Dials == (afterPeer ? 2 : 1) && changed.Credentials == 1 &&
                !changed.Trace.Any(step => step.StartsWith("lease:2:", StringComparison.Ordinal)),
                $"changed Windows login {(afterPeer ? "after" : "before")} fallback peer verification prevents credential leasing");
        }

        var changedPeer = new Provider(Local, graphicsOutcomes: [decodeError, ready], changedPeerAt: 2);
        var changedPeerTab = Start(changedPeer, (_, expected, stage) => InspectGraphics(changedPeer, expected, stage));
        await WaitFor(changedPeerTab, NativeTabState.PeerRejected);
        Check(changedPeer.Dials == 2 && changedPeer.Credentials == 1 &&
            !changedPeer.Trace.Any(step => step.StartsWith("lease:2:", StringComparison.Ordinal)),
            "fallback rejects a changed certificate without leasing credentials");

        var unknown = new Provider(Local, graphicsOutcomes: [decodeError, ready]);
        var unknownTab = Start(unknown, (_, expected, stage) => stage == Stage.Capture
            ? Evaluate([Login, Replacement], expected, stage)
            : InspectGraphics(unknown, expected, stage));
        await WaitFor(unknownTab, NativeTabState.ReconnectBlocked);
        Check(unknown.Dials == 1 && unknown.Credentials == 1 && unknown.Retired == 1,
            "a decode failure with no uniquely verified Windows login never redials");

        var rejected = new Provider(Local, graphicsOutcomes: [NativeLoginOutcome.SavedCredentialRejected, ready]);
        var rejectedTab = Start(rejected, (_, expected, stage) => InspectGraphics(rejected, expected, stage),
            NativeTabIntent.Manual, allowAuto: false);
        await WaitFor(rejectedTab, NativeTabState.AuthenticationRejected);
        Check(rejected.Dials == 1 && rejected.Credentials == 1 && rejected.GraphicsAdvances == 0,
            "unconfirmed authentication cannot enter the graphics fallback sequence");

        var preAuth = new Provider(Local, graphicsOutcomes: [decodeError, ready], openingFailure: NativePeerOutcome.GraphicsUnavailable);
        var preAuthTab = Start(preAuth, (_, expected, stage) => InspectGraphics(preAuth, expected, stage));
        await WaitFor(preAuthTab, NativeTabState.GraphicsCandidateUnavailable);
        Check(preAuth.Dials == 1 && preAuth.Credentials == 0 && preAuth.GraphicsAdvances == 0,
            "a graphics failure before credentials never opens a fallback connection");

        var revoked = new Provider(Local, permitUnattended: false, graphicsOutcomes: [decodeError, ready]);
        bool current = true;
        var revokedTab = Start(revoked, (_, expected, stage) => InspectGraphics(revoked, expected, stage),
            NativeTabIntent.Manual, allowAuto: false, current: () => current, delay: (_, _) =>
            {
                current = false;
                return Task.CompletedTask;
            });
        await WaitFor(revokedTab, NativeTabState.TargetChanged);
        Check(revoked.Dials == 1 && revoked.Credentials == 1,
            "a manual fallback cannot outlive its original connection operation");

        foreach (bool allowAuto in new[] { false, true })
        {
            var visible = new Provider(Local, original: Login, reconnected: Login, permitUnattended: allowAuto,
                graphicsOutcomes: [ready, ready]);
            var visibleTab = Start(visible, (_, expected, stage) => InspectGraphics(visible, expected, stage, existing: true),
                NativeTabIntent.Manual, allowAuto);
            await WaitFor(visibleTab, NativeTabState.Connected);
            visible.DropOriginal(NativeTabDisconnect.PicturePresentationFailed);
            await WaitFor(visibleTab, allowAuto ? NativeTabState.Stopped : NativeTabState.PictureRecoveryStopped);
            Check(visible.Dials == (allowAuto ? 2 : 1) && visible.Credentials == visible.Dials &&
                visible.GraphicsAdvances == (allowAuto ? 1 : 0),
                $"a failure after the first frame follows the existing recovery authorization (allowed={allowAuto})");
        }
    }

    private static RdpReconnectSession.Review InspectGraphics(Provider provider, Session? expected, Stage stage,
        bool existing = false)
    {
        provider.Trace.Enqueue($"wts:{stage}:{provider.Dials}");
        return Evaluate(stage switch
        {
            Stage.Active or Stage.Capture => [Login],
            Stage.Disconnected => [Detached],
            _ => existing ? [Detached] : []
        }, expected, stage);
    }

    private static void CheckTrace(Provider provider, string description, params string[] expected)
    {
        string[] trace = provider.Trace.ToArray();
        int next = 0;
        foreach (string step in trace)
            if (next < expected.Length && expected[next] == step) next++;
        Check(next == expected.Length, $"{description} ({string.Join(", ", trace)})");
    }

    private static RdpReconnectSession.Review Evaluate(Session?[]? roster, Session? expected, Stage stage) =>
        RdpReconnectSession.Evaluate(roster, Login.OwnerSid, expected?.Id ?? 0, 1, stage, expected);

    private static NativeTabLifecycle Start(Provider provider,
        Func<SoulLinkNativeTarget, Session?, Stage, RdpReconnectSession.Review> inspect, NativeTabIntent intent = NativeTabIntent.Auto,
        bool allowAuto = true, Func<bool>? current = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        var tab = new NativeTabLifecycle(provider, new(), provider.Target, current ?? (() => true), () => allowAuto,
            delay ?? ((_, _) => Task.CompletedTask), inspect);
        Check(tab.TryStart(intent), "start authorized native tab fixture");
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
        Session? original = null, Session? reconnected = null, bool transientFirst = false, bool waitForDrop = false,
        Task? finishDisposal = null, NativePeerOutcome? openingFailure = null, bool permitUnattended = true,
        NativeLoginOutcome[]? graphicsOutcomes = null, int? changedPeerAt = null)
        : IVerifiedNativeTabProvider
    {
        private readonly NativeTabApproval _approval = new(target, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            new string('a', 64), permitUnattended, new(1920, 1080));
        private readonly TaskCompletionSource<NativeTabDisconnect> _originalEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _dials, _credentials, _retired, _connectionDisposals;
        private int _graphicsMode, _graphicsSequences, _graphicsAdvances;

        internal SoulLinkNativeTarget Target => target;
        internal int Dials => Volatile.Read(ref _dials);
        internal int Credentials => Volatile.Read(ref _credentials);
        internal int Retired => Volatile.Read(ref _retired);
        internal int ConnectionDisposals => Volatile.Read(ref _connectionDisposals);
        internal int GraphicsSequences => Volatile.Read(ref _graphicsSequences);
        internal int GraphicsAdvances => Volatile.Read(ref _graphicsAdvances);
        internal ConcurrentQueue<string> Trace { get; } = new();
        internal void DropOriginal(NativeTabDisconnect reason = NativeTabDisconnect.TransportLost) => _originalEnd.SetResult(reason);

        public NativeTabApproval? ReadApproval(SoulLinkNativeTarget exact) => exact == target ? _approval : null;
        public bool HasGraphicsPolicy => graphicsOutcomes != null;
        public void BeginGraphicsSequence()
        {
            _graphicsMode = 0;
            Interlocked.Increment(ref _graphicsSequences);
        }
        public bool TryNextGraphics()
        {
            Interlocked.Increment(ref _graphicsAdvances);
            if (graphicsOutcomes == null || _graphicsMode + 1 >= graphicsOutcomes.Length) return false;
            _graphicsMode++;
            return true;
        }
        public Task<NativePeerOpen> VerifyPeerAsync(NativeTabApproval exact, CancellationToken ct)
        {
            int number = Interlocked.Increment(ref _dials);
            Trace.Enqueue($"verify:{number}:{_graphicsMode}");
            if (openingFailure is { } failure) return Task.FromResult(new NativePeerOpen(failure));
            string fingerprint = number == changedPeerAt ? new('b', 64) : exact.PeerSha256;
            return Task.FromResult(transientFirst && number == 1 ? new NativePeerOpen(NativePeerOutcome.TransientBeforeCredential) :
                new NativePeerOpen(NativePeerOutcome.Verified, new Stream(this, new(exact, Guid.NewGuid(), fingerprint), number)));
        }

        public Task<INativeRdpCredentialTicket?> LeaseSavedAfterVerificationAsync(IVerifiedNativeRdpStream stream,
            NativePeerProof exact, Func<bool> current, CancellationToken ct)
        {
            Trace.Enqueue($"lease:{Dials}:{_graphicsMode}");
            return Task.FromResult<INativeRdpCredentialTicket?>(current() && stream.Proof == exact ? new Ticket(exact) : null);
        }

        private NativeSavedLogin LoginWith(NativePeerProof proof, int dial)
        {
            Interlocked.Increment(ref _credentials);
            Trace.Enqueue($"authenticate:{dial}:{_graphicsMode}");
            var outcome = graphicsOutcomes?[_graphicsMode] ?? (dial == 1 ? first : NativeLoginOutcome.Authenticated);
            if (outcome != NativeLoginOutcome.Authenticated) return new(outcome);
            var disconnected = dial == 1 && (original != null || waitForDrop)
                ? _originalEnd.Task : Task.FromResult(NativeTabDisconnect.Ended);
            return new(NativeLoginOutcome.Authenticated,
                new Connection(this, proof, disconnected, dial == 1 ? original : reconnected, finishDisposal));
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

        private sealed class Connection(Provider provider, NativePeerProof proof, Task<NativeTabDisconnect> disconnected,
            Session? session, Task? finishDisposal)
            : INativeRdpConnection
        {
            public NativePeerProof Binding => proof;
            public DevRdpRasterSize? NegotiatedSize => proof.Approval.Requested;
            public Task<NativeTabDisconnect> Disconnected => disconnected;
            public Session? WindowsReconnectLogin => session;
            public async ValueTask DisposeAsync()
            {
                if (finishDisposal != null) await finishDisposal;
                Interlocked.Increment(ref provider._connectionDisposals);
            }
        }
    }
}
