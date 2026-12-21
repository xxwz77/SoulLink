using System.Diagnostics;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using SoulLink.Plugins;
using SoulLink.Rdp.ViewerProof;
using SoulLink.Services;

namespace SoulLink.MoraVerify;

internal static class BitmapPresentationCheck
{
    private const int Width = 384, Height = 256, Stride = Width * 4, NativeHeader = 48;
    private static void Check(bool ok, string what)
    {
        if (!ok) throw new InvalidOperationException(what);
    }

    private static void TestLocalStall()
    {
        var account = new SoulLink.Models.Account { RdpUseNativeDxgi = true, Id = "test" };
        var compatible = account.ForFreeRdpConnection(true);
        Check(!compatible.RdpUseNativeDxgi && account.RdpUseNativeDxgi && compatible.Id == account.Id &&
              ReferenceEquals(account, account.ForFreeRdpConnection(false)), "SDL override leaves saved account unchanged");
        RdpLocalFrameStall progress = default;
        for (int i = 0; i < 6; i++) progress.Observe(1, 50, 3, i * 1000);
        Check(!progress.Stalled, "static desktop");
        progress.Observe(1, 150, 3, 12000);
        progress.Observe(1, 170, 3, 13000);
        progress.Observe(1, 190, 3, 14000);
        Check(!progress.Stalled, "delayed heartbeat and brief jitter");
        progress.Observe(1, 210, 3, 15000);
        Check(progress.Stalled, "continued updates without local presentation");
        progress.Suspend();
        Check(progress.Stalled, "returning to an unchanged stalled viewport");
        progress.Observe(1, 210, 3, 16000);
        Check(progress.Stalled, "silence is not recovery");
        progress.Observe(1, 210, 4, 17000);
        Check(!progress.Stalled, "new local presentation");
        for (int i = 1; i <= 3; i++) progress.Observe(1, 210 + i, 4, 17000 + i * 1000);
        Check(progress.Stalled, "second stall");
        progress.Observe(2, 214, 4, 21000);
        Check(!progress.Stalled, "different viewport");
        progress.Observe(2, 215, 4, 22000);
        progress.Observe(2, 216, 4, 23000);
        progress.Suspend();
        progress.Observe(2, 217, 4, 24000);
        Check(!progress.Stalled, "hidden time excluded from stall detection");
        for (int i = 0; i < 5; i++) progress.Observe(2, 10 + i, 0, 22000 + i * 1000);
        Check(!progress.Stalled, "waiting for first frame");
    }

