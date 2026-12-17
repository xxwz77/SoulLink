using System.Globalization;
using System.Text.Json;
using Microsoft.ClearScript;
using Microsoft.ClearScript.V8;

namespace SoulLink.CoopSeat;

internal sealed class GuestScript : IDisposable
{
    private readonly GuestScriptAssets _assets;
    private readonly IGameWindow _game;
    private readonly SeatNavigation _navigation;
    private readonly PotParty _party;
    private readonly CancellationTokenSource _stop;
    private bool _started;
    private bool _disposed;

    internal GuestScript(string workerRoot, IGameWindow game, SeatNavigation navigation, PotParty party, CancellationToken ct)
    {
        _assets = new GuestScriptAssets(workerRoot);
        _game = game;
        _navigation = navigation;
        _party = party;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
    }

    internal async Task RunAsync(string settingsJson, int seat, Action<string> report, Action<string> diagnostic, bool watch, byte[]? moduleScript, byte[]? matchImage, Action<string?> failureReason)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_started) throw new InvalidOperationException("一个团购脚本实例只能运行一次。");
        _started = true;
        var settings = BuildSettings(settingsJson, seat, moduleScript != null, watch);
        // Older modules have no embedded task. Keep the old adapter isolated to their protocol.
        var script = moduleScript == null ? PrepareScript(_assets.ReadSource())
            : new System.Text.UTF8Encoding(false, true).GetString(moduleScript);
        var ct = _stop.Token;
        ct.ThrowIfCancellationRequested();
        using var bridge = new GuestScriptBridge(_assets, _game, _navigation, _party, report, diagnostic, ct, watch, moduleScript != null, matchImage);
        try
        {
            await ExecuteAsync(script, settings, bridge.Sync, bridge.Async, ct, moduleScript != null).ConfigureAwait(false);
            if (!bridge.Left) throw new InvalidOperationException("团购占位未确认离队。");
        }
        finally
        {
            if (bridge.FailureReason is { } reason) failureReason(reason);
            _game.ReleaseAll();
        }
    }

    internal static async Task VerifyAsync(string workerRoot)
    {
        var assets = new GuestScriptAssets(workerRoot);
        var script = PrepareScript(assets.ReadSource());
        foreach (string image in GuestScriptResources.Images.Keys)
            assets.ReadImage(image);
        for (int actual = 2; actual <= 4; actual++)
        {
            var fixture = new GuestScriptVerification(assets, actual);
            var settings = BuildSettings("""{"p1UID":"100000001","p1Name":"TestHost","p2UID":"100000002","p3UID":"100000003","p4UID":"100000004","usingCharacter":"2"}""", 2);
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await ExecuteAsync(script, settings, fixture.Sync, fixture.Async, ct.Token).ConfigureAwait(false);
            fixture.Verify();
        }
        var rejectionSettings = BuildSettings("""{"p1UID":"100000001","p1Name":"TestHost"}""", 2);
        // Advance just the test VM's clock on sleep, keeping the reviewed retry loop intact.
        string simulated = """
            const NativeDate = Date, originalSleep = sleep;
            let simTime = 0;
            globalThis.Date = class extends NativeDate {
                constructor(...args) { super(...(args.length ? args : [simTime])); }
                static now() { return simTime; }
            };
            globalThis.sleep = async ms => { simTime += ms; await originalSleep(ms); };
            """ + "\n" + script;
        using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            var retry = new GuestScriptVerification(assets, 2, admitAfter: 3);
            await ExecuteAsync(simulated, rejectionSettings, retry.Sync, retry.Async, limit.Token).ConfigureAwait(false);
            retry.Verify();
            var expired = new GuestScriptVerification(assets, 2, admitAfter: int.MaxValue);
            try
            {
                await ExecuteAsync(simulated, rejectionSettings, expired.Sync, expired.Async, limit.Token).ConfigureAwait(false);
                throw new InvalidDataException("超时后未结束小号申请。");
            }
            catch (ScriptEngineException error) when (error.Message.Contains("未能加入指定世界") &&
                expired.Attempts > 1 && !expired.HasRunRoute && expired.ElapsedMs is >= 600_000 and < 650_000) { }
            using var canceled = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
            var stopped = new GuestScriptVerification(assets, 2, admitAfter: 2);
            async Task<string> CancelAfterFirst(string command, string json)
            {
                if (stopped.Attempts == 1) canceled.Cancel();
                canceled.Token.ThrowIfCancellationRequested();
                return await stopped.Async(command, json).ConfigureAwait(false);
            }
            try
            {
                await ExecuteAsync(simulated, rejectionSettings, stopped.Sync, CancelAfterFirst, canceled.Token).ConfigureAwait(false);
                throw new InvalidDataException("取消后仍在申请。");
            }
            catch (OperationCanceledException) when (!limit.IsCancellationRequested && stopped.Attempts == 1 && !stopped.HasRunRoute) { }
            Console.WriteLine($"Guest join retries: admitted on third; {expired.Attempts} attempts in {expired.ElapsedMs} simulated ms, no route; cancellation stopped after one.");
        }
        var wrongHost = new GuestScriptVerification(assets, 2, wrongHost: true);
        var hostSign = new GuestScriptVerification(assets, 1);
        await VerifyRejectionAsync(wrongHost, () => wrongHost.HasReadHostCard,
            "无法核实多人界面中的指定房主").ConfigureAwait(false);
        await VerifyRejectionAsync(hostSign, () => hostSign.HasSeenHostSign, "当前为房主").ConfigureAwait(false);

        async Task VerifyRejectionAsync(GuestScriptVerification fixture, Func<bool> observed, string expectedError)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await ExecuteAsync(script, rejectionSettings, fixture.Sync, fixture.Async, deadline.Token).ConfigureAwait(false);
            }
            catch (ScriptEngineException error) when (observed() && !fixture.HasRunRoute &&
                error.Message.Contains(expectedError, StringComparison.Ordinal))
            {
                return;
            }
            throw new InvalidOperationException("团购脚本房主拒绝验证失败。");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stop.Cancel();
        _stop.Dispose();
    }

    internal static string BuildSettings(string input, int allocatedSeat, bool module = false, bool watch = false)
    {
        if (allocatedSeat is < 2 or > 4) throw new ArgumentOutOfRangeException(nameof(allocatedSeat));
        using var document = JsonDocument.Parse(input);
        var json = document.RootElement;
        if (json.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("团购配置须为 JSON 对象。", nameof(input));
        string Text(string name) => json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!.Trim() : "";
        var settings = module ? new Dictionary<string, object>(StringComparer.Ordinal) { ["watch"] = watch }
            : new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["groupMode"] = "按照下列配置自动进入并运行",
            ["runningOrder"] = "1",
            ["yourIndex"] = allocatedSeat.ToString(CultureInfo.InvariantCulture),
            ["energySavingPlaceholder"] = true,
            ["energySavingKey"] = "F2"
        };
        var uids = new HashSet<string>(StringComparer.Ordinal);
        for (int position = 1; position <= 4; position++)
        {
            string uid = Text($"p{position}UID");
            string name = Text($"p{position}Name");
            if ((position == 1 || uid.Length != 0) &&
                (uid.Length is < 9 or > 10 || !uid.All(char.IsAsciiDigit) || !uids.Add(uid)))
                throw new ArgumentException("团购名单存在缺失、重复或格式错误的 UID。", nameof(input));
            if (name.Length > 40 || name.Any(char.IsControl))
                throw new ArgumentException("团购名单昵称格式错误。", nameof(input));
            settings[$"p{position}UID"] = uid;
            settings[$"p{position}Name"] = name;
        }
        string character = Text("usingCharacter");
        if (character.Length != 0 && character is not ("1" or "2" or "3" or "4"))
            throw new ArgumentException("占位角色编号须为 1 至 4。", nameof(input));
        settings["usingCharacter"] = character;
        return JsonSerializer.Serialize(settings);
    }

    internal static async Task ExecuteAsync(
        string script, string settings, Func<string, string, string> sync,
        Func<string, string, Task<string>> callAsync, CancellationToken ct, bool module = false)
    {
        using var engine = new V8ScriptEngine(V8ScriptEngineFlags.DisableGlobalMembers |
            V8ScriptEngineFlags.EnableTaskPromiseConversion)
        {
            AllowReflection = false,
            ContinuationCallback = () => !ct.IsCancellationRequested
        };
        var install = (ScriptObject)engine.Evaluate("SoulLinkGuestApi", module ? GuestScriptBridge.ModuleApi : GuestScriptBridge.Prelude);
        install.Invoke(false, sync, callAsync, settings);
        object result = engine.Evaluate(module ? "GuestTask.js" : "ArtifactsGroupPurchasing/main.js", script);
        if (result is not Task task) throw new InvalidOperationException("团购脚本未返回可等待的执行结果。");
        try
        {
            await task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (ScriptEngineException) when (ct.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            throw;
        }
    }

    private static string PrepareScript(string source)
    {
        // The reviewed source is hashed before adapting its entry point and adding confirmation hooks.
        string ReplaceOne(string code, string old, string replacement)
        {
            var offset = code.IndexOf(old, StringComparison.Ordinal);
            if (offset < 0 || code.IndexOf(old, offset + old.Length, StringComparison.Ordinal) >= 0)
                throw new InvalidDataException("团购脚本兼容入口无法唯一定位。");
            return string.Concat(code.AsSpan(0, offset), replacement.AsSpan(), code.AsSpan(offset + old.Length));
        }

        // The signed guest script also declares host-only request templates. Do not load them.
        foreach (var name in new[] { "yUI", "allowEnter" })
            source = ReplaceOne(source, $"    const {name}Ro = RecognitionObject.TemplateMatch(file.ReadImageMatSync(\"assets/RecognitionObject/{name}.png\"));", "");
        source = ReplaceOne(source, "\n(async function () {", "\nconst __guestCompletion = (async function () {");
        source = ReplaceOne(source, "    // 读取运行记录\n    await readOnlineRecord();",
            "    if (await getPlayerSign() !== 0) throw new Error('起始状态须为已确认的单人世界');");
        source = ReplaceOne(source, "            const enterSuccess = await autoEnter(autoEnterSettings);",
            "            const enterSuccess = await autoEnter(autoEnterSettings);\n" +
            "            if (!enterSuccess) throw new Error('未能加入指定世界');");
        // Some F2 panels keep the previous query instead of restoring the empty-field template.
        source = ReplaceOne(source,
            "            if (!await findAndClick(enterUIDRo)) { await genshin.returnMainUi(); continue; }\n" +
            "            await sleep(1000); inputText(enteringUID);",
            "            if (await findAndClick(enterUIDRo)) { await sleep(1000); inputText(enteringUID); }\n" +
            "            else if (!__seat.hasQuery(enteringUID)) { await genshin.returnMainUi(); continue; }");
        // Keep the original F2 loop and its single deadline, including the time spent searching.
        source = ReplaceOne(source, "    postClickDelay = 50) {", "    postClickDelay = 50, canClick = () => true) {");
        source = ReplaceOne(source, "                            res.click();",
            "                            if (!canClick()) return false;\n                            res.click();");
        source = ReplaceOne(source, "findAndClick(requestEnterRo)",
            "findAndClick(requestEnterRo, true, 3000, 50, 0, 50, 50, () => new Date() - start < totalTime)");
        source = ReplaceOne(source, "    if (groupNumBer === 1) {\n        log.info",
            "    await __seat.requireGuest(groupNumBer);\n    if (groupNumBer === 1) {\n        log.info");
        source = ReplaceOne(source, "            if (playerSign > 1) {\n                log.info",
            "            if (playerSign === 1) throw new Error('当前为房主');\n" +
            "            if (playerSign > 1) {\n                log.info");
        source = ReplaceOne(source,
            "        if (energySavingPlaceholder) {\n            await keyPress(energySavingKey);\n            await sleep(1000);",
            "        await __seat.verifyRoute();\n" +
            "        if (energySavingPlaceholder) {\n            await keyPress(energySavingKey);\n            await sleep(1000);\n" +
            "            await __seat.confirmHolding();");
        source = ReplaceOne(source, "                await sleep(15000);",
            "                if (await __seat.checkMinute()) break; else continue;");
        source = ReplaceOne(source, "            log.warn(\"超时仍未回到主界面，主动退出\");",
            "            throw new Error('等待本车释放通知超时');");
        source = ReplaceOne(source, "        await leaveCurrentWorld();\n    } else if (groupNumBer === 0)",
            "        await __seat.confirmLeft();\n    } else if (groupNumBer === 0)");
        source = ReplaceOne(source, "    const results = await Promise.allSettled([pathingTask, pickupTask, errorProcessTask]);",
            "    const results = await Promise.allSettled([pathingTask, pickupTask, errorProcessTask]);\n" +
            "    if (gameRegion) { gameRegion.dispose(); gameRegion = null; }");
        const string recordFinalization = "    try {\n        if (skipRunning && !runnedEnding)";
        int start = source.IndexOf(recordFinalization, StringComparison.Ordinal);
        int end = source.IndexOf("\n})();", Math.Max(start, 0), StringComparison.Ordinal);
        if (start < 0 || end < 0) throw new InvalidDataException("团购脚本收尾入口无法定位。");
        return source.Remove(start, end - start) + "\n__guestCompletion;";
    }
}
