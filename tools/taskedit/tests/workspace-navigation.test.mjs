import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';
import {createContext, runInContext} from 'node:vm';

const html = readFileSync(new URL('../../../docs/web-index.html', import.meta.url), 'utf8');
const accounts = [
  {id:'first', user:'First', online:true, bgiPath:'C:/BGI/One/BetterGI.exe'},
  {id:'second', user:'Second User', online:true, bgiPath:'C:/BGI/Two/BetterGI.exe'}
];

function pageFunction(name) {
  const match = html.match(new RegExp('^(?:async )?function ' + name + '\\([^]*?^}', 'm'));
  assert.ok(match, name);
  return match[0];
}

function workspace() {
  const nodes = new Map();
  const element = id => {
    if (!nodes.has(id)) nodes.set(id, {querySelectorAll:() => [], replaceChildren() {}, setAttribute() {}});
    return nodes.get(id);
  };
  const links = [...html.matchAll(/<a [^>]*data-page="([^"]+)"/g)].map(([,page]) => ({
    dataset:{page},
    setAttribute(key, value) { this[key] = value; },
    removeAttribute(key) { delete this[key]; }
  }));
  element('workspaceNav').querySelectorAll = () => links;
  let request;
  const runtime = createContext({
    $:element, AbortController, URLSearchParams, workspacePage:'', workspaceAccountId:'', workspaceModules:{bgiTaskEdit:true},
    workspaceHome:'/', hostedDeviceRoot:'', directLinkQuery:'', users:[], ledgerViews:new Map(), desktopPluginPages:new Map(),
    workspaceSessionIssue:'', workspaceSessionExpired:() => false,
    document:{body:{dataset:{}, classList:{add() {}}}, documentElement:{dataset:{}}},
    esc:String, enabledMiyousheRegions:() => ['cn'], miyoushePageTitle:() => '米游社',
    workspaceCanView:user => user.online, hideRemoteUi() {}, hideFuncPages() {}, taskWorkspace:false,
    quickActions:{}, bgiUpdates:{}, renderQuickActions() {}, refreshQuickActions() {},
    renderBgiUpdateJob() {}, loadBgiUpdates() {}, scheduleBgiUpdateStatus() {},
    ensureSessions:signal => new Promise((resolve, reject) => {
      request = {complete() { if (!signal.aborted) runtime.users = accounts; resolve(); }, fail:reject};
    })
  });
  for (const name of ['workspaceUrl','syncWorkspace','taskEditorAccount','syncGlobalNavigation','showQuickActions','showBgiUpdates']) {
    runInContext(pageFunction(name), runtime);
  }
  return {runtime, element, href:page => links.find(link => link.dataset.page === page).href,
    finish:async () => { request.complete(); await new Promise(setImmediate); },
    fail:async () => { request.fail(new Error('offline')); await new Promise(setImmediate); }};
}

test('task links require the running module and disappear when disabled', () => {
  const site = workspace();
  site.runtime.users = accounts;
  for (const enabled of [undefined, false, true, false]) {
    site.runtime.workspaceModules = {bgiTaskEdit:enabled};
    site.runtime.syncWorkspace('inventory', accounts[0]);
    const link = site.element('workspaceNav').querySelectorAll().find(a => a.dataset.page === 'tasks');
    assert.equal(link.hidden, enabled !== true);
    assert.equal(!!site.href('tasks'), enabled === true);
    assert.equal(!!site.runtime.workspaceUrl('tasks', accounts[0]), enabled === true);
  }
});

test('editing a second account keeps its navigation through quick actions, updates and a full reload', async () => {
  const editor = workspace();
  editor.runtime.users = accounts;
  editor.runtime.syncWorkspace('tasks', accounts[1]);
  assert.equal(editor.href('actions'), '/#/actions/second');
  const next = workspace();
  next.runtime.showQuickActions('second');
  assert.equal(next.href('updates'), '/#/updates/second');
  await next.finish();
  assert.equal(next.href('inventory'), '/#/inventory/second');
  next.runtime.showBgiUpdates('second');
  await next.finish();
  assert.equal(next.href('ledger'), '/#/ledger/second');
  const tasks = new URL(next.href('tasks'), 'https://fixture.invalid');
  assert.equal(tasks.pathname, '/taskedit/');
  assert.deepEqual([...tasks.searchParams], [['account', 'Second User']]);
});

