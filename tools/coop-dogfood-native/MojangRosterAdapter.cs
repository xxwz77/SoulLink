using System.IO;
using System.Text;

namespace SoulLink.CoopDogfood.Native;

// Instrument an isolated copy when each required code location can be identified.
internal static class MojangRosterAdapter
{
    private const string Resource = "SoulLink.CoopDogfood.Native.MojangCoopRoster.js";
    private const string GuestRouteCompleted = "        log.info(`${folderName} 的全部路线已完成`);";
    private const string EmitGuestReady = """
        if (files.length && settings.groupMode === "使用JSON配置文件") {
            const match = readMatchInfo();
            const info = match.onlineInfo;
            if (info?.notHost && match.soulLinkRosterProtocol === 1 && /^[0-9a-f]{32}$/.test(info.rideIdentifier)
                && info.targetRoom === "sl-" + info.rideIdentifier && /^[1-9][0-9]{8,9}$/.test(info.uid))
                log.info(`[SoulLink-Guest/1] ${info.rideIdentifier} ${info.uid} ready`);
        }
        """;

    internal static byte[]? Build(ReadOnlySpan<byte> source)
    {
        var text = Encoding.UTF8.GetString(source).TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!ReplaceOnce(ref text, "(async function () {\n", "(async function () {\n    try {\n") ||
            !ReplaceOnce(ref text, "\n})();",
                """

                    if (slCoopHostCompleted) slCoopReportOutcome('succeeded', 'group-completed');
                    } catch (error) {
                        const message = String(error?.message || error);
                        if (!/task was canceled|operation was canceled|任务被取消/i.test(message))
                            slCoopReportOutcome('failed', error?.soulLinkOutcomeReason || 'script-failed');
                        throw error;
                    }
                })();
                """) ||
            !ReplaceOnce(ref text, "    const targetPngs = await readFolder(targetsPath, \".png\");",
                """
                    const slTemplates = slCoopNameTemplates(enterMode);
                    const targetPngs = slTemplates ?? await readFolder(targetsPath, ".png");
                """) ||
            !ReplaceOnce(ref text, "        const baseName = f.fileName.replace(/\\.png$/i, '');",
                "        const baseName = f.soulLinkName ?? f.fileName.replace(/\\.png$/i, '');") ||
            !ReplaceOnce(ref text, "        if (baseName.endsWith(\"备注\")) {",
                "        if (!slTemplates && baseName.endsWith(\"备注\")) {") ||
            !AdaptTemplateSelection(ref text) ||
            !ReplaceOnce(ref text, "    if (groupNumBer === 1) {\n",
                """
                    if (groupNumBer === 1) {
                        const slContext = slCoopRosterContext();
                        if (slContext && (skipRunning || !await slCoopConfirmAllGuests(slContext))) {
                            slCoopFail(crashType === 'waitForExpectedPlayers' ? 'join-timeout' : 'roster-unverified',
                                'SoulLink：游戏内来客身份尚未确认');
                        }
                """ + "\n") ||
            !ReplaceOnce(ref text, "            await waitForReady(totalNumber);\n",
                """
                            if (slContext && totalNumber !== 4)
                                slCoopFail('roster-unverified', 'SoulLink：来客人数未核实');
                            const guestsReady = await waitForReady(totalNumber);
                            if (slContext && !guestsReady)
                                slCoopFail('readiness-timeout', 'SoulLink：等待来客就位超时');
                            if (slContext && !await slCoopConfirmAllGuests(slContext, true))
                                slCoopFail('roster-unverified', 'SoulLink：实际席位待核对');
                """ + "\n") ||
            !ReplaceOnce(ref text, "                    await runEndingPath(i, false);",
                """
                                    const ranBeforeKick = await runEndingPath(i, false);
                                    if (slContext && !ranBeforeKick)
                                        slCoopFail('required-route-missing', 'SoulLink：未执行必需的前置路线');
                """) ||
            !ReplaceOnce(ref text, "                    await runEndingPath(i, true);",
                """
                                    const ranAfterKick = await runEndingPath(i, true);
                                    if (slContext && i > 1 && !ranAfterKick)
                                        slCoopFail('required-route-missing', 'SoulLink：未执行必需的后置路线');
                """) ||
            !ReplaceOnce(ref text, "            log.info(`${folderName} 的全部路线已完成`);\n        } else {",
                """
                            log.info(`${folderName} 的全部路线已完成`);
                            return true;
                        } else {
                """) ||
            !ReplaceOnce(ref text, "                            if (shouldKick && !kickFailed) {\n",
                """
                                            if (slContext && shouldKick && !kickFailed) {
                                                kickFailed = !await slCoopKickRouteGuest(slContext, i, confirmKickRo);
                                            } else if (shouldKick && !kickFailed) {
                """ + "\n") ||
            !AdaptGuestCompletion(ref text) ||
            !ReplaceOnce(ref text, "        while (kickAttempts < 10) {\n",
                """
                        if (slContext) {
                            if (!await slCoopFinishGuests(slContext, confirmKickRo))
                                slCoopFail('release-unverified', 'SoulLink：未能确认目标成员已离队');
                            slCoopHostCompleted = true;
                        }
                        while (!slContext && kickAttempts < 10) {
                """ + "\n")) return null;

