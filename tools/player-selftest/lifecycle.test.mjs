import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { runInNewContext } from 'node:vm';

const html = readFileSync(new URL('../../docs/web-index.html', import.meta.url), 'utf8');
const through = (start, end) => {
  const from = html.indexOf(start);
  const to = html.indexOf(end, from + start.length);
  assert.ok(from >= 0 && to >= 0, `Missing browser source boundaries for ${start}`);
  return html.slice(from, to);
};
const player = [
  through('const hostedDevice =', 'const workspaceHeader ='),
  through('let liveRunning =', '// ═════════════ Annex-B'),
  through('function avcCodecFromSps', 'let _glRenderer ='),
  through('let _glRenderer =', '// ── 输入 ──'),
  through('function startFpsPolling()', '// 直播画质滑杆'),
  through('function suspendPlayback()', '// 滚轮用真实鼠标滚轮'),
  through('function applyRemoteUser(u)', '// ══════════════════════════════════════════════════════════════'),
  through('async function postInputRaw(', '// ── 远端光标位置回传'),
  through('function consumeCursorEcho(resp)', '// 通用发送'),
].join('\n');
const settle = () => new Promise(resolve => setImmediate(resolve));
const deferred = () => {
  let resolve;
  const promise = new Promise(finish => { resolve = finish; });
  return { promise, resolve };
};
const noop = () => {};
const session = (id, sessionId) => ({ id, sessionId, remoteControlEnabled: true, online: true, directPort: 9123 });
const first = session('first', 4);
const second = session('second', 5);

const cloudDevice = '123456789012345678901234567890ab';
const cloudProxy = '/api/remote/browser/devices/' + cloudDevice + '/proxy';

function fixture({ mobile = true, mediaSupported = true, webCodecs = true, protocol = 'http:', search = '',
    secureContext = true, hosted = false, initial = first, reply, clock = performance, mediaRanges }) {
  const classes = () => {
    const values = new Set();
    return { contains: value => values.has(value), add: value => values.add(value),
      remove: value => values.delete(value), toggle: noop };
  };
  const video = Object.assign(new EventTarget(), {
    classList: classes(),
    src: '', plays: 0, loads: 0, paused: true, playbackRate: 1, currentTime: 0,
    play() { this.plays++; this.paused = false; return Promise.resolve(); },
    pause() { this.paused = true; },
    removeAttribute(attr) { assert.equal(attr, 'src'); this.src = ''; },
    load() { this.loads++; },
  });
  let drawn = 0;
  const canvas = { width: 300, height: 150, classList: classes(),
    getContext: type => type === '2d' ? { drawImage: () => drawn++ } : null };
  const diagnostics = Object.assign(new EventTarget(), {
    open: false,
    showModal() { this.open = true; },
    close() { this.open = false; this.dispatchEvent(new Event('close')); },
  });
  const elements = { liveVideo: video, vframe: canvas, ph: { style: {} }, phtxt: {},
    reconn: { style: {} }, pauseBtn: { classList: classes() }, shortcutDockBtn: {},
    liveDiag: diagnostics, liveDiagClient: {}, liveDiagHost: {},
    liveDiagOpen: new EventTarget(), liveDiagRefresh: new EventTarget(), liveDiagClose: new EventTarget() };
  const sources = [], appended = [], removed = [], revoked = [];
  class MediaSource extends EventTarget {
    static isTypeSupported(mime) { return mime === 'video/mp4; codecs="avc1.42C01E"'; }
    constructor() { super(); sources.push(this); this.readyState = 'closed'; }
    endOfStream() { this.readyState = 'ended'; }
    addSourceBuffer() {
      const buffer = Object.assign(new EventTarget(), { buffered: { length: 0 }, appendBuffer(bytes) {
        appended.push(Buffer.from(bytes));
        if (mediaRanges) buffer.buffered = mediaRanges(bytes);
        queueMicrotask(() => buffer.dispatchEvent(new Event('updateend')));
      } });
      return buffer;
    }
    removeSourceBuffer(buffer) { removed.push(buffer); }
  }
  const document = Object.assign(new EventTarget(), { hidden: false,
    documentElement: { dataset: hosted ? { soullinkDevice: cloudDevice } : {} }, body: { classList: classes() } });
  const opened = [];
  const window = Object.assign(new EventTarget(), { MediaSource: mediaSupported ? MediaSource : undefined,
    isSecureContext: secureContext, open: (...args) => opened.push(args) });
  const requests = [], decoders = [], decodedChunks = [], timers = new Map(), releases = [], ordered = [], cursors = [];
  let nextTimerId = 0;
  const schedule = (callback, delay, kind = 'timer') => {
    const id = ++nextTimerId;
    timers.set(id, { callback, delay, kind });
    return id;
  };
  const cancel = id => timers.delete(id);
  const interpreter = {
    window, document, AbortController, AbortSignal, DOMException, Headers, performance: clock, Date, URLSearchParams,
    URL: { createObjectURL: () => 'blob:fixture-' + sources.length, revokeObjectURL: url => revoked.push(url) },
    navigator: { platform: mobile ? 'iPhone' : 'Win32', userAgent: mobile ? 'iPhone' : '' },
    location: { protocol, hostname: '127.0.0.1', search, replace: url => opened.push([url]) },
    console: { warn: noop }, $: id => elements[id], cur: initial, paused: false, streamFps: 30,
    gameModeEnabled: false, streamFullscreen: null, look: null, curId: '',
    __fpsInfo: {},
    setTimeout: schedule, setInterval: schedule, clearTimeout: cancel, clearInterval: cancel,
    requestAnimationFrame: callback => schedule(callback, 0, 'frame'), cancelAnimationFrame: cancel,
    VideoDecoder: webCodecs ? class {
      constructor(callbacks) { this.callbacks = callbacks; this.state = 'unconfigured'; decoders.push(this); }
      configure() { this.state = 'configured'; }
      reset() { this.state = 'unconfigured'; }
      decode(chunk) { decodedChunks.push(chunk); }
      close() { assert.notEqual(this.state, 'closed'); this.state = 'closed'; }
    } : undefined,
    EncodedVideoChunk: class { constructor(config) { Object.assign(this, config); } },
    async fetch(url, options) {
      requests.push({ url, options });
      const response = await reply(url, options);
      return { headers: new Headers(), ...response };
    },
    releaseAllInputs: keepalive => releases.push({ keepalive, session: interpreter.cur }),
    hasHeldInput: () => true,
    plLifecycleExit: noop, closeShortcutDock: noop, leaveStreamFullscreen: noop,
    syncViewportReset: noop, syncVmouseVisibility: noop, clearViewportTouches: noop,
    stopVmouseEdgePan: noop, closeWsInput: noop, applyFullscreenUi: noop,
    refreshMobileGameLayout: noop, resetMobileViewport: noop, renderFpsInfo: noop,
    hideRemoteCursor: noop, buildUserSwitch: noop, resetSavedList: noop, syncCapture: noop, syncWorkspace: noop,
    renderMobileViewport: noop, sendInputOrdered: (...args) => ordered.push(args),
    updateRemoteCursor: (...args) => cursors.push(args),
  };
  const api = runInNewContext(player + `\n liveRunning = true;
    ({ startPlayback, stopLive, applyRemoteUser, scheduleReconnect, startFpsPolling,
      postInputRaw, createFramedH264Reader, createFmp4SegmentReader, fmp4FragmentInfo, fmp4CatchUpTarget, consumeCursorEcho })`, interpreter);
  return { api, document, window, canvas, video, timers, requests, decoders, sources, appended, removed, revoked,
    openSource() {
      const source = sources.at(-1);
      source.readyState = 'open';
      source.dispatchEvent(new Event('sourceopen'));
    },
    runTimer(delay) {
      const [id, timer] = [...timers].find(([, timer]) => timer.delay === delay);
      timers.delete(id);
      timer.callback();
    },
    drawn: () => drawn, releases, pause: () => elements.pauseBtn.onclick(),
    message: () => elements.phtxt.textContent, prompt: () => elements.reconn.onclick(), opened, ordered, cursors,
    diagnostics, decodedChunks, openDiagnostics: () => elements.liveDiagOpen.dispatchEvent(new Event('click')),
    clientDiag: () => elements.liveDiagClient.textContent, hostDiag: () => elements.liveDiagHost.textContent };
}