test('opening an old global bookmark loads account navigation and failed requests can be retried', async () => {
  const site = workspace();
  site.runtime.showBgiUpdates('');
  await site.fail();
  assert.equal(site.element('workspaceNavRetry').hidden, false);
  void site.element('workspaceNavRetry').onclick();
  await site.finish();
  assert.equal(site.href('ledger'), '/#/ledger/first');
  assert.equal(site.element('workspaceNavRetry').hidden, true);
});

test('a late response after leaving quick actions cannot repaint the current navigation', async () => {
  const site = workspace();
  site.runtime.showQuickActions('second');
  site.runtime.quickActions.page.abort();
  site.runtime.syncWorkspace('inventory', accounts[0]);
  await site.finish();
  assert.equal(site.runtime.workspacePage, 'inventory');
  assert.equal(site.href('ledger'), '/#/ledger/first');
});

test('legacy BGI directories match an unambiguous ordinary account without changing the editing target', () => {
  const {taskEditorAccount} = workspace().runtime;
  const primary = {id:'primary-session', user:'Second User', primarySession:true};
  const roster = [primary, ...accounts];
  assert.equal(taskEditorAccount(new URLSearchParams({account:'second user'}), roster), accounts[1]);
  const legacy = new URLSearchParams({bgi:'c:\\bgi\\two\\'});
  assert.equal(taskEditorAccount(legacy, roster), accounts[1]);
  assert.equal(taskEditorAccount(legacy, [...roster, {...accounts[1],id:'other'}]), null);
  assert.equal(taskEditorAccount(new URLSearchParams(), roster), null);
});

test('task editor keeps the selected account, BGI count and mobile workbench selection', async () => {
  const {runtime, element} = workspace();
  const workbench = {dataset:{tab:'workbench'}, setAttribute(name, value) { this[name] = value; }};
  element('mobileNav').querySelectorAll = () => [workbench];
  runtime.location = {search:'?account=Second+User'};
  runtime.ensureSessions = async () => { runtime.users = [{...accounts[0], bgiRunning:true}, accounts[1]]; };
  runInContext(pageFunction('refreshTaskNavigation'), runtime);
  await runtime.refreshTaskNavigation();
  assert.equal(element('selectedAccount').value, 'second');
  assert.equal(element('liveCount').textContent, '1 BGI');
  assert.equal(workbench['aria-current'], 'page');
});

test('desktop and mobile links share the task draft guard and preserve the device route', () => {
  const {runtime, element} = workspace();
  runtime.workspaceHome = '/?soullink-device=fixture&soullink-route=lan';
  const mobileLink = {hash:'#/settings', dataset:{tab:'settings'}};
  element('mobileNav').querySelectorAll = () => [mobileLink];
  const menus = ['workspaceNav','mobileNav','mobileWorkbenchChoices'].map(element);
  for (const menu of menus) menu.addEventListener = (event, handler) => { menu[event] = handler; };
  const protectedLinks = [];
  runtime.leaveTaskEditor = href => protectedLinks.push(href);
  runInContext(pageFunction('bindTaskNavigation'), runtime);
  runtime.bindTaskNavigation();
  assert.equal(mobileLink.href, runtime.workspaceHome + '#/settings');
  for (const menu of menus) {
    const click = {target:{closest:() => mobileLink}, button:0, preventDefault() { this.defaultPrevented = true; }};
    menu.click({...click, ctrlKey:true});
    menu.click({...click, defaultPrevented:true});
    menu.click(click);
    assert.equal(click.defaultPrevented, true);
  }
  assert.deepEqual(protectedLinks, menus.map(() => mobileLink.href));
});
