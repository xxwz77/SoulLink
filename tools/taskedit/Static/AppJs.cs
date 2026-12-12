using System;

namespace SoulLink.TaskEdit
{
    // 页面入口：初始化、保存流程、版本栏、字段级校验回填。
    internal static partial class TaskEditStatic
    {
        private const string AppJs = """
'use strict';
(function (TE) {

  TE.app = {
    version: '',
    canWrite: false,

    init: function () {
      TE.tabs.init(); TE.dirty.paint();
      TE.app.initTheme();
      TE.el('saveBtn').onclick = TE.app.save;
      TE.el('reloadBtn').onclick = function () { TE.guardNavigation(TE.app.reload); };
      TE.el('accountLabel').onclick = TE.app.openAccounts;
      TE.app.reload();
      if (TE.cloudDevice) {
        const canvas = TE.el('canvas');
        new MutationObserver(TE.app.paintAccess).observe(canvas, {childList: true, subtree: true});
        let accessTimer = 0;
        async function watchAccess() {
          if (!document.hidden && TE.api.account()) {
            await TE.app.refreshAccess();
            if (!document.hidden && !accessTimer)
              accessTimer = setTimeout(() => { accessTimer = 0; watchAccess(); }, 5000);
          }
        }
        document.addEventListener('visibilitychange', () => {
          clearTimeout(accessTimer);
          accessTimer = 0;
          if (!document.hidden) watchAccess();
        });
        watchAccess();
      }
    },

    initTheme: function () {
      const root = document.documentElement;
      if (root.hasAttribute('data-embedded')) {
        const shell = parent.document.documentElement;
        const palette = {
          bg:'bg0', panel:'card', panel2:'card2', hover:'card-hover', line:'border', line2:'border-hi',
          fg:'txt', fg2:'txt2', fg3:'txt3', acc:'accent', acc2:'violet', tag:'accent-bg', tagline:'accent-border',
          ok:'mint', okbg:'mint-bg', err:'rose', errbg:'rose-bg',
          'glass-card':'glass-card', 'glass-rim':'glass-rim', 'glass-control':'glass-control',
          'glass-chrome':'glass-chrome', 'glass-shadow':'glass-shadow'
        };
        const sync = () => {
          root.dataset.theme = shell.dataset.theme;
          root.dataset.motion = shell.dataset.motion;
          const styles = parent.getComputedStyle(shell);
          for (const [editor, workspace] of Object.entries(palette)) {
            root.style.setProperty('--' + editor, styles.getPropertyValue('--' + workspace));
          }
        };
        sync();
        const observer = new MutationObserver(sync);
        const options = {attributes:true, attributeFilter:['data-theme','data-theme-art','data-motion','style']};
        observer.observe(shell, options);
        window.addEventListener('pagehide', () => observer.disconnect());
        window.addEventListener('pageshow', event => {
          if (event.persisted) {
            sync();
            observer.observe(shell, options);
          }
        });
        return;
      }
      var media = window.matchMedia('(prefers-color-scheme: light)');
      var theme;
      try { theme = localStorage.getItem('soullink-theme'); } catch (_) {}
      var followsSystem = theme !== 'dark' && theme !== 'light';
      var toggle = TE.el('themeBtn');
      function paintTheme() {
        if (followsSystem) theme = media.matches ? 'light' : 'dark';
        root.dataset.theme = theme;
        var label = theme === 'dark' ? '切换亮色' : '切换暗色';
        toggle.textContent = theme === 'dark' ? '🌙' : '☀️';
        toggle.title = label;
        toggle.setAttribute('aria-label', label);
      }
      paintTheme();
      media.addEventListener?.('change', paintTheme);
      toggle.onclick = function () {
        followsSystem = false;
        theme = theme === 'dark' ? 'light' : 'dark'; paintTheme();
        try { localStorage.setItem('soullink-theme', theme); } catch (_) {}
      };
    },

    accounts: async function () {
      var resp = await TE.fetch('/api/sessions', {
        credentials: 'same-origin', cache: 'no-store', signal: AbortSignal.timeout?.(7000)
      });
      if (!resp.ok) throw new Error('账号列表不可用');
      return ((await resp.json()).sessions || []).filter(s => s.bound && s.user);
    },

    accountNames: async function () {
      return [...new Set((await TE.app.accounts()).map(s => s.user))];
    },

    refreshAccess: function () {
      if (TE.app.accessRequest) return TE.app.accessRequest;
      TE.app.accessRequest = TE.app.accounts().then(sessions => {
        const accounts = sessions.filter(s => s.user === TE.api.account());
        const account = accounts.length === 1 ? accounts[0] : null;
        TE.app.canWrite = (account?.remoteFeatureWrites ?? account?.remoteControlEnabled) === true;
      }).catch(() => { TE.app.canWrite = false; }).finally(() => {
        TE.app.accessRequest = null;
        TE.app.paintAccess();
      });
      return TE.app.accessRequest;
    },

    paintAccess: function () {
      const info = TE.el('cloudPermission');
      if (!info) return;
      const readOnly = !TE.api.canWrite();
      info.hidden = !readOnly || !TE.api.account();
      const message = '只读 · 当前账号未开启修改权限。';
      if (info.textContent !== message) info.textContent = message;

      const canvas = TE.el('canvas');
      const mutations = TE.tabs.cur === 'group'
        ? 'input,select:not(#gChoose),textarea,[data-drag-handle],[data-group-menu]'
        : 'input:not(#pSearch),select:not(#pCategory,#pRegion,#pColor),[data-add],[data-del]';
      if (TE.tabs.cur === 'dragon') {
        TE.dragonOps.paint();
        return;
      }
      if (readOnly) TE.$$(mutations, canvas).forEach(el => {
        if (!el.disabled) { el.disabled = true; el.dataset.cloudLocked = '1'; }
      });
      else TE.$$('[data-cloud-locked]', canvas).forEach(el => {
        el.disabled = false;
        delete el.dataset.cloudLocked;
      });
      if (TE.el('dRun')) TE.el('dRun').disabled = readOnly || !!TE.app.saving;
      TE.dirty.paint();
    },

    accountUrl: function (name) {
      const page = TE.cloudPath ? TE.cloudPath + '/tasks/' : '/taskedit/';
      const standalone = !TE.cloudPath && window === window.top &&
        new URLSearchParams(location.search).get('frame') === '1';
      return page + (standalone ? '?frame=1&account=' : '?account=') + encodeURIComponent(name);
    },

    openAccounts: async function () {
      var anchor = TE.el('accountLabel');
      anchor.disabled = true;
      try {
        var users = await TE.app.accountNames();
        var account = TE.api.account();
        if (!users.includes(account)) users.unshift(account);
        var rect = anchor.getBoundingClientRect();
        TE.menu(rect.left, rect.bottom + 4, users.map(function (name) {
          return {
            label: name, current: name === account,
            action: function () {
              if (name !== account) TE.guardNavigation(function () {
                location.assign(TE.app.accountUrl(name));
              });
            }
          };
        }), { title: '切换账号', anchor: anchor });
      } catch (e) {
        TE.toast(e.message, 'err');
      } finally {
        anchor.disabled = false;
      }
    },

    chooseAccount: async function () {
      var users = await TE.app.accountNames();
      var select = TE.el('accountSelect');
      select.innerHTML = '<option value="">请选择账号</option>' + users.map(function (user) {
        return '<option value="' + TE.attr(user) + '">' + TE.esc(user) + '</option>';
      }).join('');
      select.hidden = false;
      TE.el('accountLabel').hidden = true;
      select.onchange = function () {
        if (select.value) {
          const target = document.documentElement.hasAttribute('data-embedded') ? parent : window;
          target.location.assign(TE.app.accountUrl(select.value));
        }
      };
      TE.el('canvas').textContent = users.length ? '请选择要编辑的 BGI 账号。' : '当前没有已绑定的账号。';
    },

    reload: async function () {
      var reload = TE.el('reloadBtn');
      if (reload.disabled) return;
      reload.disabled = true;
      TE.tree.generation++;
      TE.$$('.tab').forEach(t => t.disabled = true);
      TE.busy(true);
      var account = TE.api.account(), hasAccount = new URLSearchParams(location.search).has('account');
      var label = TE.el('accountLabel'), ver = TE.el('verBar');
      label.textContent = account || '本地 BGI';
      label.title = account ? '切换账号 · ' + account : '本地 BGI';
      label.disabled = !account;
      ver.textContent = '';
      try {
        if (hasAccount && !account.trim()) throw new Error('账号不能为空');
        if (!hasAccount && !TE.api.bgi()) { await TE.app.chooseAccount(); return; }
        if (TE.cloudDevice) await TE.app.refreshAccess();
        var v = await TE.api.get('/version');
        if (TE.cloudDevice && v._status === 404) v = {};
        else if (!(TE.cloudDevice ? v.configured : v.root) || v._status >= 400)
          throw new Error(v.error || '该账号未绑定可用的 BGI 目录');
        TE.app.version = v;
        ver.textContent = [v.channel, v.productVersion || v.baseVersion].filter(Boolean).join(' · ');
        ver.title = [ver.textContent, v.root].filter(Boolean).join(' · ');
        var banner = TE.el('capBanner');
        if (v.channel && !String(v.channel).toLowerCase().includes('teabag')) {
          banner.className = 'banner warn';
          banner.textContent = '当前 BGI 渠道为「' + v.channel + '」，保存时将校验茶包版独有字段。';
        }
        await TE.tree.load();
        TE.$$('.tab').forEach(t => t.disabled = false);
        TE.tree.show(TE.tabs.cur);
      } catch (e) {
        TE.el('canvas').textContent = '无法打开任务编辑器：' + e.message;
      } finally { reload.disabled = false; }
    },

    /*
     * 保存：把当前选中的对象 POST 回去。
     * ★ 服务端会跑 BgiValidator（字段级 + 能力集），返回 422 + errors 时
     *   前端要把错误**定位到具体字段并标红**（用户要求）。
     */
    save: function () {
      if (!TE.api.canWrite()) { TE.toast('当前页面为只读', 'warn'); return; }
      if (!TE.dirty.any()) { TE.toast('没有需要保存的修改', 'warn'); return; }

      if (TE.app.saving) return;
      var kind = TE.tabs.cur;
      if (kind === 'dragon') return TE.dragonOps.save(false);

      var btn = TE.el('saveBtn');
      btn.disabled = true;
      btn.innerHTML = '<span class="busy"></span> 保存中';

      var task;
      if (kind === 'group' && TE.group.data) {
        task = TE.api.post('/groups/' + encodeURIComponent(TE.group.name), TE.group.data);

      } else if (TE.tabs.cur === 'pick' && TE.pick.data) {
        task = TE.pick.save();
      } else {
        btn.disabled = false; TE.dirty.paint();
        return;
      }

      TE.app.saving = true;
      TE.el('canvas').inert = true;
      task.then(function (r) {
        TE.app.saving = false; TE.el('canvas').inert = false;
        btn.disabled = false; TE.dirty.paint();
        if (r && (r.ok === true || r._status === 200)) {
          if (kind === 'pick') TE.pick.acceptSaved();
          TE.dirty.map = {}; TE.dirty.paint();
          TE.toast('已保存' + (r.backup ? '（备份：' + r.backup + '）' : ''), 'ok', 3600);
        } else if (r && r.errors && r.errors.length) {
          TE.app.showErrors(r.errors);
        } else {
          TE.toast('保存失败：' + ((r && r.error) || '未知错误'), 'err', 4200);
        }
      }).catch(function (e) {
        TE.app.saving = false; TE.el('canvas').inert = false;
        btn.disabled = false; TE.dirty.paint();
        TE.toast('保存失败：' + e.message, 'err', 4200);
      });
    },

    /* 把服务端校验错误标红到具体字段 */
    showErrors: function (errors) {
      var html = '<div class="banner err">保存被拒绝：' + errors.length + ' 个问题</div>';
      html += '<table class="grid"><thead><tr><th>字段</th><th>问题</th><th>阻断</th></tr></thead><tbody>';
      for (var i = 0; i < errors.length; i++) {
        var e = errors[i];
        html += '<tr><td class="mono">' + TE.esc(e.path || '') + '</td>' +
          '<td>' + TE.esc(e.message || '') + '</td>' +
          '<td>' + (e.blocking ? '<span class="tag" style="background:var(--errbg);color:var(--err)">是</span>' : '否') +
          '</td></tr>';
      }
      html += '</tbody></table>';
      html += '<div class="desc">提示：错误路径形如 <code>config.autoFightConfig.Timeout</code>，' +
        '对应上面表单里的字段名。</div>';

      TE.modal({
        title: '保存被拒绝', bodyHtml: html, wide: true, okText: '我知道了',
        onOk: function () {
          /* 尽力把第一个错误字段标红（按 data-n 或 data-dk 匹配末段） */
          var first = errors.filter(function (x) { return x.blocking; })[0] || errors[0];
          if (first && first.path) {
            var leaf = String(first.path).split('.').pop();
            var field;
            TE.$$('[data-n],[data-dk]').forEach(function (inp) {
              var n = inp.getAttribute('data-n') || inp.getAttribute('data-dk');
              if (n && n.toLowerCase() === leaf.toLowerCase()) {
                inp.classList.add('bad');
                var tip = inp.parentNode.querySelector('.err-tip');
                if (!tip) { tip = document.createElement('div'); tip.className = 'err-tip'; inp.parentNode.appendChild(tip); }
                tip.textContent = first.message || '';
                if (!field) field = inp;
              }
            });
            if (field) {
              if (field.closest('.dragon-config')) TE.el('dConfigView')?.click();
              for (var parent = field.parentElement; parent; parent = parent.parentElement) {
                if (parent.tagName === 'DETAILS') parent.open = true;
              }
              field.scrollIntoView({ behavior: 'smooth', block: 'center' });
            }
          }
        }
      });
    }
  };

  /* 启动 */
  document.addEventListener('DOMContentLoaded', function () {
    try { TE.app.init(); } catch (e) {
      TE.toast('初始化失败：' + e.message, 'err', 5000);
    }
  });
})(window.TE);
""";
    }
}