const mp4Box = (type, payload) => {
  const header = Buffer.alloc(8);
  header.writeUInt32BE(header.length + payload.length);
  header.write(type, 4, 'ascii');
  return Buffer.concat([header, Buffer.from(payload)]);
};
const initMp4 = Buffer.concat([mp4Box('ftyp', [1]), mp4Box('moov', [2, 3])]);
const fragment = Buffer.concat([mp4Box('moof', [4, 5]), mp4Box('mdat', [6, 7, 8])]);

function mediaFragment(firstTicks, samples, keyFirst = true) {
  const tfdt = Buffer.alloc(12);
  tfdt.writeUInt32BE(1 << 24);
  tfdt.writeBigUInt64BE(BigInt(firstTicks), 4);
  const trun = Buffer.alloc(12 + samples.length * 12);
  trun.writeUInt32BE(0x701);
  trun.writeUInt32BE(samples.length, 4);
  for (const [i, duration] of samples.entries()) {
    trun.writeUInt32BE(duration, 12 + i * 12);
    trun.writeUInt32BE(1, 16 + i * 12);
    trun.writeUInt32BE(i === 0 && keyFirst ? 0x02000000 : 0x01010000, 20 + i * 12);
  }
  return Buffer.concat([mp4Box('moof', mp4Box('traf', Buffer.concat([mp4Box('tfdt', tfdt), mp4Box('trun', trun)]))),
    mp4Box('mdat', new Uint8Array(samples.length))]);
}

function videoResponse(onCancel = noop) {
  let bytes = Buffer.concat([initMp4, fragment]);
  const pending = deferred();
  const cancel = async () => { onCancel(); pending.resolve({ done: true }); };
  return {
    ok: true,
    headers: new Headers({ 'Content-Type': 'video/mp4', 'X-SoulLink-Codec': 'avc1.42C01E' }),
    body: { cancel, getReader: () => ({ cancel, read() {
      if (!bytes) return pending.promise;
      const value = bytes;
      bytes = null;
      return Promise.resolve({ value });
    } }) },
  };
}

test('diagnostics combine browser and PC progress and cancel the old session probe', async () => {
  const firstProbe = deferred();
  const secondProbe = deferred();
  const f = fixture({ reply: url => {
    if (url.startsWith('/api/live/diagnostics?')) {
      return url.endsWith('=4') ? firstProbe.promise : secondProbe.promise;
    }
    return deferred().promise;
  } });
  const diagResponse = stage => ({
    ok: true,
    headers: new Headers({ 'Content-Type': 'application/json' }),
    json: async () => ({ ok: true, stage }),
  });

  f.api.startPlayback();
  f.openDiagnostics();
  const firstRequest = f.requests.find(({ url }) => url.endsWith('sessionId=4'));
  assert.match(f.clientDiag(), /fMP4.*等待 HTTP 响应/);
  f.api.applyRemoteUser(second);
  assert.equal(firstRequest.options.signal.aborted, true);
  assert.equal(f.diagnostics.open, false);
  f.openDiagnostics();
  secondProbe.resolve(diagResponse('waiting_encode'));
  await settle();
  assert.match(f.hostDiag(), /等待视频输出/);
  firstProbe.resolve(diagResponse('agent_rejected'));
  await settle();
  assert.match(f.hostDiag(), /等待视频输出/);
  f.api.stopLive();
});

