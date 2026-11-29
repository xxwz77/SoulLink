namespace SoulLink.TaskEdit
{
    internal static partial class TaskEditStatic
    {
        private const string GroupOpsJs = """
'use strict';
(function (TE) {
  const group = TE.group;

  Object.assign(group, {
    pick: function (apiPath, kind) {
      const names = {js:'JS 脚本', pathing:'地图追踪任务', keymouse:'键鼠脚本', solotask:'独立任务'};
      let choices = [];
      const multiple = kind === 'pathing';
      TE.modal({
        title: '添加' + names[kind],
        bodyHtml: '<input class="group-picker-search" type="search" id="groupPickSearch" aria-label="搜索任务" placeholder="搜索任务">' +
          '<div class="pick" id="groupPickList"><div class="empty">正在读取 BetterGI 任务…</div></div>',
        okText: '添加',
        onOk: function (close) {
          const selected = TE.$$('input:checked', list).map((input) => choices[+input.value]);
          if (!selected.length) { TE.toast('请先选择任务', 'warn'); return false; }
          close();
          group.addProjects(kind, selected);
        }
      });
      const list = TE.el('groupPickList');
      const search = TE.el('groupPickSearch');
      search.oninput = function () {
        const query = search.value.trim().toLowerCase();
        TE.$$('label', list).forEach((label) => { label.hidden = !label.textContent.toLowerCase().includes(query); });
      };
      TE.api.get(apiPath).then(function (response) {
        if (!list.isConnected) return;
        if (!Array.isArray(response)) throw new Error(response.error || '任务列表不可用');
        choices = response.map((choice) => group.pickable(choice, kind));
        if (!choices.length) {
          list.textContent = '当前 BetterGI 安装没有可添加的任务。';
          return;
        }
        list.innerHTML = choices.map(function (choice, i) {
          return '<label class="row group-pick-choice"><input name="groupPickItem" type="' + (multiple ? 'checkbox' : 'radio') +
            '" value="' + i + '"><span>' + TE.esc(choice.name) + '</span>' + (choice.folder && choice.folder !== choice.name ?
              '<small>' + TE.esc(choice.folder) + '</small>' : '') + '</label>';
        }).join('');
        search.oninput();
      }).catch((error) => { if (list.isConnected) list.textContent = error.message; });
    },

    pickable: function (choice, kind) {
      if (typeof choice === 'object') return { name: choice.name, folder: choice.folderName || '' };
      if (kind === 'pathing') {
        const slash = Math.max(choice.lastIndexOf('/'), choice.lastIndexOf('\\'));
        return { name: choice.slice(slash + 1), folder: slash < 0 ? '' : choice.slice(0, slash) };
      }
      return { name: choice, folder: kind === 'js' || kind === 'keymouse' ? choice : '' };
    },

    addProjects: function (kind, choices) {
      const type = { js:'Javascript', pathing:'Pathing', solotask:'SoloTask', keymouse:'KeyMouse', shell:'Shell' }[kind];
      const projects = group.projects();
      const data = group.data;
      const pascal = Object.hasOwn(data, 'Projects') && !Object.hasOwn(data, 'projects');
      const names = pascal
        ? ['Type','Name','FolderName','Status','Schedule','RunNum']
        : ['type','name','folderName','status','schedule','runNum'];
      for (const choice of choices) {
        const values = [type, choice.name, choice.folder, 'Enabled', 'Daily', 1];
        projects.push(Object.fromEntries(names.map((key, i) => [key, values[i]])));
      }
      group.fvSet(data, 'projects', projects);
      group.updateIndexes(projects);
      group.selected = projects.at(-1);
      group.inspector = kind === 'solotask' ? 'solo' : 'common';
      group.dirty();
      group.render();
    },

    addShell: function () {
      TE.modal({
        title: '添加Shell',
        bodyHtml: '<div class="field"><label for="shCmd">命令</label><div class="ctl"><textarea id="shCmd"></textarea></div></div>',
        okText: '添加',
        onOk: function (close) {
          const command = TE.el('shCmd').value.trim();
          if (!command) { TE.toast('命令不能为空', 'warn'); return false; }
          close();
          group.addProjects('shell', [{ name: command, folder: '' }]);
        }
      });
    },

    remove: function (project) {
      TE.confirm('移除任务', '确定从当前配置组移除「' + group.fv(project, 'name') + '」吗？',
        () => group.removeProjects([project]), true);
    },

    removeByFolder: function (project) {
      const pathFolder = (p) => String(group.fv(p, 'folderName') || '').replace(/[/\\]+/g, '\\').toLowerCase();
      const folder = pathFolder(project);
      const matches = group.projects().filter((item) => group.typeOf(item).key === 'pathing' && pathFolder(item) === folder);
      const display = group.fv(project, 'folderName') || '地图追踪根目录';
      TE.confirm('根据文件夹移除', '确定从当前配置组移除「' + display + '」中的 ' + matches.length + ' 项地图追踪任务吗？',
        () => group.removeProjects(matches), true);
    },

    removeProjects: function (selected) {
      const projects = group.projects().filter((project) => !selected.includes(project));
      group.fvSet(group.data, 'projects', projects);
      group.updateIndexes(projects);
      group.dirty();
      group.render();
    },

    showDir: function (project) {
      const type = project ? group.typeOf(project).key : 'group';
      const folder = project ? (group.fv(project, 'folderName') || '') : '';
      const query = '?type=' + encodeURIComponent(type) + '&folder=' + encodeURIComponent(folder);
      TE.modal({ title: project ? '任务所在目录' : '配置组目录', bodyHtml: '<p id="groupDirStatus">正在读取目录…</p>' +
        '<input type="text" class="group-directory-field" id="groupDirectory" aria-label="目录路径" hidden readonly>',
        okText: '复制路径', cancelText: '关闭',
        onOk: function () {
          if (!path.value) return false;
          const fallback = function () {
            path.focus();
            path.select();
            const copied = document.execCommand('copy');
            TE.toast(copied ? '已复制目录路径' : '路径已选中，可手动复制', copied ? 'ok' : 'warn');
          };
          if (navigator.clipboard?.writeText)
            navigator.clipboard.writeText(path.value).then(() => TE.toast('已复制目录路径', 'ok'), fallback);
          else fallback();
          return false;
        }
      });
      const path = TE.el('groupDirectory');
      const status = TE.el('groupDirStatus');
      TE.api.get('/groupdir' + query).then(function (response) {
        if (!path.isConnected) return;
        if (!response.path) throw new Error(response.error || '目录不可用');
        path.value = response.path;
        path.hidden = false;
        status.textContent = '可复制路径，在 BetterGI 所在电脑打开。';
      }).catch((error) => { if (status.isConnected) status.textContent = error.message; });
    },

    soloValue: function (project) {
      const keys = ['soloTaskSettingsObject', 'SoloTaskSettingsObject', 'soloTaskSettings', 'SoloTaskSettings'];
      const key = keys.find((name) => Object.hasOwn(project, name)) ||
        (Object.hasOwn(project, 'Name') ? 'SoloTaskSettingsObject' : 'soloTaskSettingsObject');
      return { key: key, value: project[key] || {} };
    },

    soloHtml: function (project) {
      const settings = group.soloValue(project).value;
      const labels = {
        route:'路线', routeName:'路线名称', path:'路径', avatar:'角色', avatarName:'角色名称',
        character:'角色', characterName:'角色名称', enabled:'启用', count:'次数', timeout:'超时时间',
        strategy:'策略', difficulty:'难度', operationMode:'执行模式', groupIndex:'路径组',
        partyName:'配队名称', sortMode:'路线排序模式', pickupMode:'拾取模式', accountName:'账户名称',
        targetEliteNum:'目标精英数量', targetMonsterNum:'目标小怪数量', priorityTags:'优先关键词',
        excludeTags:'排除关键词', multiplayerPartyName:'联机队伍名称', multiplayerRole:'联机角色',
        playerName:'玩家名', playerUid:'玩家 UID', expectedPlayerCount:'房间期望人数',
        partyTimeoutSeconds:'组队等待超时（秒）', targetHostName:'目标房主'
      };
      const fields = Object.entries(settings).map(function ([key, value], i) {
        const id = 'gSolo-' + i;
        const attr = ' id="' + id + '" data-solo="' + TE.attr(key) + '"';
        let control;
        if (typeof value === 'boolean')
          control = '<label class="sw"><input type="checkbox"' + attr + (value ? ' checked' : '') + '><i></i></label>';
        else if (typeof value === 'number')
          control = '<input type="number" step="any"' + attr + ' value="' + TE.attr(value) + '">';
        else
          control = '<input type="text"' + attr + ' value="' + TE.attr(typeof value === 'string' ? value : JSON.stringify(value)) + '">';
        return '<div class="field"><label for="' + id + '">' + TE.esc(labels[key] || key) +
          '</label><div class="ctl">' + control + '</div></div>';
      }).join('');
      return (fields || '<p class="group-empty">当前任务继承 BetterGI 默认设置。</p>') +
        '<details class="card"><summary>高级配置 JSON</summary><div class="body">' +
        '<textarea id="gSoloRaw" class="group-solo-raw" aria-label="高级配置 JSON">' + TE.esc(JSON.stringify(settings, null, 2)) +
        '</textarea><button type="button" class="btn" id="gSoloApply">应用 JSON</button></div></details>' +
        '<p class="group-solo-message" id="gSoloStatus" role="status"></p>';
    },

    bindSolo: function (slot, project) {
      const current = group.soloValue(project);
      const raw = TE.el('gSoloRaw');
      const status = TE.el('gSoloStatus');
      function fail(message) {
        status.classList.add('error');
        status.textContent = message;
      }
      TE.$$('[data-solo]', slot).forEach(function (input) {
        input.onchange = function () {
          const field = input.dataset.solo;
          const initial = current.value[field];
          let value;
          try {
            if (typeof initial === 'boolean') value = input.checked;
            else if (typeof initial === 'number') {
              value = input.valueAsNumber;
              if (!Number.isFinite(value)) throw new Error('请输入有效数字。');
            } else if (typeof initial === 'string') value = input.value;
            else value = JSON.parse(input.value);
          } catch (error) {
            input.classList.add('bad');
            fail(error.message);
            return;
          }
          input.classList.remove('bad');
          status.classList.remove('error');
          status.textContent = '';
          current.value[field] = value;
          project[current.key] = current.value;
          raw.value = JSON.stringify(current.value, null, 2);
          group.dirty();
        };
      });
      TE.el('gSoloApply').onclick = function () {
        let values;
        try {
          values = JSON.parse(raw.value);
          if (!values || Array.isArray(values) || typeof values !== 'object') throw new Error('JSON 必须是对象。');
        } catch (error) {
          raw.classList.add('bad');
          fail(error.message);
          return;
        }
        project[current.key] = values;
        group.dirty();
        group.paintInspector();
      };
    }
  });
})(window.TE);
""";
    }
}
