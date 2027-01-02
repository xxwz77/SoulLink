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
        await CheckDetachedWithoutPolicyAsync();
        await CheckInitialLoginRetryAsync();
        await CheckAutomationAsync();
        await CheckManagedRecoveryAsync();
        await CheckGraphicsFallbackAsync();
        await CheckLiveGraphicsFallbackAsync();
        await CheckQueuedCurrentAsync();
        await CheckManualReconnectAsync();
        await CheckTransportRecoveryAsync(NativeTabDisconnect.TransportLost);
        await CheckUnsupportedRecoveryAsync();
        var cold = new Provider(Local, original: Login, permitUnattended: false);
        var coldTab = Start(cold, (_, expected, stage) => Evaluate([], expected, stage),
            NativeTabIntent.Manual, allowAuto: false);
        await WaitFor(coldTab, NativeTabState.Connected);
        Check(cold.ExpectedLogin == null && cold.Credentials == 1 && cold.DialAuthorizations.SequenceEqual([false]) && cold.StartupReads == 0,
            "manual open after Windows logoff creates a session with startup disabled");
        await coldTab.RetireAsync();
        foreach (var intent in new[] { NativeTabIntent.Auto, NativeTabIntent.Manual, NativeTabIntent.Reconnect })
        {
            var resume = new Provider(Local, original: Login, permitUnattended: intent == NativeTabIntent.Auto);
            var restored = Start(resume, (_, expected, stage) =>
                Evaluate(stage is Stage.Active or Stage.Disconnected ? [Login] : [Detached], expected, stage), intent, singleSession: true);
            await WaitFor(restored, NativeTabState.Connected);
            resume.DropOriginal();
            await WaitFor(restored, NativeTabState.ReconnectBlocked);
            Check(resume.Dials == 1 && resume.Credentials == 1 && resume.InputConfirmations == 1 &&
                resume.ExpectedLogin == Detached, $"{intent} restores once and never takes over a login that remains active after a drop");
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
        foreach (var intent in new[] { NativeTabIntent.Manual, NativeTabIntent.Reconnect })
        {
            var manualOnly = new Provider(Local, original: Login, permitUnattended: false);
            var tab = Start(manualOnly, (_, expected, stage) =>
                Evaluate(stage == Stage.Active ? [Login] : [Detached], expected, stage),
                intent, allowAuto: false, singleSession: true);
            await WaitFor(tab, NativeTabState.Connected);
            manualOnly.DropOriginal();
            await WaitFor(tab, NativeTabState.ReconnectBlocked);
            Check(manualOnly.Dials == 1 && manualOnly.Credentials == 1 && manualOnly.InputConfirmations == 1 &&
                manualOnly.ExpectedLogin == Detached && manualOnly.DialAuthorizations.SequenceEqual([false]) && manualOnly.GrantReads == 0,
                $"{intent} restores only the original desktop once with startup disabled");

            var mismatch = new Provider(Local, permitUnattended: false, changedPeerAt: 1);
            await WaitFor(Start(mismatch, (_, expected, stage) => Evaluate([Detached], expected, stage),
                intent, allowAuto: false, singleSession: true), NativeTabState.PeerRejected);
            Check(mismatch.Dials == 1 && mismatch.Credentials == 0, $"{intent} still verifies the peer before credentials");
        }
        foreach (var intent in new[] { NativeTabIntent.Auto, NativeTabIntent.ScopedLogin })
        {
            var unattended = new Provider(Local, permitUnattended: false);
            await WaitFor(Start(unattended, (_, expected, stage) => Evaluate([Detached], expected, stage),
                intent, singleSession: true), intent == NativeTabIntent.Auto
                    ? NativeTabState.NeedsTargetApproval : NativeTabState.ReconnectBlocked);
            Check(unattended.Dials == 0 && unattended.Credentials == 0, $"{intent} cannot reuse a manual permit to resume");
        }
        var explicitOpen = new Provider(Local, original: Login, reconnected: Login, permitUnattended: false, savedBackground: true);
        var manualTab = Start(explicitOpen, (_, expected, stage) =>
            Evaluate(stage == Stage.Active ? [Login] : [Detached], expected, stage), NativeTabIntent.Manual, singleSession: true);
        await WaitFor(manualTab, NativeTabState.Connected);
        Check(explicitOpen.Dials == 1 && explicitOpen.InputConfirmations == 1 && explicitOpen.ExpectedLogin == Detached &&
            explicitOpen.StartupReads == 0, "manual open ignores a separately saved startup grant");
        explicitOpen.DropOriginal();
        await WaitFor(manualTab, NativeTabState.Connected, 2);
        Check(explicitOpen.Dials == 2 && explicitOpen.Credentials == 2 && explicitOpen.InputConfirmations == 2 &&
            explicitOpen.DialAuthorizations.SequenceEqual([false, true]),
            "a live manual tab recovers its original login using the independent background grant");
        await manualTab.RetireAsync();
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
        {
            var provider = new Provider(Local, permitUnattended: intent == NativeTabIntent.Auto);
            var tab = Start(provider, (_, expected, stage) => Evaluate([Login], expected, stage), intent);
            var blocked = await WaitFor(tab, NativeTabState.ReconnectBlocked);
            Check(blocked.CanOfferPasswordLogin == (intent == NativeTabIntent.Manual),
                $"{intent} only an initial explicit manual open can offer a password fallback");
            Check(provider.Dials == 0 && provider.Credentials == 0 && blocked.ExistingLogin == Login,
                $"{intent} cannot submit Windows credentials for an active login");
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
            Evaluate(stage == Stage.Active ? [Login] : [Detached], expected, stage), NativeTabIntent.PasswordLogin,
            passwordLogin: Detached, singleSession: true);
        await WaitFor(optedInTab, NativeTabState.Connected);
        optedIn.DropOriginal();
        await WaitFor(optedInTab, NativeTabState.ReconnectBlocked);
        Check(optedIn.Dials == 1 && optedIn.Credentials == 1 && optedIn.ExpectedLogin == Detached && optedIn.InputConfirmations == 1,
            "confirmed ordinary login verifies the original desktop before enabling input and does not retry");

        var detaching = Login with { State = "Conn", Station = "", Protocol = 0 };
        foreach (var intent in new[] { NativeTabIntent.Manual, NativeTabIntent.Auto, NativeTabIntent.Reconnect })
        {
            var settling = new Provider(Local, original: Login, permitUnattended: intent == NativeTabIntent.Auto);
            int before = 0;
            var waiting = Start(settling, (_, expected, stage) =>
            {
                int sample = ++before;
                // Two 125 ms intervals cover the observed ~184 ms disconnect race.
                if (sample == 1) return Evaluate([detaching], expected, stage);
                if (sample == 2) return default;
                return Evaluate(stage == Stage.Active ? [Login] : [Detached], expected, stage);
            }, intent);
            await WaitFor(waiting, NativeTabState.Connected);
            Check(before == 6 && settling.Dials == 1 && settling.Credentials == 1 && settling.ExpectedLogin == Detached,
                $"{intent} waits through a disconnect transition and resumes only the original login");
            await waiting.RetireAsync();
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
            Check(unavailable.Dials == 1 && unavailable.Credentials == 1 && unavailableReads == 4,
                $"manual first connection can follow an unavailable roster at check {missingRead} once all three checks confirm there is no login");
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
                Check(preTls.Dials == 1 && preTls.Credentials == 0 && (intent != NativeTabIntent.Manual || preTls.StartupReads == 0) &&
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
            Evaluate(transientReplaced.Dials == 0 ? [] : [Replacement], expected, stage), NativeTabIntent.Auto);
        await WaitFor(transientReplacedTab, NativeTabState.ReconnectBlocked);
        Check(transientReplaced.Dials == 1 && transientReplaced.Credentials == 0,
            "a login that appears after a transient cold peer failure blocks another dial");

        var reconnect = new Provider(Local, original: Login);
        var reconnectTab = Start(reconnect, (_, expected, stage) => Evaluate([], expected, stage));
        await WaitFor(reconnectTab, NativeTabState.Connected);
        reconnect.DropOriginal();
        var lostResult = await WaitFor(reconnectTab, NativeTabState.ReconnectBlocked);
        Check(reconnect.Dials == 1 && reconnect.Credentials == 1 && lostResult.ExistingLogin == Login &&
            lostResult.ReconnectRefusal?.Contains("未确认") == true,
            "a missing original desktop cannot turn a managed recovery into a cold login");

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

    private static async Task CheckManualReconnectAsync()
    {
        foreach (bool staleActive in new[] { false, true })
        {
            var provider = new Provider(Local, original: Login, permitUnattended: false);
            int before = 0, after = 0, detaching = 0, active = 0;
            var tab = Start(provider, (_, expected, stage) =>
            {
                if (stage == Stage.Disconnected && expected == Login)
                    return Evaluate([++detaching == 1 ? Login : Detached], expected, stage);
                if (stage == Stage.Active && expected == Detached)
                {
                    ++active;
                    return Evaluate([Login], expected, stage);
                }
                if (provider.Dials == 0)
                {
                    ++before;
                    return Evaluate([staleActive ? Login : Detached], expected, stage);
                }
                ++after;
                return Evaluate([Detached], expected, stage);
            }, NativeTabIntent.Reconnect, allowAuto: false, singleSession: true);
            await WaitFor(tab, NativeTabState.Connected);
            Check(before == 1 && detaching == (staleActive ? 2 : 0) && after == 2 && active == 1 &&
                provider.Dials == 1 && provider.Credentials == 1 && provider.InputConfirmations == 1 &&
                provider.StartupReads == 0 && provider.ExpectedLogin == Detached,
                $"manual reconnect checks Windows before and after the peer, at credential handoff and after login (stale Active={staleActive})");
            await tab.RetireAsync();
        }

        foreach (bool beforePeer in new[] { true, false })
        {
            var provider = new Provider(Local, permitUnattended: false);
            var tab = Start(provider, (_, expected, stage) => Evaluate(
                stage == Stage.Disconnected || provider.Dials > 0 ? [Detached with { LogonTime = Login.LogonTime + 1 }] :
                beforePeer ? [Login] : [Detached], expected, stage), NativeTabIntent.Reconnect, singleSession: true);
            await WaitFor(tab, NativeTabState.ReconnectBlocked);
            Check(provider.Dials == (beforePeer ? 0 : 1) && provider.Credentials == 0,
                $"manual reconnect pins identity across {(beforePeer ? "WTS detachment" : "peer verification")}");
        }

        foreach (bool revoke in new[] { false, true })
        {
            var provider = new Provider(Local, permitUnattended: false);
            var tab = Start(provider, (_, expected, stage) =>
            {
                if (stage == Stage.Disconnected && revoke) provider.RenewApproval();
                return Evaluate([Login], expected, stage);
            }, NativeTabIntent.Reconnect, singleSession: true);
            await WaitFor(tab, revoke ? NativeTabState.TargetChanged : NativeTabState.ReconnectBlocked);
            Check(provider.Dials == 0 && provider.Credentials == 0,
                revoke ? "manual reconnect rejects a replacement grant during WTS detachment"
                    : "manual reconnect never takes over an active desktop after the grace period");
        }
    }

    private static async Task CheckDetachedWithoutPolicyAsync()
    {
        foreach (var intent in new[] { NativeTabIntent.Auto, NativeTabIntent.Manual, NativeTabIntent.Reconnect })
        foreach (var detached in new[] { Detached, Login with { State = "Disc" } })
        {
            var provider = new Provider(Local, original: Login, permitUnattended: intent == NativeTabIntent.Auto);
            var tab = Start(provider, (_, expected, stage) =>
                Evaluate(stage == Stage.Active ? [Login] : [detached], expected, stage), intent,
                allowAuto: intent == NativeTabIntent.Auto);
            await WaitFor(tab, NativeTabState.Connected);
            Check(provider.Dials == 1 && provider.Credentials == 1 && provider.InputConfirmations == 1 &&
                provider.ExpectedLogin == detached && provider.DialAuthorizations.SequenceEqual([intent == NativeTabIntent.Auto]),
                $"{intent} restores one verified disconnected login without a registry guarantee (protocol {detached.Protocol})");
            await tab.RetireAsync();
        }

        foreach (var (name, roster) in new (string, Session?[]?)[]
        {
            ("active", [Login]), ("recycled", [Detached with { LogonTime = Login.LogonTime + 1 }]),
            ("different owner", [Detached with { OwnerSid = Login.OwnerSid + "-other" }]),
            ("ambiguous", [Detached, Replacement]), ("unknown", null), ("missing", []),
            ("console", [Detached with { Station = "Console" }])
        })
        {
            var provider = new Provider(Local);
            var tab = Start(provider, (_, expected, stage) =>
                Evaluate(provider.Trace.Contains("lease:1:0") ? roster : [Detached], expected, stage));
            await WaitFor(tab, NativeTabState.ReconnectBlocked);
            Check(provider.Dials == 1 && provider.Credentials == 0 && provider.InputConfirmations == 0,
                $"unattended restore stops when the login becomes {name} during credential acquisition");
        }

        var cold = new Provider(Local);
        var coldTab = Start(cold, (_, expected, stage) =>
            Evaluate(cold.Trace.Contains("lease:1:0") ? [Login] : [], expected, stage));
        await WaitFor(coldTab, NativeTabState.ReconnectBlocked);
        Check(cold.Dials == 1 && cold.Credentials == 0, "a login appearing during a cold credential lease prevents a second login");

        var replaced = new Provider(Local, original: Replacement);
        var rejected = Start(replaced, (_, expected, stage) =>
            Evaluate(stage == Stage.Active ? [Login] : [Detached], expected, stage));
        await WaitFor(rejected, NativeTabState.ReconnectBlocked);
        Check(replaced.Dials == 1 && replaced.Credentials == 1 && replaced.InputConfirmations == 0,
            "a different desktop reported by the authenticated stream is never enabled or retried");
    }

    private static async Task CheckManagedRecoveryAsync()
    {
        const NativeLoginOutcome ready = NativeLoginOutcome.Authenticated;
        foreach (var intent in new[] { NativeTabIntent.Auto, NativeTabIntent.Manual })
        foreach (var fault in new[] { NativeTabDisconnect.GraphicsUnavailable, NativeTabDisconnect.PicturePresentationFailed,
            NativeTabDisconnect.TransportLost, NativeTabDisconnect.Unsupported })
        {
            var provider = new Provider(Local, original: Login, reconnected: Login, permitUnattended: false,
                savedBackground: true, graphicsOutcomes: [ready, ready]);
            var tab = Start(provider, (_, expected, stage) => Evaluate(provider.Credentials == 0 ? [] :
                stage == Stage.Active ? [Login] : [Detached], expected, stage), intent, singleSession: false);
            var before = await WaitFor(tab, NativeTabState.Connected);
            provider.DropOriginal(fault);
            var after = await WaitFor(tab, NativeTabState.Connected, 2);
            Check(after.Generation == before.Generation && tab.ReadPictureStatus().Ready &&
                provider.Dials == 2 && provider.Credentials == 2 && provider.ExpectedLogin == Detached &&
                provider.InputConfirmations == 1 && provider.ConnectionDisposals == 1 && provider.Retired == 1 &&
                provider.DialAuthorizations.SequenceEqual([intent == NativeTabIntent.Auto, true]) &&
                provider.GraphicsAdvances == (fault is NativeTabDisconnect.TransportLost or NativeTabDisconnect.Unsupported ? 0 : 1),
                $"{intent} actively recovers the verified desktop after {fault} without a single-session registry guarantee");
            await tab.RetireAsync();
        }

        foreach (var change in new[] { "disabled", "revoked", "lease race", "recycled", "unknown", "ended" })
        {
            var provider = new Provider(Local, original: Login, reconnected: Login, permitUnattended: false,
                savedBackground: true, graphicsOutcomes: [ready, ready]);
            var tab = Start(provider, (_, expected, stage) =>
            {
                if (stage == Stage.Disconnected && change == "revoked") provider.BackgroundApprovalAvailable = false;
                return Evaluate(provider.Credentials == 0 ? [] : stage == Stage.Active ? [Login] :
                    change == "recycled" || change == "lease race" && provider.Trace.Contains("lease:2:1")
                        ? [Detached with { LogonTime = Login.LogonTime + 1 }] : [Detached], expected, stage);
            }, NativeTabIntent.Manual, allowAuto: change != "disabled");
            await WaitFor(tab, NativeTabState.Connected);
            provider.DropOriginal(change switch
            {
                "unknown" => NativeTabDisconnect.Unknown, "ended" => NativeTabDisconnect.Ended,
                _ => NativeTabDisconnect.GraphicsUnavailable
            });
            await WaitFor(tab, change switch
            {
                "unknown" or "ended" => NativeTabState.Stopped, "lease race" => NativeTabState.ReconnectBlocked,
                _ => NativeTabState.PictureRecoveryStopped
            });
            Check(provider.Dials == (change == "lease race" ? 2 : 1) && provider.Credentials == 1 &&
                provider.InputConfirmations == 0, $"managed recovery withholds credentials on {change}");
            await tab.RetireAsync();
        }

        foreach (bool changed in new[] { false, true })
        {
            var provider = new Provider(Local, original: Login, reconnected: Login, permitUnattended: false);
            var tab = Start(provider, (_, expected, stage) => Evaluate(provider.Credentials == 0 ? [] :
                stage == Stage.Active ? [Login] : [Detached], expected, stage), NativeTabIntent.Manual, allowAuto: false);
            await WaitFor(tab, NativeTabState.Connected);
            provider.DropOriginal();
            await WaitFor(tab, NativeTabState.ReconnectBlocked);
            await tab.RetireAsync();
            provider.RenewApproval(changed);
            Check(tab.TryStart(NativeTabIntent.Reconnect), "request manual recovery of this tab's last proven desktop");
            await WaitFor(tab, changed ? NativeTabState.ReconnectBlocked : NativeTabState.Connected);
            Check(provider.Dials == (changed ? 1 : 2) && provider.Credentials == provider.Dials &&
                provider.InputConfirmations == (changed ? 0 : 1) && provider.DialAuthorizations.All(grant => !grant),
                changed ? "changed binding prevents reuse of the old desktop proof" :
                "a new manual permit can recover the same proven desktop without enabling unattended login");
            await tab.RetireAsync();
        }
    }

    private static async Task CheckUnsupportedRecoveryAsync()
    {
        var terminal = new DevSustainReply
        {
            Stop = 5, Notice = 1, Transport = 21, ShareEpoch = 2, Share = 15,
            DiagnosticPath = 4, DiagnosticClass = 8, ProtocolKind = uint.MaxValue
        };
        Check(terminal.UnsupportedOn(21, 2, 15), "named active slow-channel Unsupported is recoverable");
        foreach (var rejected in new[]
        {
            terminal with { Stop = 4 }, terminal with { Stop = 11 }, terminal with { Stop = 9 },
            terminal with { Notice = 0 }, terminal with { Notice = 4 }, terminal with { Reserved = 1 },
            terminal with { Share = 0 }, terminal with { Transport = 22 }, terminal with { ShareEpoch = 3 },
            terminal with { Share = 16 }, terminal with { FrameBytes = 4 }
        })
            Check(!rejected.UnsupportedOn(21, 2, 15), "stale, unnamed, malformed or normal end is not live Unsupported");

        // Reproduce the reported sequence: GFX fallback succeeded, then
        // Bitmap received Unsupported. No graphics candidate remains.
        const NativeLoginOutcome ready = NativeLoginOutcome.Authenticated;
        var provider = new Provider(Local, original: Login, reconnected: Login,
            permitUnattended: false, savedBackground: true, graphicsOutcomes: [ready, ready]);
        var tab = Start(provider, (_, expected, stage) => Evaluate(provider.Credentials == 0 ? [] :
            stage == Stage.Active ? [Login] : [Detached], expected, stage), NativeTabIntent.Manual, singleSession: false);
        var first = await WaitFor(tab, NativeTabState.Connected);
        provider.DropOriginal(NativeTabDisconnect.GraphicsUnavailable);
        await WaitFor(tab, NativeTabState.Connected, 2);
        provider.DropOriginal(NativeTabDisconnect.Unsupported);
        var restored = await WaitFor(tab, NativeTabState.Connected, 3);
        Check(first.Generation == restored.Generation && provider.GraphicsAdvances == 1 &&
            provider.Dials == 3 && provider.ExpectedLogin == Detached && provider.InputConfirmations == 2 &&
            provider.ConnectionDisposals == 2 && provider.Retired == 2 && tab.ReadPictureStatus().Ready,
            "Bitmap Unsupported after GFX fallback reconnects the same logon without changing graphics or logging off");
        await tab.RetireAsync();
        await CheckTransportRecoveryAsync(NativeTabDisconnect.Unsupported);

        WtsSessionQuery.RawSession Row(int id, string name) => new() { Id = id, UserName = name };
        var rows = new[] { Row(6, "other"), Row(Login.Id, "测试用户") };
        foreach (string user in new[] { "测试用户", @".\测试用户", @"MACHINE\测试用户", "测试用户@example.test" })
        {
            var found = RdpReconnectSession.FindByUserName(user, Login.OwnerSid, rows, 0, 1,
                Stage.Disconnected, null, id => id == Login.Id ? Detached : throw new InvalidDataException());
            Check(found.Session == Detached, "Windows username selects the current session ID without a configured ID");
        }
        var reused = RdpReconnectSession.FindByUserName("测试用户", Login.OwnerSid,
            [Row(Login.Id, "other"), Row(Replacement.Id, "测试用户")], Login.Id, 1,
            Stage.Disconnected, Login, _ => throw new InvalidDataException());
        Check(reused.Refusal != null && reused.Session == null, "never dial a reused Windows session number");

        var byName = new Provider(Local, original: Login, reconnected: Login) { HideReconnectProof = true };
        var byNameTab = Start(byName, (_, expected, stage) =>
            RdpReconnectSession.FindByUserName("测试用户", Login.OwnerSid, byName.Credentials == 0 ? [] : rows,
                expected?.Id ?? 0, 1, stage, expected, _ => stage == Stage.Active ? Login : Detached),
            singleSession: false);
        await WaitFor(byNameTab, NativeTabState.Connected);
        byName.DropOriginal(NativeTabDisconnect.Unsupported);
        var success = await WaitFor(byNameTab, NativeTabState.Connected, 2);
        Check(byName.ExpectedLogin == Detached && byName.InputConfirmations == 1 &&
            byName.Credentials == 2 && !success.CanOfferPasswordLogin,
            "Unsupported resolves a missing first-frame hint by username while the stream is active");
        await byNameTab.RetireAsync();

        var noGrant = new Provider(Local, original: Login, permitUnattended: false);
        var noGrantTab = Start(noGrant, (_, expected, stage) => Evaluate([], expected, stage),
            NativeTabIntent.Manual, allowAuto: false);
        await WaitFor(noGrantTab, NativeTabState.Connected);
        noGrant.DropOriginal(NativeTabDisconnect.Unsupported);
        var stopped = await WaitFor(noGrantTab, NativeTabState.ReconnectBlocked);
        Check(!stopped.CanOfferPasswordLogin && noGrant.Dials == 1 && noGrant.Credentials == 1,
            "Unsupported cannot show a password fallback or turn manual permission into an unattended grant");
    }

    private static async Task CheckTransportRecoveryAsync(NativeTabDisconnect loss)
    {
        var provider = new Provider(Local, original: Login, reconnected: Login);
        int waiting = 0;
        var delays = new List<TimeSpan>();
        var tab = Start(provider, (_, expected, stage) => Evaluate(stage switch
        {
            Stage.Disconnected when expected == Login && ++waiting == 1 => [Login],
            Stage.Active => [Login],
            _ => provider.Credentials == 0 ? [] : [Detached]
        }, expected, stage), singleSession: true, delay: (delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        });
        var initial = await WaitFor(tab, NativeTabState.Connected);
        for (int attempt = 2; attempt <= 4; ++attempt)
        {
            provider.DropOriginal(loss);
            var recovered = await WaitFor(tab, NativeTabState.Connected, attempt);
            Check(recovered.Generation == initial.Generation && provider.ExpectedLogin == Detached &&
                provider.Dials == attempt && provider.Credentials == attempt && provider.InputConfirmations == attempt - 1 &&
                provider.ConnectionDisposals == attempt - 1 && provider.Retired == attempt - 1 &&
                provider.GraphicsAdvances == 0 && provider.DialAuthorizations.All(grant => grant),
                $"authorized {loss} recovery {attempt} retires the old stream and verifies the same login before input");
        }
        provider.DropOriginal(loss);
        var exhausted = await WaitFor(tab, NativeTabState.ReconnectBlocked);
        Check(waiting == 4 && delays.Select(delay => delay.TotalSeconds).SequenceEqual([1d, 3d, 7d]) &&
            provider.Dials == 4 && provider.Credentials == 4 && !exhausted.CanOfferPasswordLogin &&
            exhausted.ReconnectRefusal?.Contains("上限") == true,
            "transport loss waits through Active to Disc without resetting the retry budget");

        foreach (var (name, roster) in new (string, Session?[])[]
        {
            ("a recycled session ID", [Detached with { LogonTime = Login.LogonTime + 1 }]),
            ("a different owner", [Detached with { OwnerSid = Login.OwnerSid + "-other" }]),
            ("a different session", [Replacement with { State = "Disc" }]),
            ("ambiguous logins", [Detached, Replacement]),
            ("a console login", [Detached with { Station = "Console" }])
        })
        {
            var guarded = new Provider(Local, original: Login);
            var guardedTab = Start(guarded, (_, expected, stage) =>
                Evaluate(stage == Stage.Disconnected ? roster : [], expected, stage), singleSession: true);
            await WaitFor(guardedTab, NativeTabState.Connected);
            guarded.DropOriginal(loss);
            await WaitFor(guardedTab, NativeTabState.ReconnectBlocked);
            Check(guarded.Dials == 1 && guarded.Credentials == 1, $"{loss} recovery refuses {name}");
        }

        var unproven = new Provider(Local, original: Login) { HideReconnectProof = true };
        var unprovenTab = Start(unproven, (_, expected, stage) =>
            Evaluate(stage == Stage.Active ? [Login] : [Detached], expected, stage), singleSession: true);
        await WaitFor(unprovenTab, NativeTabState.Connected);
        unproven.DropOriginal(loss);
        var blocked = await WaitFor(unprovenTab, NativeTabState.ReconnectBlocked);
        Check(unproven.Dials == 1 && unproven.Credentials == 1 && blocked.ExistingLogin == null,
            "the requested login cannot replace missing transport identity evidence");

        foreach (var (change, terminal, dials, credentials) in new[]
        {
            ("revoked grant", NativeTabState.ReconnectBlocked, 1, 1),
            ("reissued grant", NativeTabState.TargetChanged, 1, 1),
            ("changed target", NativeTabState.TargetChanged, 1, 1),
            ("auto disabled", NativeTabState.TargetChanged, 1, 1),
            ("replaced after backoff", NativeTabState.ReconnectBlocked, 1, 1),
            ("changed peer", NativeTabState.PeerRejected, 2, 1),
            ("active during peer check", NativeTabState.ReconnectBlocked, 2, 1),
            ("wrong stream login", NativeTabState.ReconnectBlocked, 2, 2)
        })
        {
            bool delayed = false;
            var guarded = new Provider(Local, original: Login, reconnected: change == "wrong stream login" ? Replacement : Login,
                changedPeerAt: change == "changed peer" ? 2 : null, savedBackground: true);
            var guardedTab = new NativeTabLifecycle(guarded, new(), Local, () => !delayed || change != "changed target",
                () => !delayed || change != "auto disabled", (_, _) =>
                {
                    delayed = true;
                    if (change == "reissued grant") guarded.RenewApproval();
                    return Task.CompletedTask;
                }, (_, expected, stage) =>
                {
                    if (stage == Stage.Disconnected && change == "revoked grant") guarded.BackgroundApprovalAvailable = false;
                    return Evaluate(guarded.Credentials == 0 ? [] :
                        delayed && change == "replaced after backoff" ? [Replacement] :
                        stage == Stage.Active || guarded.Dials == 2 && change == "active during peer check" ? [Login] :
                        [Detached], expected, stage);
                }, () => false);
            Check(guardedTab.TryStart(NativeTabIntent.Auto), "start authorized transport recovery fixture");
            await WaitFor(guardedTab, NativeTabState.Connected);
            guarded.DropOriginal(loss);
            await WaitFor(guardedTab, terminal);
            Check(guarded.Dials == dials && guarded.Credentials == credentials && guarded.InputConfirmations == 0 &&
                !guardedTab.ReadPictureStatus().Ready, $"{loss} recovery stops on {change}");
        }

        var inspecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new Provider(Local, original: Login);
        var cancelledTab = Start(cancelled, (_, expected, stage) =>
        {
            if (stage != Stage.Disconnected) return Evaluate([], expected, stage);
            inspecting.TrySetResult();
            return Evaluate([Login], expected, stage);
        }, singleSession: true);
        await WaitFor(cancelledTab, NativeTabState.Connected);
        cancelled.DropOriginal(loss);
        await inspecting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancelledTab.RetireAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Check(cancelledTab.ReadStatus().State == NativeTabState.Cancelled && cancelled.Dials == 1 && cancelled.Credentials == 1,
            "closing a tab cancels transport recovery while waiting for the original desktop");

        var closing = new Provider(Local, original: Login);
        var closingTab = Start(closing, (_, expected, stage) =>
            Evaluate(closing.Credentials == 0 ? [] : [Detached], expected, stage), singleSession: true);
        var connected = await WaitFor(closingTab, NativeTabState.Connected);
        Check(closingTab.ReserveConfirmedLogoff(connected.Generation, connected.Attempt), "reserve confirmed logoff");
        closing.DropOriginal(loss);
        await WaitFor(closingTab, NativeTabState.Stopped);
        Check(closing.Dials == 1 && closing.Credentials == 1, "confirmed logoff suppresses transport recovery");
    }

    private static async Task CheckGraphicsFallbackAsync()
    {
        NativeLoginOutcome decodeError = NativeLoginOutcome.GraphicsDecodeFailure;
        NativeLoginOutcome ready = NativeLoginOutcome.Authenticated;
        foreach (bool alreadyDetached in new[] { false, true })
        {
            var manual = new Provider(Local, reconnected: Login, permitUnattended: false, savedBackground: alreadyDetached,
                graphicsOutcomes: [decodeError, ready, ready], verifiedFailure: true);
            var tab = Start(manual, (_, expected, stage) => Evaluate(stage switch
            {
                Stage.Capture or Stage.Active => [Login],
                _ => alreadyDetached || manual.Credentials > 0 ? [Detached] : []
            }, expected, stage), NativeTabIntent.Manual, allowAuto: alreadyDetached, singleSession: true);
            await WaitFor(tab, NativeTabState.Connected);
            manual.DropOriginal(NativeTabDisconnect.GraphicsUnavailable);
            if (alreadyDetached)
            {
                await WaitFor(tab, NativeTabState.Connected, 3);
                Check(manual.ExpectedLogin == Detached && manual.DialAuthorizations.SequenceEqual([false, false, true]) &&
                    manual.InputConfirmations == 2 && manual.GraphicsAdvances == 2,
                    "manual startup fallback can later recover a managed desktop with its independent grant");
                await tab.RetireAsync();
            }
            else
            {
                await WaitFor(tab, NativeTabState.PictureRecoveryStopped);
                Check(manual.ExpectedLogin == Detached && manual.DialAuthorizations.SequenceEqual([false, false]) &&
                    manual.InputConfirmations == 1 && manual.GraphicsAdvances == 1 && manual.GrantReads == 0,
                    "a manual cold open without background permission can only change renderer during startup");
            }
        }
        foreach (bool alreadyDetached in new[] { false, true })
        {
            int waiting = 0;
            var gpu = new Provider(Local, reconnected: Login, graphicsOutcomes: [decodeError, ready], verifiedFailure: true);
            var recovered = Start(gpu, (_, expected, stage) => Evaluate(stage switch
            {
                Stage.Capture or Stage.Active => [Login],
                Stage.Disconnected when ++waiting == 1 => [Login],
                _ => alreadyDetached || gpu.Credentials != 0 ? [Detached] : []
            }, expected, stage), singleSession: true);
            await WaitFor(recovered, NativeTabState.Connected);
            Check(waiting == 2 && gpu.Dials == 2 && gpu.Credentials == 2 && gpu.ExpectedLogin == Detached &&
                gpu.GraphicsAdvances == 1 && gpu.InputConfirmations == 1,
                "0x314 waits for disconnect then recovers the same desktop with a fresh verified stream");
            gpu.DropOriginal();
            await recovered.RetireAsync();
        }
        foreach (var changed in new[] { Replacement, Detached with {LogonTime = Login.LogonTime + 1} })
        {
            var gpu = new Provider(Local, graphicsOutcomes: [decodeError, ready], verifiedFailure: true);
            var stopped = await WaitFor(Start(gpu, (_, expected, stage) => Evaluate(stage switch
            {
                Stage.Capture => [Login], Stage.Disconnected => [changed], _ => []
            }, expected, stage), singleSession: true), NativeTabState.PictureRecoveryStopped);
            Check(gpu.Dials == 1 && gpu.Credentials == 1 && gpu.GraphicsAdvances == 0 &&
                stopped.ReconnectRefusal?.Contains("解码") == true, "0x314 protects a replaced desktop and explains the graphics failure");
        }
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

    private static async Task CheckLiveGraphicsFallbackAsync()
    {
        NativeLoginOutcome ready = NativeLoginOutcome.Authenticated;
        foreach (var intent in new[] { NativeTabIntent.Manual, NativeTabIntent.Reconnect })
        {
            var early = new Provider(Local, reconnected: Login, permitUnattended: false,
                liveGraphicsDial: 2, verifiedFailure: true, startupWindow: TimeSpan.FromSeconds(3),
                graphicsOutcomes: [NativeLoginOutcome.GraphicsDecodeFailure, ready, ready]);
            var session = Start(early, (_, expected, stage) => Evaluate(
                stage is Stage.Active or Stage.Capture ? [Login] : [Detached], expected, stage),
                intent, singleSession: true);
            var second = await WaitFor(session, NativeTabState.Connected, attempt: 2);
            early.DropOriginal(NativeTabDisconnect.GraphicsUnavailable);
            var third = await WaitFor(session, NativeTabState.Connected, attempt: 3);
            Check(third.Generation == second.Generation && early.GraphicsAdvances == 2 &&
                early.ExpectedLogin == Detached && early.InputConfirmations == 2 &&
                early.DialAuthorizations.SequenceEqual([false, false, false]),
                "early CPU failure continues the same manual gesture on bitmap with the same desktop");
            await session.RetireAsync();
        }
        foreach (var (reason, window, fault) in new[]
        {
            ("expired grace", TimeSpan.FromTicks(1), NativeTabDisconnect.GraphicsUnavailable),
            ("out of range", TimeSpan.FromMinutes(1), NativeTabDisconnect.GraphicsUnavailable),
            ("unverified display failure", TimeSpan.FromSeconds(3), NativeTabDisconnect.PicturePresentationFailed)
        })
        {
            var limited = new Provider(Local, original: Login, permitUnattended: false,
                startupWindow: window, graphicsOutcomes: [ready, ready]);
            var guarded = Start(limited, (_, expected, stage) =>
                Evaluate(stage == Stage.Disconnected ? [Detached] : [], expected, stage),
                NativeTabIntent.Manual, singleSession: true);
            await WaitFor(guarded, NativeTabState.Connected);
            limited.DropOriginal(fault);
            await WaitFor(guarded, NativeTabState.PictureRecoveryStopped);
            Check(limited.Dials == 1 && limited.GraphicsAdvances == 0, $"manual continuation stops on {reason}");
            await guarded.RetireAsync();
        }
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new Provider(Local, reconnected: Login,
            finishDisposal: released.Task, liveGraphicsDial: 2, verifiedFailure: true,
            graphicsOutcomes: [NativeLoginOutcome.GraphicsDecodeFailure, ready, ready]);
        int disconnectedChecks = 0;
        var tab = Start(provider, (_, expected, stage) => Evaluate(stage switch
        {
            Stage.Active or Stage.Capture => [Login],
            Stage.Disconnected when provider.Dials == 2 && ++disconnectedChecks == 1 => [Login],
            _ => provider.Credentials > 0 ? [Detached] : []
        }, expected, stage), NativeTabIntent.Auto, singleSession: true);
        var cpu = await WaitFor(tab, NativeTabState.Connected);
        Check(cpu.Attempt == 2 && provider.GraphicsAdvances == 1, "confirmed GPU fault recovers the original desktop on CPU GFX");
        provider.DropOriginal(NativeTabDisconnect.GraphicsUnavailable);
        await provider.ConnectionDisposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(provider.Dials == 2 && provider.ConnectionDisposals == 0 && provider.Retired == 1,
            "a finished GFX poll does not release the fence while its connection is still closing");
        released.SetResult();
        var bitmap = await WaitFor(tab, NativeTabState.Connected, attempt: 3);
        Check(bitmap.Generation == cpu.Generation && disconnectedChecks == 2 && provider.Dials == 3 &&
            provider.Credentials == 3 && provider.Retired == 2 && provider.ConnectionDisposals == 1 &&
            provider.ExpectedLogin == Detached && provider.GraphicsSequences == 1 && provider.GraphicsAdvances == 2 &&
            provider.InputConfirmations == 2 && provider.DialAuthorizations.SequenceEqual([true, true, true]),
            "startup recovery uses the saved grant throughout and checks the same detached login");
        await tab.RetireAsync();

        foreach (var (name, roster) in new (string, Session?[])[]
        {
            ("a session still connecting", [Login with { State = "Conn" }]),
            ("an owner change on the same session ID", [Detached with { OwnerSid = Replacement.OwnerSid + "-other" }]),
            ("a reused session ID", [Detached with { LogonTime = Detached.LogonTime + 1 }]),
            ("multiple Windows logins", [Detached, Replacement])
        })
        {
            var guarded = new Provider(Local, original: Login, graphicsOutcomes: [ready, ready]);
            var guardedTab = Start(guarded, (_, expected, stage) =>
                Evaluate(stage == Stage.Disconnected ? roster : [], expected, stage), singleSession: true);
            await WaitFor(guardedTab, NativeTabState.Connected);
            guarded.DropOriginal(NativeTabDisconnect.GraphicsUnavailable);
            await WaitFor(guardedTab, NativeTabState.PictureRecoveryStopped);
            Check(guarded.Dials == 1 && guarded.Credentials == 1 && guarded.GraphicsAdvances == 0,
                $"live graphics fallback protects {name}");
        }

        foreach (var (name, saved, revoke, fault) in new[]
        {
            ("no saved background approval", false, false, NativeTabDisconnect.GraphicsUnavailable),
            ("approval revoked during the Windows roster inspection", true, true, NativeTabDisconnect.GraphicsUnavailable),
            ("a presentation failure without a proven stream login", true, false, NativeTabDisconnect.PicturePresentationFailed)
        })
        {
            var guarded = new Provider(Local, original: Login, permitUnattended: false, savedBackground: saved,
                graphicsOutcomes: [ready, ready]) { HideReconnectProof = fault == NativeTabDisconnect.PicturePresentationFailed };
            var guardedTab = Start(guarded, (_, expected, stage) =>
            {
                if (revoke && stage == Stage.Disconnected) guarded.BackgroundApprovalAvailable = false;
                return Evaluate(stage == Stage.Disconnected ? [Detached] : [], expected, stage);
            }, saved ? NativeTabIntent.Auto : NativeTabIntent.Manual, singleSession: true);
            await WaitFor(guardedTab, NativeTabState.Connected);
            guarded.DropOriginal(fault);
            await WaitFor(guardedTab, NativeTabState.PictureRecoveryStopped);
            Check(guarded.Dials == 1 && guarded.Credentials == 1 && guarded.GraphicsAdvances == 0,
                $"live graphics fallback stops with {name}");
        }

        var inspecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new Provider(Local, original: Login, graphicsOutcomes: [ready, ready]);
        var cancelledTab = Start(cancelled, (_, expected, stage) =>
        {
            if (stage != Stage.Disconnected) return Evaluate([], expected, stage);
            inspecting.TrySetResult();
            return Evaluate([Login], expected, stage);
        }, singleSession: true);
        await WaitFor(cancelledTab, NativeTabState.Connected);
        cancelled.DropOriginal(NativeTabDisconnect.GraphicsUnavailable);
        await inspecting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(await cancelledTab.StopAsync(TimeSpan.FromSeconds(5)) && cancelledTab.ReadStatus().State == NativeTabState.Cancelled &&
            cancelled.Dials == 1 && cancelled.Credentials == 1 && cancelled.GraphicsAdvances == 0,
            "stopping the tab while Windows is detaching cancels live graphics fallback");
    }

    private enum QueuedDecision { Allow, Revoke, Cancel, Disconnect }

    private static async Task CheckQueuedCurrentAsync()
    {
        foreach (var phase in new[] { NativeTabState.Authenticating, NativeTabState.Connected })
        foreach (var decision in Enum.GetValues<QueuedDecision>().Where(decision =>
            phase == NativeTabState.Connected || decision != QueuedDecision.Disconnect))
        {
            var provider = new Provider(Local, original: Login);
            var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var checkCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var runCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var inDispatcher = new AsyncLocal<bool>();
            var timeout = TimeSpan.FromSeconds(5);
            int authorized = 1;
            NativeTabLifecycle tab = null!;

            bool NeedsDispatcher() => provider.FirstPictureDelivered && tab.ReadStatus().State == phase;
            bool Current() => Volatile.Read(ref authorized) == 1 && (inDispatcher.Value || !NeedsDispatcher());

            async Task<bool> CheckCurrentAsync(Func<bool> current, CancellationToken ct)
            {
                if (NeedsDispatcher() && queued.TrySetResult())
                {
                    try { await runCheck.Task.WaitAsync(ct); }
                    catch (OperationCanceledException) { checkCancelled.TrySetResult(); throw; }
                }
                ct.ThrowIfCancellationRequested();
                inDispatcher.Value = true;
                try { return current(); }
                finally { inDispatcher.Value = false; }
            }

            tab = new NativeTabLifecycle(provider, new(), provider.Target, Current, () => true,
                inspectWindowsReconnect: (_, expected, stage) => Evaluate(stage == Stage.Active ? [Login] : [Detached], expected, stage),
                singleSession: () => true, checkCurrentAsync: CheckCurrentAsync);
            Check(tab.TryStart(NativeTabIntent.Auto), $"{phase}: start fixture with a queued UI authorization check");
            try
            {
                await queued.Task.WaitAsync(timeout);
                Check(!Current() && provider.ConnectionDisposals == 0 && provider.Dials == 1 && provider.Credentials == 1 &&
                    provider.InputConfirmations == (phase == NativeTabState.Connected ? 1 : 0),
                    $"{phase}: temporary synchronous refusal does not dispose the exact stream while its UI check is queued");

                if (decision == QueuedDecision.Disconnect)
                {
                    provider.DropOriginal(NativeTabDisconnect.Ended);
                    await WaitFor(tab, NativeTabState.Stopped);
                    await checkCancelled.Task.WaitAsync(timeout);
                    Check(provider.ConnectionDisposals == 1 && provider.Retired == 1 && provider.Dials == 1,
                        "Connected: transport ending cancels the queued UI check and releases that stream");
                    continue;
                }

                if (decision == QueuedDecision.Cancel)
                {
                    Check(await tab.StopAsync(timeout) && tab.ReadStatus().State == NativeTabState.Cancelled &&
                        checkCancelled.Task.IsCompletedSuccessfully && provider.ConnectionDisposals == 1 &&
                        provider.Retired == 1 && provider.Dials == 1,
                        $"{phase}: cancellation drains the queued authorization and retires only the existing stream");
                    continue;
                }

                if (decision == QueuedDecision.Revoke)
                    Volatile.Write(ref authorized, 0);
                runCheck.TrySetResult();

                if (decision == QueuedDecision.Revoke)
                {
                    await WaitFor(tab, NativeTabState.TargetChanged);
                    Check(!tab.ReadPictureStatus().Ready && provider.ConnectionDisposals == 1 &&
                        provider.Retired == 1 && provider.Dials == 1,
                        $"{phase}: the queued recheck rejects withdrawn authorization and retires the exact stream");
                }
                else
                {
                    await provider.TransportChecked.Task.WaitAsync(timeout);
                    Check(tab.ReadPictureStatus().Ready && provider.ConnectionDisposals == 0 &&
                        provider.Dials == 1 && provider.Credentials == 1 && provider.InputConfirmations == 1 &&
                        provider.ExpectedLogin == Detached,
                        $"{phase}: a successful queued check retains the connection, picture and original Windows login");
                }
            }
            finally
            {
                runCheck.TrySetResult();
                await tab.StopAsync(timeout);
            }
        }
    }

    private static async Task CheckAutomationAsync()
    {
        bool permitted = true;
        var login = new NativeAutomationLogin(false, 0, () => permitted);
        var reconnect = new NativeAutomationLogin(true, 0, () => permitted);
        Check(login.CheckExisting(null, false) == null && login.CheckExisting(Detached, false) == null &&
            login.CheckExisting(Login, false) is { ok: true }, "automation login reuses an active session without taking it over");
        Check(reconnect.CheckExisting(null, false) is { ok: false } &&
            reconnect.CheckExisting(Login, false) is { ok: false } &&
            reconnect.CheckExisting(Login, true) is { ok: true } && reconnect.CheckExisting(Detached, false) == null,
            "automation reconnect requires an original desktop and never takes over an active login");

        var pending = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var submitted = login.RunAsync(() => pending.Task, ok => settled.SetResult(ok));
        login.BeginOpening();
        Check(!submitted.IsCompleted, "zero wait still requires the native tab to accept the request");
        login.Submitted();
        Check(submitted.IsCompletedSuccessfully && (await submitted).ok && !settled.Task.IsCompleted,
            "zero wait acknowledges submission separately from successful login");
        permitted = false;
        Check(!login.Current(), "automation revocation after submission cancels unconfirmed login");
        pending.SetResult((false, "cancelled"));
        Check(!await settled.Task.WaitAsync(TimeSpan.FromSeconds(2)), "late failure is observed after submission");

        permitted = true;
        var wait = new NativeAutomationLogin(false, 10, () => permitted);
        pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmed = wait.RunAsync(() => pending.Task, _ => throw new InvalidOperationException());
        wait.BeginOpening();
        wait.Submitted();
        Check(!confirmed.IsCompleted, "positive wait requires a confirmed login");
        var cold = new Provider(Local, original: Login, permitUnattended: false);
        var opening = Start(cold, (_, expected, stage) => Evaluate([], expected, stage),
            NativeTabIntent.ScopedLogin, current: wait.Current);
        await WaitFor(opening, NativeTabState.Connected);
        pending.SetResult((true, "confirmed"));
        Check((await confirmed).ok && cold.Dials == 1 && cold.Credentials == 1 && cold.DialAuthorizations.SequenceEqual([false]),
            "automation can start a new local login without enabling startup auto-connect");
        permitted = false;
        Check(wait.Current(), "a completed flow no longer owns the verified tab");
        await opening.RetireAsync();

        var revoked = new NativeAutomationLogin(false, 5, () => permitted);
        var blocked = new Provider(Local, permitUnattended: false);
        var cancelled = Start(blocked, (_, expected, stage) => Evaluate([], expected, stage),
            NativeTabIntent.ScopedLogin, current: revoked.Current);
        await WaitFor(cancelled, NativeTabState.TargetChanged);
        Check(blocked.Dials == 0 && blocked.Credentials == 0, "revoked flow authorization prevents a scoped dial");

        var rejected = new Provider(Local, permitUnattended: false, changedPeerAt: 1);
        var mismatch = Start(rejected, (_, expected, stage) => Evaluate([], expected, stage), NativeTabIntent.ScopedLogin);
        await WaitFor(mismatch, NativeTabState.PeerRejected);
        Check(rejected.Dials == 1 && rejected.Credentials == 0, "scoped login verifies the listener before using saved credentials");

        var timeout = new NativeAutomationLogin(false, 1, () => true);
        timeout.BeginOpening();
        await Task.Delay(1050);
        Check(!timeout.Current(), "the configured positive wait bounds unconfirmed login");

        foreach (Session[] roster in new[] { Array.Empty<Session>(), new[] { Replacement with { State = "Disc" } } })
        {
            var provider = new Provider(Local);
            var tab = Start(provider, (_, expected, stage) => Evaluate(roster, expected, stage),
                singleSession: true, expectedLogin: Detached);
            await WaitFor(tab, NativeTabState.ReconnectBlocked);
            Check(provider.Dials == 0 && provider.Credentials == 0,
                "automation cannot turn a vanished or replaced original login into a cold login");
        }
        var restored = new Provider(Local, original: Login);
        var resumed = Start(restored, (_, expected, stage) =>
            Evaluate(stage == Stage.Active ? [Login] : [Detached], expected, stage), singleSession: true, expectedLogin: Detached);
        await WaitFor(resumed, NativeTabState.Connected);
        Check(restored.ExpectedLogin == Detached && restored.InputConfirmations == 1 && restored.Credentials == 1,
            "automation with a saved grant restores only the pinned login");
        await resumed.RetireAsync();
    }

    private static async Task CheckInitialLoginRetryAsync()
    {
        var activation = NativeRdpInitialNegotiation.ReadLoginOutcome(0x307);
        Check(activation == NativeLoginOutcome.AuthenticationOrActivationRejected &&
            NativeRdpInitialNegotiation.ReadLoginOutcome(0x306) == NativeLoginOutcome.Unknown,
            "only the specific 0x307 activation result enters the initial login review");
        Check(LocalLoginRetry.AccountReady(0, 0, 0, uint.MaxValue, 100) &&
            !LocalLoginRetry.AccountReady(0, 1, 0, uint.MaxValue, 100) &&
            !LocalLoginRetry.AccountReady(0, uint.MaxValue, 0, uint.MaxValue, 100) &&
            !LocalLoginRetry.AccountReady(2, 0, 0, uint.MaxValue, 100) &&
            !LocalLoginRetry.AccountReady(16, 0, 0, uint.MaxValue, 100) &&
            !LocalLoginRetry.AccountReady(0, 0, 1, uint.MaxValue, 100) &&
            !LocalLoginRetry.AccountReady(0, 0, 0, 100, 100),
            "initial login retry rejects bad password counts, lockout, disabled and expired accounts");

        static RdpReconnectSession.Review Empty(SoulLinkNativeTarget _, Session? expected, Stage stage) =>
            Evaluate([], expected, stage);
        var queue = new StartupRdpQueue(1);
        await queue.WaitForTurnAsync(default);
        long start = Environment.TickCount64;
        var recovered = new Provider(Local, first: activation, reconnected: Login);
        var delays = new List<TimeSpan>();
        var tab = Start(recovered, Empty, delay: (delay, _) =>
        {
            Check(recovered.Retired == 1, "initial login failure releases the first worker before waiting");
            delays.Add(delay);
            return Task.CompletedTask;
        }, startupQueue: queue, canRetryLogin: target => target == Local);
        await WaitFor(tab, NativeTabState.Connected, 2);
        Check(delays.SequenceEqual([TimeSpan.FromSeconds(5)]) && Environment.TickCount64 - start >= 950 &&
            recovered.Credentials == 2 && recovered.Dials == 2 && recovered.GraphicsAdvances == 0 &&
            recovered.DialAuthorizations.SequenceEqual([true, true]),
            "initial login retry respects the shared boot queue and verifies a new stream with the same grant");
        await tab.RetireAsync();

        var exhausted = new Provider(Local, graphicsOutcomes: [activation]);
        var limited = Start(exhausted, Empty, canRetryLogin: _ => true);
        var limit = await WaitFor(limited, NativeTabState.Failed, 2);
        Check(exhausted.Dials == 2 && exhausted.Credentials == 2 && exhausted.GraphicsAdvances == 0 &&
            limit.ReconnectRefusal != null, "repeated 0x307 stops after a single initial login retry");

        foreach (var (outcome, intent, state) in new[]
        {
            (NativeLoginOutcome.SavedCredentialRejected, NativeTabIntent.Auto, NativeTabState.AuthenticationRejected),
            (NativeLoginOutcome.Unknown, NativeTabIntent.Auto, NativeTabState.Failed),
            (activation, NativeTabIntent.Manual, NativeTabState.Failed),
            (activation, NativeTabIntent.ScopedLogin, NativeTabState.Failed)
        })
        {
            var denied = new Provider(Local, first: outcome);
            var blocked = Start(denied, Empty, intent, canRetryLogin: _ => true);
            await WaitFor(blocked, state);
            Check(denied.Dials == 1 && denied.Credentials == 1, $"{intent} {outcome} has no initial login retry");
        }
        var remote = new Provider(Local with { LocalDelivery = false, Host = "rdp.example.invalid" }, first: activation);
        await WaitFor(Start(remote, Empty, canRetryLogin: _ => true), NativeTabState.Failed);
        Check(remote.Dials == 1, "remote 0x307 never uses a local account check to authorize retry");
        var original = new Provider(Local, first: activation);
        var restoring = Start(original, (_, expected, stage) => Evaluate([Detached], expected, stage),
            singleSession: true, expectedLogin: Detached, canRetryLogin: _ => true);
        await WaitFor(restoring, NativeTabState.Failed);
        Check(original.Dials == 1, "a failed pinned reconnect cannot become a cold login");

        foreach (string change in new[] { "bad password", "locked later", "existing", "appeared", "revoked", "unknown account" })
        {
            var provider = new Provider(Local, first: activation);
            bool delayed = false;
            var guarded = Start(provider, (_, expected, stage) =>
                Evaluate(change == "existing" && provider.Credentials > 0 || change == "appeared" && delayed
                    ? [Login] : [], expected, stage),
                delay: (_, _) =>
                {
                    delayed = true;
                    if (change == "revoked") provider.BackgroundApprovalAvailable = false;
                    return Task.CompletedTask;
                }, canRetryLogin: _ => change switch
                {
                    "unknown account" => throw new InvalidOperationException(),
                    "bad password" => false,
                    "locked later" => !delayed,
                    _ => true
                });
            await WaitFor(guarded, change switch
            {
                "revoked" => NativeTabState.TargetChanged,
                "appeared" or "existing" => NativeTabState.ReconnectBlocked,
                _ => NativeTabState.Failed
            });
            Check(provider.Dials == 1 && provider.Credentials == 1 &&
                delayed == (change is "appeared" or "revoked" or "locked later"), $"initial login retry stops on {change}");
        }
        var cancelled = new Provider(Local, first: activation);
        var pending = Start(cancelled, Empty, delay: (_, ct) => Task.Delay(Timeout.Infinite, ct), canRetryLogin: _ => true);
        await WaitFor(pending, NativeTabState.RetryWaiting);
        await pending.RetireAsync();
        Check(cancelled.Dials == 1 && pending.ReadStatus().State == NativeTabState.Cancelled,
            "retiring the tab cancels the initial login retry");
    }

    private static NativeTabLifecycle Start(Provider provider,
        Func<SoulLinkNativeTarget, Session?, Stage, RdpReconnectSession.Review> inspect, NativeTabIntent intent = NativeTabIntent.Auto,
        bool allowAuto = true, Func<bool>? current = null, Func<TimeSpan, CancellationToken, Task>? delay = null,
        Session? passwordLogin = null, bool singleSession = false, Session? expectedLogin = null,
        StartupRdpQueue? startupQueue = null, Func<SoulLinkNativeTarget, bool>? canRetryLogin = null)
    {
        var tab = new NativeTabLifecycle(provider, new(), provider.Target, current ?? (() => true), () =>
            { Interlocked.Increment(ref provider.StartupReads); return allowAuto; },
            delay ?? ((_, _) => Task.CompletedTask), inspect, () => singleSession,
            startupQueue: startupQueue, canRetryLogin: canRetryLogin);
        Check(tab.TryStart(intent, passwordLogin, expectedLogin), "start authorized native tab fixture");
        return tab;
    }

    private static async Task<NativeTabStatus> WaitFor(NativeTabLifecycle tab, NativeTabState state, int? attempt = null)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (tab.ReadStatus() is var status && (status.State != state || attempt != null && status.Attempt != attempt))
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
        NativeLoginOutcome[]? graphicsOutcomes = null, int? changedPeerAt = null, int? openingFailureAt = null,
        bool verifiedFailure = false, bool savedBackground = false, int? liveGraphicsDial = null,
        TimeSpan startupWindow = default)
        : IVerifiedNativeTabProvider
    {
        private NativeTabApproval _approval = new(target, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            new string('a', 64), permitUnattended, new(1920, 1080));
        private TaskCompletionSource<NativeTabDisconnect> _originalEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<NativeTabDisconnect> _replacementEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _dials, _credentials, _retired, _connectionDisposals, _inputConfirmations, _firstPictureDelivered;
        private int _graphicsMode, _graphicsSequences, _graphicsAdvances;
        private NativeTabApproval? _sequenceApproval;

        internal SoulLinkNativeTarget Target => target;
        internal int Dials => Volatile.Read(ref _dials);
        internal int StartupReads;
        internal int GrantReads;
        internal int Credentials => Volatile.Read(ref _credentials);
        internal int Retired => Volatile.Read(ref _retired);
        internal int ConnectionDisposals => Volatile.Read(ref _connectionDisposals);
        internal int GraphicsSequences => Volatile.Read(ref _graphicsSequences);
        internal int GraphicsAdvances => Volatile.Read(ref _graphicsAdvances);
        internal int InputConfirmations => Volatile.Read(ref _inputConfirmations);
        internal bool FirstPictureDelivered => Volatile.Read(ref _firstPictureDelivered) != 0;
        internal bool ApprovalAvailable { get; set; } = true;
        internal bool BackgroundApprovalAvailable { get; set; } = true;
        internal bool HideReconnectProof { get; set; }
        internal bool AllowContinuation { get; set; } = true;
        internal Session? ExpectedLogin { get; private set; }
        internal ConcurrentQueue<string> Trace { get; } = new();
        internal ConcurrentQueue<bool> DialAuthorizations { get; } = new();
        internal TaskCompletionSource ConnectionDisposalStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource TransportChecked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void DropOriginal(NativeTabDisconnect reason = NativeTabDisconnect.TransportLost) =>
            Interlocked.Exchange(ref _originalEnd, new(TaskCreationOptions.RunContinuationsAsynchronously)).SetResult(reason);

        internal void RenewApproval(bool changedBinding = false) => _approval = _approval with
        {
            Enrollment = Guid.NewGuid(), PermitUnattended = false,
            CredentialRevision = changedBinding ? Guid.NewGuid() : _approval.CredentialRevision
        };

        public NativeTabApproval? ReadApproval(SoulLinkNativeTarget exact) => ApprovalAvailable && exact == target ? _approval : null;
        public NativeTabApproval? ReadBackgroundApproval(SoulLinkNativeTarget exact)
        {
            Interlocked.Increment(ref StartupReads);
            Interlocked.Increment(ref GrantReads);
            return BackgroundApprovalAvailable && ReadApproval(exact) is { } grant && (grant.PermitUnattended || savedBackground)
                ? grant with { PermitUnattended = true } : null;
        }
        public bool HasGraphicsPolicy => graphicsOutcomes != null;
        public TimeSpan StartupRecoveryWindow => startupWindow;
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
            DialAuthorizations.Enqueue(exact.PermitUnattended);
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
            if (outcome != NativeLoginOutcome.Authenticated) return new(outcome, VerifiedGraphicsFailure: verifiedFailure);
            var disconnected = liveGraphicsDial is { } live ? (dial == live ? _originalEnd.Task : _replacementEnd.Task) :
                (dial == 1 && (original != null || waitForDrop)) || (dial > 1 && reconnected != null)
                    ? _originalEnd.Task : Task.FromResult(NativeTabDisconnect.Ended);
            Volatile.Write(ref _firstPictureDelivered, 1);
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
            public Session? WindowsReconnectLogin => provider.HideReconnectProof ? null : session;
            public Session? CurrentWindowsLogin => session;
            public void ConfirmSameStreamInput() => Interlocked.Increment(ref provider._inputConfirmations);
            public void CheckTransportHealth() => provider.TransportChecked.TrySetResult();
            public async ValueTask DisposeAsync()
            {
                provider.ConnectionDisposalStarted.TrySetResult();
                if (finishDisposal != null) await finishDisposal;
                Interlocked.Increment(ref provider._connectionDisposals);
            }
        }
    }
}