test('pause preserves a single diagnostic snapshot for the selected Windows session', async () => {
  let now = 100;
  const pending = deferred();
  const f = fixture({ clock: { now: () => now }, reply: url => url.startsWith('/api/live/diagnostics?')
    ? Promise.resolve({ status: 404 }) : pending.promise });
  f.api.startPlayback();
  now = 220;
  pending.resolve({ ...videoResponse(), status: 200 });
  await settle();
  now = 300;
  f.openSource();
  await settle();
  now = 450;
  f.video.dispatchEvent(new Event('playing'));
  f.video.getVideoPlaybackQuality = () => ({ totalVideoFrames: 19, droppedVideoFrames: 1 });
  now = 5900;
  f.pause();
  now = 7500;
  f.video.getVideoPlaybackQuality = () => ({ totalVideoFrames: 0, droppedVideoFrames: 0 });
  f.openDiagnostics();
  assert.match(f.clientDiag(), /^已暂停\n上次播放（暂停前）\nfMP4/);
  assert.match(f.clientDiag(), /本次连接 5\.8 秒/);
  assert.match(f.clientDiag(), /HTTP 响应 120 ms · 首个媒体分片 200 ms · 开始播放 350 ms/);
  assert.match(f.clientDiag(), /总帧 19 · 掉帧 1（5\.3%）/);
  f.api.applyRemoteUser({ ...first, sessionId: second.sessionId });
  f.openDiagnostics();
  assert.equal(f.clientDiag(), '已暂停');
  f.api.applyRemoteUser(second);
  f.openDiagnostics();
  assert.equal(f.clientDiag(), '已暂停');
});

test('fMP4 diagnostics report video dimensions and count only actual catch-up seeks', async () => {
  let now = 100;
  const f = fixture({ clock: { now: () => now },
    mediaRanges: () => ({ length: 1, start: () => 0, end: () => 4 }),
    reply: async url => url.startsWith('/api/live/diagnostics?') ? { status: 404 } : videoResponse() });
  f.api.startPlayback();
  await settle();
  f.openSource();
  await settle();
  Object.assign(f.video, { readyState: 2, videoWidth: 1920, videoHeight: 1080, currentTime: 3.8 });
  f.video.dispatchEvent(new Event('playing'));
  f.openDiagnostics();
  assert.match(f.clientDiag(), /视频尺寸 1920 × 1080 · 主动追帧跳转 0 次/);

  f.video.currentTime = 1;
  f.video.dispatchEvent(new Event('timeupdate'));
  assert.equal(f.video.currentTime, 3.65);
  assert.match(f.clientDiag(), /主动追帧跳转 1 次/);
  f.video.currentTime = 2;
  now += 200;
  f.video.dispatchEvent(new Event('timeupdate'));
  assert.equal(f.video.currentTime, 2);
  assert.match(f.clientDiag(), /主动追帧跳转 1 次/);
  now += 600;
  f.video.dispatchEvent(new Event('timeupdate'));
  assert.equal(f.video.currentTime, 3.65);
  assert.match(f.clientDiag(), /主动追帧跳转 2 次/);

  f.pause();
  f.video.videoWidth = 0;
  f.openDiagnostics();
  assert.match(f.clientDiag(), /视频尺寸 1920 × 1080 · 主动追帧跳转 2 次/);
  f.pause();
  await settle();
  f.openSource();
  await settle();
  f.video.dispatchEvent(new Event('playing'));
  f.openDiagnostics();
  assert.match(f.clientDiag(), /主动追帧跳转 0 次/);
  f.api.stopLive();
});

test('switching accounts aborts a delayed fMP4 response without replacing the new video', async () => {
  const pending = deferred();
  let canceledLateBody = 0;
  const f = fixture({ reply: url => url.includes('/first/') ? pending.promise : Promise.resolve(videoResponse()) });
  f.api.startPlayback();
  f.api.applyRemoteUser(second);
  await settle();
  f.openSource();
  assert.equal(f.video.src, 'blob:fixture-1');
  assert.equal(f.requests[0].options.signal.aborted, true);
  pending.resolve(videoResponse(() => canceledLateBody++));
  await settle();
  assert.equal(f.video.src, 'blob:fixture-1');
  assert.equal(f.video.plays, 1);
  assert.equal(canceledLateBody, 1);
  assert.equal(f.sources.length, 1);
  assert.equal(f.releases[0].session, first);
  assert.deepEqual(f.requests.map(({ url }) => url), ['/api/web-stream/first/fmp4', '/api/web-stream/second/fmp4']);
  assert.deepEqual(f.requests.map(({ options }) => options.headers['X-SoulLink-Web-Session']), ['4', '5']);
  f.pause();
  f.api.stopLive();
  assert.equal(f.video.src, '');
  assert.equal(f.video.paused, true);
  assert.equal(f.video.classList.contains('show'), false);
  assert.equal(f.timers.size, 0);
});

