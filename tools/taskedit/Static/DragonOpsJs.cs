namespace SoulLink.TaskEdit
{
    internal static partial class TaskEditStatic
    {
        private const string DragonOpsJs = """
'use strict';
(function (TE) {
  const ops = TE.dragonOps = {state:'unknown', bar, bind, enter, empty, paint, save};
  const labels = {running:'运行中 · 保存前需关闭', stopped:'已关闭', unknown:'状态未知 · 保存前需确认'};
  let detail = '', serial = 0;
  const account = TE.api.account;
  const path = name => '/onedragons/' + encodeURIComponent(name);

  function bar() {
    return '<div class="native-tools banner info dragon-runtime"><span id="dState" role="status"></span>' +
      '<button class="btn" id="dRefresh">刷新状态</button><button class="btn" id="dStop">关闭 BGI</button></div>';
  }
  function empty() {
    TE.dragon.name = '';
    TE.dragon.isNew = false;
    TE.el('canvas').innerHTML = TE.dragon.toolbar(false) + '<p>当前账号暂无一条龙配置</p>';
    bind();
  }
  function paint() {
    const active = TE.tabs.cur === 'dragon';
    const locked = !!TE.app.saving;
    const readOnly = !TE.api.canWrite('dragon');
    const run = TE.el('dRun');
    if (run) {
      run.hidden = !active || !TE.dragon.data || !TE.el('dLayout');
      run.disabled = locked || readOnly;
    }
    const state = TE.el('dState');
    if (!active || !state) return;
    const status = 'BGI ' + labels[ops.state] + (detail ? '（' + detail + '）' : '');
    if (state.textContent !== status) state.textContent = status;
    TE.el('dStop').hidden = ops.state !== 'running';
    TE.el('dRefresh').disabled = !account() || !!TE.app.saving;
    TE.el('dStop').disabled = locked || readOnly;
    ['dCreate', 'dChoose', 'dManage', 'dAdd', 'dTaskControls', 'dConfigControls'].forEach(id => {
      const control = TE.el(id);
      if (control) control.disabled = locked || readOnly && id !== 'dChoose';
    });
    TE.dirty.paint();
  }
  async function runtime(action, name) {
    if (!account()) throw Error('请从账号入口打开');
    const url = '/api/bgi/editor/' + action;
    const status = action === 'status';
    if (!status && !TE.api.canWrite('dragon')) throw Error('当前页面为只读');
    const response = await TE.fetch(status ? url + '?account=' + encodeURIComponent(account()) : url, {
      credentials:'same-origin', cache:'no-store', method:status ? 'GET' : 'POST',
      ...(status ? {} : {headers:{'Content-Type':'application/json'}, body:JSON.stringify({account:account(),name})})
    });
    const r = await response.json();
    if (!response.ok || r.ok !== true || r.account !== account() || !['running','stopped'].includes(r.state))
      throw Error(r.error || '无法核实本账号的 BGI 状态');
    return r.state;
  }
  async function refresh() {
    const ticket = ++serial;
    let state = 'unknown', reason = '';
    try { state = await runtime('status'); } catch (e) { reason = e.message; }
    if (ticket === serial) { ops.state = state; detail = reason; paint(); }
    return state;
  }
  function enter() { ops.state = 'unknown'; detail = ''; paint(); refresh(); }
  async function checked() {
    if (await refresh() !== 'stopped') throw Error(detail || 'BGI 已重新运行，请确认关闭后重试');
  }
  async function locked(work) {
    if (TE.app.saving || TE.tabs.cur !== 'dragon') return;
    TE.app.saving = true; paint();
    try { await work(); }
    catch (e) { await refresh(); TE.toast(e.message, 'err', 6000); }
    finally { TE.app.saving = false; paint(); }
  }
  function requestWrite(label, message, work, confirmStopped = false) {
    if (!TE.api.canWrite('dragon')) return;
    return locked(async () => {
      const state = await refresh();
      if (state === 'unknown') throw Error(detail || '无法确认 BGI 状态，请刷新后重试');
      if (state === 'stopped' && !confirmStopped) { await work(); return; }
      const allowStop = state === 'running';
      TE.modal({
        title: (allowStop ? '关闭 BGI 并' : '') + label + '？',
        bodyHtml: '<p>' + TE.esc((allowStop ? '账号「' + account() + '」的 BGI 正在运行。确认后将先关闭 BGI。' : '') + message) + '</p>',
        okText: allowStop ? '关闭并' + label : label,
        onOk: function (close) {
          close();
          locked(async () => {
            if (allowStop && await refresh() === 'running') await runtime('stop', '');
            await checked();
            await work();
          });
        }
      });
    });
  }
  function bind() {
    TE.el('dRefresh').onclick = () => locked(refresh);
    TE.el('dStop').onclick = () => TE.confirm('关闭当前账号的 BGI？', '将停止账号「' + account() + '」正在运行的 BGI。', () => locked(async () => {
      await runtime('stop', '');
      if (await refresh() !== 'stopped') throw Error('尚未确认关闭，请刷新状态后重试');
      TE.toast('已确认 BGI 关闭，可以保存', 'ok');
    }), true);
    const create = TE.el('dCreate');
    if (create) create.onclick = () => fileDialog('create');
    const manage = TE.el('dManage');
    const run = TE.el('dRun');
    if (manage) {
      manage.onclick = () => {
        const bounds = manage.getBoundingClientRect();
        const items = TE.dragon.isNew ? [{label:'重命名草稿', action:() => fileDialog('renameDraft')}] : [
          {label:'重命名', action:() => fileDialog('rename')},
          {label:'删除配置', danger:true, action:() => fileDialog('delete')}
        ];
        TE.menu(bounds.left, bounds.bottom, items, {title:'管理一条龙配置', anchor:manage});
      };
      if (run) run.onclick = () => save(true);
    }
    paint();
  }
  function fileDialog(action) {
    if (action !== 'renameDraft' && TE.dirty.any()) { TE.toast('请先保存当前草稿，再管理配置', 'warn'); return; }
    const name = TE.dragon.name;
    const title = {create:'新建一条龙',rename:'重命名一条龙',renameDraft:'重命名一条龙草稿',delete:'删除一条龙'}[action];
    TE.modal({title, okText:action === 'delete' ? '确认删除' : action === 'create' ? '开始编辑' : '确定', bodyHtml:action === 'delete'
      ? '<p>确认删除账号「' + TE.esc(account()) + '」的「' + TE.esc(name) + '」？</p>'
      : '<label>配置名称 <input id="dName" maxlength="128" value="' + TE.attr(action === 'create' ? '' : name) + '"></label>', onOk:() => {
      const value = action === 'delete' ? '' : TE.el('dName').value.trim();
      if (action !== 'delete') {
        if (!value || (action !== 'create' && value === name)) {
          TE.toast('请输入新的配置名称', 'warn'); return false;
        }
        if (TE.tree.onedragons.some(n => n.toLowerCase() === value.toLowerCase())) {
          TE.toast('已有同名配置', 'warn'); return false;
        }
      }
      if (action === 'create') TE.dragon.openDraft(value);
      else if (action === 'renameDraft') {
        TE.dragon.data.Name = value;
        TE.dragon.openDraft(value, TE.dragon.data);
      } else mutate(action, name, value, false);
    }});
  }
  function mutate(action, name, value, confirmed) {
    const label = action === 'delete' ? '删除配置' : '重命名配置';
    return requestWrite(label, '将' + label + '「' + name + '」。', async () => {
      const body = action === 'delete' ? {} : {name:value};
      if (confirmed) body.confirmReferences = true;
      const r = await TE.api.post(path(name) + '/' + action, body);
      if (r._status === 409 && r.code === 'references' && !confirmed && Array.isArray(r.references)) {
        TE.confirm('此配置仍被引用', r.references.join('、') + '。继续后这些引用可能失效。', () => mutate(action, name, value, true), true);
        return;
      }
      if (r.ok !== true || r._status >= 400) throw Error(r.error || '配置操作失败');
      TE.draft.del('dragon:' + name);
      const names = TE.tree.onedragons.filter(n => n !== name);
      if (action !== 'delete') names.push(r.name || value);
      TE.tree.onedragons = names;
      TE.tree.show('dragon', action === 'delete' ? names[0] : r.name || value);
      TE.toast('配置已' + {rename:'改名',delete:'删除'}[action], 'ok');
    });
  }
  function save(run) {
    const {name, data, isNew} = TE.dragon;
    if (!name || !data) { TE.toast('请先选择一条龙配置', 'warn'); return; }
    const key = TE.dragon.draftKey();
    const message = '将保存「' + name + '」' + (run ? '，然后在账号「' + account() + '」执行。' : '。');
    return requestWrite(run ? '保存并执行' : '保存', message, async () => {
      if (TE.dragon.data !== data || TE.dragon.name !== name) throw Error('当前配置已切换，请重新保存');
      const r = await TE.api.post(isNew ? '/onedragons' : path(name), isNew ? {name, configuration:data} : data);
      if (r.ok !== true || r._status >= 400) {
        if (Array.isArray(r.errors) && r.errors.length) { TE.app.showErrors(r.errors); return; }
        throw Error(r.error || '保存失败，请重试');
      }
      TE.draft.del(key); TE.dirty.clear(key);
      if (isNew) {
        TE.tree.onedragons.push(name);
        TE.tree.remembered.dragon = name;
        TE.dragon.isNew = false;
        TE.dragon.render();
      }
      if (run) {
        try {
          await checked();
          if (await runtime('start', name) !== 'running') throw Error('尚未确认启动');
          ops.state = 'running';
        } catch (e) { throw Error('配置已保存，执行未确认：' + e.message); }
      }
      TE.toast(run ? '已保存并启动一条龙' : '配置已保存', 'ok');
    }, run);
  }
})(window.TE);
""";
    }
}
