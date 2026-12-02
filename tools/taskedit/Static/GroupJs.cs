namespace SoulLink.TaskEdit
{
    internal static partial class TaskEditStatic
    {
        private const string GroupJs = """
'use strict';
(function (TE) {
  const group = TE.group = TE.group || {};

  Object.assign(group, {
    name: '', data: null, selected: null, inspector: 'common', pane: 'tasks',

    open: function (name) {
      group.name = name;
      group.selected = null;
      group.inspector = 'common';
      group.pane = 'tasks';
      TE.busy(true, '加载配置组「' + name + '」…');
      return TE.tree.readDetail('/groups/' + encodeURIComponent(name), function (d) {
        if (!d || d._status >= 400 || d.ok === false) {
          TE.el('canvas').innerHTML = '<div class="banner err">读取失败：' + TE.esc((d && d.error) || '未知错误') + '</div>';
          return;
        }
        group.data = d;
        group.render();
      }, function (e) {
        TE.el('canvas').innerHTML = '<div class="banner err">读取失败：' + TE.esc(e.message) + '</div>';
      });
    },

    projects: function () {
      return group.data?.projects || group.data?.Projects || [];
    },

    config: function () {
      return group.data?.config || group.data?.Config || {};
    },

    choose: function (name) {
      if (name && name !== group.name)
        TE.guardNavigation(function () { TE.tree.show('group', name); });
    },

    render: function () {
      const projects = group.projects();
      const selected = projects.includes(group.selected) ? group.selected : projects[0];
      if (selected !== group.selected) {
        group.selected = selected || null;
        group.inspector = selected && group.typeOf(selected).key === 'solotask' ? 'solo' : 'common';
      }
      if (!group.selected && group.pane === 'inspect') group.pane = 'tasks';
      const name = TE.esc(group.name);
      const names = TE.tree.groups;
      const pickerItems = names.map((value) =>
        '<button type="button" class="group-choice' + (value === group.name ? ' selected' : '') +
        '" aria-pressed="' + (value === group.name) + '" title="' + TE.attr(value) + '" data-group-name="' +
        TE.attr(value) + '">' + TE.esc(value) + '</button>').join('');
      const pickerOptions = names.map((value) =>
        '<option value="' + TE.attr(value) + '"' + (value === group.name ? ' selected' : '') +
        '>' + TE.esc(value) + '</option>').join('');
      const showSettings = group.pane === 'settings';
      const html = '<div class="group-editor' + (showSettings ? ' group-editor-settings' : '') +
        (group.pane === 'inspect' ? ' group-editor-inspect' : '') + '">' +
        '<aside class="group-library" aria-label="配置组"><h2>配置组</h2>' + pickerItems + '</aside>' +
        '<section class="group-workspace">' +
        '<header class="group-header"><h2 class="group-name" title="' + TE.attr(group.name) + '">' + name + '</h2>' +
        '<select id="gChoose" class="group-mobile-choice" aria-label="切换配置组">' + pickerOptions + '</select>' +
        (showSettings ? '<button type="button" class="btn" id="gBack">返回任务</button>' :
          '<button type="button" class="btn" id="gSet">配置组设置</button>') +
        '</header>' +
        (showSettings ? group.settingsHtml(group.config()) :
          '<div class="group-tools" aria-label="配置组工具">' +
          '<button type="button" class="btn" id="gAdd" aria-haspopup="true">＋ 添加</button>' +
          '<button type="button" class="btn" id="gMore" aria-haspopup="true">更多 ▾</button>' +
          '</div>' + group.rowsHtml(projects)) + '</section>' +
        (showSettings ? '' : '<aside class="group-inspector" id="gInspector" aria-label="任务设置">' +
          group.inspectorHtml(group.selected) + '</aside>') + '</div>';
      const canvas = TE.el('canvas');
      canvas.innerHTML = html;
      group.bind();
    },

    fv: function (obj, name) {
      if (!obj) return undefined;
      const alternate = name[0].toUpperCase() + name.slice(1);
      return obj[name] === undefined ? obj[alternate] : obj[name];
    },

    fvSet: function (obj, name, value) {
      const alternate = name[0].toUpperCase() + name.slice(1);
      obj[Object.hasOwn(obj, alternate) && !Object.hasOwn(obj, name) ? alternate : name] = value;
    },

    typeOf: function (project) {
      const type = String(group.fv(project, 'type') || project.projectType || '').toLowerCase();
      switch (type) {
        case 'solotask': return { key: 'solotask', label: '独立任务' };
        case 'javascript':
        case 'js': return { key: 'javascript', label: 'JS 脚本' };
        case 'pathing': return { key: 'pathing', label: '地图追踪' };
        case 'shell': return { key: 'shell', label: 'Shell' };
        case 'keymouse': return { key: 'keymouse', label: '键鼠脚本' };
      }
      if (group.fv(project, 'soloTaskSettingsObject') || group.fv(project, 'soloTaskSettings'))
        return { key: 'solotask', label: '独立任务' };
      if (group.fv(project, 'jsScriptSettingsObject') || (!type && group.fv(project, 'folderName')))
        return { key: 'javascript', label: 'JS 脚本' };
      return { key: '', label: type || '未知类型' };
    },

    isEnabled: function (project) {
      const status = group.fv(project, 'status');
      return status ? String(status).toLowerCase() === 'enabled' : group.fv(project, 'enabled') !== false;
    },

    setEnabled: function (project, enabled) {
      group.fvSet(project, 'status', enabled ? 'Enabled' : 'Disabled');
      if (group.fv(project, 'enabled') !== undefined) group.fvSet(project, 'enabled', enabled);
      group.dirty();
    },

    dirty: function () {
      TE.dirty.mark('group:' + group.name);
    },

    showInspector: function (project, mode) {
      if (!group.projects().includes(project)) return;
      group.selected = project;
      group.inspector = mode || (group.typeOf(project).key === 'solotask' ? 'solo' : 'common');
      const entering = group.pane !== 'inspect';
      group.pane = 'inspect';
      group.paintInspector();
      if (entering && matchMedia('(max-width:840px)').matches) {
        TE.el('canvas').scrollTop = 0;
        TE.el('gInspector').querySelector('[data-inspector-back]')?.focus({ preventScroll: true });
      }
    },

    paintInspector: function () {
      const slot = TE.el('gInspector');
      if (!slot) return;
      slot.closest('.group-editor').classList.toggle('group-editor-inspect', group.pane === 'inspect');
      TE.$$('[data-project]', TE.el('gList')).forEach(function (row) {
        const selected = group.projects()[+row.dataset.project] === group.selected;
        row.classList.toggle('selected', selected);
        row.querySelector('[data-group-select]').setAttribute('aria-pressed', selected);
      });
      slot.innerHTML = group.inspectorHtml(group.selected);
      group.bindInspector(slot);
    },

    bind: function () {
      const canvas = TE.el('canvas');
      TE.$$('[data-group-name]', canvas).forEach(function (button) {
        button.onclick = function () { group.choose(button.dataset.groupName); };
      });
      const choose = TE.el('gChoose');
      choose.onchange = function () {
        const requested = choose.value;
        choose.value = group.name;
        group.choose(requested);
      };
      if (group.pane === 'settings') {
        TE.el('gBack').onclick = function () { group.pane = 'tasks'; group.render(); };
        group.bindSettings(group.config());
        return;
      }
      TE.el('gSet').onclick = function () { group.pane = 'settings'; group.render(); };
      const canWrite = TE.api.canWrite('group');
      const more = TE.el('gMore');
      more.hidden = !!TE.cloudDevice;
      more.onclick = function () {
        const bounds = this.getBoundingClientRect();
        TE.menu(bounds.left, bounds.bottom,
          [{ label: '本地目录', action: function () { group.showDir(); } }], { title: '更多' });
      };
      const add = TE.el('gAdd');
      add.hidden = !canWrite;
      add.onclick = function () {
        const bounds = this.getBoundingClientRect();
        group.showAddMenu(bounds.left, bounds.bottom);
      };
      const list = TE.el('gList');
      list.onclick = function (event) {
        const menu = event.target.closest('[data-group-menu]');
        const select = event.target.closest('[data-group-select]');
        const row = event.target.closest('[data-project]');
        if (!row) return;
        const project = group.projects()[+row.dataset.project];
        if (menu && canWrite) {
          const bounds = menu.getBoundingClientRect();
          group.showRowMenu(project, bounds.left, bounds.bottom, menu);
        } else if (select) {
          group.showInspector(project);
        }
      };
      list.onchange = function (event) {
        if (!canWrite) return;
        const input = event.target.closest('[data-group-enable]');
        const row = event.target.closest('[data-project]');
        if (!input || !row) return;
        const project = group.projects()[+row.dataset.project];
        group.setEnabled(project, input.checked);
        const status = TE.el('gInspector').querySelector('[data-project-field="status"]');
        if (status && project === group.selected) status.checked = input.checked;
      };
      list.oncontextmenu = function (event) {
        if (!canWrite) return;
        if (event.target.closest('[data-drag-handle]')) return;
        event.preventDefault();
        const row = event.target.closest('[data-project]');
        if (row) group.showRowMenu(group.projects()[+row.dataset.project], event.clientX, event.clientY, row.querySelector('[data-group-menu]'));
        else group.showAddMenu(event.clientX, event.clientY);
      };
      if (canWrite) {
        TE.bindTaskDrag(list, '[data-project]', group.moveTo);
        TE.bindTaskMenuPress(list, '[data-project]', function (row, x, y) {
          group.showRowMenu(group.projects()[+row.dataset.project], x, y, row.querySelector('[data-group-menu]'));
        });
      }
      group.bindInspector(TE.el('gInspector'));
    },

    moveTo: function (from, to) {
      const projects = group.projects();
      if (from < 0 || to < 0 || from >= projects.length || to >= projects.length || from === to) return;
      const project = projects.splice(from, 1)[0];
      projects.splice(to, 0, project);
      group.updateIndexes(projects);
      group.dirty();
      group.render();
      const handle = TE.el('gList').querySelector('[data-project="' + to + '"] [data-drag-handle]');
      if (handle) handle.focus({ preventScroll: true });
    },

    updateIndexes: function (projects) {
      projects.forEach((project, i) => group.fvSet(project, 'index', i + 1));
    },

    addItems: function (context) {
      const items = [
        { label: context ? '添加JS脚本' : 'JS脚本', action: () => group.pick('/pickable/js?details=1', 'js') },
        { label: context ? '添加地图追踪任务' : '地图追踪任务', action: () => group.pick('/pickable/pathing', 'pathing') },
        { label: context ? '添加键鼠脚本' : '键鼠脚本', action: () => group.pick('/pickable/keymouse', 'keymouse') },
        { label: context ? '添加Shell' : 'Shell', action: () => group.addShell() }
      ];
      if (TE.app.version.channel === 'teabag' || group.projects().some((p) => group.typeOf(p).key === 'solotask'))
        items.push({ label: context ? '添加独立任务' : '独立任务', action: () => group.pick('/pickable/solotasks', 'solotask') });
      return items;
    },

    menuFor: function (project) {
      const type = group.typeOf(project).key;
      const items = group.addItems(true);
      items.push({ sep: true },
        { label: '下一次任务从此处执行', disabled: true, hint: '请在 BetterGI 调度器中设置' },
        { label: '修改通用配置', action: () => group.showInspector(project, 'common') });
      if (type === 'javascript')
        items.push({ label: '修改JS脚本自定义配置', action: () => TE.js.open(project) });
      if (type === 'solotask')
        items.push({ label: '修改独立任务配置', action: () => group.showInspector(project, 'solo') });
      if (!TE.cloudDevice && ['javascript', 'pathing', 'keymouse'].includes(type))
        items.push({ label: '打开所在目录', action: () => group.showDir(project) });
      items.push({ label: '移除', danger: true, action: () => group.remove(project) });
      if (type === 'pathing')
        items.push({ label: '根据文件夹移除', danger: true, action: () => group.removeByFolder(project) });
      return items;
    },

    showRowMenu: function (project, x, y, anchor) {
      TE.menu(x, y, group.menuFor(project), { title: group.fv(project, 'name'), anchor: anchor });
    },

    showAddMenu: function (x, y) {
      TE.menu(x, y, group.addItems(false), { title: '添加任务' });
    }
  });
})(window.TE);
""";
    }
}
