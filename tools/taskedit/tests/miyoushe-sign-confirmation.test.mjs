import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';
import {createContext, runInContext} from 'node:vm';

const html = readFileSync(new URL('../../../docs/web-index.html', import.meta.url), 'utf8');
const source = name => {
  const match = html.match(new RegExp(`^(?:async )?function ${name}\\([^]*?^}`, 'm'));
  assert.ok(match, name);
  return match[0];
};
const game = {id:'hk4e_cn@cn', name:'原神', kind:'game', enabled:true};
const like = {id:'like@cn', name:'点赞', kind:'community', enabled:true};
const share = {id:'share@cn', name:'分享', kind:'community', enabled:true};
const revision = ' opaque-revision/对照= ';
const selectedLogin = {account:'Test Account', state:'stored', uid:'123', aidMasked:'1*3', updatedAtMs:100};
const loadedSettings = (overrides = {}) => ({ok:true, account:'TEST ACCOUNT', region:'cn', loginRevision:revision,
  manualSignConfirmationRequired:true, communityAuthorized:true, globalEnabled:true, accountEnabled:true,
  time:'08:45', forumId:'2', forums:[{id:'2',name:'原神讨论区'},{id:'3',name:'另一讨论区'}], projects:[game, like],
  ...overrides});

function page({settings = loadedSettings(), status = selectedLogin, authorized = true, region = 'cn'} = {}) {
  const account = {id:'fixture', user:'Test Account', remoteFeatureWrites:authorized};
  const view = {user:account.user, region, controller:new AbortController()};
  const fields = {mySignGlobal:{checked:settings.globalEnabled}, mySignAccount:{checked:settings.accountEnabled},
    mySignTime:{value:settings.time}, mySignForum:region === 'cn' ? {value:settings.forumId} : null,
    mySignBtn:authorized ? {disabled:!['ok','stored'].includes(status.state)} : null,
    myRunFeedback:{}, mySignFeedback:{}, miyousheBody:{querySelectorAll:() => []}};
  const boxes = settings.projects.map(project => ({value:project.id, checked:project.enabled}));
  const submit = {};
  fields.mySignSettings = {
    querySelector:() => submit,
    querySelectorAll: selector => ({'input[name=myProject]:checked':boxes.filter(box => box.checked),
      'input[name=myProject]':boxes, 'input,select':[...boxes,fields.mySignGlobal,fields.mySignAccount,fields.mySignTime]})[selector]
  };
  const requests = [], messages = [], reloads = [], tracked = [];
  const site = {live:true, fresh:settings, freshStatus:status, confirm:() => true, fields, boxes, requests, messages, reloads, tracked,
    rejectRun:null, runResult:{ok:true, accepted:true, batchId:'fixture-batch'}};
  const response = (result, code = 200) => ({ok:code < 400, status:code, json:async () => result});
  const runtime = createContext({AbortController, URLSearchParams, setTimeout, clearTimeout, $:id => fields[id], users:[account],
    workspaceCanWrite:user => user.remoteFeatureWrites, miyousheRegionLabels:{cn:'米游社国服', os:'HoYoLAB 国际服'},
    confirm(message) { messages.push(message); return site.confirm(); },
    loadMiyoushe(_account, refreshedRegion, message) { reloads.push({region:refreshedRegion,message}); site.live = false; },
    workspaceFetch(path, options) {
      const [action, query] = path.slice('/api/miyoushe/'.length).split('?');
      const body = options.body ? JSON.parse(options.body) : null;
      requests.push({action, body, query:new URLSearchParams(query), signal:options.signal});
      if (action === 'sign/settings') return Promise.resolve(site.fresh).then(result => response(result));
      if (action === 'login/status') return Promise.resolve(site.freshStatus).then(result => response(result));
      if (action === 'sign/run') return site.rejectRun ? response(site.rejectRun, 409) : response(site.runResult);
      throw new Error('Unexpected request ' + action);
    }});
  for (const name of ['miyousheJson', 'miyousheSettingsMatch','miyousheLoginIdentity','miyousheManualPlan',
    'miyousheSignState','miyousheSignSummary','wireMiyoushe']) runInContext(source(name), runtime);
  runtime.wireMiyoushe(account, view, status, settings, () => site.live, async id => {tracked.push(id);});
  site.run = () => fields.mySignBtn?.onclick();
  site.save = () => fields.mySignSettings.onsubmit?.({preventDefault(){}});
  site.sent = () => requests.filter(row => row.action === 'sign/run');
  site.account = account;
  return site;
}

test('the browser sends the exact opaque login revision, discussion area and explicit like confirmation', async () => {
  const site = page();
  await site.run();
  assert.match(site.messages[0], /Test Account.*原神、点赞/);
  assert.match(site.messages[0], /1\*3/);
  assert.match(site.messages[0], /原神讨论区.*不会自动发帖/);
  assert.match(site.messages[0], /实际点赞帖子/);
  assert.deepEqual(site.sent().map(row => row.body), [{account:'Test Account', region:'cn', background:true,
    loginRevision:revision, signProjects:['hk4e_cn@cn','like@cn'], forumId:'2', confirmLike:true}]);
  assert.deepEqual(site.tracked, ['fixture-batch']);
});