        using var stream = typeof(MojangRosterAdapter).Assembly.GetManifestResourceStream(Resource);
        if (stream is null) return null;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var adapter = reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
        return Encoding.UTF8.GetBytes(adapter + "\n" + text);
    }

    private static bool AdaptTemplateSelection(ref string text)
    {
        const string exact = "    const selectedTargets = selectTemplates(targetList, targetsRo);";
        const string ranked = "    const selectedTargets = useAllTargetImages\n" +
            "        ? mapAllTemplatesToClosestNames(targetList, targetsRo)\n" +
            "        : selectClosestTemplates(targetList, targetsRo);";
        const string boundTargets = """
                const selectedTargets = slTemplates
                    ? targetsRo.map(template => ({ ...template, targetName: template.baseName, nameSimilarity: 1 }))
                    :
            """;
        bool usesExact = text.Contains(exact, StringComparison.Ordinal);
        if (usesExact == text.Contains(ranked, StringComparison.Ordinal)) return false;
        string select = usesExact ? exact : ranked;
        string fallback = select[(select.IndexOf('=') + 1)..].TrimStart();
        if (!ReplaceOnce(ref text, select, boundTargets.TrimEnd() + " " + fallback)) return false;

        const string match = "        if (matches.length) return { method: '模板匹配', result: matches[0].targetName };";
        const string rankedMatch = "            if (matched.length > 0) {";
        return usesExact
            ? ReplaceOnce(ref text, match, "        if (slTemplates && matches.length !== 1) return { result: null };\n" + match)
            : ReplaceOnce(ref text, rankedMatch,
                """
                            if (slTemplates) {
                                const name = matched.length === 1 ? matched[0].name : null;
                                return { method: '模板匹配', result: name && targetList.includes(name) && !enteredPlayers.includes(name) ? name : null };
                            }
                """ + "\n" + rankedMatch);
    }

    private static bool AdaptGuestCompletion(ref string text)
    {
        const string placeholder = "\n\n        // 节能占位模式";
        const string endOfGuest = "\n    }\n}\n/**\n * 自动联机脚本";
        bool hasPlaceholder = text.Contains(GuestRouteCompleted + placeholder, StringComparison.Ordinal);
        if (hasPlaceholder == text.Contains(GuestRouteCompleted + endOfGuest, StringComparison.Ordinal)) return false;
        string tail = hasPlaceholder ? placeholder : endOfGuest;
        return ReplaceOnce(ref text, GuestRouteCompleted + tail, GuestRouteCompleted + "\n" + EmitGuestReady + tail);
    }

    private static bool ReplaceOnce(ref string text, string anchor, string replacement)
    {
        int index = text.IndexOf(anchor, StringComparison.Ordinal);
        if (index < 0 || text.IndexOf(anchor, index + anchor.Length, StringComparison.Ordinal) >= 0) return false;
        text = string.Concat(text.AsSpan(0, index), replacement, text.AsSpan(index + anchor.Length));
        return true;
    }
}
