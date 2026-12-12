import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';
import {createContext, runInContext} from 'node:vm';

const page = readFileSync(new URL('../../../docs/web-index.html', import.meta.url), 'utf8');
const analysis = page.slice(page.indexOf('const RA = {'), page.indexOf('// ── 新入口：showLedger'));
const escapeHtml = page.slice(page.indexOf('function esc(s) {'), page.indexOf('\n}', page.indexOf('function esc(s) {')) + 2);

function fixture(fetch) {
  const dialogs = {open: false};
  const picker = {open: false, isConnected: true, contains: () => false, querySelectorAll: () => []};
  const summary = {focus: () => {}};
  const ledgerBody = {innerHTML: '', addEventListener: () => {}};
  const location = {hash: '#/ledger/demo'};
  const workspaceMain = {addEventListener: () => {}};
  const context = createContext({
    fetch, workspaceFetch: fetch, location, AbortController, URLSearchParams,
    selectedMiyousheRegion: () => 'cn',
    history: {replaceState: (_, _title, url) => { location.hash = url; }},
    document: {
      activeElement: null,
      querySelector: selector => selector === '.workspace>main' ? workspaceMain : null,
      querySelectorAll: () => [],
    },
    $: id => ({ledgerBody, raRouteSelect: picker, raRouteSummary: summary, raLogDialog: dialogs, raErrorDialog: dialogs})[id] || null,
  });
  const run = script => runInContext(script, context);
  run(`${escapeHtml}\n${analysis}\nconst renderAnalysis = raRender; raRender = () => {}; RA.user = {id:'old-profile', user:'old-account'};`);
  return {context, run, picker, summary, ledgerBody, location};
}

const index = {
  ok: true,
  filters: [
    {id:'zero_income',label:'零收益路线',section:'reward',count:1},
    {id:'error',label:'全部报错路线',section:'error',count:2},
    {id:'error_type:路径异常',label:'路径异常',section:'error',count:1},
    {id:'revival',label:'复苏路线',section:'character',count:1},
    {id:'skipped',label:'服务端新增跳过状态',section:'state',count:4},
  ],
  matches: [
    {runId:'run-a',routeId:'a-01',filterIds:['error','error_type:路径异常','revival']},
    {runId:'run-a',routeId:'a-01',filterIds:['error','error_type:路径异常','revival']},
    {runId:'run-a',routeId:'a-1',filterIds:['error']},
    {runId:'run-b',routeId:'b-1',filterIds:['zero_income']},
  ],
};
const jsonResponse = data => ({ok:true,status:200,json:async () => data});

test('keeps the overview before the toolbar and exposes the current choices inside mobile dropdowns', () => {
  const {run, ledgerBody} = fixture(() => { throw new Error('Unexpected fetch'); });
  run(`
    raWire = () => {};
    RA.runs = [{runId:'one',group:'路线组',state:'Finished'}];
    RA.date = '2026-11-28';
    RA.f.group = '路线组';
    RA.f.sort = 'dur-desc';
    renderAnalysis();
  `);
  const html = ledgerBody.innerHTML;
  assert.match(html, /^<div class="metrics ra-metrics">/);
  assert.ok(html.indexOf('class="ra-toolbar"') > html.indexOf('class="metrics ra-metrics"'));
  assert.match(html, /class="ra-f ra-f-menu"><span>配置组<\/span><select id="raGroup">.*value="路线组" selected/);
  assert.match(html, /class="ra-f ra-f-menu"><span>排序<\/span><select id="raSort">.*value="dur-desc" selected/);
  assert.match(html, /class="ra-route-inline-label" aria-hidden="true">路线状态<\/span><span class="ra-route-value">全部路线/);
});

test('opens lazily, reuses the index and renders backend labels in their matching groups', async () => {
  const requests = [];
  const {run, picker, summary} = fixture(async url => {
    requests.push(url);
    return jsonResponse(index);
  });
  run(`RA.days = 14; raWireRouteFilter();`);
  assert.equal(requests.length, 0);
  summary.onclick({preventDefault() {}});
  assert.equal(picker.open, true);
  await new Promise(resolve => setImmediate(resolve));
  picker.open = false;
  picker.ontoggle();
  picker.open = true;
  picker.ontoggle();
  assert.deepEqual(requests, ['/api/bgi/runs/routes?user=old-account&profile=old-profile&days=14']);
  const html = run(`raRouteToolbarHtml()`);
  assert.match(html, /aria-label="报错类型".*全部报错路线.*路径异常/);
  assert.match(html, /aria-label="执行状态".*服务端新增跳过状态/);
});

