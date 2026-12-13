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
        foreach (var intent in new[] { NativeTabIntent.Auto, NativeTabIntent.Manual, NativeTabIntent.Reconnect })
        {
            var resume = new Provider(Local, original: Login);
            var restored = Start(resume, (_, expected, stage) =>
                Evaluate(stage == Stage.Active ? [Login] : [Detached], expected, stage), intent, singleSession: true);
            await WaitFor(restored, NativeTabState.Connected);
            resume.DropOriginal();
            await WaitFor(restored, NativeTabState.ReconnectBlocked);
            Check(resume.Dials == 1 && resume.Credentials == 1 && resume.InputConfirmations == 1 &&
                resume.ExpectedLogin == Detached, $"{intent} restores the pinned detached login once");
        }
        foreach (var after in new[] { Login, Detached with { LogonTime = 999999 }, Replacement })
        {
            var resumeRace = new Provider(Local);
            var tab = Start(resumeRace, (_, expected, stage) =>
                Evaluate([resumeRace.Dials == 0 ? Detached : after], expected, stage), singleSession: true);
            await WaitFor(tab, NativeTabState.ReconnectBlocked);
            Check(resumeRace.Credentials == 0, "state and identity checked again before credential use");
        }
        foreach (var roster in new[] { new[] { Login }, new[] { Detached, Replacement } })
        {
            var occupied = new Provider(Local);
            await WaitFor(Start(occupied, (_, expected, stage) => Evaluate(roster, expected, stage),
                singleSession: true), NativeTabState.ReconnectBlocked);
            Check(occupied.Dials == 0, "never displace an active or ambiguous session");
        }
        var manualOnly = new Provider(Local, permitUnattended: false);
        await WaitFor(Start(manualOnly, (_, expected, stage) => Evaluate([Detached], expected, stage),
            NativeTabIntent.Manual, singleSession: true), NativeTabState.ReconnectBlocked);
        Check(manualOnly.Dials == 0, "single session policy alone is not an unattended grant");
        foreach (var intent in new[] { NativeTabIntent.Manual, NativeTabIntent.Auto, NativeTabIntent.Reconnect, NativeTabIntent.PasswordLogin })
        {
            var existing = new Provider(Local with { Host = "127.0.0.2" });
            var guarded = Start(existing, (_, expected, stage) => Evaluate([Detached, Replacement], expected, stage), intent,
                passwordLogin: intent == NativeTabIntent.PasswordLogin ? Detached : null);
            var result = await WaitFor(guarded, NativeTabState.ReconnectBlocked);
            Check(existing.Dials == 0 && existing.Credentials == 0 && result.ReconnectRefusal?.Contains("多个") == true,
                $"{intent} refuses ambiguous local sessions before opening the worker");
        }
        foreach (var intent in new[] { NativeTabIntent.Manual, NativeTabIntent.Auto, NativeTabIntent.Reconnect })
        foreach (var existing in new[] { Login, Detached })
        {
            var provider = new Provider(Local);
            var tab = Start(provider, (_, expected, stage) => Evaluate([existing], expected, stage), intent);
            var blocked = await WaitFor(tab, NativeTabState.ReconnectBlocked);
            Check(provider.Dials == 0 && provider.Credentials == 0 && blocked.ExistingLogin == existing,
                $"{intent} cannot submit Windows credentials for an existing {existing.State} login");
        }
        var noLogin = new Provider(Local);
        var noLoginTab = Start(noLogin, (_, expected, stage) => Evaluate([], expected, stage), NativeTabIntent.Reconnect);
        var noLoginResult = await WaitFor(noLoginTab, NativeTabState.ReconnectBlocked);
        Check(noLogin.Dials == 0 && noLogin.Credentials == 0 && noLoginResult.ReconnectRefusal == RdpReconnectSession.NoExistingLogin,
            "reconnect-only cannot silently become a cold login after the old session disappears");
        var expired = new Provider(Local);
        expired.ApprovalAvailable = false;
        var expiredTab = Start(expired, (_, expected, stage) => Evaluate([Detached], expected, stage), NativeTabIntent.Reconnect);
        var expiredResult = await WaitFor(expiredTab, NativeTabState.ReconnectBlocked);
        Check(expired.Dials == 0 && expired.Credentials == 0 && expiredResult.ExistingLogin == Detached &&
            !expiredTab.TryStart((NativeTabIntent)int.MaxValue), "read-only reconnect works after its old dial grant expires and refuses unknown intents");

        var optedIn = new Provider(Local, original: Login);
        var optedInTab = Start(optedIn, (_, expected, stage) =>
            Evaluate(stage == Stage.Active ? [Login] : [Detached], expected, stage), NativeTabIntent.PasswordLogin, passwordLogin: Detached);
        await WaitFor(optedInTab, NativeTabState.Connected);
        optedIn.DropOriginal();
        await WaitFor(optedInTab, NativeTabState.ReconnectBlocked);
        Check(optedIn.Dials == 1 && optedIn.Credentials == 1 && optedIn.ExpectedLogin == Detached && optedIn.InputConfirmations == 1,
            "confirmed ordinary login verifies the original desktop before enabling input and does not retry");

        var detaching = Login with { State = "Conn", Station = "", Protocol = 0 };
        foreach (var intent in new[] { NativeTabIntent.Manual, NativeTabIntent.Auto, NativeTabIntent.Reconnect })
        {
            var settling = new Provider(Local);
            int before = 0;
            var waiting = Start(settling, (_, expected, stage) =>
            {
                int sample = ++before;
                // Two 125 ms intervals cover the observed ~184 ms disconnect race.
                if (sample == 1) return Evaluate([detaching], expected, stage);
                if (sample == 2) return default;
                return Evaluate([Detached], expected, stage);
            }, intent);
            var result = await WaitFor(waiting, NativeTabState.ReconnectBlocked);
            Check(before == 3 && settling.Dials == 0 && settling.Credentials == 0 && result.ExistingLogin == Detached,
                $"{intent} identifies the original login through a disconnect transition without redialing");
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

        var transientReplaced = new Provider(Local, transientFirst: true);
        var transientReplacedTab = Start(transientReplaced, (_, expected, stage) =>
            Evaluate(transientReplaced.Dials == 0 ? [] : [Replacement], expected, stage), NativeTabIntent.Manual);
        await WaitFor(transientReplacedTab, NativeTabState.ReconnectBlocked);
        Check(transientReplaced.Dials == 1 && transientReplaced.Credentials == 0,
            "a login that appears after a transient cold peer failure blocks another dial");

        var reconnect = new Provider(Local, original: Login);
        var reconnectTab = Start(reconnect, (_, expected, stage) => Evaluate([], expected, stage));
        await WaitFor(reconnectTab, NativeTabState.Connected);
        reconnect.DropOriginal();
        var lostResult = await WaitFor(reconnectTab, NativeTabState.ReconnectBlocked);
        Check(reconnect.Dials == 1 && reconnect.Credentials == 1 && lostResult.ExistingLogin == Login,
            "transport loss preserves the confirmed login without starting another password exchange");

        var unverified = new Provider(Local, waitForDrop: true);
        var unverifiedTab = Start(unverified, (_, expected, stage) => Evaluate([], expected, stage));
        await WaitFor(unverifiedTab, NativeTabState.Connected);
        unverified.DropOriginal();
        var unverifiedResult = await WaitFor(unverifiedTab, NativeTabState.ReconnectBlocked);
        Check(unverified.Dials == 1 && unverified.Credentials == 1 && unverifiedResult.ExistingLogin == null,
            "no ordinary login action is offered after an unidentified desktop disconnects");

        var raced = new Provider(Local);
        var racedTab = Start(raced, (_, expected, stage) =>
            Evaluate(raced.Dials == 0 ? [Detached] : [Detached, Replacement], expected, stage),
            NativeTabIntent.PasswordLogin, passwordLogin: Detached);
        await WaitFor(racedTab, NativeTabState.ReconnectBlocked);
        Check(raced.Dials == 1 && raced.Credentials == 0, "a duplicate created during peer verification withholds even opted-in credentials");

        var changedPeer = new Provider(Local, changedPeerAt: 1);
        var changedPeerTab = Start(changedPeer, (_, expected, stage) => Evaluate([Detached], expected, stage),
            NativeTabIntent.PasswordLogin, passwordLogin: Detached);
        await WaitFor(changedPeerTab, NativeTabState.PeerRejected);
        Check(changedPeer.Dials == 1 && changedPeer.Credentials == 0,
            "explicit ordinary login cannot bypass the enrolled certificate and same transport proof");

        var replaced = new Provider(Local, original: Replacement);
        var replacedTab = Start(replaced, (_, expected, stage) => Evaluate(stage == Stage.Active ? [Login] : [Detached], expected, stage),
            NativeTabIntent.PasswordLogin, passwordLogin: Detached);
        await WaitFor(replacedTab, NativeTabState.ReconnectBlocked);
        Check(replaced.Dials == 1 && replaced.Credentials == 1 && replaced.ConnectionDisposals == 1 && !replacedTab.ReadPictureStatus().Ready,
            "a different login proven by the new transport is closed without reporting recovery or redialing");

        foreach (var actual in new Session?[] { null, Login with { LogonTime = Login.LogonTime + 1 } })
        {
            var proof = new Provider(Local, original: actual, waitForDrop: true);
            var proofTab = Start(proof, (_, expected, stage) => Evaluate(stage == Stage.Active ? [Login] : [Detached], expected, stage),
                NativeTabIntent.PasswordLogin, passwordLogin: Detached);
            await WaitFor(proofTab, NativeTabState.ReconnectBlocked);
            Check(proof.Dials == 1 && proof.Credentials == 1 && proof.InputConfirmations == 0 &&
                !proofTab.ReadPictureStatus().Ready && proof.ConnectionDisposals == 1,
                actual == null ? "a WTS match without proof from the actual stream stays hidden"
                    : "a session ID reused at another logon time never enables display or input");
        }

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
        {
            bool background = intent == NativeTabIntent.Auto;
            var provider = new Provider(Local, reconnected: Login, permitUnattended: background,
                graphicsOutcomes: [decodeError, ready]);
            var tab = Start(provider, (_, expected, stage) => Evaluate(stage switch
            {
                Stage.Capture or Stage.Active => [Login],
                _ => provider.Credentials == 0 ? [] : [Detached]
            }, expected, stage), intent, allowAuto: background);
            var failed = await WaitFor(tab, NativeTabState.PictureRecoveryStopped);
            Check(provider.Dials == 1 && provider.Credentials == 1 && provider.GraphicsAdvances == 0 &&
                failed.ExistingLogin == Login, $"{intent} records a failed renderer but never sends a second password automatically");

            await tab.RetireAsync();
            var previous = provider.ReadApproval(Local)!;
            provider.RenewApproval();
            var confirmation = provider.ReadApproval(Local)!;
            Check(previous.Enrollment != confirmation.Enrollment && !confirmation.PermitUnattended &&
                previous.SameConnectionBinding(confirmation), "explicit confirmation uses a new single-use grant for the same target");
            Check(tab.TryStart(NativeTabIntent.PasswordLogin, failed.ExistingLogin), "start confirmed renderer continuation");
            await WaitFor(tab, NativeTabState.Connected);
            Check(provider.Dials == 2 && provider.Credentials == 2 && provider.GraphicsSequences == 1 &&
                provider.GraphicsAdvances == 1 && provider.InputConfirmations == 1 && provider.Trace.Contains("authenticate:2:1"),
                $"{intent} uses the next renderer exactly once and enables input after proof from the original login");
            provider.DropOriginal(NativeTabDisconnect.PicturePresentationFailed);
            await WaitFor(tab, NativeTabState.PictureRecoveryStopped);
            Check(provider.Dials == 2 && provider.Credentials == 2, "a fault after confirmed presentation cannot trigger another login");
        }

        foreach (bool changeBinding in new[] { false, true })
        {
            var provider = new Provider(Local, permitUnattended: false, graphicsOutcomes: [decodeError, ready]);
            var tab = Start(provider, (_, expected, stage) => Evaluate(stage switch
            {
                Stage.Capture => [Login],
                _ => provider.Credentials == 0 ? [] : [Detached]
            }, expected, stage), NativeTabIntent.Manual, allowAuto: false);
            var failed = await WaitFor(tab, NativeTabState.PictureRecoveryStopped);
            await tab.RetireAsync();
            provider.RenewApproval(changeBinding);
            provider.AllowContinuation = changeBinding;
            Check(tab.TryStart(NativeTabIntent.PasswordLogin, failed.ExistingLogin), "attempt to continue the selected renderer");
            await WaitFor(tab, NativeTabState.ReconnectBlocked);
            Check(provider.Dials == 1 && provider.Credentials == 1 && provider.GraphicsAdvances == 0,
                changeBinding ? "changed approval binding prevents a held renderer continuation"
                    : "the provider may refuse a continuation when the renderer preference or module changes");
        }

        var exhausted = new Provider(Local, permitUnattended: false, graphicsOutcomes: [decodeError]);
        var exhaustedTab = Start(exhausted, (_, expected, stage) => Evaluate(stage == Stage.Capture
            ? [Login] : exhausted.Credentials == 0 ? [] : [Detached], expected, stage), NativeTabIntent.Manual, allowAuto: false);
        var exhaustedStatus = await WaitFor(exhaustedTab, NativeTabState.PictureRecoveryStopped);
        await exhaustedTab.RetireAsync();
        exhausted.RenewApproval();
        Check(exhaustedTab.TryStart(NativeTabIntent.PasswordLogin, exhaustedStatus.ExistingLogin), "request the exhausted graphics sequence");
        await WaitFor(exhaustedTab, NativeTabState.ReconnectBlocked);
        Check(exhausted.Dials == 1 && exhausted.Credentials == 1 && exhausted.GraphicsSequences == 1,
            "exhausted graphics fallbacks do not restart the failed rendering mode");

        var unknown = new Provider(Local, graphicsOutcomes: [decodeError, ready]);
        var unknownTab = Start(unknown, (_, expected, stage) => Evaluate(stage == Stage.Capture
            ? [Login, Replacement] : [], expected, stage));
        await WaitFor(unknownTab, NativeTabState.ReconnectBlocked);
        Check(unknown.Dials == 1 && unknown.Credentials == 1 && unknown.Retired == 1 && unknown.GraphicsAdvances == 0,
            "a decode failure with no uniquely verified Windows login cannot advance graphics");

        var rejected = new Provider(Local, graphicsOutcomes: [NativeLoginOutcome.SavedCredentialRejected, ready]);
        var rejectedTab = Start(rejected, (_, expected, stage) => Evaluate([], expected, stage),
            NativeTabIntent.Manual, allowAuto: false);
        await WaitFor(rejectedTab, NativeTabState.AuthenticationRejected);
        Check(rejected.Dials == 1 && rejected.Credentials == 1 && rejected.GraphicsAdvances == 0,
            "failed authentication cannot enter the graphics fallback sequence");

        var preAuth = new Provider(Local, graphicsOutcomes: [ready, ready],
            openingFailure: NativePeerOutcome.GraphicsUnavailable, openingFailureAt: 1);
        var preAuthTab = Start(preAuth, (_, expected, stage) => Evaluate([], expected, stage),
            NativeTabIntent.Manual, allowAuto: false);
        await WaitFor(preAuthTab, NativeTabState.Stopped);
        Check(preAuth.Dials == 2 && preAuth.Credentials == 1 && preAuth.GraphicsAdvances == 1 &&
            preAuth.Trace.Contains("authenticate:2:1") && !preAuth.Trace.Contains("lease:1:0"),
            "a graphics failure before credentials may select a fallback inside the same operation");

        var revoked = new Provider(Local, graphicsOutcomes: [ready, ready],
            openingFailure: NativePeerOutcome.GraphicsUnavailable, openingFailureAt: 1);
        bool current = true;
        var revokedTab = Start(revoked, (_, expected, stage) => Evaluate([], expected, stage),
            NativeTabIntent.Manual, allowAuto: false, current: () => current, delay: (_, _) =>
            {
                current = false;
                return Task.CompletedTask;
            });
        await WaitFor(revokedTab, NativeTabState.TargetChanged);
        Check(revoked.Dials == 1 && revoked.Credentials == 0,
            "changing the configuration during a pre-authentication fallback prevents the next dial");

        var live = new Provider(Local, original: Login);
        var liveTab = Start(live, (_, expected, stage) => Evaluate([], expected, stage));
        var connected = await WaitFor(liveTab, NativeTabState.Connected);
        Check(liveTab.RequestWakeRecovery(connected.Generation, connected.Attempt), "request recovery on a continuously connected stream");
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            while (liveTab.WakeRecoveryPending(connected.Generation, connected.Attempt))
                await Task.Delay(10, deadline.Token);
        }
        Check(liveTab.ReadPictureStatus().Ready && live.Dials == 1 && live.Credentials == 1 && live.ConnectionDisposals == 0,
            "missing new pictures do not tear down a live local transport");
        live.DropOriginal();
        await WaitFor(liveTab, NativeTabState.ReconnectBlocked);
    }

    private static RdpReconnectSession.Review Evaluate(Session?[]? roster, Session? expected, Stage stage) =>
        RdpReconnectSession.Evaluate(roster, Login.OwnerSid, expected?.Id ?? 0, 1, stage, expected);

    private static NativeTabLifecycle Start(Provider provider,
        Func<SoulLinkNativeTarget, Session?, Stage, RdpReconnectSession.Review> inspect, NativeTabIntent intent = NativeTabIntent.Auto,
        bool allowAuto = true, Func<bool>? current = null, Func<TimeSpan, CancellationToken, Task>? delay = null,
        Session? passwordLogin = null, bool singleSession = false)
    {
        var tab = new NativeTabLifecycle(provider, new(), provider.Target, current ?? (() => true), () => allowAuto,
            delay ?? ((_, _) => Task.CompletedTask), inspect, () => singleSession);
        Check(tab.TryStart(intent, passwordLogin), "start authorized native tab fixture");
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
        NativeLoginOutcome[]? graphicsOutcomes = null, int? changedPeerAt = null, int? openingFailureAt = null)
        : IVerifiedNativeTabProvider
    {
        private NativeTabApproval _approval = new(target, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            new string('a', 64), permitUnattended, new(1920, 1080));
        private readonly TaskCompletionSource<NativeTabDisconnect> _originalEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _dials, _credentials, _retired, _connectionDisposals, _inputConfirmations;
        private int _graphicsMode, _graphicsSequences, _graphicsAdvances;
        private NativeTabApproval? _sequenceApproval;

        internal SoulLinkNativeTarget Target => target;
        internal int Dials => Volatile.Read(ref _dials);
        internal int Credentials => Volatile.Read(ref _credentials);
        internal int Retired => Volatile.Read(ref _retired);
        internal int ConnectionDisposals => Volatile.Read(ref _connectionDisposals);
        internal int GraphicsSequences => Volatile.Read(ref _graphicsSequences);
        internal int GraphicsAdvances => Volatile.Read(ref _graphicsAdvances);
        internal int InputConfirmations => Volatile.Read(ref _inputConfirmations);
        internal bool ApprovalAvailable { get; set; } = true;
        internal bool AllowContinuation { get; set; } = true;
        internal Session? ExpectedLogin { get; private set; }
        internal ConcurrentQueue<string> Trace { get; } = new();
        internal void DropOriginal(NativeTabDisconnect reason = NativeTabDisconnect.TransportLost) => _originalEnd.SetResult(reason);

        internal void RenewApproval(bool changedBinding = false) => _approval = _approval with
        {
            Enrollment = Guid.NewGuid(), PermitUnattended = false,
            CredentialRevision = changedBinding ? Guid.NewGuid() : _approval.CredentialRevision
        };

        public NativeTabApproval? ReadApproval(SoulLinkNativeTarget exact) => ApprovalAvailable && exact == target ? _approval : null;
        public bool HasGraphicsPolicy => graphicsOutcomes != null;
        public void BeginGraphicsSequence()
        {
            _graphicsMode = 0;
            _sequenceApproval = null;
            Interlocked.Increment(ref _graphicsSequences);
        }
        public bool TryNextGraphics()
        {
            Interlocked.Increment(ref _graphicsAdvances);
            if (graphicsOutcomes == null || _graphicsMode + 1 >= graphicsOutcomes.Length) return false;
            _graphicsMode++;
            return true;
        }
        public bool TryContinueGraphics(NativeTabApproval approval) => AllowContinuation &&
            _sequenceApproval is { } previous && previous.Enrollment != approval.Enrollment &&
            !approval.PermitUnattended && previous.SameConnectionBinding(approval) && TryNextGraphics();

        public Task<NativePeerOpen> VerifyPeerAsync(NativeTabApproval exact, CancellationToken ct) => VerifyPeerAsync(exact, null, ct);

        public Task<NativePeerOpen> VerifyPeerAsync(NativeTabApproval exact, Session? expectedLogin, CancellationToken ct)
        {
            ExpectedLogin = expectedLogin;
            _sequenceApproval ??= exact;
            int number = Interlocked.Increment(ref _dials);
            Trace.Enqueue($"verify:{number}:{_graphicsMode}");
            if (openingFailure is { } failure && (openingFailureAt == null || openingFailureAt == number))
                return Task.FromResult(new NativePeerOpen(failure));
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
            var disconnected = (dial == 1 && (original != null || waitForDrop)) || (dial > 1 && reconnected != null)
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
            public void ConfirmSameStreamInput() => Interlocked.Increment(ref provider._inputConfirmations);
            public async ValueTask DisposeAsync()
            {
                if (finishDisposal != null) await finishDisposal;
                Interlocked.Increment(ref provider._connectionDisposals);
            }
        }
    }
}