test('mobile playback requests cursor echo once and ignores a late echo after pause', async () => {
  const f = fixture({ reply: () => Promise.resolve(videoResponse()) });
  f.api.startPlayback();
  await settle();
  f.openSource();
  await settle();
  f.video.dispatchEvent(new Event('playing'));
  f.video.dispatchEvent(new Event('playing'));
  assert.deepEqual(f.ordered, [['noop', -1, -1]]);
  f.api.consumeCursorEcho({ cursor: { nx: .2, ny: .3, visible: false } });
  assert.deepEqual(f.cursors, [[.2, .3, false]]);
  f.pause();
  f.api.consumeCursorEcho({ cursor: { nx: .4, ny: .5, visible: true } });
  assert.deepEqual(f.cursors, [[.2, .3, false]]);
});

test('pagehide frees fMP4 media resources until pageshow', async () => {
  let canceled = 0;
  const f = fixture({ reply: () => Promise.resolve(videoResponse(() => canceled++)) });
  f.api.startPlayback();
  await settle();
  f.openSource();
  await settle();
  f.window.dispatchEvent(new Event('pagehide'));
  f.window.dispatchEvent(new Event('online'));
  assert.equal(canceled, 1);
  assert.equal(f.removed.length, 1);
  assert.deepEqual(f.revoked, ['blob:fixture-1']);
  assert.equal(f.video.plays, 1);
  assert.equal(f.video.paused, true);
  assert.equal(f.timers.size, 0);
  assert.equal(f.releases.at(-1).keepalive, true);
  assert.equal(f.requests.length, 1);
  f.window.dispatchEvent(Object.assign(new Event('pageshow'), { persisted: true }));
  await settle();
  assert.equal(f.sources.length, 2);
  assert.equal(f.requests.length, 2);
});

test('hiding a direct stream closes its decoder, cancels I/O and clears the canvas', async () => {
  const read = deferred();
  const pendingIdr = deferred();
  const pendingInfo = deferred();
  let infoCount = 0, readerCancelled = 0;
  let seed = framedH264([0x67, 66, 192, 30], [0x68, 0xaa], [0x65, 0xf0]);
  const f = fixture({ mobile: false, reply: url => {
    if (url.endsWith('/api/info')) {
      return ++infoCount === 1 ? pendingInfo.promise : Promise.resolve({ ok: true, json: async () => ({ streamVersion: 2 }) });
    }
    if (url.endsWith('/api/idr')) return pendingIdr.promise;
    return Promise.resolve({ ok: true, body: { getReader: () => ({
      read() {
        const value = seed;
        seed = null;
        return value ? Promise.resolve({ value }) : read.promise;
      },
      cancel: async () => { readerCancelled++; read.resolve({ done: true }); },
    }) } });
  } });
  f.api.startFpsPolling();
  f.api.startPlayback();
  await settle();
  const [decoder] = f.decoders;
  let framesClosed = 0;
  const frame = { displayWidth: 1920, displayHeight: 1080, timestamp: f.decodedChunks[0].timestamp, close: () => framesClosed++ };
  decoder.callbacks.output(frame);
  decoder.callbacks.error(new Error('fixture decode error'));
  f.api.scheduleReconnect();
  f.document.hidden = true;
  f.document.dispatchEvent(new Event('visibilitychange'));
  decoder.callbacks.output(frame);
  assert.equal(decoder.state, 'closed');
  assert.equal(readerCancelled, 1);
  assert.equal(f.canvas.classList.contains('show'), false);
  assert.deepEqual([f.canvas.width, f.canvas.height], [1, 1]);
  assert.equal(f.drawn(), 1);
  assert.equal(framesClosed, 2);
  assert.equal(f.timers.size, 0);
  for (const { options } of [f.requests[0], ...f.requests.slice(2)]) {
    assert.equal(options.signal.aborted, true);
  }
  pendingInfo.resolve({ json: async () => ({}) });
  pendingIdr.resolve({ json: async () => ({ ok: true }) });
  await settle();
  assert.equal(f.decoders.length, 1);
});

test('fMP4 parser separates complete media units across arbitrary HTTP read boundaries', async () => {
  const { api } = fixture({ reply: noop });
  const bytes = Buffer.concat([initMp4, fragment]);
  let offset = 0;
  const next = api.createFmp4SegmentReader({ async read() {
    if (offset === bytes.length) return { done: true };
    const chunk = bytes.subarray(offset, offset + 3);
    offset += chunk.length;
    return { value: chunk, done: false };
  } });
  assert.deepEqual(Buffer.from(await next(true)), initMp4);
  assert.deepEqual(Buffer.from(await next(false)), fragment);
  assert.equal(await next(false), null);

  const truncated = [fragment.subarray(0, fragment.length - 1)];
  const bad = api.createFmp4SegmentReader({ async read() {
    return truncated.length ? { value: truncated.shift(), done: false } : { done: true };
  } });
  await assert.rejects(bad(false), /分片不完整/);
});

test('fMP4 back-buffer trimming recognizes the relay keyframe boundary only on sync samples', () => {
  const { api } = fixture({ reply: noop });
  assert.deepEqual({ ...api.fmp4FragmentInfo(mediaFragment(225000, [9000, 90000])) },
    { keyframe: 2.5, tail: 2.6, duration: 1 });
  assert.equal(api.fmp4FragmentInfo(mediaFragment(225000, [9000], false)).keyframe, null);
  assert.equal(api.fmp4FragmentInfo(mediaFragment(225000, [9000, 0])).tail, null);
});

