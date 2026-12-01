using System;

namespace SoulLink.TaskEdit
{
    // 一条龙编辑器：任务列表 + 可折叠分区卡片。
    internal static partial class TaskEditStatic
    {
        private const string DragonJs = """
'use strict';
(function (TE) {

  TE.dragon = TE.dragon || {};

  Object.assign(TE.dragon, {
    name: '', data: null, isNew: false, view: 'order',

    draftKey: function () {
      return TE.dragon.isNew ? 'dragon-new' : 'dragon:' + TE.dragon.name;
    },

    markDirty: function () { TE.dirty.mark(TE.dragon.draftKey()); },

    openDraft: function (name, draft) {
      TE.dragon.name = name;
      TE.dragon.isNew = true;
      TE.dragon.view = 'order';
      TE.dragon.data = draft || { Name: name, TaskOrder: [], TaskDefinitions: {}, TaskEnabledList: {}, NextTaskId: '' };
      TE.dragon.markDirty();
      TE.dragon.render();
    },

    open: function (name) {
      TE.dragon.name = name;
      TE.dragon.isNew = false;
      TE.busy(true, '加载一条龙「' + name + '」…');
      return TE.tree.readDetail('/onedragons/' + encodeURIComponent(name), function (d) {
        if (!d || d._status >= 400 || d.ok === false) {
          TE.el('canvas').innerHTML = '<div class="banner err">读取失败：' + TE.esc((d && d.error) || '未知错误') + '</div>';
          return;
        }
        var draft = TE.api.canWrite('dragon') ? TE.draft.load('dragon:' + name) : null;
        TE.dragon.data = draft || d;
        if (draft) { TE.dragon.markDirty(); TE.toast('已恢复本账号的未保存草稿', 'warn'); }
        TE.dragon.render();
      }, function (e) {
        TE.el('canvas').innerHTML = '<div class="banner err">读取失败：' + TE.esc(e.message) + '</div>';
      });
    },

    toolbar: function (withProfile) {
      var isNew = TE.dragon.isNew;
      var picker = withProfile ? '<select class="config-choice" id="dChoose" aria-label="切换一条龙配置">' +
        (isNew ? '<option value="" selected>' + TE.esc(TE.dragon.name) + '（草稿）</option>' : '') +
        TE.tree.onedragons.map(function (name) {
          return '<option value="' + TE.attr(name) + '"' + (!isNew && name === TE.dragon.name ? ' selected' : '') + '>' + TE.esc(name) + '</option>';
        }).join('') + '</select>' : '';
      return '<div class="dragon-toolbar"><div class="dragon-profile"><h2>一条龙</h2>' + picker +
        '<button type="button" class="btn" id="dCreate">＋ 新建一条龙</button>' +
        (withProfile ? '<button type="button" class="btn" id="dManage" aria-haspopup="menu">管理配置</button>' : '') +
        '</div>' + TE.dragonOps.bar() + '</div>';
    },

    render: function () {
      var d = TE.dragon.data || {};
      var html = '<div class="dragon-editor">' + TE.dragon.toolbar(true) +
        '<nav class="dragon-view-switch" aria-label="一条龙编辑视图">' +
        '<button class="btn" id="dOrderView" type="button" aria-controls="dOrderPane">执行顺序</button>' +
        '<button class="btn" id="dConfigView" type="button" aria-controls="dConfigPane">配置</button></nav>' +
        '<div class="dragon-layout" id="dLayout"><section class="dragon-order" id="dOrderPane" aria-labelledby="dOrderTitle">' +
        '<div class="native-tools"><h3 id="dOrderTitle">执行顺序</h3><button class="btn" id="dAdd" title="添加任务">＋ 添加</button></div>' +
        '<fieldset class="dragon-controls" id="dTaskControls">' +
        '<div class="dragon-task-list" id="dTasks" role="list">' + TE.dragon.taskListHtml(d) + '</div></fieldset></section>' +
        '<section class="dragon-config" id="dConfigPane" aria-labelledby="dConfigTitle">' +
        '<div class="native-tools"><h3 id="dConfigTitle">配置</h3></div>' +
        '<fieldset class="dragon-controls" id="dConfigControls">' + TE.dragon.sectionsHtml(d) + '</fieldset></section></div></div>';

      TE.el('canvas').innerHTML = html;
      TE.bindSettingCards(TE.el('dConfigControls'));
      TE.dragon.bind(d);
      TE.dragonOps.bind();
    },

    setView: function (view) {
      TE.dragon.view = view;
      TE.el('dLayout').dataset.view = view;
      TE.el('dOrderView').setAttribute('aria-pressed', view === 'order');
      TE.el('dConfigView').setAttribute('aria-pressed', view === 'config');
    },

    taskIds: function (d) {
      var order = TE.dragon.arr(TE.dragon.read(d, 'TaskOrder'));
      var definitions = TE.dragon.defsMap(TE.dragon.read(d, 'TaskDefinitions'));
      var enabled = TE.dragon.arr(TE.dragon.read(d, 'TaskEnabledList'));
      return Array.from(new Set(order.concat(Object.keys(definitions), enabled)));
    },

    taskListHtml: function (d) {
      var defsMap = TE.dragon.defsMap(TE.dragon.read(d, 'TaskDefinitions'));
      var ids = TE.dragon.taskIds(d);
      var next = TE.dragon.read(d, 'NextTaskId');

      if (!ids.length) {
        return '<div class="hint">该一条龙暂无任务。</div>';
      }
      return ids.map(function (id, index) {
        var nm = defsMap[id] || TE.dragon.taskLabel(id);
        return '<div class="task-row dragon-task-row' + (next === id ? ' marked' : '') + '" role="listitem" data-id="' + TE.attr(id) +
          '" data-i="' + index + '">' +
          '<button class="task-grip" type="button" data-drag-handle title="拖动或用方向键排序" aria-label="调整 ' + TE.attr(nm) + ' 的顺序">⠿</button>' +
          '<span class="task-copy"><strong>' + TE.esc(nm) + '</strong>' +
          (next === id ? '<small class="dragon-start-mark">⚑ 下次从此执行</small>' : '') + '</span>' +
          '<label class="sw"><input type="checkbox" data-den="' + TE.attr(id) + '" aria-label="启用 ' + TE.attr(nm) + '"' +
          (TE.dragon.taskEnabled(d, id) ? ' checked' : '') + '><i></i></label>' +
          '<button class="btn task-menu" data-dragon-menu type="button" aria-haspopup="menu" aria-label="' + TE.attr(nm) + ' 的任务操作">⋯</button></div>';
      }).join('');
    },

    taskEnabled: function (d, id) {
      var enabled = TE.dragon.read(d, 'TaskEnabledList');
      return Array.isArray(enabled) ? enabled.includes(id) : enabled?.[id] === true;
    },

    /* 把任意值规整成数组（真实配置里可能是 null / 对象 / 数组）。 */
    arr: function (v) {
      if (Array.isArray(v)) return v.slice();
      if (v === null || v === undefined) return [];
      if (typeof v === 'object') return Object.keys(v);
      return [];
    },

    /*
     * TaskDefinitions 归一成 { guid: 显示名 } 字典。
     * 真实形状（A2 实测）：{"<guid>":"异常处理", "<guid>":"进入莫酱-循环上线", …}
     * 也兼容两种退化形状：数组 [{id,name}] 与纯字符串数组。
     */
    defsMap: function (v) {
      var out = Object.create(null);
      if (!v) return out;
      if (Array.isArray(v)) {
        for (var i = 0; i < v.length; i++) {
          var e = v[i];
          var k = TE.dragon.definitionId(e);
          if (k === null) continue;
          out[k] = typeof e === 'object' ? String(e.name || e.Name || e.value || e.Value || k) : k;
        }
        return out;
      }
      if (typeof v === 'object') {
        for (var key in v) {
          if (!Object.prototype.hasOwnProperty.call(v, key)) continue;
          var val = v[key];
          /* 值可能是字符串（正常）或对象（防御） */
          out[key] = (val && typeof val === 'object')
            ? String(val.name || val.Name || val.value || key)
            : String(val === null || val === undefined ? key : val);
        }
      }
      return out;
    },

    definitionId: function (entry) {
      if (entry == null) return null;
      if (typeof entry !== 'object') return String(entry);
      var id = entry.id || entry.Id || entry.key || entry.Key;
      return id ? String(id) : null;
    },

    /* 任务 ID → 中文显示名（BGI 内置任务的中文名对照；未知则原样显示）。 */
    taskLabel: function (id) {
      var MAP = {
        'AutoGetReward': '领取邮件奖励',
        'AutoDailyReward': '领取每日奖励',
        'AutoDomain': '自动秘境',
        'AutoBoss': '自动首领讨伐',
        'AutoLeyLineOutcrop': '自动地脉花',
        'AutoHoeing': '自动尘歌壶',
        'AutoFight': '自动战斗',
        'AutoCook': '自动烹饪',
        'AutoWood': '自动伐木',
        'AutoFishing': '自动钓鱼',
        'AutoArtifactSalvage': '圣遗物分解',
        'AutoMusicGame': '自动音游'
      };
      var key = String(id || '');
      if (MAP[key]) return MAP[key];
      /* 宽松匹配：以某个键开头/包含 */
      for (var k in MAP) {
        if (key.indexOf(k) >= 0) return MAP[k] + '（' + key + '）';
      }
      return key || '(未命名任务)';
    },

    /* 读字段：PascalCase 优先，再试 camelCase */
    read: function (d, name) {
      if (!d) return null;
      if (name in d) return d[name];
      var camel = name.charAt(0).toLowerCase() + name.slice(1);
      if (camel in d) return d[camel];
      return null;
    },

    write: function (d, name, v) {
      if (name in d) { d[name] = v; return; }
      var camel = name.charAt(0).toLowerCase() + name.slice(1);
      if (camel in d) { d[camel] = v; return; }
      d[name] = v;
    },
  });
})(window.TE);
""";
    }
}
