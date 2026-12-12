import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';
import {createContext, runInContext} from 'node:vm';

const html = readFileSync(new URL('../../../docs/web-index.html', import.meta.url), 'utf8');
const local = 'a'.repeat(32), other = 'b'.repeat(32), wrong = 'c'.repeat(32);
const role = {id:'shared',label:'花园',bound:true,online:true,videoEnabled:true};

function site(device = local, storage = new Map(), identity = 'ordinary') {
  const calls = [];
  const runtime = createContext({
    AbortController, URL, URLSearchParams, setTimeout, clearTimeout, hostedRoot:'/browser/', hostedDevice:device,
    hostedDeviceRoot:device && '/browser/devices/' + device, workspaceHome:'', workspaceAccountId:'',
    directTargetVerified:true, ledgerViews:new Map(), users:[{...role,lanPaired:true}, {...role,id:'second'}],
    renderUsers() {}, location:{assign(path) { this.href = path; }},
    localStorage:{getItem:key => storage.get(key), setItem:(key,value) => storage.set(key,value), removeItem:key => storage.delete(key)},
    workspaceDirectoryJson:async path => {
      calls.push(path);
      if (path === '/browser/me') return {bindingName:identity};
      if (path === '/browser/devices') return {devices:[local,other,other.toUpperCase(),wrong]
        .map(id => ({id,name:'<书房>',online:true}))};
      return {deviceId:other, sessions:[role,role,{...role,id:'revoked',bound:false},
        {...role,id:'primary-session',primarySession:true}, {...role,id:'restricted',videoEnabled:false}]};
    }
  });
  runInContext(html.slice(html.indexOf('let overviewVisible ='),html.indexOf('const overviewNumberFormat ='))
    + '\noverviewVisible = true; overviewRequest = new AbortController();',runtime);
  for (const name of ['workspaceSavedAliases','workspaceHostName','workspaceRoleDirectory','workspaceSessionUsers',
      'workspaceParallel','workspaceCanView','workspaceSessionExpired','workspaceUrl','workspaceRoleUrl','workspaceDevicePath',
      'overviewAccounts','overviewSelectorOptions','selectOverviewChoice','esc'])
    runInContext(html.match(new RegExp('^(?:async )?function '+name+'\\([^]*?^}', 'm'))[0],runtime);
  return {runtime,calls,refresh:() => runtime.refreshOverviewSources(new AbortController().signal),
    choice:() => runInContext('overviewChoice',runtime)};
}

test('mixed overview isolates identical accounts, permissions and destinations across verified computers', async () => {
  const {runtime,calls,refresh} = site();
  await refresh();
  assert.deepEqual(calls,['/browser/me']);
  runtime.selectOverviewChoice('mixed');
  await refresh();
  const cards = runtime.overviewAccounts();
  assert.equal(cards.length,4);
  assert.equal(new Set(cards.map(card => card.overviewKey)).size,4);
  assert.equal(runtime.users.length,2);
  assert.equal(runtime.workspaceUrl('remote',cards[0]),'#/remote/shared');
  assert.equal(runtime.workspaceUrl('remote',cards[2]),'/browser/devices/'+other+'/workspace/#/remote/shared');
  assert.equal(runtime.workspaceUrl('ledger',cards[2]),'/browser/devices/'+other+'/workspace/#/ledger/shared');
  assert.equal(runtime.workspaceUrl('remote',cards[3]),'');
  assert.equal(calls.filter(path => path.includes('/proxy/')).length,2);
  const options = runtime.overviewSelectorOptions(runtime.users);
  assert.match(options,/混合路线/);
  assert.match(options,/局域网/);
  assert.match(options,/&lt;书房&gt;/);
  assert.doesNotMatch(options,/revoked|primary-session/);
});