test('fMP4 catches up from a sub-1.5 second backlog and leaves the last static sample playing', () => {
  const { api } = fixture({ reply: noop });
  const short = api.fmp4FragmentInfo(mediaFragment(90000, [9000, 9000]));
  const staticSample = api.fmp4FragmentInfo(mediaFragment(90000, [9000, 90000]));
  assert.ok(Math.abs(api.fmp4CatchUpTarget(.45, .1, 1.2, short) - .94) < 1e-9);
  assert.equal(api.fmp4CatchUpTarget(1.15, .1, 2.1, staticSample), null);
  assert.equal(api.fmp4CatchUpTarget(.8, .1, 1.2, short), null);
  assert.equal(api.fmp4CatchUpTarget(.45, .1, 1.2, null), null);
  assert.equal(api.fmp4CatchUpTarget(.4, 1, 2.1, staticSample), 1.11);
});

test('fMP4 drains through clean EOF and keeps its final frame before automatic reconnect', async () => {
  const eof = deferred();
  const f = fixture({ reply: () => ({
    ok: true, headers: new Headers({ 'Content-Type': 'video/mp4', 'X-SoulLink-Codec': 'avc1.42C01E' }),
    body: { getReader() {
      let bytes = Buffer.concat([initMp4, mediaFragment(0, [90000])]);
      return { read() {
        const value = bytes;
        bytes = null;
        return value ? Promise.resolve({ value }) : eof.promise;
      }, cancel: async () => eof.resolve({ done: true }) };
    } },
  }) });
  f.api.startPlayback();
  await settle();
  f.openSource();
  await settle();
  Object.assign(f.video, { readyState: 2, videoWidth: 640, videoHeight: 360 });
  f.video.dispatchEvent(new Event('playing'));
  eof.resolve({ done: true });
  await settle();
  assert.equal(f.sources[0].readyState, 'ended');
  assert.equal(f.drawn(), 0);
  assert.equal(f.video.classList.contains('show'), true);
  f.video.dispatchEvent(new Event('ended'));
  assert.equal(f.video.classList.contains('show'), false);
  assert.equal(f.canvas.classList.contains('show'), true);
  assert.equal(f.drawn(), 1);
  f.pause();
});

test('old mobile bookmark uses session-bound fMP4 video and input and releases them on pause', async () => {
  let canceledRead = 0;
  const f = fixture({ search: '?live=hls', reply: url => {
    if (url.endsWith('/input')) return Promise.resolve({ json: async () => ({ ok: true }) });
    return Promise.resolve(videoResponse(() => canceledRead++));
  } });
  f.api.startPlayback();
  await settle();
  f.openSource();
  await settle();
  assert.deepEqual(f.appended, [initMp4, fragment]);
  assert.equal(f.video.plays, 1);
  assert.equal(f.video.disableRemotePlayback, true);
  assert.deepEqual(await f.api.postInputRaw({ action: 'keyup' }, true), { ok: true });
  assert.deepEqual(f.requests.map(req => req.url), ['/api/web-stream/first/fmp4', '/api/web-stream/first/input']);
  for (const req of f.requests) {
    assert.equal(req.options.headers['X-SoulLink-Web-Stream'], '1');
    assert.equal(req.options.headers['X-SoulLink-Web-Session'], '4');
  }
  f.pause();
  await settle();
  assert.equal(f.requests[0].options.signal.aborted, true);
  assert.equal(canceledRead, 1);
  assert.equal(f.removed.length, 1);
  assert.deepEqual(f.revoked, ['blob:fixture-1']);
  assert.equal(f.video.src, '');
  assert.equal(f.video.paused, true);
  assert.equal(f.timers.size, 0);
});

test('unsupported mobile browser gets actionable guidance without starting playback', () => {
  const f = fixture({ mediaSupported: false, reply: noop });
  f.api.startPlayback();
  assert.match(f.message(), /不支持实时视频播放.*新版 Chrome、Edge/);
  assert.equal(f.requests.length, 0);
  assert.equal(f.timers.size, 0);
});

test('desktop falls back to authenticated fMP4 and input after direct startup fails', async () => {
  const f = fixture({ mobile: false, reply: async url => {
    if (url.endsWith('/api/info')) return { ok: true, json: async () => ({ streamVersion: 1 }) };
    if (url.endsWith('/stream')) return { ok: false, status: 503 };
    if (url.endsWith('/input')) return { json: async () => ({ ok: true }) };
    return videoResponse();
  } });
  f.api.startPlayback();
  await settle();
  assert.equal(f.decoders[0].state, 'closed');
  assert.equal(f.requests[1].options.signal.aborted, true);
  assert.equal(f.sources.length, 1);
  assert.deepEqual(await f.api.postInputRaw({ action: 'keyup' }, true), { ok: true });
  assert.deepEqual(f.requests.map(({ url }) => url), ['http://127.0.0.1:9123/api/info',
    'http://127.0.0.1:9123/stream', '/api/web-stream/first/fmp4', '/api/web-stream/first/input']);
  assert.equal(f.requests.at(-1).options.headers['X-SoulLink-Web-Session'], '4');
  f.pause();
});

test('insecure LAN pages, unsupported browsers and explicit fMP4 use the compatibility path', async () => {
  const cases = [
    [{ secureContext: false }, /安全上下文/],
    [{ webCodecs: false }, /浏览器不支持 WebCodecs/],
    [{ search: '?live=fmp4' }, /网址指定 fMP4/],
  ];
  for (const [overrides, reason] of cases) {
    const f = fixture({ mobile: false, ...overrides, reply: async () => videoResponse() });
    f.diagnostics.showModal();
    f.api.startPlayback();
    await settle();
    assert.deepEqual(f.requests.map(({ url }) => url), ['/api/web-stream/first/fmp4']);
    assert.match(f.clientDiag(), reason);
    f.pause();
  }
});

