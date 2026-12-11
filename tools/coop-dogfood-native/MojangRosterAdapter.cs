using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace SoulLink.CoopDogfood.Native;

// Instrument an isolated copy of the inspected script, without redistributing
// the upstream source or touching an installed copy during room operations.
internal static class MojangRosterAdapter
{
    private const string SourceDigest = "621516D33E3ECE5B0EB5BB93F36A92023A50345542B4E23AEF7C9EECD7138D7B";
    private const string Resource = "SoulLink.CoopDogfood.Native.MojangCoopRoster.js";

    internal static byte[]? Build(ReadOnlySpan<byte> source)
    {
        if (Convert.ToHexString(SHA256.HashData(source)) != SourceDigest) return null;
        var text = Encoding.UTF8.GetString(source).Replace("\r\n", "\n", StringComparison.Ordinal);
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
            !ReplaceOnce(ref text, "    const selectedTargets = selectTemplates(targetList, targetsRo);",
                """
                    const selectedTargets = slTemplates
                        ? targetsRo.map(template => ({ ...template, targetName: template.baseName, nameSimilarity: 1 }))
                        : selectTemplates(targetList, targetsRo);
                """) ||
            !ReplaceOnce(ref text, "        if (matches.length) return { method: '模板匹配', result: matches[0].targetName };",
                """
                        if (slTemplates && matches.length !== 1) return { result: null };
                        if (matches.length) return { method: '模板匹配', result: matches[0].targetName };
                """) ||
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
            !ReplaceOnce(ref text, "        log.info(`${folderName} 的全部路线已完成`);\n\n        // 节能占位模式",
                """
                        log.info(`${folderName} 的全部路线已完成`);
                        if (files.length && settings.groupMode === "使用JSON配置文件") {
                            const match = readMatchInfo();
                            const info = match.onlineInfo;
                            if (info?.notHost && match.soulLinkRosterProtocol === 1 && /^[0-9a-f]{32}$/.test(info.rideIdentifier)
                                && info.targetRoom === "sl-" + info.rideIdentifier && /^[1-9][0-9]{8,9}$/.test(info.uid))
                                log.info(`[SoulLink-Guest/1] ${info.rideIdentifier} ${info.uid} ready`);
                        }

                        // 节能占位模式
                """) ||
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
        return Encoding.UTF8.GetBytes(adapter + "\n" + text.TrimStart('\uFEFF'));
    }

    private static bool ReplaceOnce(ref string text, string anchor, string replacement)
    {
        int index = text.IndexOf(anchor, StringComparison.Ordinal);
        if (index < 0 || text.IndexOf(anchor, index + anchor.Length, StringComparison.Ordinal) >= 0) return false;
        text = string.Concat(text.AsSpan(0, index), replacement, text.AsSpan(index + anchor.Length));
        return true;
    }
}