test('cancelling, unsaved edits, and a switch while confirming do not send a run', async () => {
  const cancelled = page();
  cancelled.confirm = () => false;
  await cancelled.run();
  assert.equal(cancelled.messages.length, 1);
  assert.equal(cancelled.sent().length, 0);

  const edited = page();
  edited.boxes[0].checked = false;
  await edited.run();
  assert.equal(edited.requests.length, 0);
  assert.match(edited.fields.myRunFeedback.textContent, /先保存/);

  const switched = page();
  switched.confirm = () => { switched.live = false; return true; };
  await switched.run();
  assert.equal(switched.messages.length, 1);
  assert.equal(switched.sent().length, 0);
});

test('manual community tasks require new protocol and respect explicit lack of authorization', async () => {
  const legacy = loadedSettings();
  delete legacy.loginRevision;
  for (const [settings, message] of [[legacy,/更新电脑端/],
    [loadedSettings({loginRevision:''}),/登录状态已变化/],
    [loadedSettings({communityAuthorized:false}),/酒馆扫码授权/],
    [loadedSettings({manualSignConfirmationRequired:false}),/更新电脑端/]]) {
    const site = page({settings});
    await site.run();
    assert.match(site.fields.myRunFeedback.textContent, message);
    assert.equal(site.messages.length, 0);
    assert.equal(site.sent().length, 0);
  }
  const unknown = loadedSettings({projects:[game, share]});
  delete unknown.communityAuthorized;
  const compatible = page({settings:unknown});
  await compatible.run();
  assert.equal(compatible.sent().length, 1);
  assert.ok(!('confirmLike' in compatible.sent()[0].body));
});

test('fresh login, selected projects, discussion area, account, and current permission are checked', async () => {
  for (const [fresh, expected] of [[loadedSettings({loginRevision:'replacement'}),/登录账号或凭据已变化/],
    [loadedSettings({forumId:'3'}),/讨论区已变化/],
    [loadedSettings({projects:[game]}),/项目或讨论区已变化/],
    [loadedSettings({account:'Other'}),/账号或区服不匹配/],
    [loadedSettings({region:'os'}),/账号或区服不匹配/],
    [loadedSettings({communityAuthorized:false}),/酒馆扫码授权/]]) {
    const site = page();
    site.fresh = fresh;
    await site.run();
    assert.match(site.reloads[0]?.message ?? site.fields.myRunFeedback.textContent, expected);
    assert.equal(site.messages.length, 0);
    assert.equal(site.sent().length, 0);
  }
  const reauth = page();
  reauth.freshStatus = {...selectedLogin,state:'needs_login'};
  await reauth.run();
  assert.match(reauth.fields.myRunFeedback.textContent, /在电脑端登录/);
  assert.equal(reauth.sent().length, 0);

  const revoked = page();
  revoked.confirm = () => { revoked.account.remoteFeatureWrites = false; return true; };
  await revoked.run();
  assert.equal(revoked.sent().length, 0);
});

test('an older game-only host remains compatible and never receives a synthetic revision or like consent', async () => {
  const osGame = {...game,id:'hk4e_global@os'};
  const settings = loadedSettings({region:'os', forumId:null, forums:[], projects:[osGame], communityAuthorized:false});
  delete settings.loginRevision;
  delete settings.manualSignConfirmationRequired;
  const site = page({settings,region:'os'});
  site.runResult = {ok:true, items:[{state:'signed'}]};
  await site.run();
  assert.deepEqual(site.sent().map(row => row.body), [{account:'Test Account', region:'os', background:true, signProjects:[osGame.id]}]);
  assert.match(site.requests[0].query.get('user'), /^Test Account$/);
  assert.equal(site.requests[0].query.get('region'), 'os');
  assert.doesNotMatch(site.messages[0], /点赞|讨论区/);
  assert.deepEqual(site.tracked, []);
});

test('legacy domestic settings cannot submit unchecked community options through an endpoint that ignores the selection', async () => {
  const settings = loadedSettings({projects:[game, {...like,enabled:false}]});
  delete settings.loginRevision;
  delete settings.manualSignConfirmationRequired;
  const unsafeLegacy = page({settings});
  await unsafeLegacy.run();
  assert.match(unsafeLegacy.fields.myRunFeedback.textContent, /无法确认签到选项/);
  assert.equal(unsafeLegacy.sent().length, 0);

  const checkedLegacy = page({settings:{...settings,manualSignConfirmationRequired:true}});
  await checkedLegacy.run();
  assert.deepEqual(checkedLegacy.sent().map(row => row.body), [{account:'Test Account',region:'cn',background:true,
    signProjects:[game.id],forumId:'2'}]);
});

test('server conflicts and login changes while saving require a new explicit confirmation', async () => {
  const conflicted = page();
  conflicted.rejectRun = {ok:false, code:'sign_confirmation_changed', error:'登录账号已变化，请刷新并重新确认'};
  await conflicted.run();
  assert.equal(conflicted.sent().length, 1);
  assert.deepEqual(conflicted.tracked, []);
  assert.match(conflicted.reloads[0].message, /重新确认/);

  const edited = page();
  edited.fields.mySignTime.value = '07:00';
  edited.fresh = loadedSettings({loginRevision:'replacement',time:'07:00'});
  await edited.save();
  assert.deepEqual(edited.requests.map(({action,body}) => ({action,body})), [
    {action:'sign/settings',body:{account:'Test Account',region:'cn',signTime:'07:00'}}]);
  assert.match(edited.reloads[0].message, /设置已保存.*登录账号已变化/);
  assert.equal(edited.messages.length, 0);
});