test('HTTPS desktop routes raw H.264, keyframe requests and input through its authenticated origin', async () => {
  const waiting = deferred();
  let canceled = 0;
  const f = fixture({ mobile: false, protocol: 'https:', reply: async url => {
    if (!url.endsWith('/stream?v=2')) return { json: async () => ({ ok: true }) };
    return { ok: true, body: { getReader: () => ({ read: () => waiting.promise, cancel: async () => {
      canceled++;
      waiting.resolve({ done: true });
    } }) } };
  } });
  f.api.startPlayback();
  await settle();
  f.runTimer(2000);
  assert.deepEqual(await f.api.postInputRaw({ action: 'keyup' }, false), { ok: true });
  assert.deepEqual(f.requests.map(({ url }) => url), ['/api/web-stream/first/stream?v=2',
    '/api/web-stream/first/idr', '/api/web-stream/first/input']);
  for (const { options } of f.requests) {
    assert.equal(options.headers['X-SoulLink-Web-Stream'], '1');
    assert.equal(options.headers['X-SoulLink-Web-Session'], '4');
    assert.equal(options.headers['X-SoulLink-Token'], undefined);
  }
  assert.equal(f.requests[0].options.credentials, 'same-origin');
  assert.equal(f.requests[1].options.credentials, 'same-origin');
  assert.equal(f.sources.length, 0);
  f.pause();
  assert.equal(canceled, 1);
  assert.equal(f.requests[0].options.signal.aborted, true);
  assert.equal(f.requests[1].options.signal.aborted, true);
  assert.equal(f.decoders[0].state, 'closed');
  assert.equal(f.timers.size, 0);
});

test('HTTPS desktop falls back to Annex-B only for the older agent protocol response', async () => {
  const waiting = deferred();
  let canceled = 0;
  const f = fixture({ mobile: false, protocol: 'https:', reply: async url => {
    if (url.endsWith('/stream?v=2')) return { status: 409, ok: false,
      headers: new Headers({ 'X-SoulLink-Video-Issue': 'video_protocol' }),
      body: { cancel: async () => canceled++ } };
    return { ok: true, body: { getReader: () => ({ read: () => waiting.promise,
      cancel: async () => waiting.resolve({ done: true }) }) } };
  } });
  f.api.startPlayback();
  await settle();
  assert.deepEqual(f.requests.map(({ url }) => url), ['/api/web-stream/first/stream?v=2', '/api/web-stream/first/stream']);
  assert.equal(canceled, 1);
  assert.equal(f.decoders[0].state, 'unconfigured');
  assert.equal(f.sources.length, 0);
  f.pause();
});

test('HTTPS desktop respects same-origin authentication, permission and session failures', async () => {
  for (const [status, message] of [[401, /需要网页登录/], [403, /关闭或没有观看权限/], [409, /会话或代理已变更/]]) {
    let canceled = 0;
    const f = fixture({ mobile: false, protocol: 'https:', reply: async () => ({ status, ok: false,
      body: { cancel: async () => canceled++ } }) });
    f.api.startPlayback();
    await settle();
    assert.match(f.message(), message);
    assert.deepEqual(f.requests.map(({ url }) => url), ['/api/web-stream/first/stream?v=2']);
    assert.equal(f.requests[0].options.signal.aborted, true);
    assert.equal(canceled, 1);
    assert.equal(f.decoders[0].state, 'closed');
    assert.equal(f.timers.size, 0);
  }
});

test('HTTPS desktop falls back to fMP4 after raw startup fails and retries raw video for a new Windows session', async () => {
  const f = fixture({ mobile: false, protocol: 'https:', reply: async url =>
    url.endsWith('/stream?v=2') ? { status: 503, ok: false } : videoResponse() });
  f.diagnostics.showModal();
  f.api.startPlayback();
  await settle();
  assert.match(f.clientDiag(), /WebCodecs 起播失败/);
  assert.equal(f.decoders[0].state, 'closed');
  f.api.applyRemoteUser({ ...first, sessionId: 8 });
  await settle();
  assert.deepEqual(f.requests.filter(req => req.url.startsWith('/api/web-stream/')).map(({ url, options }) =>
    [url, options.headers['X-SoulLink-Web-Session']]), [
    ['/api/web-stream/first/stream?v=2', '4'], ['/api/web-stream/first/fmp4', '4'],
    ['/api/web-stream/first/stream?v=2', '8'], ['/api/web-stream/first/fmp4', '8'],
  ]);
  assert.equal(f.requests[1].options.signal.aborted, true);
  f.pause();
});

test('initial fMP4 transient failure backs off and reconnects', async () => {
  let attempts = 0;
  const f = fixture({ reply: async () => ++attempts === 1 ? { status: 503, ok: false } : videoResponse() });
  f.api.startPlayback();
  await settle();
  assert.match(f.message(), /HTTP 503.*自动重连/);
  assert.equal(f.requests[0].options.signal.aborted, true);
  assert.equal(f.timers.size, 1);
  f.runTimer(500);
  await settle();
  assert.equal(f.requests.length, 2);
  assert.equal(f.sources.length, 1);
  f.pause();
});

test('fMP4 authentication error points to the existing sign-in flow without starting another stream', async () => {
  const f = fixture({ reply: () => Promise.resolve({ status: 401, ok: false }) });
  f.api.startPlayback();
  await settle();
  assert.match(f.message(), /需要网页登录/);
  f.prompt();
  assert.deepEqual(f.opened, [['/taskedit/login', '_blank', 'noopener']]);
  assert.match(f.message(), /重新连接/);
  assert.equal(f.requests.length, 1);
  assert.equal(f.requests[0].options.signal.aborted, true);
  assert.equal(f.timers.size, 0);
});

