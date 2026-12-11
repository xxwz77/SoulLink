let slCoopSequence = 0;
let slCoopHostCompleted = false;
let slCoopOutcomeReported = false;

function slCoopFail(reason, message) {
    const error = new Error(message);
    error.soulLinkOutcomeReason = reason;
    throw error;
}

function slCoopReportOutcome(outcome, reason) {
    if (slCoopOutcomeReported) return;
    try {
        const context = slCoopRosterContext();
        if (!context) return;
        const execution = readMatchInfo().onlineInfo?.executionIdentifier;
        if (!/^[0-9a-f]{32}$/.test(execution) || !/^[1-9][0-9]{8,9}$/.test(context.hostUid)) return;
        slCoopOutcomeReported = true;
        log.info(`[SoulLink-Coop-Outcome/1] ${context.nonce} ${execution} ${++slCoopSequence} ${outcome} ${reason} ${context.hostUid}`);
    } catch (_) {
        // Evidence emission cannot replace or conceal the original script result.
    }
}

function slCoopRosterContext() {
    if (settings.groupMode !== "使用JSON配置文件") return null;
    const match = readMatchInfo();
    const nonce = match.onlineInfo?.rideIdentifier;
    if (match.soulLinkRosterProtocol !== 1 || String(match.myPosition) !== "1" ||
        !/^sl-[0-9a-f]{32}$/.test(match.onlineInfo?.targetRoom) || !/^[0-9a-f]{32}$/.test(nonce)) return null;
    const roster = currentRoster();
    if (roster.length !== 4 || new Set(roster.map(member => member.uid)).size !== 4 ||
        !roster.every(member => /^[1-9][0-9]{7,9}$/.test(member.uid))) return null;
    return { nonce, roster, hostUid: roster.find(member => member.position === 1).uid };
}

function slCoopNameTemplates(enterMode) {
    if (enterMode !== '等待他人进入' || settings.groupMode !== '使用JSON配置文件' ||
        readMatchInfo()?.soulLinkRosterProtocol !== 1) return null;
    const context = slCoopRosterContext();
    if (!context) throw new Error('SoulLink：无法核对本车名单与昵称截图');
    return context.roster.filter(member => member.position !== 1).map(member => ({
        fullPath: `targets\\${context.nonce}\\${member.position}.png`,
        soulLinkName: member.username,
    }));
}

function slCoopReadHostCards(context, clickUid, clickPosition) {
    const buttons = [null, kick2pRo, kick3pRo, kick4pRo];
    const rows = [null, null, null, null];
    const frame = captureGameRegion();
    try {
        for (let row = 0; row < rows.length; row++) {
            const button = row === 0 ? null : frame.Find(buttons[row]);
            const lines = readCardLines(frame, row);
            if (row > 0 && !button.isExist()) {
                if (lines.length) return null;
                continue;
            }
            const member = identifyPlayerCard(lines, context.roster);
            if (!member) return null;
            const badgeArea = Array.from(frame.findMulti(RecognitionObject.ocr(180, 146 + 125 * row, 1100, 124)),
                item => String(item.text || '').trim());
            const badges = [...new Set(badgeArea.map(text => /^([1-4])\s*P$/i.exec(text)?.[1]).filter(Boolean))];
            if (badges.length !== 1) return null;
            const position = Number(badges[0]);
            if (rows[position - 1] || rows.some(prior => prior?.uid === member.uid) ||
                (position === 1) !== (member.uid === context.hostUid) || (row === 0) !== (position === 1)) return null;
            rows[position - 1] = { uid: member.uid, button };
        }
        if (rows[0]?.uid !== context.hostUid) return null;
        if (clickUid) {
            const guest = rows[clickPosition - 1];
            if (guest?.uid !== clickUid || !guest.button?.isExist()) return null;
            guest.button.click();
        }
        return rows.map(row => row?.uid || '-');
    } finally {
        frame.dispose();
    }
}

async function slCoopReadRoster(context, allowSolo) {
    await genshin.returnMainUi();
    if (allowSolo && await getPlayerSign() === 0) {
        await sleep(500);
        if (await getPlayerSign() === 0) return [context.hostUid, '-', '-', '-'];
        return null;
    }
    await keyPress('F2');
    await sleep(1500);
    const first = slCoopReadHostCards(context);
    await sleep(500);
    const second = slCoopReadHostCards(context);
    return first && second && first.every((uid, index) => uid === second[index]) ? second : null;
}

function slCoopLogRoster(context, phase, position, roster) {
    log.info(`[SoulLink-Coop/1] ${context.nonce} ${++slCoopSequence} ${phase} ${position} ${roster.join(' ')}`);
}

async function slCoopConfirmAllGuests(context, captureRouteSeats = false) {
    const roster = await slCoopReadRoster(context, false);
    if (!roster || roster.includes('-')) return false;
    slCoopLogRoster(context, 'roster', 0, roster);
    if (captureRouteSeats) context.routeUids = roster;
    return true;
}

async function slCoopKickRouteGuest(context, route, confirm) {
    const uid = context.routeUids?.[route - 1];
    const roster = await slCoopReadRoster(context, false);
    const index = roster?.indexOf(uid) ?? -1;
    return index > 0 && await slCoopKickGuest(context, index + 1, confirm, uid);
}

async function slCoopKickGuest(context, position, confirm, expectedUid) {
    const before = await slCoopReadRoster(context, false);
    const uid = before?.[position - 1];
    if (!uid || uid === '-' || uid === context.hostUid || (expectedUid && uid !== expectedUid)) return false;
    slCoopLogRoster(context, 'roster', 0, before);
    slCoopLogRoster(context, 'kick', position, before);
    if (!slCoopReadHostCards(context, uid, position)) return false;
    await sleep(500);
    if (!await findAndClick(confirm)) return false;
    const expected = before.filter(member => member !== '-' && member !== uid).sort().join(' ');
    for (let retry = 0; retry < 5; retry++) {
        await sleep(600);
        const after = await slCoopReadRoster(context, expected === context.hostUid);
        if (!after || after.includes(uid)) continue;
        if (after.filter(member => member !== '-').sort().join(' ') !== expected) break;
        slCoopLogRoster(context, 'left', position, after);
        return true;
    }
    return false;
}

async function slCoopFinishGuests(context, confirm) {
    for (let remaining = 3; remaining > 0; remaining--) {
        const roster = await slCoopReadRoster(context, true);
        if (!roster) return false;
        const index = roster.findIndex((uid, i) => i > 0 && uid !== '-');
        if (index < 0) return true;
        if (!await slCoopKickGuest(context, index + 1, confirm, roster[index])) return false;
    }
    return true;
}
