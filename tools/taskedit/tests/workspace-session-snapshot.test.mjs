import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';
import {createContext, runInContext} from 'node:vm';

const html = readFileSync(new URL('../../../docs/web-index.html', import.meta.url), 'utf8');
const functionSource = name => {
  const match = html.match(new RegExp(`^(?:async )?function ${name}\\([^]*?^}`, 'm'));
  assert.ok(match, name);
  return match[0];
};
const fixture = (id, overrides = {}) => ({id, user:id, label:`Host ${id}`, bound:true, online:true,
  bgiRunning:true, recording:true, remoteControlEnabled:true, videoEnabled:true,
  remoteFeatureWrites:true, sessionId:24, directPort:15000, today:{moraIncome:43}, ...overrides});
const response = (sessions, fields = {}) => ({ok:true, snapshotComplete:true, deviceId:'fixture-a',
  directToken:'fixture-media-token', sessions, ...fields});

function browser() {
  let now = 1_000, nextTimer = 0;
  const requests = [], nodes = new Map(), timers = new Map(), events = {};
  const location = {hash:'#/'};
  function createElement() {
    const selectors = new Map();
    return {children:[], style:{}, dataset:{}, setAttribute() {}, removeAttribute(name) { delete this[name]; },
      querySelector(selector) {
        if (!selectors.has(selector)) selectors.set(selector, {});
        return selectors.get(selector);
      },
      insertBefore(child, next) {
        this.children = this.children.filter(node => node !== child);
        this.children.splice(next ? this.children.indexOf(next) : this.children.length, 0, child);
        child.remove = () => { this.children = this.children.filter(node => node !== child); };
      },
      replaceChildren() { this.children = []; }};
  }
  const $ = id => {
    if (!nodes.has(id)) nodes.set(id, createElement());
    return nodes.get(id);
  };
  const document = {hidden:false, body:{classList:{contains:() => false}}, createElement,
    addEventListener(name, action) { events[name] = action; }};
  let selected, stopped = 0;
  const runtime = createContext({$, document, location, homeHistory:{sync(){},stop(){}}, AbortController, DOMException, URLSearchParams,
    Date:class extends Date { static now() { return now; } }, Intl, users:[], cur:null, taskWorkspace:false, workspaceModules:{},
    workspaceAccountId:'', workspaceHome:'', window:{__slToken:''}, hostedDeviceRoot:'', hostedDevice:'',
    directTargetVerified:true, appIsDark:false, accountOrder:[], ledgerViews:new Map(),
    desktopPluginPages:new Map(), hostedStatusRequest:null, stopHostedStatus() {}, scheduleHostedStatus() {},
    stopLive() { stopped++; }, setPh() {}, applyTheme() {}, applySettings() {},
    syncWorkspace(_page, user) { selected = user; }, esc:String, glassIcon:() => '',
    setTimeout(action, interval) { timers.set(++nextTimer, {action, due:now + interval}); return nextTimer; },
    clearTimeout(id) { timers.delete(id); },
    workspaceFetch(path, {signal}) {
      return new Promise((resolve, reject) => requests.push({path, signal, fail:reject,
        finish(data, status = 200) { resolve({ok:status >= 200 && status < 300, status, json:async () => data}); }}));
    }});
  runInContext(html.slice(html.indexOf('let overviewVisible ='), html.indexOf('const overviewNumberFormat =')), runtime);
  runInContext('const overviewNumberFormat = new Intl.NumberFormat("zh-CN"); overviewVisible = true;', runtime);
  for (const name of ['workspaceSessionUsers','workspaceCanView','workspaceCanWrite','workspaceUrl', 'dailyValues', 'userDailyMetrics','formatRdpStatus',
    'updateUserCard','overviewAccounts','orderedOverviewAccounts','renderUsers','workspaceSessionExpired','cancelWorkspaceSessionRequest',
    'stopWorkspaceSessionControls','invalidateWorkspaceSessions','ensureSessions']) runInContext(functionSource(name), runtime);
  const route = functionSource('route');
  runInContext(route.slice(0, route.indexOf('  if (mobileWorkbenchSwitcher.open)')) + '}', runtime);
  const visibility = html.match(/^document.addEventListener\('visibilitychange', \(\) => \{\r?\n  for \(const plugin of desktopPluginPages[^]*?^\}\);/m);
  assert.ok(visibility);
  runInContext(visibility[0], runtime);
  return {runtime, $, requests, document, location, get selected() { return selected; }, get stopped() { return stopped; },
    get cards() { return Array.from(runtime.overviewAccounts()); },
    hide() { document.hidden = true; events.visibilitychange(); },
    show() { document.hidden = false; events.visibilitychange(); },
    advance(ms) { now += ms; },
    runDueTimers() {
      for (const [id, timer] of [...timers]) if (timer.due <= now && timers.delete(id)) timer.action();
    },
    async load(data, status = 200) {
      const pending = runtime.loadUsers();
      requests.at(-1).finish(data, status);
      await pending;
    }};
}

test('the primary desktop stays reachable without becoming a game account, including on refresh and revocation', async () => {
  const site = browser();
  const desktop = fixture('primary-session', {primarySession:true, bgiRunning:false});
  const modules = {primarySessionRemote:true};
  await site.load(response([desktop, fixture('a')], {modules}));
  assert.equal(site.selected.id, 'a');
  assert.deepEqual(site.cards.map(card => card.id), ['a']);
  assert.equal(site.$('mTotal').textContent, 1);
  assert.equal(site.$('mOnline').textContent, 1);
  assert.equal(site.$('primaryDesktop').href, '#/remote/primary-session');
  await site.load(response([desktop], {modules}));
  assert.equal(site.$('mTotal').textContent, 0);
  assert.equal(site.$('primaryDesktop').hidden, false);
  await site.load(response([], {snapshotComplete:false}));
  assert.equal(site.$('primaryDesktop').hidden, true);
  assert.equal(site.$('primaryDesktop').href, undefined);
  await site.load(response([desktop]));
  assert.equal(site.$('primaryDesktop').hidden, true);
});

test('session picker groups by verified device, deduplicates routes and keeps same-name sessions on different PCs', async () => {
  const a = 'a'.repeat(32), b = 'b'.repeat(32), c = 'c'.repeat(32);
  const id = 'acc_a2', calls = [];
  const runtime = createContext({users:[],hostedDevice:a,hostedRoot:'/host/',hostedDeviceRoot:'/host/devices/'+a,
    workspaceHome:'', URLSearchParams,workspaceSavedAliases:()=>({}),
    workspaceDirectoryJson:async path => {
      if (path === '/host/me') return {};
      if (path === '/host/devices') return {devices:[a,a.toUpperCase(),b,c].map(id => ({id,online:true,name:id[0]}))};
      calls.push(path);
      return response([fixture(id,{lanPaired:true}),fixture(id),fixture('disabled',{videoEnabled:false}),
        fixture('primary-session',{primarySession:true})], {deviceId:path.includes(b) ? b : a});
    }});
  for (const name of ['workspaceSessionUsers','workspaceHostName','workspaceParallel','workspaceRoleDirectory',
      'workspaceDevicePath','workspaceRoleUrl']) runInContext(functionSource(name), runtime);
  const groups = await runtime.workspaceRoleDirectory('remote', new AbortController().signal);
  assert.equal(calls.length, 3);
  assert.deepEqual(Array.from(groups,g=>[g.device,g.roles.length]), [[a,1],[b,1]]);
  assert.equal(runtime.workspaceRoleUrl('remote',groups[0],groups[0].roles[0]), '#/remote/'+id);
  assert.equal(runtime.workspaceRoleUrl('remote',groups[1],groups[1].roles[0]), '/host/devices/'+b+'/workspace/#/remote/'+id);
});

test('an incomplete overview retains only display fields and revokes media token, navigation and remote control', async () => {
  const site = browser();
  await site.load(response([fixture('a')]));
  assert.equal(site.requests[0].path, '/api/sessions?picks=1');
  assert.equal(site.runtime.window.__slToken, 'fixture-media-token');
  assert.equal(site.selected.id, 'a');
  site.runtime.cur = site.selected;
  await site.load(response([fixture('bogus')], {snapshotComplete:false, directToken:'unverified-new-token'}));
  assert.equal(site.runtime.users.length, 0);
  assert.equal(site.runtime.cur, null);
  assert.equal(site.stopped, 1);
  assert.equal(site.runtime.window.__slToken, '');
  assert.equal(site.selected, undefined);
  assert.deepEqual(site.cards.map(card => card.id), ['a']);
  assert.ok(!('sessionId' in site.cards[0]) && !('directPort' in site.cards[0]) && !('recording' in site.cards[0]));
  assert.equal(site.runtime.workspaceCanView(site.cards[0]), false);
  assert.equal(site.runtime.workspaceCanWrite(site.cards[0]), false);
  assert.doesNotMatch(site.$('users').children[0].lastActions, /href=/);
  assert.match(site.$('users').children[0].__lastHead, /待刷新/);
  assert.equal(site.$('mOnline').textContent, '—');
  await site.load(response([fixture('a')]));
  assert.equal(site.selected.id, 'a');
  assert.match(site.$('users').children[0].lastActions, /href=/);
});

test('an incomplete refresh does not extend the display lifetime', async () => {
  const site = browser();
  await site.load(response([fixture('a')]));
  site.advance(8000);
  await site.load(response([], {snapshotComplete:false}));
  site.advance(3999);
  assert.equal(site.cards.length, 1);
  site.advance(1);
  site.runDueTimers();
  assert.equal(site.cards.length, 0);
  assert.equal(site.$('users').children.length, 0);
  assert.match(site.$('empty').textContent, /未取得完整/);
});

test('a complete session keeps its authorization on pages without a status poll', async () => {
  const site = browser();
  const pending = site.runtime.ensureSessions();
  site.requests.at(-1).finish(response([fixture('a')]));
  await pending;
  const account = site.runtime.users[0];
  site.advance(60_000);
  assert.equal(site.runtime.workspaceCanView(account), true);
  assert.equal(site.runtime.workspaceCanWrite(account), true);
  await site.load(response([], {snapshotComplete:false}));
  assert.equal(site.runtime.workspaceCanView(account), false);
  assert.equal(site.runtime.workspaceCanWrite(account), false);
  assert.equal(site.cards.length, 0);
});

test('complete empty response and access rejection discard remembered display and token immediately', async () => {
  const site = browser();
  await site.load(response([fixture('a')]));
  await site.load(response([]));
  assert.equal(site.runtime.window.__slToken, '');
  assert.match(site.$('empty').textContent, /还没有绑定账号/);
  await site.load(response([], {snapshotComplete:false}));
  assert.equal(site.cards.length, 0);
  await site.load(response([fixture('b')]));
  await site.load({}, 403);
  assert.equal(site.cards.length, 0);
  assert.match(site.$('empty').textContent, /访问权限已失效/);
  assert.equal(site.runtime.window.__slToken, '');
});

test('explicit losses in a partial snapshot and a different device discard affected remembered accounts', async () => {
  const site = browser();
  await site.load(response([fixture('a'), fixture('b'), fixture('c', {primarySession:true})], {modules:{primarySessionRemote:true}}));
  await site.load(response([fixture('b', {bound:false})], {snapshotComplete:false, modules:{primarySessionRemote:false}}));
  assert.deepEqual(site.cards.map(card => card.id), ['a']);
  await site.load(response([fixture('new')], {snapshotComplete:false, deviceId:'fixture-b'}));
  assert.equal(site.cards.length, 0);
  await site.load(response([fixture('new')], {deviceId:'fixture-b'}));
  assert.deepEqual(site.cards.map(card => card.id), ['new']);
});

test('superseded requests, route changes and hidden pages ignore delayed responses', async () => {
  const site = browser();
  const older = assert.rejects(site.runtime.ensureSessions(), {name:'AbortError'});
  const newer = site.runtime.ensureSessions();
  assert.equal(site.requests[0].signal.aborted, true);
  site.requests[1].finish(response([fixture('new')]));
  await newer;
  site.requests[0].finish(response([fixture('old')], {directToken:'old-token'}));
  await older;
  assert.deepEqual(site.cards.map(card => card.id), ['new']);
  assert.equal(site.runtime.window.__slToken, 'fixture-media-token');

  const changingRoute = assert.rejects(site.runtime.ensureSessions(), {name:'AbortError'});
  site.location.hash = '#/ledger/new';
  site.runtime.route();
  assert.equal(site.requests[2].signal.aborted, true);
  site.requests[2].finish(response([fixture('wrong-page')]));
  await changingRoute;

  const hiding = assert.rejects(site.runtime.ensureSessions(), {name:'AbortError'});
  site.hide();
  assert.equal(site.requests[3].signal.aborted, true);
  site.requests[3].finish(response([fixture('hidden-page')]));
  await hiding;
  assert.deepEqual(site.cards.map(card => card.id), ['new']);
});

test('a network failure and a deadline revoke control before a delayed reply arrives', async () => {
  const site = browser();
  const initial = site.runtime.ensureSessions();
  site.requests.at(-1).finish(response([fixture('a')]));
  await initial;
  const lost = assert.rejects(site.runtime.ensureSessions(), /offline/);
  site.requests.at(-1).fail(new Error('offline'));
  await lost;
  assert.equal(site.runtime.window.__slToken, '');
  assert.deepEqual(site.cards.map(card => card.id), ['a']);

  const restored = site.runtime.ensureSessions();
  site.requests.at(-1).finish(response([fixture('a')]));
  await restored;
  const timedOut = assert.rejects(site.runtime.ensureSessions(), {name:'TimeoutError'});
  site.advance(7000);
  site.runDueTimers();
  assert.equal(site.requests.at(-1).signal.aborted, true);
  assert.equal(site.runtime.window.__slToken, '');
  assert.deepEqual(site.cards.map(card => card.id), ['a']);
  site.requests.at(-1).finish(response([fixture('late')]));
  await timedOut;
  assert.deepEqual(site.cards.map(card => card.id), ['a']);
});

test('returning to the foreground restarts a route whose initial status request was interrupted', async () => {
  const site = browser();
  runInContext('overviewVisible = false;', site.runtime);
  site.location.hash = '#/remote/a';
  const interrupted = assert.rejects(site.runtime.ensureSessions(), {name:'AbortError'});
  site.hide();
  assert.equal(runInContext('resumeWorkspaceSessionRoute', site.runtime), true);
  let resumed;
  const route = site.runtime.route;
  site.runtime.route = () => { resumed = site.location.hash; route(); };
  site.show();
  assert.equal(resumed, '#/remote/a');
  assert.equal(runInContext('resumeWorkspaceSessionRoute', site.runtime), false);
  site.requests.at(-1).fail(new Error('late offline error'));
  await interrupted;
});