test('last choice is scoped to login and device, and removed on revocation', async () => {
  const storage = new Map(), first = site(local,storage);
  await first.refresh();
  first.runtime.selectOverviewChoice('mixed');
  const reload = site(local,storage);
  await reload.refresh();
  assert.equal(reload.choice(),'mixed');
  reload.runtime.selectOverviewChoice('device:'+other+':shared');
  assert.equal(reload.runtime.location.href,'/browser/devices/'+other+'/workspace/#/');
  const target = site(other,storage);
  await target.refresh();
  assert.equal(target.choice(),'account:shared');
  assert.equal(target.runtime.overviewAccounts().length,1);
  const signedOut = site(other,storage,'another');
  await signedOut.refresh();
  assert.equal(signedOut.choice(),'');
  target.runtime.users = [target.runtime.users[1]];
  await target.refresh();
  assert.equal(target.choice(),'');
  assert.deepEqual([...storage.values()],['mixed']);
});

test('direct overview works without device binding or directory requests and survives unavailable storage', async () => {
  const storage = new Map(), direct = site('',storage);
  await direct.refresh();
  direct.runtime.selectOverviewChoice('account:second');
  const reload = site('',storage);
  await reload.refresh();
  assert.equal(reload.choice(),'account:second');
  reload.runtime.localStorage = null;
  reload.runtime.selectOverviewChoice('mixed');
  await reload.refresh();
  assert.equal(reload.runtime.overviewAccounts().length,2);
  assert.deepEqual(reload.calls,[]);
});

test('direct mixed view keeps local, LAN and relay sessions distinct and drops revoked peers', async () => {
  const {runtime,refresh} = site('');
  runInContext('workspaceSessionDevice = ' + JSON.stringify(local),runtime);
  await refresh();
  runtime.selectOverviewChoice('mixed');
  const relay = 'https://example.test/browser/devices/' + wrong + '/workspace/';
  runtime.workspaceDirectoryJson = async path => {
    assert.equal(path,'/api/overview/devices?device=' + local);
    return {ok:true,deviceId:local,groups:[
      {device:other,name:'书房',root:'http://127.0.0.1:10800/',route:'lan',roles:[role]},
      {device:wrong,name:'客厅',root:relay,route:'tunnel',roles:[role]}
    ]};
  };
  await refresh();
  const rows = runtime.overviewAccounts();
  assert.equal(rows.length,4);
  assert.equal(new Set(rows.map(row => row.overviewKey)).size,4);
  assert.equal(runtime.workspaceUrl('remote',rows[0]),'#/remote/shared');
  assert.equal(runtime.workspaceUrl('remote',rows[2]),
    'http://127.0.0.1:10800/?soullink-device=' + other + '&soullink-route=lan#/remote/shared');
  assert.equal(runtime.workspaceUrl('remote',rows[3]),relay + '#/remote/shared');
  runInContext('nextDirectDirectory = 0',runtime);
  runtime.workspaceDirectoryJson = async () => ({ok:false});
  await refresh();
  assert.equal(runtime.overviewAccounts().length,2);
});

test('late directory responses cannot revive a canceled mixed view', async () => {
  const {runtime,refresh} = site();
  await refresh();
  runtime.selectOverviewChoice('mixed');
  let finish;
  runtime.workspaceRoleDirectory = () => new Promise(resolve => { finish = resolve; });
  const pending = refresh();
  await new Promise(setImmediate);
  runtime.selectOverviewChoice('account:second');
  finish([{device:other,name:'late',roles:[role]}]);
  await pending;
  assert.doesNotMatch(runtime.overviewSelectorOptions(runtime.users),/late/);
  assert.deepEqual(Array.from(runtime.overviewAccounts(),u => u.id),['second']);
});

test('offline devices and failed identity checks remove previously available remote links', async () => {
  const {runtime,refresh,choice} = site();
  await refresh();
  runtime.selectOverviewChoice('mixed');
  await refresh();
  const read = runtime.workspaceDirectoryJson;
  runtime.workspaceDirectoryJson = path => path === '/browser/devices'
    ? {devices:[{id:other,online:false}]} : read(path);
  await refresh();
  assert.equal(runtime.overviewAccounts().length,2);
  runtime.workspaceDirectoryJson = read;
  await refresh();
  assert.equal(runtime.overviewAccounts().length,4);
  runtime.workspaceDirectoryJson = async () => ({ok:false});
  await refresh();
  assert.equal(choice(),'');
  assert.equal(runtime.overviewAccounts().length,2);
  runtime.selectOverviewChoice('device:'+other+':shared');
  assert.equal(runtime.location.href,undefined);
});