test('hosted browser uses device-bound H.264, fMP4 fallback and the same input route', async () => {
  const f = fixture({ hosted: true, protocol: 'https:', initial: { ...first, videoEnabled: true }, reply: async url => {
    if (url.includes('/stream?')) return { ok: false, status: 503 };
    if (url.includes('/input?')) return { json: async () => ({ ok: true }) };
    return videoResponse();
  } });
  f.api.startPlayback();
  await settle();
  assert.equal(f.decoders[0].state, 'closed');
  assert.equal(f.sources.length, 1);
  assert.deepEqual(await f.api.postInputRaw({ action: 'keyup' }, true), { ok: true });
  assert.deepEqual(f.requests.map(({ url }) => url), [cloudProxy + '/stream?sessionId=4&v=2',
    cloudProxy + '/stream/fmp4?sessionId=4', cloudProxy + '/stream/input?sessionId=4']);
  const input = f.requests.at(-1).options;
  assert.equal(input.method, 'POST');
  assert.equal(input.headers.get('X-SoulLink-Browser'), '1');
  assert.equal(input.headers.get('X-SoulLink-Web-Session'), null);
  assert.equal(input.credentials, 'same-origin');
  f.pause();
});

test('hosted read-only session can watch and cannot send input', async () => {
  const f = fixture({ hosted: true, protocol: 'https:', webCodecs: false,
    initial: { ...first, videoEnabled: true, remoteControlEnabled: false }, reply: async () => videoResponse() });
  f.api.startPlayback();
  await settle();
  f.openSource();
  await settle();
  f.video.dispatchEvent(new Event('playing'));
  assert.deepEqual(f.appended, [initMp4, fragment]);
  assert.deepEqual(f.ordered, []);
  assert.equal(await f.api.postInputRaw({ action: 'keyup' }, true), null);
  assert.deepEqual(f.requests.map(({ url }) => url), [cloudProxy + '/stream/fmp4?sessionId=4']);
  f.pause();
});

const framedH264 = (...nals) => {
  const data = Buffer.concat(nals.map(nal => Buffer.from([0, 0, 0, 1, ...nal])));
  const header = Buffer.alloc(4);
  header.writeUInt32BE(data.length);
  return Buffer.concat([header, data]);
};

test('a changed desktop SPS with the same AVC profile waits for an IDR and restores separate parameter packets', async () => {
  const sps = [0x67, 66, 192, 30, 0x11], replacement = [0x67, 66, 192, 30, 0x22];
  const pps = [0x68, 0xaa], key = [0x65, 0xf0];
  const frames = [framedH264(sps, pps, key), framedH264(replacement), framedH264([0x41, 0xaa]), framedH264(key)];
  const pending = deferred();
  const f = fixture({ hosted: true, protocol: 'https:', initial: { ...first, videoEnabled: true }, reply: async url => {
    if (url.includes('/idr?')) return { ok: true, json: async () => ({ ok: true }) };
    return { ok: true, body: { getReader: () => ({
      read: () => frames.length ? Promise.resolve({ value: frames.shift() }) : pending.promise,
      cancel: async () => pending.resolve({ done: true }),
    }) } };
  } });
  f.api.startPlayback();
  await settle();
  assert.deepEqual(f.decodedChunks.map(frame => frame.type), ['key', 'key']);
  assert.deepEqual(Buffer.from(f.decodedChunks[1].data), framedH264(replacement, pps, key).subarray(4));
  f.pause();
});

function latencyFixture() {
  let now = 0, waiting;
  const ack = deferred();
  const f = fixture({ mobile: false, clock: { now: () => now }, reply: url => {
    if (url.endsWith('/api/info')) return { ok: true, json: async () => ({ streamVersion: 2 }) };
    if (url.endsWith('/api/idr')) return ack.promise;
    return { ok: true, body: { getReader: () => ({
      read: () => (waiting = deferred()).promise,
      cancel: async () => waiting?.resolve({ done: true }),
    }) } };
  } });
  f.api.startPlayback();
  return {
    f, ack,
    async push(value, at) { now = at; waiting.resolve({ value }); await settle(); },
    output(chunk, at) {
      now = at;
      let closed = false;
      const frame = { timestamp: chunk.timestamp, displayWidth: 320, displayHeight: 180,
        close() { assert.equal(closed, false); closed = true; } };
      f.decoders[0].callbacks.output(frame);
      assert.equal(closed, true);
    },
  };
}

test('WebCodecs recovers shallow aged backlog before IDR acknowledgment and never feeds broken deltas', async () => {
  const test = latencyFixture(), { f } = test;
  await settle();
  const key = framedH264([0x67, 66, 192, 30], [0x68, 0xaa], [0x65, 0xf0]);
  const delta = framedH264([0x41, 0xf0]);
  f.decoders[0].decodeQueueSize = 0;
  await test.push(key, 100);
  test.output(f.decodedChunks[0], 115);
  await test.push(delta, 200);
  await test.push(delta, 550);
  await test.push(delta, 600);
  assert.deepEqual(f.decodedChunks.map(chunk => chunk.type), ['key', 'delta']);
  assert.equal(f.requests.filter(req => req.url.endsWith('/api/idr')).length, 1);
  await test.push(key, 620);
  await test.push(delta, 660);
  test.ack.resolve({ ok: true, json: async () => ({ ok: true }) });
  await settle();
  test.output(f.decodedChunks[1], 665); // output from before reset
  test.output(f.decodedChunks[2], 670);
  assert.equal(f.drawn(), 2);
  assert.deepEqual(f.decodedChunks.map(chunk => chunk.type), ['key', 'delta', 'key', 'delta']);
  assert.equal(f.window.__slVideoMetrics.ageRecoveries, 1);
  assert.equal(f.window.__slVideoMetrics.skipped, 2);
  f.pause();
});

