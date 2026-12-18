// 联机团购 2.8.3 的小号流程。车次分配的序号和游戏实际分配的队伍编号可能不同。
(async ({ settings, sync, run }) => {
    const routes = {
        2: "纳塔-度假村多人狗粮踩点2.json",
        3: "须弥-智障厅多人狗粮踩点2.json",
        4: "稻妻-踏鞴砂多人狗粮踩点2.json"
    };
    const uid = settings.p1UID;
    const wait = ms => run("wait", ms);
    const stage = code => sync("progress", code);
    const fail = reason => sync("fail", reason);
    const icon = name => "assets/RecognitionObject/" + name + ".png";
    function inspect(action) {
        const frame = sync("capture");
        if (frame == null) return null;
        try {
            const find = (path, area = null, threshold = 0.8) => sync("find", frame, path, area, threshold);
            return action(find, hit => sync("hit", frame, hit[4]), frame);
        } finally { sync("dispose", frame); }
    }

    async function click(name, deadline) {
        const until = Math.min(Date.now() + 3000, deadline);
        do {
            const clicked = inspect((find, hit) => {
                const match = find(icon(name));
                if (!match || Date.now() >= until) return false;
                hit(match);
                return true;
            });
            if (clicked) return true;
            await wait(150);
        } while (Date.now() < until);
        return false;
    }

    function observe(code) {
        stage(code);
        sync("signal", code);
    }

    // 团购脚本 getPlayerSign。过图时黑屏、缺帧和编号冲突都不是 0P。
    async function getPlayerSign(deadline) {
        do {
            if (!await run("tryMain", Math.max(5000, Math.min(30000, deadline - Date.now())))) {
                await wait(500);
                continue;
            }
            await wait(500);
            sync("move", 1555, 860);
            const sign = inspect(find => {
                const matches = [0, 1, 2, 3, 4].filter(i =>
                    find(icon(i + "P"), [200, 10, 400, 70], 0.95));
                return matches.length === 1 ? matches[0] : null;
            });
            if (sign != null) return sign;
            await wait(250);
        } while (Date.now() < deadline);
        return null;
    }

    const text = (frame, rect) => sync("ocr", frame, rect).join("").replace(/\s/g, "");
    const notice = frame => text(frame, [770, 180, 385, 85]);
    const empty = frame => /没有搜索到|未搜索到|没有找到/.test(text(frame, [720, 470, 480, 115]));

    function searchResult(find, hit, frame, deadline) {
        const button = icon("requestEnter");
        // 同一帧判断并点击。只要有其他玩家卡片，即使其他按钮不可用，也不能申请。
        if (find(button, [1470, 300, 325, 670])) return "guest-not-found";
        const gray = (y, h) => sync("meanGray", frame, [310, y, 210, h]);
        for (let row = 0; row < 6; row++) {
            const y = 172 + row * 128;
            const body = gray(y + 20, 70);
            const card = body >= 160 && body - gray(y - 8, 5) >= 30;
            if (row && card) return "guest-not-found";
            if (!row && !card) return empty(frame) ? "guest-not-found" : "guest-search-retry";
        }
        if (/无法查找|找不到对应玩家|未找到对应玩家/.test(notice(frame))) return "guest-not-found";
        const match = find(button);
        if (!match || match[0] < 1470 || match[1] < 172 || match[1] + match[3] / 2 >= 300)
            return "guest-search-retry";
        if (sync("matchImage", frame, [322, 181, 475, 55], 12, 46) < 0.72) return "guest-name-mismatch";
        if (Date.now() >= deadline) return "guest-search-retry";
        hit(match);
        return "applied";
    }

    async function apply(deadline) {
        sync("press", "F2");
        await wait(2000);
        if (await click("enterUID", deadline)) {
            await wait(1000);
            sync("text", uid);
            await wait(1000);
        } else if (!sync("hasQuery", uid)) return false;
        if (!await click("search", deadline)) return false;
        stage("guest-query");
        await wait(2000);
        const result = inspect((find, hit, frame) => searchResult(find, hit, frame, deadline));
        if (result !== "applied") {
            if (!result || result === "guest-search-retry") stage("guest-search-retry");
            else observe(result);
            return false;
        }

        // 申请后仍在搜索页时才识别拒绝提示。加载画面没有卡片，不能据此认定房主未开门。
        await wait(800);
        const denied = inspect((find, _, frame) => find(icon("search"), [1450, 75, 350, 114]) &&
            (/无法进入|不允许加入|拒绝了/.test(notice(frame)) || empty(frame)));
        if (denied) {
            observe("guest-entry-denied");
            return "denied";
        }
        await wait(3200);
        return "waiting";
    }

    async function join() {
        const deadline = Date.now() + 600000;
        let requested = false, last = false;
        while (true) {
            stage("guest-check");
            // 截止后不再申请。若最后一次申请正在过图，给画面留出恢复时间。
            const index = await getPlayerSign(requested ? deadline + 150000 : deadline);
            if (routes[index]) {
                if (!requested) fail("guest-seat-invalid");
                observe("guest-entered");
                return index;
            }
            if (index === 1) fail("guest-seat-invalid");
            if (Date.now() >= deadline) {
                // 最后一次申请可能刚好跨过截止时间。只有确认单人世界才请求释放本席。
                if (index === 0) sync("signal", "guest-join-timeout");
                fail("guest-join-timeout");
            }
            if (index === 0) {
                if (last === "waiting") observe("guest-join-waiting");
                last = await apply(deadline);
                if (last) requested = true;
            }
        }
    }

    // 只在路线执行期间拾取脚本允许的目标，结束或取消时先收回伴随任务。
    async function follow(index) {
        const items = sync("path", "assets/targetItems").map(path => {
            const name = path.split(/[\\/]/).pop().replace(/\.png$/, "");
            return [sync("image", path), 14 + 28 * Math.min(5, [...name].length)];
        });
        let active = true;
        async function interact() {
            let lastItem = "", lastY = 0, nextRoll = 0, nextCheck = 0;
            while (active) {
                await wait(100);
                if (!active) break;
                const now = Date.now();
                const action = inspect(find => {
                    if (now >= nextCheck) {
                        nextCheck = now + 5000;
                        if (find(icon("readingUI"), [72, 22, 61, 57])) return "main";
                        if (find(icon("dialogueUI"), [187, 26, 103, 69])) return "dialogue";
                    }
                    const f = find("assets/F_Dialogue.png", [1102, 335, 34, 400], 0.95);
                    if (!f) {
                        if (now >= nextRoll && find("assets/拾取滚轮.png", [1017, 496, 512, 85])) return "down";
                        return;
                    }
                    const y = Math.round(f[1] + f[3] / 2);
                    for (const [path, width] of items) {
                        if (!find(path, [1219, y - 15, width, 30], 0.9)) continue;
                        if (path !== lastItem || Math.abs(y - lastY) > 20) {
                            lastItem = path;
                            lastY = y;
                            return "pickup";
                        }
                        lastItem = "";
                        break;
                    }
                    return now % 1000 < 450 ? "up" : "down";
                });
                if (!active) break;
                if (action === "pickup") sync("press", "F");
                else if (action === "main") await run("main");
                else if (action === "dialogue") sync("click", 960, 540);
                else if (action) {
                    nextRoll = now + 200;
                    await run("wheel", action === "up" ? "assets/滚轮上翻.json" : "assets/滚轮下翻.json");
                }
            }
        }
        const path = run("runFile", routes[index], index).finally(() => { active = false; });
        const [route, pickup] = await Promise.allSettled([path, interact()]);
        if (route.status === "rejected") throw route.reason;
        if (pickup.status === "rejected") throw pickup.reason;
        return route.value;
    }

    async function position(index) {
        for (let attempt = 0; attempt < 2; attempt++) {
            const end = await follow(index);
            stage("guest-endpoint");
            const point = await run("position");
            if (await getPlayerSign(Date.now() + 150000) !== index) fail("guest-endpoint-invalid");
            if (Math.hypot(point.x - end.x, point.y - end.y) <= 25) return;
            if (Math.hypot(point.x - 2297.3, point.y + 823.8) >= 100) break;
        }
        fail("guest-endpoint-invalid");
    }

    async function hold(index) {
        stage("guest-saving");
        sync("press", "F2");
        let stable = 0;
        for (let i = 0; i < 30 && stable < 2; i++) {
            await wait(400);
            stable = sync("panel") ? stable + 1 : 0;
        }
        if (stable < 2) fail("guest-panel-missing");
        sync("pause");
        stage("guest-rest");
        sync("signal", "positioned:" + index);
        const deadline = Date.now() + 90 * 60000;
        let sample = 0;
        while (Date.now() < deadline) {
            await wait(60000);
            const status = await run("observe");
            if (status === "Solo") {
                sync("signal", "left:" + index);
                return;
            }
            if (settings.watch && status === "Holding") sync("signal", "watch:" + index + ":" + (++sample));
        }
        fail("guest-release-timeout");
    }

    await run("statue");
    if (settings.usingCharacter) {
        await wait(1000);
        sync("press", settings.usingCharacter);
    }
    const index = await join();
    await position(index);
    // 确认单人世界并发出 left 后，本车授权随时可能结束。下一车开始时再回神像。
    await hold(index);
})(api)
