using System;

namespace SoulLink.TaskEdit
{
    // 一条龙表单的绑定与校验（从 DragonJs 拆出控制体积）。
    internal static partial class TaskEditStatic
    {
        private const string DragonBindJs = """
'use strict';
(function (TE) {

  Object.assign(TE.dragon, {

    bind: function (d) {
      var c = TE.el('canvas');
      TE.el('dAdd').onclick = function () { TE.dragon.pickTasks(d); };
      var picker = TE.el('dChoose');
      picker.onchange = function () {
        var name = picker.value;
        picker.value = TE.dragon.isNew ? '' : TE.dragon.name;
        if (name && (TE.dragon.isNew || name !== TE.dragon.name))
          TE.guardNavigation(function () { TE.tree.show('dragon', name); });
      };
      TE.el('dOrderView').onclick = function () { TE.dragon.setView('order'); };
      TE.el('dConfigView').onclick = function () { TE.dragon.setView('config'); };
      TE.dragon.setView(TE.dragon.view);

      /* 字段改动 → 写回 + 校验 */
      TE.$$('[data-dk]', c).forEach(function (inp) {
        var ev = (inp.type === 'checkbox' || inp.tagName === 'SELECT') ? 'change' : 'input';
        inp.addEventListener(ev, function () { TE.dragon.applyField(d, inp); });
        if (ev !== 'change') inp.addEventListener('change', function () { TE.dragon.applyField(d, inp); });
      });
      TE.dragon.bindExtras(d, c);
      TE.dragon.bindTaskList(d);
    },

    canEdit: function (d) {
      return TE.dragon.data === d && TE.tabs.cur === 'dragon' && !TE.app.saving && TE.api.canWrite('dragon');
    },

    bindTaskList: function (d) {
      var list = TE.el('dTasks');
      list.onclick = function (event) {
        var button = event.target.closest('[data-dragon-menu]');
        if (!button) return;
        var row = button.closest('[data-i]');
        var rect = button.getBoundingClientRect();
        TE.dragon.taskMenu(d, row, rect.left, rect.bottom, button);
      };
      list.oncontextmenu = function (event) {
        var row = event.target.closest('[data-i]');
        if (!row || !TE.dragon.canEdit(d)) return;
        event.preventDefault();
        TE.dragon.taskMenu(d, row, event.clientX, event.clientY, row.querySelector('[data-dragon-menu]'));
      };
      TE.bindTaskMenuPress(list, '.dragon-task-row', function (row, x, y) {
        TE.dragon.taskMenu(d, row, x, y, row.querySelector('[data-dragon-menu]'));
      });

      list.onchange = function (event) {
        var cb = event.target.closest('[data-den]');
        if (!cb || !TE.dragon.canEdit(d)) return;
        var id = cb.dataset.den;
        var enabled = TE.dragon.read(d, 'TaskEnabledList') || Object.create(null);
        if (Array.isArray(enabled)) {
          if (!cb.checked && !TE.dragon.arr(TE.dragon.read(d, 'TaskOrder')).includes(id))
            TE.dragon.write(d, 'TaskOrder', TE.dragon.taskIds(d));
          enabled = enabled.filter(function (key) { return key !== id; });
          if (cb.checked) enabled.push(id);
        } else {
          Object.defineProperty(enabled, id, { value: cb.checked, enumerable: true, configurable: true, writable: true });
        }
        TE.dragon.write(d, 'TaskEnabledList', enabled);
        if (!cb.checked && TE.dragon.read(d, 'NextTaskId') === id) TE.dragon.setStart(d, '');
        else TE.dragon.markDirty();
      };
      TE.bindTaskDrag(list, '.dragon-task-row', function (from, to) {
        if (!TE.dragon.canEdit(d) || from === to) return;
        var ids = TE.dragon.taskIds(d);
        if (from < 0 || to < 0 || from >= ids.length || to >= ids.length) return;
        var item = ids.splice(from, 1)[0];
        ids.splice(to, 0, item);
        TE.dragon.write(d, 'TaskOrder', ids);
        TE.dragon.updateTaskList(d);
      });
    },

    updateTaskList: function (d) {
      var list = TE.el('dTasks');
      list.innerHTML = TE.dragon.taskListHtml(d);
      TE.dragon.markDirty();
    },

    taskMenu: function (d, row, x, y, anchor) {
      if (!TE.dragon.canEdit(d)) return;
      var id = row.dataset.id;
      var name = TE.dragon.defsMap(TE.dragon.read(d, 'TaskDefinitions'))[id] || TE.dragon.taskLabel(id);
      var start = TE.dragon.read(d, 'NextTaskId');
      TE.menu(x, y, [
        { label: '下次从此执行', disabled: start === id || !TE.dragon.taskEnabled(d, id), action: function () { TE.dragon.setStart(d, id); } },
        { label: '清除标记', disabled: !start, action: function () { TE.dragon.setStart(d, ''); } },
        { label: '删除任务', danger: true, action: function () {
          TE.confirm('删除任务？', '将从当前一条龙移除「' + name + '」。', function () { TE.dragon.deleteTask(d, id); }, true);
        } }
      ], { title: name, anchor: anchor });
    },

    setStart: function (d, id) {
      if (!TE.dragon.canEdit(d) || (id && !TE.dragon.taskEnabled(d, id))) return;
      TE.dragon.write(d, 'NextTaskId', id);
      var output = TE.el('dragonNextTaskId');
      if (output) output.textContent = id || '—';
      TE.dragon.updateTaskList(d);
    },

    deleteTask: function (d, id) {
      if (!TE.dragon.canEdit(d)) return;
      TE.dragon.write(d, 'TaskOrder', TE.dragon.taskIds(d).filter(function (key) { return key !== id; }));
      var enabled = TE.dragon.read(d, 'TaskEnabledList');
      if (Array.isArray(enabled)) TE.dragon.write(d, 'TaskEnabledList', enabled.filter(function (key) { return key !== id; }));
      else if (enabled) delete enabled[id];
      var defs = TE.dragon.read(d, 'TaskDefinitions');
      if (Array.isArray(defs)) TE.dragon.write(d, 'TaskDefinitions', defs.filter(function (entry) { return TE.dragon.definitionId(entry) !== id; }));
      else if (defs) delete defs[id];
      if (TE.dragon.read(d, 'NextTaskId') === id) TE.dragon.setStart(d, '');
      else TE.dragon.updateTaskList(d);
    },

    pickTasks: function (d) {
      if (!TE.dragon.canEdit(d)) return;
      // 茶包版一条龙原生添加菜单中的内置任务名，执行器按这些名称识别。
      var builtIn = TE.app.version?.channel === 'teabag' ? [
        '领取邮件', '合成树脂', '自动秘境', '自动首领讨伐', '自动幽境危战', '自动地脉花', '领取每日奖励', '领取尘歌壶奖励'
      ] : [];
      var choices = Array.from(new Set(builtIn.concat(TE.tree.groups)));
      if (!choices.length) { TE.toast('当前没有可添加的任务', 'warn'); return; }
      var defs = TE.dragon.read(d, 'TaskDefinitions');
      if (Array.isArray(defs)) { TE.toast('此版本的任务定义格式不支持添加任务', 'warn'); return; }
      TE.modal({ title: '选择要添加的任务', okText: '添加', bodyHtml:
        '<div class="pick">' + choices.map(function (name, i) {
          return '<label class="row"><input type="checkbox" data-add-task="' + i + '">' + TE.esc(name) +
            '<small class="desc">' + (builtIn.includes(name) ? '一条龙任务' : '配置组') + '</small></label>';
        }).join('') + '</div>', onOk: function () {
          if (!TE.dragon.canEdit(d)) return;
          var selected = TE.$$('[data-add-task]:checked', TE.el('modalBody'));
          if (!selected.length) { TE.toast('请至少选择一个任务', 'warn'); return false; }
          var ids = TE.dragon.taskIds(d);
          var enabled = TE.dragon.read(d, 'TaskEnabledList') || Object.create(null);
          var definitions = Object.assign(Object.create(null), defs);
          // 原生旧格式以任务名作键；转入定义字典时保留原任务名和顺序。
          ids.forEach(function (id) { if (!(id in definitions)) definitions[id] = id; });
          selected.forEach(function (cb) {
            // getRandomValues also works on HTTP LAN origins where randomUUID is unavailable.
            var bytes = crypto.getRandomValues(new Uint8Array(16));
            bytes[6] = (bytes[6] & 15) | 64; bytes[8] = (bytes[8] & 63) | 128;
            var hex = Array.from(bytes, b => b.toString(16).padStart(2, '0')).join('');
            var id = hex.replace(/^(........)(....)(....)(....)(............)$/, '$1-$2-$3-$4-$5');
            var name = choices[+cb.dataset.addTask];
            definitions[id] = name;
            if (builtIn.includes(name)) {
              var previous = ids.findLastIndex(function (key) { return builtIn.includes(definitions[key]); });
              ids.splice(previous + 1, 0, id);
            } else ids.push(id);
            if (Array.isArray(enabled)) enabled.push(id); else enabled[id] = true;
          });
          TE.dragon.write(d, 'TaskDefinitions', definitions);
          TE.dragon.write(d, 'TaskOrder', ids);
          TE.dragon.write(d, 'TaskEnabledList', enabled);
          TE.dragon.updateTaskList(d);
        }
      });
    },

    applyField: function (d, inp) {
      var k = inp.getAttribute('data-dk'), t = inp.getAttribute('data-dt');
      var v;
      if (t === 'bool') v = inp.checked;
      else if (t === 'num') v = inp.value === '' ? null : TE.num(inp.value, 0);
      else v = inp.value;
      TE.dragon.write(d, k, v);
      TE.dragon.validate(inp, k, v);
      TE.dragon.markDirty();
    },

    validate: function (inp, name, v) {
      var bad = null;
      if (v !== null && v !== '' && typeof v === 'number') {
        if (name === 'AutoBossRunCount' && v < 1) bad = '必须 ≥ 1';
        else if (name === 'AutoBossTimeout' && v < 1) bad = '必须 ≥ 1';
        else if (v < 0) bad = '必须 ≥ 0';
      }
      inp.classList.toggle('bad', !!bad);
      var tip = inp.parentNode.querySelector('.err-tip');
      if (bad) {
        if (!tip) { tip = document.createElement('div'); tip.className = 'err-tip'; inp.parentNode.appendChild(tip); }
        tip.textContent = bad;
      } else if (tip) { tip.remove(); }
    }
  });
})(window.TE);
""";
    }
}