test('WebCodecs does not draw obsolete outputs but keeps a late final static picture', async () => {
  const test = latencyFixture(), { f } = test;
  await settle();
  const key = framedH264([0x67, 66, 192, 30], [0x68, 0xaa], [0x65, 0xf0]);
  const delta = framedH264([0x41, 0xf0]);
  await test.push(key, 100);
  test.output(f.decodedChunks[0], 115);
  await test.push(delta, 200);
  await test.push(delta, 250);
  test.output(f.decodedChunks[1], 750);
  assert.equal(f.drawn(), 1);
  assert.equal(f.window.__slVideoMetrics.staleOutputs, 1);
  test.output(f.decodedChunks[2], 900);
  assert.equal(f.drawn(), 2);
  assert.equal(f.window.__slVideoMetrics.decoded, 3);
  assert.equal(f.window.__slVideoMetrics.presented, 2);
  f.pause();
});

test('an initial decode burst preserves the first key output while dependent deltas wait', async () => {
  const test = latencyFixture(), { f } = test;
  await settle();
  const key = framedH264([0x67, 66, 192, 30], [0x68, 0xaa], [0x65, 0xf0]);
  await test.push(key, 100);
  f.decoders[0].decodeQueueSize = 6;
  await test.push(framedH264([0x41, 0xf0]), 130);
  assert.equal(f.decodedChunks.length, 1);
  test.output(f.decodedChunks[0], 650);
  assert.equal(f.drawn(), 1);
  f.pause();
});

test('legacy Annex-B submits the final complete keyframe and waits for codec output on EOF', async () => {
  const bytes = deferred(), eof = deferred();
  let firstRead = true;
  const f = fixture({ mobile: false, reply: url => {
    if (url.endsWith('/api/info')) return { ok: true, json: async () => ({ streamVersion: 1 }) };
    return { ok: true, body: { getReader: () => ({
      read() {
        if (!firstRead) return eof.promise;
        firstRead = false;
        return bytes.promise;
      },
      cancel: async () => eof.resolve({ done: true }),
    }) } };
  } });
  f.api.startPlayback();
  await settle();
  const decoder = f.decoders[0];
  const drain = deferred();
  decoder.flush = () => drain.promise;
  bytes.resolve({ value: framedH264([0x67, 66, 192, 30], [0x68, 0xaa], [0x65, 0xf0]).subarray(4) });
  await settle();
  assert.equal(f.decodedChunks.length, 0);
  eof.resolve({ done: true });
  await settle();
  assert.equal(f.decodedChunks.length, 1);
  assert.equal(decoder.state, 'configured');
  decoder.callbacks.output({ timestamp: f.decodedChunks[0].timestamp, displayWidth: 320, displayHeight: 180, close() {} });
  drain.resolve();
  await settle();
  assert.equal(decoder.state, 'closed');
  assert.equal(f.drawn(), 1);
  assert.equal(f.canvas.classList.contains('show'), true);
  f.pause();
});

test('length-prefixed H.264 reader handles split headers and bounded payloads', async () => {
  const { api } = fixture({ reply: noop });
  const key = framedH264([0x67, 66, 192, 30], [0x65, 0xf0]);
  const delta = framedH264([0x41, 0xf0]);
  const chunks = [key.subarray(0, 2), key.subarray(2, 8), Buffer.concat([key.subarray(8), delta])];
  const read = api.createFramedH264Reader({ async read() {
    return chunks.length ? { value: chunks.shift() } : { done: true };
  } });
  assert.deepEqual(Buffer.from(await read()), key.subarray(4));
  assert.deepEqual(Buffer.from(await read()), delta.subarray(4));
  assert.equal(await read(), null);

  for (const [input, expected] of [[Buffer.from([1, 0, 0, 1]), /长度无效/], [delta.subarray(0, 5), /视频帧不完整/]]) {
    let next = input;
    const bad = api.createFramedH264Reader({ async read() {
      const value = next;
      next = null;
      return value ? { value } : { done: true };
    } });
    await assert.rejects(bad(), expected);
  }
});

test('hosted WebCodecs requests one IDR and does not resume deltas after its decode queue drains', async () => {
  const key = framedH264([0x67, 66, 192, 30], [0x65, 0xf0]);
  const delta = framedH264([0x41, 0xf0]);
  const frames = [[key, 0], [delta, 6], [delta, 0], [key, 0], [delta, 0]];
  const pending = deferred();
  const f = fixture({ hosted: true, protocol: 'https:', initial: { ...first, videoEnabled: true }, reply: async url => {
    if (url.includes('/idr?')) return { ok: true, json: async () => ({ ok: true }) };
    return { ok: true, body: { getReader: () => ({
      read() {
        if (!frames.length) return pending.promise;
        const [value, queueSize] = frames.shift();
        f.decoders[0].decodeQueueSize = queueSize;
        return Promise.resolve({ value });
      },
      cancel: async () => pending.resolve({ done: true }),
    }) } };
  } });
  f.api.startPlayback();
  await settle();
  assert.deepEqual(f.decodedChunks.map(frame => frame.type), ['key', 'key', 'delta']);
  assert.equal(f.window.__slVideoMetrics.skipped, 2);
  assert.deepEqual(f.requests.map(req => req.url), [cloudProxy + '/stream?sessionId=4&v=2',
    cloudProxy + '/stream/idr?sessionId=4']);
  assert.equal(f.requests.at(-1).options.headers.get('X-SoulLink-Browser'), '1');
  f.pause();
});