test('scopes matching runs, same-name route executions and errors by exact execution IDs', () => {
  const {context, run} = fixture(() => { throw new Error('Unexpected fetch'); });
  context.index = index;
  const html = run(`
    RA.routeIndex = index;
    RA.f.routeStatus = 'error_type:路径异常';
    RA.runs = [
      {runId:'run-a',group:'第一组',startAtMs:1,state:'Failed'},
      {runId:'run-b',group:'第二组',startAtMs:2,state:'Finished'},
    ];
    RA.details = {'run-a': {
      ok: true, run: {},
      routes: [{routeId:'a-01',name:'同名路线',startAtMs:1}, {routeId:'a-1',name:'同名路线',startAtMs:2}],
      errors: [{routeId:'a-01',message:'匹配的原文'}, {routeId:'a-1',message:'非匹配原文'}],
      characterEvents: [{routeId:'a-01',kind:'revival',character:'匹配角色'}, {routeId:'a-1',kind:'death',character:'非匹配角色'}],
    }};
    RA.selectedRun = 'run-a';
    raSetRouteMatches();
    raRunsSectionHtml();
  `);
  assert.match(html, /匹配 1 次路线执行/);
  assert.match(html, /data-route="a-01"/);
  assert.doesNotMatch(html, /data-rt=|展开.*次明细/);
  assert.match(html, /匹配的原文/);
  assert.match(html, /匹配角色/);
  assert.doesNotMatch(html, /data-route="a-1"|非匹配原文|非匹配角色|第二组/);
  assert.equal(run(`raFilteredRuns().length`), 2);
  assert.match(run(`RA.f.group = '第二组'; raRunsSectionHtml()`), /没有匹配的运行记录/);
});

test('shows each saved execution on the requested run without opening route cards', async () => {
  const requests = [];
  const {run, location} = fixture(async url => {
    requests.push(url);
    if (url.includes('/runs/detail')) return jsonResponse({ok:true, run:{}, errors:[], routes:[
      {routeId:'a1',kind:'route',name:'同名',startAtMs:3},
      {routeId:'a2',kind:'route',name:'同名',startAtMs:1},
      {routeId:'a3',kind:'script',name:'同名',startAtMs:2},
    ]});
    if (url.includes('/api/bgi/runs?')) return jsonResponse({ok:true,items:[
      {runId:'early',group:'同组',startAtMs:1,startDay:'2026-11-28'},
      {runId:'target',group:'同组',startAtMs:2,startDay:'2026-11-28'},
    ]});
    return jsonResponse({ok:true,items:[]});
  });
  location.hash += '?date=2026-11-28&run=target';
  await run(`raLoadFilterFromHash(); raLoad({id:'sample-profile',user:'sample'});`);
  await run(`raFetchDetail('target')`);
  const html = run(`raRunsSectionHtml()`);
  assert.match(html, /data-select-run="target"[^>]*aria-pressed="true"/);
  assert.match(html, /data-select-run="early"[^>]*aria-pressed="false"/);
  assert.equal([...html.matchAll(/class="ra-exec"/g)].length, 3);
  assert.match(html, /data-route="a2".*data-route="a1"/);
  assert.match(html, /2 条路线或脚本/);
  assert.equal(requests.filter(url => url.includes('/runs/detail')).length, 1);
});

test('keeps opaque filter IDs in share links and does not present an old desktop as zero matches', async () => {
  const {run, location} = fixture(async () => ({ok:false,status:404}));
  location.hash = '#/ledger/demo?date=2026-11-28&routeStatus=' + encodeURIComponent('error_type:路径异常');
  run(`raLoadFilterFromHash(); raSaveFilter();`);
  assert.equal(run(`RA.date`), '2026-11-28');
  assert.equal(new URLSearchParams(location.hash.split('?')[1]).get('routeStatus'), 'error_type:路径异常');
  await run(`raLoadRouteIndex()`);
  const html = run(`raRunsSectionHtml()`);
  assert.match(html, /请更新桌面端/);
  assert.doesNotMatch(html, /没有匹配路线/);
  run(`raResetFilter()`);
  assert.equal(run(`RA.f.routeStatus`), '');
  assert.equal(new URLSearchParams(location.hash.split('?')[1]).has('routeStatus'), false);
});

test('ignores an old account index that finishes after switching periods and accounts', async () => {
  let oldSignal, completeOldRequest;
  const {run} = fixture((url, options) => {
    if (url.startsWith('/api/bgi/runs/routes?')) {
      oldSignal = options.signal;
      return new Promise(resolve => { completeOldRequest = resolve; });
    }
    return Promise.resolve(jsonResponse({ok:true, items:[]}));
  });
  const old = run(`RA.date = '2026-11-28'; raLoadRouteIndex()`);
  await run(`RA.days = 3; RA.date = ''; raLoad({id:'new-profile',user:'new-account'});`);
  assert.equal(oldSignal.aborted, true);
  completeOldRequest(jsonResponse(index));
  await old;
  assert.equal(run(`RA.routeIndex`), null);
  assert.equal(run(`RA.routeMatches`), null);
  assert.equal(run(`RA.user.user`), 'new-account');
});
