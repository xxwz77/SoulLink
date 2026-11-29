namespace SoulLink.TaskEdit
{
    internal static partial class TaskEditStatic
    {
        private const string GroupTableJs = """
'use strict';
(function (TE) {
  const group = TE.group;
  const icons = {
    pathing: '<path d="M20 10c0 5-8 10-8 10S4 15 4 10a8 8 0 1 1 16 0Z"/><circle cx="12" cy="10" r="2.5"/>',
    javascript: '<path d="m8 7-5 5 5 5m8-10 5 5-5 5m-3-13-2 16"/>',
    solotask: '<path d="m3 8 9-5 9 5-9 5-9-5Zm0 4 9 5 9-5M3 16l9 5 9-5"/>',
    shell: '<path d="m5 6 6 6-6 6m8 0h6"/>',
    keymouse: '<rect x="3" y="6" width="18" height="12" rx="2"/><path d="M6 10h2m3 0h2m3 0h2m-9 4h6"/>'
  };

  group.rowsHtml = function (projects) {
    const rows = projects.map(function (project, i) {
      const name = group.fv(project, 'name') || '未命名任务';
      const folder = group.fv(project, 'folderName');
      const type = group.typeOf(project);
      const icon = icons[type.key] || '<circle cx="12" cy="12" r="7"/>';
      const selected = project === group.selected;
      return '<div class="group-task' + (selected ? ' selected' : '') + '" data-project="' + i + '">' +
        '<button type="button" class="task-grip" data-drag-handle aria-label="拖动排序 ' + TE.attr(name) + '" title="拖动排序"></button>' +
        '<button type="button" class="group-task-select" data-group-select aria-pressed="' + selected + '"' +
        ' title="' + TE.attr(folder ? name + ' · ' + folder : name) + '">' +
        '<span class="group-task-icon"><svg viewBox="0 0 24 24" aria-hidden="true">' + icon + '</svg></span>' +
        '<span class="group-task-caption"><strong>' + TE.esc(name) + '</strong>' +
        '<span>' + TE.esc(type.label) + '</span></span></button>' +
        '<label class="sw group-task-switch"><input type="checkbox" data-group-enable aria-label="启用 ' + TE.attr(name) + '"' +
        (group.isEnabled(project) ? ' checked' : '') + '><i></i></label>' +
        '<button type="button" class="btn group-task-more" data-group-menu aria-haspopup="true"' +
        ' aria-label="' + TE.attr(name + '的任务操作') + '">⋯</button></div>';
    }).join('');
    return '<div class="group-task-list" id="gList">' +
      (rows || '<p class="group-empty">暂无任务，可从「添加」选择任务。</p>') + '</div>';
  };

  group.inspectorHtml = function (project) {
    if (!project) return '<p class="group-empty">选择任务后可编辑设置。</p>';
    const mode = group.inspector;
    const name = group.fv(project, 'name') || '未命名任务';
    const type = group.typeOf(project);
    const heading = mode === 'solo' ? '独立任务设置' : mode === 'js' ? 'JS 脚本自定义配置' : '通用配置';
    let html = '<button type="button" class="btn group-inspector-back" data-inspector-back>返回任务</button>' +
      '<header><h2>' + heading + '</h2><span>' + TE.esc(name) + ' · ' + TE.esc(type.label) + '</span></header>';
    const extra = type.key === 'solotask' ? '独立任务配置' : type.key === 'javascript' ? '脚本自定义配置' : '';
    if (extra) {
      html += '<div class="group-inspector-modes" aria-label="任务配置种类">' +
        '<button type="button" class="btn" data-inspector-mode="common" aria-pressed="' + (mode === 'common') + '">通用配置</button>' +
        '<button type="button" class="btn" data-inspector-mode="' + (type.key === 'solotask' ? 'solo' : 'js') +
        '" aria-pressed="' + (mode !== 'common') + '">' + extra + '</button></div>';
    }
    if (mode === 'solo') return html + group.soloHtml(project);
    if (mode === 'js') return html + TE.js.settingsHtml(project);
    return html + group.commonHtml(project);
  };

  group.bindInspector = function (slot) {
    const project = group.selected;
    if (!slot || !project) return;
    const back = slot.querySelector('[data-inspector-back]');
    back.onclick = function () {
      group.pane = 'tasks';
      slot.closest('.group-editor').classList.remove('group-editor-inspect');
      TE.el('gList').querySelector('.selected [data-group-select]')?.focus({ preventScroll: true });
    };
    TE.$$('[data-inspector-mode]', slot).forEach(function (button) {
      button.onclick = function () {
        if (button.dataset.inspectorMode === 'js') TE.js.open(project);
        else group.showInspector(project, button.dataset.inspectorMode);
      };
    });
    if (group.inspector === 'solo') group.bindSolo(slot, project);
    else if (group.inspector === 'js') TE.js.bind(slot);
    else group.bindCommon(slot, project);
  };

  group.commonHtml = function (project) {
    const type = group.typeOf(project);
    const times = group.fv(project, 'runNum') ?? 1;
    const schedule = group.fv(project, 'schedule') || '';
    const jsNotification = group.fv(project, 'allowJsNotification') !== false;
    const jsHash = group.fv(project, 'allowJsHTTPHash');
    const taskId = group.fv(project, 'taskCenterTaskId');
    let html = '<div class="group-form">' +
      '<div class="field"><label for="gEnabled">启用任务</label><div class="ctl">' +
      '<label class="sw"><input type="checkbox" id="gEnabled" data-project-field="status"' +
      (group.isEnabled(project) ? ' checked' : '') + '><i></i></label></div></div>' +
      '<div class="field"><label for="gTimes">运行次数</label><div class="ctl">' +
      '<input type="number" min="0" step="1" id="gTimes" data-project-field="runNum" value="' + TE.attr(times) + '"></div></div>' +
      '<div class="field"><label for="gSchedule">执行周期</label><div class="ctl">' +
      '<input type="text" id="gSchedule" data-project-field="schedule" value="' + TE.attr(schedule) + '"></div></div>';
    if (type.key === 'javascript') {
      html += '<div class="field"><label for="gNotify">JS 通知权限</label><div class="ctl">' +
        '<label class="sw"><input type="checkbox" id="gNotify" data-project-field="allowJsNotification"' +
        (jsNotification ? ' checked' : '') + '><i></i></label></div></div>' +
        '<div class="field"><label>JS HTTP 权限记录</label><div class="ctl">' +
        (jsHash ? '已有记录' : '无记录') + '</div></div>';
    }
    if (taskId) html += '<div class="field"><label>任务中心 ID</label><div class="ctl mono">' + TE.esc(taskId) + '</div></div>';
    return html + '</div>';
  };

  group.bindCommon = function (slot, project) {
    TE.$$('[data-project-field]', slot).forEach(function (input) {
      input.onchange = function () {
        const field = input.dataset.projectField;
        if (field === 'status') {
          group.setEnabled(project, input.checked);
          const rowInput = TE.el('gList').querySelector('.selected [data-group-enable]');
          if (rowInput) rowInput.checked = input.checked;
          return;
        }
        let value = input.type === 'checkbox' ? input.checked : input.value;
        if (field === 'runNum') {
          value = Number.isFinite(input.valueAsNumber) ? Math.max(0, Math.trunc(input.valueAsNumber)) : 0;
          input.value = value;
        }
        group.fvSet(project, field, value);
        group.dirty();
      };
    });
  };
})(window.TE);
""";
    }
}