    internal static int Run()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                TestLocalStall();
                TestAutoBgiAbsence();
                TestOverviewManualFlows();
                TestSweep();
                TestMotionWithFixedOverlay();
                TestPartialFirstBand();
                TestMissingBands();
                TestRdpModuleRecovery();
                TestCpuGfx();
                TestReducedCpuInput();
                TestNativeGpuSelection();
                TestNativeGpuFaultIsolation();
                foreach (bool leased in new[] { false, true })
                {
                    TestPresentation(leased);
                    TestBlockedWpfPaint(leased);
                }
                TestRetireDuringImageSourceChange();
                TestCompositorBusy();
                TestCpuTransportRetirement();
                TestManualInputQueue();
                TestBlockedCanvasUpdate();
                CheckFallback();
                TestMappedSlots();
                TestMappedWire();
                TestMappedPresentation(false);
                TestMappedPresentation(true);
                completion.SetResult();
            }
            catch (Exception ex) { completion.SetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        completion.Task.WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
        return 0;
    }

    private static void TestAutoBgiAbsence()
    {
        var now = new DateTime(2026, 12, 13, 1, 0, 0, DateTimeKind.Utc);
        var windows = new RdpSessionOperation.Session(7, "S-1-5-21-1", now.AddMinutes(-1).ToFileTimeUtc(), 2, "RDP-Tcp#1", "Active");
        var state = new AccountState
        {
            AccountId = "rdp-test", UserName = "RdpTest", Bound = true, LocalRuntimeSource = true,
            SessionId = windows.Id, SessionState = "Active", UpdatedAt = now
        };
        bool Eligible(RdpSessionOperation.Session session, bool current = true, bool starting = false, int ageSeconds = 0) =>
            BgiRuntimeStatus.CanCheckAbsence(state, state.AccountId, state.UserName, session, current,
                TimeSpan.FromSeconds(ageSeconds), TimeSpan.FromSeconds(15), starting);
        Check(Eligible(windows), "fresh data for the exact local login admits a process absence check");
        Check(!Eligible(windows with { Id = 8 }) && !Eligible(windows with { LogonTime = now.AddSeconds(1).ToFileTimeUtc() }) &&
              !Eligible(windows with { State = "Disc" }) && !Eligible(windows with { Protocol = 0 }),
            "wrong, later, disconnected or console login cannot prove absence");
        Check(!Eligible(windows, current: false) && !Eligible(windows, ageSeconds: 16) &&
              !Eligible(windows, ageSeconds: -1) && !Eligible(windows, starting: true),
            "stale, future and starting observations cannot prove absence");
        state.BgiRunning = true;
        Check(!Eligible(windows), "a running instance requires its own verified idle reply");
        state.BgiRunning = false;
        state.LanLogSource = true;
        Check(!Eligible(windows), "a LAN source cannot prove absence in the local RDP login");
        var idle = new RdpAutoBgiIdle();
        Check(!idle.Observe(BgiRuntimeStatus.Activity.Idle, 1000, 3).IdleElapsed &&
              !idle.Observe(BgiRuntimeStatus.Activity.Starting, 3999, 3).IdleElapsed &&
              !idle.Observe(BgiRuntimeStatus.Activity.Idle, 4000, 3).IdleElapsed &&
              idle.Observe(BgiRuntimeStatus.Activity.Idle, 7000, 3).IdleElapsed &&
              !idle.Observe(BgiRuntimeStatus.Activity.Unknown, 7001, 3).IdleElapsed,
            "startup and unknown state reset the entire automatic idle interval");
    }

    private static void TestOverviewManualFlows()
    {
        var flow = new Models.AutomationFlow();
        var manual = new Models.FlowNode
        {
            Id = "manual", Kind = Models.FlowNodeKind.Condition, Type = Models.FlowNodeType.TrigManual
        };
        var action = new Models.FlowNode
        {
            Id = "action", Kind = Models.FlowNodeKind.Action, Type = Models.FlowNodeType.ActLaunchProcess
        };
        flow.Nodes.AddRange([manual, action]);
        flow.Edges.Add(new() { From = manual.Id, To = action.Id });
        Check(Views.OverviewPage.SupportsOverviewRunOnce(flow), "one connected workflow with a manual trigger");
        flow.Paused = true;
        Check(Views.OverviewPage.SupportsOverviewRunOnce(flow), "paused manual workflow keeps its disabled action visible");
        manual.Type = Models.FlowNodeType.TrigSchedule;
        Check(Views.OverviewPage.SupportsOverviewRunOnce(flow), "a manual scan can check a schedule-only workflow");
        manual.Type = Models.FlowNodeType.TrigManual;
        manual.Negated = true;
        Check(Views.OverviewPage.SupportsOverviewRunOnce(flow), "the engine evaluates the negated contact during a manual scan");
        manual.Negated = false;
        flow.Edges.Clear();
        Check(!Views.OverviewPage.SupportsOverviewRunOnce(flow), "a disconnected contact cannot start the workflow");
        flow.Edges.Add(new() { From = manual.Id, To = action.Id });
        flow.Nodes.Add(new() { Id = "separate", Kind = Models.FlowNodeKind.Action, Type = Models.FlowNodeType.ActLaunchProcess });
        Check(!Views.OverviewPage.SupportsOverviewRunOnce(flow), "a merged workflow cannot start another work tree");
    }

    private static void TestNativeGpuSelection()
    {
        var primary = new NativeGpuAdapter("RTX first", 1, 0, "10DE-00000001", false, true);
        var secondary = new NativeGpuAdapter("RTX second", 2, 0, "10DE-00000002", false, true);
        var headless = new NativeGpuAdapter("RTX headless", 3, 0, "10DE-00000003", false, false);
        var integrated = new NativeGpuAdapter("Intel", 4, 0, "8086-00000004", true, true);
        var automatic = new A3TabGraphicsDiagnostic.GpuChoice(false, 2, SavedDevice: A3TabGraphicsDiagnostic.AutomaticDevice);
        var explicitFirst = new A3TabGraphicsDiagnostic.GpuChoice(false, 2, SavedDevice: primary.SettingKey);
        NativeGpuAdapter[] peers = [primary, secondary, headless, integrated];

        using var manual = NativeGpuAdapter.Reserve(explicitFirst, peers);
        using var balanced = NativeGpuAdapter.Reserve(automatic, peers);
        using var stillManual = NativeGpuAdapter.Reserve(explicitFirst, peers);
        Check(manual?.Adapter == primary && balanced?.Adapter == secondary && stillManual?.Adapter == primary,
            "automatic allocation uses equal display adapters and counts manual connections");
        using var soleDisplay = NativeGpuAdapter.Reserve(automatic, [primary, headless]);
        Check(soleDisplay?.Adapter == primary, "a sole display is preferred even with multiple existing connections");
        manual.Dispose();
        stillManual.Dispose();
        soleDisplay.Dispose();
        using var released = NativeGpuAdapter.Reserve(automatic, peers);
        Check(released?.Adapter == primary, "a released adapter is available to subsequent connections");
        Check(NativeGpuAdapter.Resolve(automatic, []) == null &&
              NativeGpuAdapter.Resolve(automatic, [headless]) == headless &&
              NativeGpuAdapter.Resolve(automatic, [headless, secondary with { HasOutput = false }]) == null,
            "unavailable and ambiguous headless selection keeps existing fallbacks");

        const string rtx = "NVIDIA GeForce RTX 4080 Laptop GPU";
        const string physical = @"PCI\VEN_10DE&DEV_27E0&SUBSYS_12345678&REV_A1\";
        var laptop = new NativeGpuAdapter(rtx, 0x11D72, 0, "10DE-000027E0-12345678-000000A1", false, false);
        NativeGpuAdapter[] nodes = [laptop, integrated, laptop with { Low=0x1B0AE, HasOutput=true }, laptop with { Low=0x1A648 }];
        var grouped = NativeGpuAdapter.IdentifyAliases(nodes,[physical + "one"]);
        var devices = NativeGpuAdapter.PhysicalDevices(grouped);
        Check(devices.Length == 2 && devices[0].Low==0x1B0AE && devices[0].PreferenceKey==laptop.HardwareId &&
              devices[1]==integrated, "three RTX laptop session nodes show one desktop adapter alongside Intel");
        foreach(var node in nodes.Where(n=>!n.Intel))
            Check(NativeGpuAdapter.Resolve(explicitFirst with { SavedDevice=node.SettingKey },grouped)==devices[0],
                "saved NVIDIA session nodes resolve to the same physical display");
        Check(NativeGpuAdapter.Resolve(automatic,grouped.Where(n=>!n.Intel).Select(n=>n with{HasOutput=false}).ToArray())
              is { SinglePciDevice:true }, "one headless GPU with several session nodes remains selectable");
        var distinct = NativeGpuAdapter.IdentifyAliases([laptop,nodes[2]],[physical+"one",physical+"two"]);
        Check(NativeGpuAdapter.PhysicalDevices(distinct).Length==2 &&
              NativeGpuAdapter.Resolve(explicitFirst with {SavedDevice=laptop.SettingKey},distinct)==laptop &&
              NativeGpuAdapter.Resolve(explicitFirst with {SavedDevice=laptop.HardwareId},distinct)==null,
            "two identical PCI cards keep separate preferences and do not guess stale identities");
        Check(NativeGpuAdapter.PhysicalDevices(NativeGpuAdapter.IdentifyAliases(nodes,[])).Length==nodes.Length,
            "a missing PCI inventory cannot prove aliases from the name alone");

        var intelNode = integrated with { SinglePciDevice = true };
        var alias = intelNode with { Low = 5 };
        var secondIntel = integrated with { Low = 6, HardwareId = "8086-00000006" };
        using var firstIntel = NativeGpuAdapter.Reserve(automatic, [intelNode, alias, secondIntel]);
        using var nextIntel = NativeGpuAdapter.Reserve(automatic, [intelNode, alias, secondIntel]);
        Check(firstIntel?.Adapter == intelNode && nextIntel?.Adapter == secondIntel,
            "confirmed nodes of one physical Intel device share one allocation count");

        balanced.Dispose();
        released.Dispose();
        var concurrent = new NativeGpuAdapter.Reservation[16];
        try
        {
            Parallel.For(0, concurrent.Length, i => concurrent[i] = NativeGpuAdapter.Reserve(automatic, peers));
            Check(concurrent.Count(reservation => reservation?.Adapter == primary) == 8 &&
                  concurrent.Count(reservation => reservation?.Adapter == secondary) == 8,
                "simultaneous opens reserve both eligible GPUs evenly");
        }
        finally { foreach (var reservation in concurrent) reservation?.Dispose(); }
    }

    private static void TestNativeGpuFaultIsolation()
    {
        const string automatic = A3TabGraphicsDiagnostic.AutomaticDevice;
        const string explicitDevice = "10DE-00000001";
        var codec = SoulLink.Models.RdpGraphicsCodecMode.Automatic;
        var target = new SoulLinkNativeTarget("gpu-test-1", "绘图工作区", "User_42", "127.0.0.1", 3389, true);
        var approval = new NativeTabApproval(target, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new string('a', 64),
            true, new(1280, 720));
        var other = approval with { Target = target with { AccountId = "gpu-test-2", Login = "User_43" } };
        try
        {
            Check(!A3TabGraphicsDiagnostic.RequiresSavedGpuAtStartup(target, automatic) &&
                  A3TabGraphicsDiagnostic.RequiresSavedGpuAtStartup(target, explicitDevice),
                "auto permits the CPU fallback while a fixed adapter stays required at startup");
            var firstChoice = A3TabGraphicsDiagnostic.ReadRetainedGpu(approval, automatic, codec);
            var otherChoice = A3TabGraphicsDiagnostic.ReadRetainedGpu(other, explicitDevice, codec);
            Check(firstChoice.HasValue && otherChoice.HasValue, "normal local accounts can select GPUs");
            Parallel.Invoke(
                () => A3TabGraphicsDiagnostic.ReportRetainedGpuFault(target.AccountId, firstChoice.Value),
                () => A3TabGraphicsDiagnostic.ReportRetainedGpuFault(other.Target.AccountId, otherChoice.Value));
            Check(A3TabGraphicsDiagnostic.ReadRetainedGpu(approval, automatic, codec) == null &&
                  A3TabGraphicsDiagnostic.ReadRetainedGpu(other, explicitDevice, codec) == null &&
                  A3TabGraphicsDiagnostic.ReadRetainedGpu(approval, explicitDevice, codec) == otherChoice,
                "one account failure cannot erase another account's fault or block a different preference");
            A3TabGraphicsDiagnostic.ResetSavedGpuFault(target.AccountId);
            Check(A3TabGraphicsDiagnostic.ReadRetainedGpu(approval, automatic, codec) == firstChoice &&
                  A3TabGraphicsDiagnostic.ReadRetainedGpu(other, explicitDevice, codec) == null,
                "saving settings only resets the affected account's fault");
        }
        finally
        {
            A3TabGraphicsDiagnostic.ResetSavedGpuFault(target.AccountId);
            A3TabGraphicsDiagnostic.ResetSavedGpuFault(other.Target.AccountId);
        }
    }

    private static void TestRdpModuleRecovery()
    {
        var module = new SoulLinkRdpPlugin();
        ISoulLinkRdpGraphicsPolicy policy = module;
        Check(policy.StartupRecoveryWindow == TimeSpan.FromSeconds(3), "RDP startup grace");
        var tried = RdpRenderer.Gpu;
        foreach (var mode in new[] { RdpRenderer.CpuGfx, RdpRenderer.Bitmap })
        {
            Check(policy.NextRenderer(tried == RdpRenderer.Gpu ? RdpRenderer.Gpu : RdpRenderer.CpuGfx, tried) == mode,
                "RDP renderer order changed");
            tried |= mode;
        }
        Check(policy.NextRenderer(RdpRenderer.Bitmap, tried) == RdpRenderer.None, "RDP fallback loop");
        // Exercise the managed update guard without opening any desktop or native library.
        module.BindVerifiedPackage(AppContext.BaseDirectory);
        module.Start();
        int retired = 0;
        Task Retire() { retired++; return Task.CompletedTask; }
        using var first = module.RegisterConnection(Retire);
        using var second = module.RegisterConnection(Retire);
        Check(first != null && second != null && !module.TrySuspendForUpdate(), "busy update guard");
        first.Dispose();
        Check(!module.TrySuspendForUpdate(), "another desktop is still connected");
        second.Dispose();
        Check(module.TrySuspendForUpdate() && module.RegisterConnection(Retire) == null && retired == 0,
            "module must quiesce without terminating connections");
        module.ResumeAfterFailedUpdate();
        using var restored = module.RegisterConnection(Retire);
        Check(restored != null && retired == 0, "failed update did not restore the previous module");
        restored.Dispose();
        module.StopAsync().GetAwaiter().GetResult();
        Console.WriteLine("PASS: renderer order, busy module guard and failed update recovery");
    }

    private static void TestCpuGfx()
    {
        var session = new SameStreamSessionHint(1, 2, 3, 4);
        var proof = new CpuGfxInputProof(1, 2, 3, 5, 9, 10);
        Check(proof.Matches(session, 10), "missing complete frame");
        Check(!proof.Matches(null, 10) && !proof.Matches(session with { SessionId = 0 }, 10) &&
              !proof.Matches(session with { TransportEpoch = 2 }, 10) &&
              !proof.Matches(session with { ShareEpoch = 3 }, 10) &&
              !proof.Matches(session with { ShareId = 4 }, 10) &&
              !proof.Matches(session, 11) && !(proof with { Generation = 0 }).Matches(session, 10) &&
              !(proof with { Floor = 10 }).Matches(session, 10), "stale GFX proof accepted");
        Check(!NativeManualScope.PaintUsable(9, 10, proof.Floor, 0) &&
              !NativeManualScope.PaintUsable(11, 10, proof.Floor, 0) &&
              NativeManualScope.PaintUsable(10, 10, proof.Floor, 0), "GFX front buffer scope");
        if (Environment.GetEnvironmentVariable("SOULLINK_GFX_CHECK_ROOT") is not { Length: > 0 } root) return;
        bool staged = System.IO.File.Exists(System.IO.Path.Combine(root, "soullink_official_login.dll"));
        if (staged) TestGfxArchive(root, cpuGfx: true);
        var ordinary = new SoulLinkNativeTarget("profile-41", "绘图工作区", "User_42", "127.0.0.1", 3389, true);
        Check(A3TabGraphicsDiagnostic.SupportsGraphicsDevice(ordinary, true) &&
              A3TabGraphicsDiagnostic.HasSavedGpuPreference(ordinary, "auto") &&
              !A3TabGraphicsDiagnostic.SupportsGraphicsDevice(ordinary with { LocalDelivery = false }, true) &&
              !A3TabGraphicsDiagnostic.SupportsGraphicsDevice(ordinary with { Login = "" }, true),
              "configured local GFX scope");
        if (Environment.GetEnvironmentVariable("SOULLINK_GFX_V3_ROOT") is { Length: > 0 } v3)
            TestGfxArchive(v3, cpuGfx: true);
        if (Environment.GetEnvironmentVariable("SOULLINK_PREVIOUS_GFX_ROOT") is { Length: > 0 } previous)
            TestGfxArchive(previous, cpuGfx: false);
        if (staged) return;
        foreach (var slot in new[] { EnduranceSlot.A2, EnduranceSlot.A3 })
        {
            using var bundle = A3PinnedNativeBundle.OpenCpuGfx(root, slot);
            Check(bundle != null, $"fixed development CPU GFX ABI failed for {slot}");
            Check(bundle!.BindCpuGfxProof(0)().Published == 0, "invalid handle published a frame");
            Console.WriteLine($"CPU GFX {slot} package and ABI verified offline");
        }
    }

    private static void TestGfxArchive(string root, bool cpuGfx)
    {
        using var memory = new System.IO.MemoryStream();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] publicKey = key.ExportSubjectPublicKeyInfo();
        var signed = new List<CommunityModulePackage.SignedEntry>();
        using (var zip = new System.IO.Compression.ZipArchive(memory, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            WriteSignedEntry("plugin.dll", [0]);
            foreach (string file in System.IO.Directory.EnumerateFiles(root))
            {
                string name = A3PinnedNativeBundle.DeferredPackageDirectory + "/" + System.IO.Path.GetFileName(file);
                WriteSignedEntry(name, System.IO.File.ReadAllBytes(file));
            }
            byte[] signature = key.SignData(CommunityModulePackage.AuthorMessage(signed), HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            using var proof = zip.CreateEntry(CommunityModulePackage.AuthorProofEntry).Open();
            JsonSerializer.Serialize(proof, new { publicKey = Convert.ToBase64String(publicKey), signature = Convert.ToBase64String(signature) });

            void WriteSignedEntry(string name, byte[] bytes)
            {
                using var output = zip.CreateEntry(name).Open();
                output.Write(bytes);
                signed.Add(new(name, bytes.LongLength, Convert.ToHexStringLower(SHA256.HashData(bytes))));
            }
        }
        Check(memory.Length < CommunityModulePackage.PackageLimit - 128 * 1024, "RDP payload over budget");
        memory.Position = 0;
        using var archive = new System.IO.Compression.ZipArchive(memory);
        Check(SoulLinkRdpModule.ValidArchive(archive) && archive.Entries.Count == 10, "GFX package layout");
        var author = CommunityModulePackage.VerifyAuthor(archive, archive.GetEntry(CommunityModulePackage.AuthorProofEntry), "Fixture");
        Check(author.Fingerprint == Convert.ToHexStringLower(SHA256.HashData(publicKey)), "GFX archive author signature");
        var temp = System.IO.Directory.CreateTempSubdirectory("SoulLink-Module-");
        try
        {
            var fromVerifiedArchive = SoulLinkRdpModule.VerifiedPayload.Read(archive);
            var payload = SoulLinkRdpModule.VerifiedPayload.FromWorker(fromVerifiedArchive.ForWorker());
            Check(payload != null && SoulLinkRdpModule.VerifiedPayload.FromWorker(["not-a-digest"]) == null,
                "worker payload digest validation");
            SoulLinkRdpModule.ExtractPayload(archive, temp.FullName, payload!);
            string package = System.IO.Path.Combine(temp.FullName, A3PinnedNativeBundle.DeferredPackageDirectory);
            using (var unverified = A3PinnedNativeBundle.OpenDeferred(package, EnduranceSlot.A2))
                Check(unverified == null, "unregistered module path loaded");
            using (SoulLinkRdpModule.RegisterVerifiedPayload(package, payload!))
            {
                using (var native = A3PinnedNativeBundle.OpenDeferred(package, EnduranceSlot.A2))
                    Check(native?.VerifyDeferredAbiWithoutSocket() == true, "signed payload did not load");
                foreach (var slot in new[] { EnduranceSlot.A2, EnduranceSlot.A3 })
                {
                    using var gpu = A3PinnedNativeBundle.OpenRetainedGpu(package, slot);
                    using var cpu = A3PinnedNativeBundle.OpenCpuGfx(package, slot);
                    Check(gpu != null && (cpu != null) == cpuGfx, $"signed GFX capabilities for {slot}");
                    if (cpu != null)
                    {
                        Check(cpu.BindCpuGfxProof(0)().Published == 0, "invalid handle published a frame");
                        var readCodecs = cpu.BindCpuCodecs(0);
                        Check(readCodecs == null || readCodecs() == 0, "invalid handle returned CPU codecs");
                        if (Environment.GetEnvironmentVariable("SOULLINK_EXPECT_CPU_CODECS") == "1")
                            Check(readCodecs != null, "CPU codec telemetry export missing");
                    }
                }
                string graphics = System.IO.Path.Combine(package, "soullink_official_login_a3_gpu.dll");
                using (var tampered = System.IO.File.Open(graphics, System.IO.FileMode.Append))
                    tampered.WriteByte(0);
                using var rejected = A3PinnedNativeBundle.OpenDeferred(package, EnduranceSlot.A2);
                Check(rejected == null, "a DLL outside the selected mode did not match the signed payload");
            }
            Check(SoulLinkRdpModule.ReadVerifiedPayload(package) == null, "old module proof still registered");
        }
        finally { temp.Delete(true); }
        Console.WriteLine($"CPU GFX module compressed payload {memory.Length} bytes");
    }

    private static void TestMotionWithFixedOverlay()
    {
        var pixels = new byte[Stride * Height];
        var sweep = new BitmapSweep();
        long now = 0;
        BitmapBoundary Observe(int elapsed = 6) => sweep.Observe(pixels, Width, Height, now += elapsed);
        Observe();
        pixels.AsSpan().Fill(1);
        Check(Observe() == BitmapBoundary.Complete, "whole update delayed");
        // Several static HUD tiles precede the first motion. Include narrow pieces
        // and an unchanged center band, like a pan across a status overlay.
        foreach (int tiles in new[] { 2, 4, 16 })
        {
            for (int band = 0; band < 8; band++)
            for (int part = 0; part < tiles; part++)
            {
                if (band == 0) pixels[6 * Stride + 6 * 4]++;
                else if (band != 4)
                    for (int y = band * 32; y < (band + 1) * 32; y++)
                        pixels.AsSpan(y * Stride + part * Stride / tiles, Stride / tiles).Fill((byte)tiles);
                var result = Observe(16 / tiles);
                Check(result != BitmapBoundary.Complete && (result != BitmapBoundary.PreviousComplete || band == 0 && part == 0),
                    $"fixed overlay exposed intermediate picture at {tiles}/{band}/{part}");
            }
            Check(!sweep.Waiting(now + 126), "fixed overlay blocked the last quiet picture");
            pixels.AsSpan().Fill((byte)(tiles + 1));
            Check(Observe(130) == BitmapBoundary.Complete, "full repaint following fixed overlay");
        }
        int presented = 0;
        for (int pass = 1; pass <= 60; pass++)
        {
            pixels.AsSpan(0, Stride * 12).Fill((byte)pass);
            pixels.AsSpan(Stride * (Height - 12)).Fill((byte)pass);
            if (Observe(16) != BitmapBoundary.Building) presented++;
        }
        Check(presented >= 58, "independently animating header and footer froze the view");
        Console.WriteLine("PASS: persistent overlay, narrow tiles, independent header and footer motion");
    }

    private static void TestPartialFirstBand()
    {
        var pixels = new byte[Stride * Height];
        var sweep = new BitmapSweep();
        long now = 0;
        sweep.Observe(pixels, Width, Height, now);
        void Tile(int row, int rows, int col, int columns)
        {
            for (int y = row * 4; y < (row + rows) * 4; y++)
                pixels.AsSpan(y * Stride + col * Stride / 32, columns * Stride / 32).Fill(1);
            Check(sweep.Observe(pixels, Width, Height, ++now) == BitmapBoundary.Building,
                $"partial band exposed at {row}/{col}");
        }
        Tile(44, 4, 16, 8);
        Tile(44, 4, 24, 8);
        for (int col = 0; col < 32; col += 8) Tile(48, 8, col, 8);
        sweep.Reset();
        sweep.Observe(pixels, Width, Height, now);
        for (int col = 0; col < 32; col += 2) Tile(36, 4, col, 2);
        Check(!sweep.Waiting(now + 126), "narrow tiles did not settle");
        Console.WriteLine("PASS: clipped first band, repeated columns on distinct rows and lower narrow tiles");
    }

    private static void TestMissingBands()
    {
        var pixels = new byte[Stride * Height];
        var sweep = new BitmapSweep();
        long now = 0;
        BitmapBoundary Next() => sweep.Observe(pixels, Width, Height, now += 10);
        Next();
        pixels.AsSpan(0, 224 * Stride).Fill(1);
        Next();
        for (int y = 224; y < Height; ++y)
        {
            pixels.AsSpan(y * Stride, 3 * Stride / 8).Fill(1);
            pixels.AsSpan(y * Stride + 5 * Stride / 8, 3 * Stride / 8).Fill(1);
        }
        Check(Next() == BitmapBoundary.Building, "bottom corners hid missing center");
        pixels.AsSpan(224 * Stride).Fill(1);
        Check(Next() == BitmapBoundary.Complete, "last center tile did not release frame");
        pixels.AsSpan(0, 32 * Stride).Fill(2);
        Next();
        pixels.AsSpan(112 * Stride, 80 * Stride).Fill(2);
        Next();
        pixels.AsSpan(0, 32 * Stride).Fill(3);
        Check(Next() == BitmapBoundary.Building, "repeated head promoted incomplete middle");
    }

    private static void TestSweep()
    {
        var pixels = new byte[Stride * Height];
        var sweep = new BitmapSweep();
        long now = 0;
        void Observe() => sweep.Observe(pixels, Width, Height, now);
        Observe();
        for (int revision = 1; revision < 55; revision++)
        {
            // Slow sweeps span multiple 42 ms display windows. Nothing can promote an intermediate band.
            int ms = 2 + revision % 37;
            for (int band = 0; band < 8; band++)
            {
                now += ms;
                pixels.AsSpan(band * Stride * 32, Stride * 32).Fill((byte)revision);
                Observe();
                Check(sweep.Waiting(now + ms) == (band != 7), $"premature raster at {revision}/{band}");
            }
        }
        now += 10;
        pixels.AsSpan(0, 12 * Stride).Fill(88);
        Observe();
        Check(sweep.Waiting(now + 42) && !sweep.Waiting(now + 126), "quiet flush");
        now += 160;
        pixels.AsSpan(0, 192 * Stride).Fill(91);
        Observe();
        pixels.AsSpan(192 * Stride).Fill(91);
        pixels.AsSpan(0, 16 * Stride).Fill(92);
        now += 10;
        Check(sweep.Observe(pixels, Width, Height, now) == BitmapBoundary.Building && sweep.Waiting(now),
            "tail and next head in one update must not promote the unfinished previous image");
        for (int i = 0; i < 12; ++i)
        {
            now += 10;
            pixels[122 * Stride + 6 * 4]++;
            Observe();
        }
        Check(!sweep.Waiting(now), "a moving caret held a partial update indefinitely");
        pixels.AsSpan(0, 224 * Stride).Fill(99);
        now += 12;
        Observe();
        for (int y = 224; y < Height; ++y)
            pixels.AsSpan(y * Stride + Stride / 2, Stride / 2).Fill(99);
        now += 12;
        Check(sweep.Observe(pixels, Width, Height, now) == BitmapBoundary.Building, "bottom right before left");
        pixels.AsSpan(224 * Stride).Fill(99);
        now += 12;
        Check(sweep.Observe(pixels, Width, Height, now) == BitmapBoundary.Complete, "bottom left completed tail");
        pixels.AsSpan(0, 128 * Stride).Fill(100);
        now += 12;
        Observe();
        pixels.AsSpan(192 * Stride).Fill(100);
        now += 12;
        Check(sweep.Observe(pixels, Width, Height, now) == BitmapBoundary.Building, "missing middle strip");
        pixels.AsSpan(128 * Stride, 64 * Stride).Fill(100);
        now += 12;
        Check(sweep.Observe(pixels, Width, Height, now) == BitmapBoundary.Complete, "delayed middle strip");
        Console.WriteLine("PASS: 54 raster sweeps, quiet flush, split poll, cursor noise, reordered tiles and missing middle");
    }

    private static Action Drain(WpfFramePresenter presenter) => typeof(WpfFramePresenter)
        .GetMethod("Drain", BindingFlags.NonPublic | BindingFlags.Instance)!.CreateDelegate<Action>(presenter);

    private static void TestPresentation(bool leased)
    {
        var image = new Image();
        // A test process stall must not simulate a quiet network between two tiles.
        long now = 0;
        using var presenter = new WpfFramePresenter(image) { BitmapClock = () => now };
        var scope = presenter.BindPresentation(new object(), 1);
        presenter.SetBitmapCoalescing(scope, true);
        var drain = Drain(presenter);
        var attempt = new EnduranceAttempt(EnduranceSlot.A2, Guid.NewGuid());
        byte[] current = new byte[Stride * Height], visible = new byte[current.Length], good = new byte[current.Length];
        using var pool = new DevSustainFrameBuffers(current.Length + 48);
        long revision = 0;
        void Post()
        {
            ++revision;
            now += 4;
            if (!leased)
            {
                Check(presenter.PostCompleted(scope, revision, Width, Height, Stride, current), "staging failed");
                return;
            }
            var lease = pool.Rent(null, DevCopyMode.Normal) ?? throw new Exception("decoder pool exhausted");
            current.CopyTo(lease.Data, 48);
            using var frame = new EnduranceFrame(attempt, revision, Width, Height, lease, 48, DevCopyMode.Normal, null);
            Check(presenter.PostLeased(scope, frame), "queue rejected lease");
        }
        void Render(string point)
        {
            drain();
            ((BitmapSource)image.Source).CopyPixels(visible, Stride, 0);
            Check(visible.AsSpan().SequenceEqual(good), "mixed screen at " + point);
        }
        Post(); Render("start");
        for (int pass = 1; pass <= 32; pass++)
        {
            // A high-contrast horizontally scrolling scene delivered in rectangular tiles.
            for (int band = 0; band < 8; band++)
            for (int tile = 0; tile < 2; tile++)
            {
                for (int y = band * 32; y < (band + 1) * 32; y++)
                for (int x = tile * Width / 2; x < (tile + 1) * Width / 2; x++)
                {
                    int i = Stride * y + x * 4;
                    current[i] = (byte)((x + pass * 47) % 239);
                    current[i+1] = (byte)((x + y + pass * 13) % 241);
                    current[i+2] = (byte)pass;
                    current[i+3] = 255;
                }
                Post();
                if (band == 7 && tile == 1) current.CopyTo(good,0);
                else Render($"scroll {pass}/{band}/{tile}");
            }
            // Do not paint yet. The top of the next cycle must not displace this complete revision.
            current.AsSpan(0, Stride * 16).Fill((byte)(128 + pass));
            Post();
            Render("next top");
            Check(presenter.VisibleRevision(scope) == revision-1, "premature revision exposed to input");
            Check(presenter.HasPendingPaint(scope), "pending sweep lost");
            current.AsSpan().Fill((byte)(180 + pass));
            Post(); current.CopyTo(good,0); Render("solid");
        }
        Check(presenter.StagingAllocations <= (leased ? 0 : 2), "staging buffers must be bounded");
        var counts = presenter.ReadPaintCounts();
        Check(counts.Commits == 65 && counts.Held == 32 * 16 && counts.Quiet == 0,
            $"unexpected bitmap commit counts {counts}");
        current.AsSpan(0, 96 * Stride).Fill(50);
        Post();
        presenter.SetPresentationVisible(scope,false);
        presenter.SetBitmapCoalescing(scope,false);
        presenter.SetPresentationVisible(scope,true);
        presenter.SetBitmapCoalescing(scope,true);
        Render("hidden mid-sweep");
        Check(!presenter.HasPendingPaint(scope), "unfinished sweep promoted on tab switch");
        current.AsSpan().Fill(49);
        Post(); current.CopyTo(good,0); Render("restored baseline");
        current.AsSpan(0, 96 * Stride).Fill(50);
        Post();
        presenter.SetForegroundFrozen(scope,true);
        Check(!presenter.HasPendingPaint(scope) && presenter.ReadManualPresented(scope) == null, "pending paint survived freeze");
        Render("frozen");
        presenter.SetForegroundFrozen(scope,false);
        presenter.SetPresentationVisible(scope,true);
        current.AsSpan().Fill(51);
        Post(); current.CopyTo(good,0); Render("resumed");
        current.AsSpan(0, 32 * Stride).Fill(15);
        Post();
        now += 35;
        Render("still receiving");
        now += 100;
        current.CopyTo(good,0);
        Render("quiet desktop");
        Check(presenter.ReadPaintCounts().Quiet == 1, "quiet desktop did not settle");
        current.AsSpan(0, 210 * Stride).Fill(52);
        Post();
        presenter.EndPresentation(scope);
        drain();
        Check(image.Source == null, "ended view still has pixels");
        using var a = pool.Rent(null, DevCopyMode.Normal);
        using var b = pool.Rent(null, DevCopyMode.Normal);
        using var c = pool.Rent(null, DevCopyMode.Normal);
        Check(a != null && b != null && c != null, "lease leak on exit");
        Console.WriteLine($"PASS: CPU {(leased ? "lease" : "stage")} 32 tile scrolls, next-head overlap, freeze, resume, shutdown");
    }

    private static void CheckFallback()
    {
        var image = new Image();
        using var presenter = new WpfFramePresenter(image, writeLeasedPixels: (_,_,_,_,_) => throw new InvalidOperationException());
        var scope = presenter.BindPresentation(new object(), 1);
        presenter.SetBitmapCoalescing(scope, true);
        using var pool = new DevSustainFrameBuffers(Stride * Height + 48);
        var lease = pool.Rent(null, DevCopyMode.Normal)!;
        lease.Data.AsSpan(48).Fill(80);
        using var frame = new EnduranceFrame(new(EnduranceSlot.A2, Guid.NewGuid()),1,Width,Height,lease,48,DevCopyMode.Normal,null);
        Check(presenter.PostLeased(scope, frame), "leased retry setup");
        byte[] pixels = new byte[Stride * Height];
        pixels.AsSpan().Fill(80);
        pixels.AsSpan(0, 128 * Stride).Fill(25);
        Check(presenter.PostCompleted(scope,2,Width,Height,Stride,pixels), "pending before fallback");
        var drain = Drain(presenter);
        drain(); drain();
        ((BitmapSource)image.Source).CopyPixels(pixels, Stride, 0);
        Check(pixels.AsSpan().IndexOfAnyExcept((byte)80) < 0, "fallback aliased the pending raster");
        Check(presenter.VisibleRevision(scope)==1 && presenter.HasPendingPaint(scope), "fallback revision");
        Console.WriteLine("PASS: failed lease blit retries without overwriting a different pending raster");
    }

    private static void TestBlockedWpfPaint(bool leased)
    {
        using var writing = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var block = true;
        int commits = 0;
        void Blit(WriteableBitmap bitmap, Int32Rect rectangle, byte[] bytes, int stride, int offset)
        {
            if (block)
            {
                block = false;
                writing.Set();
                Check(release.Wait(TimeSpan.FromSeconds(3)), "frame receive waited on the WPF blit");
                Check(bytes.AsSpan(offset).IndexOfAnyExcept((byte)21) < 0, "in-flight pixels were overwritten");
            }
            bitmap.WritePixels(rectangle, bytes, stride, offset);
        }

        var image = new Image();
        using var presenter = new WpfFramePresenter(image, (bitmap, rectangle, bytes, stride) => Blit(bitmap, rectangle, bytes, stride, 0),
            visualCommit: (_, _, _, _, _) => commits++, writeLeasedPixels: Blit);
        var owner = new object();
        var scope = presenter.BindPresentation(owner, 1);
        using var canvas = new NativeTabPresentation(image, _ => { }, () => presenter.VisibleRevision(scope) ?? 0,
            () => presenter.NativeCommits, () => presenter.HasPendingPaint(scope));
        canvas.SetViewportVisible(true);
        var attempt = new EnduranceAttempt(EnduranceSlot.A2, Guid.NewGuid());
        using var pool = new DevSustainFrameBuffers(Stride * Height + NativeHeader);
        void Receive(long revision, byte value)
        {
            Check(canvas.PlanPoll().Visible, "visible canvas did not request a destination");
            var lease = pool.Rent(null, DevCopyMode.Normal) ?? throw new InvalidOperationException("raster pool exhausted");
            lease.Data.AsSpan(NativeHeader).Fill(value);
            using var frame = new EnduranceFrame(attempt, revision, Width, Height, lease, NativeHeader, DevCopyMode.Normal, null);
            canvas.Accept(new EndurancePoll(attempt, EndurancePollKind.NewFrame, frame, NamedLogin: true), candidate =>
            {
                Check(leased ? presenter.PostLeased(scope, candidate) :
                    presenter.PostCompleted(scope, revision, Width, Height, Stride, candidate.Packet[NativeHeader..]),
                    "presenter rejected the latest complete snapshot");
                return true;
            });
        }

        Receive(1, 21);
        var worker = Task.Run(() =>
        {
            try
            {
                Check(writing.Wait(TimeSpan.FromSeconds(3)), "WPF did not start the blit");
                for (int revision = 2; revision < 10; revision++) Receive(revision, (byte)(revision + 20));
                Check(presenter.VisibleRevision(scope) == null && presenter.HasPendingPaint(scope),
                    "an enqueued revision counted as presented");
                canvas.Dispose();
                Check(presenter.EndPresentation(scope) && presenter.ReadManualPresented(scope) == null,
                    "presenter did not retire during a blocked blit");
                using var first = pool.Rent(null, DevCopyMode.Normal);
                using var second = pool.Rent(null, DevCopyMode.Normal);
                using var third = pool.Rent(null, DevCopyMode.Normal);
                Check(first != null && second != null && (third == null) == leased,
                    "retirement released an in-flight lease or kept a queued lease");
            }
            finally { release.Set(); }
        });
        Drain(presenter)();
        worker.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        Check(image.Source == null && commits == 0 && !presenter.IsCurrent(scope), "retired paint was published");
        using var a = pool.Rent(null, DevCopyMode.Normal);
        using var b = pool.Rent(null, DevCopyMode.Normal);
        using var c = pool.Rent(null, DevCopyMode.Normal);
        Check(a != null && b != null && c != null, "dispatcher did not release the remaining lease");

        var replacement = presenter.BindPresentation(owner, 2);
        var pixels = new byte[Stride * Height];
        pixels.AsSpan().Fill(120);
        Check(presenter.PostCompleted(replacement, 1, Width, Height, Stride, pixels), "new share rejected its first frame");
        Drain(presenter)();
        ((BitmapSource)image.Source).CopyPixels(pixels, Stride, 0);
        Check(commits == 1 && presenter.ReadManualPresented(replacement)?.Painted == 1 &&
            pixels.AsSpan().IndexOfAnyExcept((byte)120) < 0, "old paint leaked into the replacement share");
        Console.WriteLine($"PASS: blocked WPF {(leased ? "lease" : "stage")} allows polling, queuing and retirement");
    }

    // CPU GFX takes visibility from the destination and publishes only sequences above
    // the caller's watermark. A hidden poll retires the current input proof.
    private sealed class RetainedCpuDesktop : IDevSustainOutputNative, ICpuGfxInput,
        IExactWindowsSessionHint, IDevSustainManualWriter
    {
        public bool RequiresGfxProof { get; init; } = true;
        public bool HasManualWriter => true;
        public SameStreamSessionHint? ReadWindowsSessionHint() => new(1, 2, 3, 4);
        public CpuGfxInputProof InputProof { get; private set; }
        internal ulong Sequence = 1, Published, Floor;
        internal bool Visible;
        internal readonly List<NativeManualAction> Sent = [];
        public uint WriteInput(in NativeManualRequest input)
        {
            Sent.Add((NativeManualAction)input.Action);
            return 0;
        }
        public DevSustainReply Poll(byte[] output, ulong afterSequence, uint waitMs) =>
            throw new InvalidOperationException("CPU worker must use output control");
        public DevNativeOutputReply PollOutput(byte[] output, ulong afterSequence, uint waitMs, uint intent)
        {
            var reply = new DevSustainReply { Stop = 2, Notice = 1, Transport = 1, ShareEpoch = 2,
                Share = 3, SurfaceSequence = Sequence };
            Visible = output != null;
            if (!Visible) Floor = Sequence;
            else if (Sequence > Math.Max(afterSequence, Published))
            {
                using var header = new BinaryWriter(new MemoryStream(output));
                header.Write("SLF1"u8);
                header.Write((ushort)1);
                header.Write((ushort)NativeHeader);
                header.Write((ushort)Width);
                header.Write((ushort)Height);
                header.Write(Stride);
                header.Write(Stride * Height);
                header.Write(reply.Share);
                header.Write(reply.Transport);
                header.Write(reply.ShareEpoch);
                header.Write(Sequence);
                reply.Stop = 1;
                reply.FrameBytes = (uint)output.Length;
                reply.PublishedSequence = Published = Sequence;
            }
            InputProof = Visible && Published > Floor ? new(1, 2, 3, 1, Floor, Published) : default;
            return new() { Sustain = reply };
        }
        public void Dispose() { }
    }

    private static void TestReducedCpuInput()
    {
        var attempt = new EnduranceAttempt(EnduranceSlot.A2, Guid.NewGuid());
        var desktop = new RetainedCpuDesktop();
        var session = new DevSustainSession(attempt, desktop, Width, Height);
        var gate = new NativeManualInputController(attempt.Id);
        ulong painted = 0;
        NativeManualScope? Current() => session.ReadManualScope(1, painted);
        void Poll(bool copy, bool reduced, bool pause = false)
        {
            var result = session.ReadNextAsync(new(copy, (long)painted, Coalescing: reduced,
                RequestsRemotePause: pause), default).Result;
            using var frame = result.Frame;
            Check(result.Kind != EndurancePollKind.Ended && (frame != null) == copy, "unexpected CPU frame");
            if (frame != null) painted = (ulong)frame.Revision;
            Check(gate.Pump(Current, session), "manual pump failed");
        }
        try
        {
            Poll(true, false);
            desktop.Sequence++;
            Poll(false, true);
            Check(desktop.Visible && desktop.Published == 1 && gate.Inspect(Current()) == NativeManualCondition.Locked,
                "visible reduced CPU poll lost takeover readiness or copied a skipped frame");
            Check(gate.Unlock(Current().Value) && gate.Pump(Current, session), "reduced CPU takeover");
            desktop.Sequence++;
            Poll(false, true);
            Check(gate.Inspect(Current()) == NativeManualCondition.Taken &&
                gate.Enqueue(Current().Value, new(NativeManualAction.Move, X:1)) &&
                gate.Enqueue(Current().Value, new(NativeManualAction.KeyDown, 30)) &&
                gate.Enqueue(Current().Value, new(NativeManualAction.KeyUp, 30)), "grant lost between paints");
            Poll(false, true);
            Poll(true, false);
            Check(painted == 3 && gate.Inspect(Current()) == NativeManualCondition.Taken &&
                desktop.Sent.SequenceEqual([NativeManualAction.Probe, NativeManualAction.Unlock,
                    NativeManualAction.Move, NativeManualAction.KeyDown, NativeManualAction.KeyUp]), "CPU input or latest frame lost");
            Poll(false, false);
            Check(!desktop.Visible && Current() == null && desktop.Sent[^1] == NativeManualAction.Relock,
                "genuinely hidden CPU view retained input");
            Poll(false, true);
            Check(Current() == null, "skipped poll reauthorized a hidden frame");
            desktop.Sequence++;
            Poll(true, false);
            Check(gate.Inspect(Current()) == NativeManualCondition.Locked, "fresh frame reused old grant");
            Poll(false, true, pause: true);
            Check(!desktop.Visible && Current() == null, "remote pause retained CPU input during coalescing");
        }
        finally { session.DisposeAsync().GetAwaiter().GetResult(); }
        var bitmap = new RetainedCpuDesktop { RequiresGfxProof = false };
        var legacy = new DevSustainSession(attempt, bitmap, Width, Height);
        try
        {
            _ = legacy.ReadNextAsync(new(false, 0, Coalescing:true), default).Result;
            Check(!bitmap.Visible && bitmap.Published == 0, "bitmap pacing changed");
        }
        finally { legacy.DisposeAsync().GetAwaiter().GetResult(); }
        Console.WriteLine("PASS reduced CPU GFX takeover, skipped paints, hidden relock, fresh proof and bitmap pacing");
    }

    // Simulate the quiet desktop case: input arrives just after a read begins.
    // The real controller and sustained session run on one owner, without live input.
    private sealed class QuietDesktop : IDevSustainOwnedNative, IExactNativeManualInput
    {
        internal Action OnRead;
        internal uint Wait;
        internal readonly List<NativeManualAction> Sent = [];
        internal readonly List<double> QueueMs = [];
        private long _begin;
        public bool SupportsVerifiedManualInput => true;
        public NativeManualScope? ReadManualScope(long presenterEpoch, ulong painted) => null;
        public DevSustainReply Poll(byte[] output, ulong afterSequence, uint waitMs)
        {
            Wait = waitMs;
            _begin = Stopwatch.GetTimestamp();
            OnRead();
            Thread.Sleep((int)waitMs);
            return new() { Stop = 2, Transport = 1, ShareEpoch = 1, Share = 1 };
        }
        public uint WriteManualInput(in NativeManualRequest input)
        {
            var action = (NativeManualAction)input.Action;
            if (action == NativeManualAction.KeyDown) QueueMs.Add(Stopwatch.GetElapsedTime(_begin).TotalMilliseconds);
            Sent.Add(action);
            return 0;
        }
        public void Dispose() { }
    }

    private static void TestManualInputQueue()
    {
        foreach (int timeout in new[] { 0, 19, 20, 101 })
        {
            var attempt = new EnduranceAttempt(EnduranceSlot.A2, Guid.NewGuid());
            var scope = new NativeManualScope(attempt.Id, 1, 1, 1, Width, Height, 1, 1);
            var desk = new QuietDesktop();
            bool clipboard = false;
            var gate = new NativeManualInputController(attempt.Id, manualPollTimeout: TimeSpan.FromMilliseconds(timeout))
                { ClipboardAccess = active => clipboard = active };
            Check(gate.Pump(() => scope, desk) && gate.PollWaitMs(true) == 100 && gate.Unlock(scope) &&
                  !clipboard && gate.Pump(() => scope, desk) && clipboard, "clipboard only after acknowledged manual takeover");
            uint budget = timeout == 20 ? 20u : 100u;
            Check(gate.PollWaitMs(false) == 100 && gate.PollWaitMs(true) == budget, "hidden or unsupported wait");
            if (timeout is 0 or 20)
            {
                var session = new DevSustainSession(attempt, desk, Width, Height);
                desk.OnRead = () => Check(gate.Enqueue(scope, new(NativeManualAction.KeyDown, 30)) &&
                    gate.Enqueue(scope, new(NativeManualAction.KeyUp, 30)) &&
                    gate.Enqueue(scope, new(NativeManualAction.Move, X:1)) &&
                    gate.Enqueue(scope, new(NativeManualAction.Move, X:2)), "enqueue while reading");
                try
                {
                    for (int i = 0; i < 5; i++)
                    {
                        var plan = new EndurancePresentation(true, 1, PollWaitMs:gate.PollWaitMs(true));
                        var receipt = session.ReadNextAsync(plan, CancellationToken.None).GetAwaiter().GetResult();
                        Check(receipt.Kind == EndurancePollKind.Waiting && desk.Wait == budget, "wrong native read budget");
                        desk.Sent.Clear();
                        Check(gate.Pump(() => scope, desk) && desk.Sent.SequenceEqual(new[] {
                            NativeManualAction.KeyDown, NativeManualAction.KeyUp, NativeManualAction.Move }),
                            "lost release or replayed stale motion");
                    }
                }
                finally { session.DisposeAsync().GetAwaiter().GetResult(); }
                Console.WriteLine($"PASS: simulated quiet poll budget={budget}ms key queue median={desk.QueueMs.Order().ElementAt(2):F1}ms");
            }
            desk.Sent.Clear();
            Check(gate.Enqueue(scope, new(NativeManualAction.ButtonDown, 1)) &&
                gate.Pump(() => null, desk) && !clipboard && gate.PollWaitMs(true) == 100 &&
                desk.Sent.SequenceEqual(new[] { NativeManualAction.Relock }), "input survived loss of focus");
        }
    }

    private sealed class PausedReceiver : IDevEnduranceSession
    {
        public EnduranceAttempt Attempt { get; } = new(EnduranceSlot.A2, Guid.NewGuid());
        internal readonly TaskCompletionSource Reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<EndurancePoll> Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Retired, Released;
        public ValueTask<EndurancePoll> ReadNextAsync(CancellationToken ct)
        {
            Reading.TrySetResult();
            return new(Reply.Task); // Simulate an IPC operation stuck despite cancellation.
        }
        public ValueTask RetireWorker()
        {
            Interlocked.Increment(ref Retired);
            Reply.TrySetResult(new(Attempt, EndurancePollKind.Ended, Stop:6));
            return ValueTask.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            Check(Reply.Task.IsCompleted, "worker was released during its pending call");
            Interlocked.Increment(ref Released);
            return ValueTask.CompletedTask;
        }
    }

    private static void TestCpuTransportRetirement()
    {
        var target = new SoulLinkNativeTarget("test", "test", "test", "127.0.0.1", 3389, true);
        var approval = new NativeTabApproval(target, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new string('a', 64),
            false, new(Width, Height));
        foreach (bool stalled in new[] { false, true })
        {
            var mount = new ContentControl();
            var receiver = new PausedReceiver();
            var peer = new NativePeerProof(approval, receiver.Attempt.Id, approval.PeerSha256);
            using var first = new EnduranceFrame(receiver.Attempt, 1, Width, Height, new byte[Stride * Height]);
            var connection = new NativeDeferredFrameConnection(mount, peer, approval.Requested, receiver, first,
                cpuGfx:true, retireWorker:receiver.RetireWorker,
                expectedWindowsLogin:stalled ? new RdpSessionOperation.Session(9, "test", 123, 2, "test", "Disc") : null);
            Check(receiver.Reading.Task.Wait(2000), "receiver did not poll");
            if (stalled)
            {
                ((NativeRdpFrameViewport)mount.Content).CommitInitialFrame!();
                Check(NativeTabPresentation.TryRead(mount) is { PaintedFrames: 0 },
                    "hidden CPU commit bypassed same-stream login verification");
            }
            if (!stalled)
            {
                receiver.Reply.SetResult(new(receiver.Attempt, EndurancePollKind.Ended, Stop:6));
                Check(connection.Disconnected.Wait(2000) && connection.Disconnected.Result == NativeTabDisconnect.TransportLost,
                    "disconnect required a responsive WPF dispatcher");
            }
            var closing = Task.Run(async () => await connection.DisposeAsync());
            // Do not dispatch UI messages until worker teardown is complete.
            Check(SpinWait.SpinUntil(() => Volatile.Read(ref receiver.Released) == 1, 6000),
                "waiting for WPF prevented CPU worker retirement");
            var timeout = Stopwatch.StartNew();
            while (!closing.IsCompleted && timeout.ElapsedMilliseconds < 2000)
                mount.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.ContextIdle, new Action(() => { }));
            closing.WaitAsync(TimeSpan.FromSeconds(1)).GetAwaiter().GetResult();
            Check(receiver.Retired == (stalled ? 1 : 0) && mount.Content == null && receiver.Released == 1,
                "unexpected worker stop or mounted viewport after retirement");
        }
        Console.WriteLine("PASS: normal and stalled CPU worker retirement while the dispatcher is blocked");
    }

    private static void TestCompositorBusy()
    {
        int locks = 0;
        using var presenter = new WpfFramePresenter(new Image())
        {
            TryLockBitmap = bitmap => ++locks != 3 && bitmap.TryLock(new Duration(TimeSpan.Zero))
        };
        var scope = presenter.BindPresentation(new object(), 1);
        var drain = Drain(presenter);
        var data = new byte[Stride * Height];
        for (int revision = 1; revision <= 3; ++revision)
        {
            Check(presenter.PostCompleted(scope, revision, Width, Height, Stride, data), "busy compositor submit");
            drain();
        }
        Check(locks == 3 && presenter.VisibleRevision(scope) == 2 && presenter.HasPendingPaint(scope),
            "busy compositor must retain the last good front and one pending candidate");
        drain();
        Check(locks == 4 && presenter.VisibleRevision(scope) == 3 && !presenter.HasPendingPaint(scope),
            "a static desktop resumes the blocked frame without needing new input");
        Console.WriteLine("PASS: busy compositor defers without blocking WPF or losing the last frame");
    }

    private static void TestBlockedCanvasUpdate()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var canvas = new NativeTabPresentation(new object(), _ =>
        {
            entered.Set();
            Check(release.Wait(TimeSpan.FromSeconds(3)), "frame receive waited on the WPF canvas callback");
        }, () => 0, () => 0, () => false);
        var worker = Task.Run(() =>
        {
            try
            {
                Check(entered.Wait(TimeSpan.FromSeconds(3)), "canvas callback did not start");
                Check(canvas.PlanPoll().Visible, "waking the canvas did not publish its receive plan");
                canvas.Dispose();
                Check(!canvas.PlanPoll().Visible, "retired canvas still requested a destination");
            }
            finally { release.Set(); }
        });
        canvas.SetViewportVisible(true);
        worker.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        Console.WriteLine("PASS: blocked canvas update allows polling and retirement");
    }

    private static void TestRetireDuringImageSourceChange()
    {
        var image = new Image();
        using var presenter = new WpfFramePresenter(image);
        var scope = presenter.BindPresentation(new object(), 1);
        var source = DependencyPropertyDescriptor.FromProperty(Image.SourceProperty, typeof(Image));
        bool retired = false;
        void Retire(object sender, EventArgs args)
        {
            if (image.Source == null || retired) return;
            retired = Task.Run(() => presenter.EndPresentation(scope))
                .WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        }
        source.AddValueChanged(image, Retire);
        try
        {
            Check(presenter.PostCompleted(scope, 1, Width, Height, Stride, new byte[Stride * Height]),
                "source change test rejected its first frame");
            Drain(presenter)();
            Check(retired && image.Source == null && presenter.NativeCommits == 0 && presenter.ReadManualPresented(scope) == null,
                "retired image source was published");
        }
        finally { source.RemoveValueChanged(image, Retire); }
        Console.WriteLine("PASS: retirement during Image.Source assignment clears the source before presentation");
    }

    // Only the test child receives a writable duplicate. The host keeps the mapping read-only.
    internal static int WriteMappedSlots()
    {
        if (!Console.IsInputRedirected || !long.TryParse(Console.ReadLine(), out long handle)) return 1;
        using var writer = NativeRdpWorkerRaster.Receive(handle, new(Width, Height), 3);
        if (!long.TryParse(Console.ReadLine(), out long wakeHandle)) return 3;
        using (var wake = NativeRdpWorkerInputWake.Receive(wakeHandle))
        using (var received = new AutoResetEvent(false))
        using (var listener = wake.Subscribe(() => received.Set()))
        {
            Console.WriteLine("listening");
            for (int i = 0; i < WakeChecks; i++)
            {
                if (!received.WaitOne(TimeSpan.FromSeconds(3))) return 4;
                Console.WriteLine("awake");
            }
        }
        var packet = new byte[writer.Capacity];
        while (Console.ReadLine() is {} line)
        {
            var poll = NativeRdpWorkerWire.Unpack<NativeRdpBitmapPoll>(Convert.FromBase64String(line));
            if (!poll.ValidFor(writer.Slots)) return 2;
            if (poll.Copy != 0)
            {
                Array.Fill(packet, checked((byte)poll.After));
                Marshal.Copy(packet, 0, writer.WriteSlot((int)poll.Copy - 1), packet.Length);
            }
            Console.WriteLine(poll.Copy);
        }
        return 0;
    }

    private const int WakeChecks = 12;

    private static void TestInputWake(Process child, StreamWriter input)
    {
        using var wake = new NativeRdpWorkerInputWake();
        input.WriteLine(wake.DuplicateFor(child.SafeHandle));
        string Read() => child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
        Check(Read() == "listening", "input wake subscription");
        var scope = new NativeManualScope(Guid.NewGuid(), 1, 1, 1, Width, Height, 1, 1);
        var desk = new QuietDesktop();
        var gate = new NativeManualInputController(scope.Attempt, manualPollTimeout:TimeSpan.FromMilliseconds(20));
        gate.AttachInputWake(wake.Signal);
        Check(gate.Pump(() => scope, desk) && gate.Unlock(scope) && Read() == "awake" &&
            gate.Pump(() => scope, desk) && gate.PollWaitMs(true) == 100, "wake takeover or idle budget");
        var timings = new List<double>();
        for (int i = 0; i < WakeChecks - 2; i++)
        {
            var start = Stopwatch.GetTimestamp();
            Check(gate.Enqueue(scope, new(NativeManualAction.Move, X:1)) &&
                gate.Enqueue(scope, new(NativeManualAction.Move, X:2)) && Read() == "awake", "input did not wake child");
            timings.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            desk.Sent.Clear();
            Check(gate.Pump(() => scope, desk) && desk.Sent.SequenceEqual(new[] { NativeManualAction.Move }),
                "pointer burst was not coalesced");
        }
        gate.Relock();
        Check(Read() == "awake" && gate.Pump(() => null, desk) && desk.Sent.Last() == NativeManualAction.Relock,
            "release did not wake child");
        Console.WriteLine($"PASS: cross-process input wake, including child acknowledgement, median={timings.Order().ElementAt(timings.Count/2):F2}ms");
    }

    private static void TestMappedWire()
    {
        var old = System.Text.Json.JsonSerializer.Deserialize<NativeRdpWorkerStarted>("{}");
        Check(old.RasterSlots == 1 && !old.InputWake, "old worker reply must use single slot and regular polling");
        var current = old with { RasterSlots = 3, Output = true, CpuGfx = true, InputWake = true };
        var reply = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(current);
        Check(new NativeRdpWorkerMessage(0, reply).ReadJson<NativeRdpWorkerStarted>() == current,
            "mapped CPU GFX reply lost its slot negotiation");
        var request = new NativeRdpBitmapPoll(1, 20, 0, 3);
        Check(NativeRdpWorkerWire.Pack(request).Length == 24 && request.ValidFor(3) && !request.ValidFor(1) &&
            !(request with { Copy = 4 }).ValidFor(3) && !(request with { Intent = 1 }).ValidFor(3) &&
            !(request with { Wait = 19 }).ValidFor(3) && !(request with { Wait = 101 }).ValidFor(3),
            "invalid worker slot, intent or wait accepted");
        var gpu = new NativeRdpGpuPoll(1, 0, 20);
        var gpuBytes = NativeRdpWorkerWire.Pack(gpu);
        Check(gpuBytes.Length == 16 && NativeRdpWorkerWire.Unpack<NativeRdpGpuPoll>(gpuBytes) == gpu &&
            gpu.Valid && (gpu with { Wait = 100 }).Valid && !(gpu with { Wait = 19 }).Valid &&
            !(gpu with { Wait = 101 }).Valid && !(gpu with { Intent = 3 }).Valid,
            "GPU poll lost the foreground wait or accepted an invalid request");
        using var reader = NativeRdpWorkerRaster.Create(new(Width, Height), 3);
        using var pool = new DevSustainFrameBuffers(reader.Capacity, reader);
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
        };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(BitmapPresentationCheck).Assembly.Location);
        start.ArgumentList.Add("--bitmap-slot-child");
        using var child = Process.Start(start)!;
        using var input = child.StandardInput;
        input.WriteLine(reader.DuplicateFor(child.SafeHandle));
        TestInputWake(child, input);
        void Poll(uint destination, byte marker)
        {
            var poll = new NativeRdpBitmapPoll(marker, 20, 0, destination);
            input.WriteLine(Convert.ToBase64String(NativeRdpWorkerWire.Pack(poll)));
            Check(child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult()
                == destination.ToString(), "child did not acknowledge the requested slot");
        }
        using var first = pool.Rent(null, DevCopyMode.Normal)!;
        using var second = pool.Rent(null, DevCopyMode.Normal)!;
        Poll((uint)first.Slot + 1, 31);
        Poll((uint)second.Slot + 1, 65);
        for (byte i = 1; i <= 64; ++i)
        {
            using var latest = pool.Rent(null, DevCopyMode.Normal)!;
            Poll((uint)latest.Slot + 1, i);
            Poll(0, 255);
            Check(latest.Bytes.IndexOfAnyExcept(i) < 0 && first.Bytes.IndexOfAnyExcept((byte)31) < 0 &&
                second.Bytes.IndexOfAnyExcept((byte)65) < 0, "worker overwrote a held or hidden raster");
        }
        input.Close();
        Check(child.WaitForExit(3000) && child.ExitCode == 0, "mapped writer did not exit cleanly");
        Check(first.Bytes.IndexOfAnyExcept((byte)31) < 0, "worker exit invalidated a held frame");
        Console.WriteLine("PASS: worker poll layout, legacy reply, cross-process mapped writes and no-copy polls");
    }

    private static void TestMappedSlots()
    {
        const int slots = 3;
        var size = new DevRdpRasterSize(Width, Height);
        using var process = Process.GetCurrentProcess();
        using var reader = NativeRdpWorkerRaster.Create(size, slots);
        using var writer = NativeRdpWorkerRaster.Receive(reader.DuplicateFor(process.SafeHandle), size, slots);
        using var pool = new DevSustainFrameBuffers(reader.Capacity, reader);
        var copies = new DevCopyAccounting();
        DevSustainFrameBuffers.Lease Rent() => pool.Rent(copies, DevCopyMode.Normal)
            ?? throw new InvalidOperationException("mapped slot unavailable");

        using var first = Rent();
        using var second = Rent();
        using var third = Rent();
        Check(new[] { first.Slot, second.Slot, third.Slot }.Order().SequenceEqual(new[] { 0, 1, 2 }),
            "three held leases must own distinct slots within bounds");
        using var fourth = pool.Rent(copies, DevCopyMode.Normal);
        Check(fourth == null && copies.Read(DevCopyMode.Normal).Allocations == 0,
            "full mapped pool must apply backpressure without allocating managed rasters");

        var packet = new byte[NativeHeader + Stride * Height];
        void WriteSlot(DevSustainFrameBuffers.Lease lease, byte value)
        {
            packet.AsSpan().Fill(value);
            Marshal.Copy(packet, 0, writer.WriteSlot(lease.Slot), packet.Length);
        }
        bool Matches(DevSustainFrameBuffers.Lease lease, byte value) =>
            lease.Bytes.Length == packet.Length && lease.Bytes.IndexOfAnyExcept(value) < 0 &&
            Marshal.ReadByte(lease.Pointer) == value;
        WriteSlot(first, 17);
        WriteSlot(second, 29);
        WriteSlot(third, 41);
        Check(Matches(first, 17) && Matches(second, 29) && Matches(third, 41), "mapped slot writes overlapped");

        int returnedSlot = second.Slot;
        second.Dispose();
        using var reused = Rent();
        WriteSlot(reused, 53);
        Check(reused.Slot == returnedSlot && Matches(reused, 53) && Matches(first, 17) && Matches(third, 41),
            "returned slot was not reused independently");

        foreach (int invalidSlot in new[] { -1, slots })
        {
            try { _ = writer.WriteSlot(invalidSlot); }
            catch (ArgumentOutOfRangeException) { continue; }
            throw new InvalidOperationException($"mapped writer accepted out-of-range slot {invalidSlot}");
        }
        Console.WriteLine("PASS: mapped slots stay isolated, apply backpressure, reuse the released slot and enforce bounds");
    }

    private static void TestMappedPresentation(bool failPointerWrite)
    {
        const int pixelBytes = Stride * Height;
        var size = new DevRdpRasterSize(Width, Height);
        using var process = Process.GetCurrentProcess();
        using var reader = NativeRdpWorkerRaster.Create(size, 3);
        using var writer = NativeRdpWorkerRaster.Receive(reader.DuplicateFor(process.SafeHandle), size, 3);
        using var pool = new DevSustainFrameBuffers(reader.Capacity, reader);
        var packet = new byte[NativeHeader + pixelBytes];
        packet.AsSpan(0, NativeHeader).Fill(213);
        for (int i = NativeHeader; i < packet.Length; i++) packet[i] = (byte)((i / 13 + i / Stride) % 211);

        var image = new Image();
        var lease = pool.Rent(null, DevCopyMode.Normal) ?? throw new InvalidOperationException("mapped slot unavailable");
        using var frame = new EnduranceFrame(new(EnduranceSlot.A2, Guid.NewGuid()), 1, Width, Height,
            lease, NativeHeader, DevCopyMode.Normal, null);
        nint firstPixel = lease.Pointer + NativeHeader;
        int pointerWrites = 0;
        bool validWrite = false;
        void FailMappedWrite(WriteableBitmap bitmap, Int32Rect rect, nint pixels, int bytes, int stride)
        {
            pointerWrites++;
            validWrite = pixels == firstPixel && bytes == pixelBytes && stride == Stride &&
                rect == new Int32Rect(0, 0, Width, Height);
            if (validWrite) bitmap.WritePixels(new Int32Rect(0, 0, Width, 1), pixels, bytes, stride);
            throw new InvalidOperationException("forced mapped write failure");
        }
        using var presenter = failPointerWrite
            ? new WpfFramePresenter(image) { BitmapClock = () => 0, WriteMappedPixels = FailMappedWrite }
            : new WpfFramePresenter(image);
        var scope = presenter.BindPresentation(new object(), 1);
        presenter.SetBitmapCoalescing(scope, failPointerWrite);
        Marshal.Copy(packet, 0, writer.WriteSlot(lease.Slot), packet.Length);
        Check(presenter.PostLeased(scope, frame), "WPF rejected mapped frame");
        frame.Dispose();
        pool.Dispose();
        reader.Dispose();
        writer.Dispose();
        using var retired = pool.Rent(null, DevCopyMode.Normal);
        Check(retired == null && lease.Bytes.SequenceEqual(packet), "queued WPF lease lost its raster on retirement");

        var drain = Drain(presenter);
        var pixels = new byte[pixelBytes];
        if (failPointerWrite)
        {
            packet.AsSpan(NativeHeader).CopyTo(pixels);
            pixels.AsSpan(0, Stride * 96).Fill(231);
            Check(presenter.PostCompleted(scope, 2, Width, Height, Stride, pixels), "could not queue newer partial raster");
            drain();
            Check(pointerWrites == 1 && validWrite && image.Source == null, "failed pointer write published or used the wrong buffer");
        }
        drain();
        Check(presenter.VisibleRevision(scope) == 1 && image.Source is BitmapSource, "WPF did not publish the mapped revision");
        ((BitmapSource)image.Source).CopyPixels(pixels, Stride, 0);
        Check(pixels.AsSpan().SequenceEqual(packet.AsSpan(NativeHeader)), "WPF pixels differ from the mapped source");
        Check(failPointerWrite ? presenter.HasPendingPaint(scope) : presenter.StagingAllocations == 0,
            "mapped fallback dropped a pending raster or direct write allocated staging");
        Console.WriteLine($"PASS: mapped WPF {(failPointerWrite ? "staged retry" : "direct write")} after producer and pool retirement");
    }
}
