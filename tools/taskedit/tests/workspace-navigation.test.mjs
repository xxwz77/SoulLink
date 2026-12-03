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
    if (!nodes.has(id)) nodes.set(id, {});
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
    $:element, AbortController, URLSearchParams, workspacePage:'', workspaceAccountId:'',
    workspaceHome:'/', hostedDeviceRoot:'', users:[], ledgerViews:new Map(), document:{body:{classList:{add() {}}}},
    esc:String, enabledMiyousheRegions:() => ['cn'], miyoushePageTitle:() => '米游社',
    workspaceCanView:user => user.online, hideRemoteUi() {}, hideFuncPages() {},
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
  assert.equal(next.href('tasks'), '/taskedit/?account=Second%20User');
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
