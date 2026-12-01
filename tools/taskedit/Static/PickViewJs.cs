namespace SoulLink.TaskEdit
{
    internal static partial class TaskEditStatic
    {
        private const string PickViewJs = """
'use strict';
(function (TE) {
  var regions=['蒙德','璃月','稻妻','须弥','枫丹','纳塔','挪德卡莱','至冬','通属地区'];
  const colorNames = {white: '白色', gray: '灰色', green: '绿色', blue: '蓝色', purple: '紫色', red: '红色', orange: '橙色', gold: '金色', yellow: '黄色'};

  function filterSelect(id, label, allLabel, values, selected, displayNames) {
    var options=values.map(function(value){
      return '<option value="'+TE.attr(value)+'"'+(selected===value?' selected':'')+'>'+TE.esc(displayNames?.[value] || value)+'</option>';
    }).join('');
    return '<select id="'+id+'" aria-label="'+label+'"><option value="all">'+allLabel+'</option>'+options+'</select>';
  }

  function setting(id, label, control, description) {
    return `<div class="pick-setting">
      <label for="${id}">${label}</label>
      ${control}
      ${description ? `<p class="desc">${description}</p>` : ''}
    </div>`;
  }

  function toggle(id, checked) {
    return `<label class="sw"><input id="${id}" type="checkbox"${checked === true ? ' checked' : ''}><i aria-hidden="true"></i></label>`;
  }

  Object.assign(TE.pick, {
    render: function(){
      const p = TE.pick, m = p.model, d = p.data;
      const white = String(m.mode || d.mode || 'Blacklist').toLowerCase() === 'whitelist';
      const canvas = TE.el('canvas');
      const advancedOpen = TE.el('pAdvanced')?.open;
      const listsOpen = TE.el('pOriginalLists')?.open;
      const scrollTop = canvas.scrollTop;
      canvas.innerHTML = `<div class="pick-page">
        <div class="head"><h2>自动拾取</h2></div>
        ${m.warning ? '<div class="banner warn">' + TE.esc(m.warning) + '</div>' : ''}
        <div class="pick-layout">
          <section class="card pick-basics" aria-label="拾取设置">
            <div class="body">
              ${setting('pEnabled', '启用自动拾取', toggle('pEnabled', d.enabled))}
              ${setting('pOcr', 'OCR 识别引擎', `<select id="pOcr">
                <option value="Paddle"${d.ocrEngine === 'Paddle' ? ' selected' : ''}>Paddle</option>
                <option value="Yap"${d.ocrEngine === 'Yap' ? ' selected' : ''}>Yap</option>
              </select>`)}
            </div>
          </section>
          ${p.templateHtml(m)}
          <details class="card pick-original" id="pOriginalLists"${listsOpen ? ' open' : ''}>
            <summary>原版拾取名单</summary>
            <div class="body">
              ${setting('pMode', '名单模式', `<select id="pMode">
                <option value="Blacklist"${!white ? ' selected' : ''}>黑名单模式</option>
                <option value="Whitelist"${white ? ' selected' : ''}>白名单模式</option>
              </select>`)}
              ${p.originalListHtml(m, d, white)}
            </div>
          </details>
          <details class="card pick-advanced" id="pAdvanced"${advancedOpen ? ' open' : ''}>
            <summary>高级拾取设置</summary>
            <div class="body">${p.advancedHtml(d)}
              ${m.root ? `<div class="pick-source">BGI · ${TE.esc(m.root)}</div>` : ''}
            </div>
          </details>
        </div>
      </div>`;
      p.bind();
      p.renderTemplates();
      canvas.scrollTop = scrollTop;
    },
    advancedHtml: function(d){
      const numberFields = [
        ['图标左偏移', 'itemIconLeftOffset', 800],
        ['文字左偏移', 'itemTextLeftOffset', 800],
        ['文字右偏移', 'itemTextRightOffset', 1200],
        ['交互延迟 (ms)', 'interactionDelay', 2000],
        ['重复按键间隔 (ms)', 'repeatFInterval', 5000],
        ['确认间隔 (ms)', 'confirmInterval', 5000],
        ['滚动距离', 'scrollDistance', 2000],
        ['滚动间隔 (ms)', 'scrollInterval', 5000],
        ['滚动后等待 (ms)', 'scrollAfterInterval', 5000],
        ['日志级别', 'pickLogLevel', 5],
        ['连续识别失败截图次数', 'autoScreenshotStreak', 10000]
      ];
      return `
        ${setting('pFast', '快速模式', toggle('pFast', d.fastModeEnabled), '忽略文字识别结果，直接拾取。')}
        ${setting('pKey', '拾取按键', '<input id="pKey" type="text" maxlength="1" value="' + TE.attr(d.pickKey || 'F') + '">')}
        ${setting('pMojang', '模板匹配', toggle('pMojang', d.mojangMatchEnabled))}
        ${setting('pThreshold', '模板匹配阈值', '<input id="pThreshold" type="number" min="0" max="1" step="0.01" value="' + TE.attr(d.mojangMatchThreshold ?? 0.85) + '">')}
        ${setting('pTest', '测试模式', toggle('pTest', d.testModeEnabled))}
        ${numberFields.map(([label, key, max]) => setting('pick-' + key, label,
          `<input id="pick-${key}" type="number" data-number="${key}" min="0" max="${max}" value="${TE.attr(d[key] ?? 0)}">`
        )).join('')}`;
    },
    originalListHtml: function(m, d, white){
      const p = TE.pick;
      if(white) return `
        <h3>拾取（用户补充）</h3>
        ${p.listHtml(m.whiteModeAllowList, 'whiteModeAllowList')}
        <h3>不拾取（精确及模糊排除）</h3>
        ${setting('pWhiteExcludeEnabled', '启用排除规则', toggle('pWhiteExcludeEnabled', d.whitelistModeDoNotPickEnabled))}
        <h4>精确匹配</h4>
        ${p.listHtml(m.whiteModeExcludeList, 'whiteModeExcludeList')}
        <h4>模糊匹配</h4>
        ${p.listHtml(m.whiteModeFuzzyExcludeList, 'whiteModeFuzzyExcludeList')}`;
      return `
        <h3>不拾取（精确）</h3>
        ${p.listHtml(m.blackList, 'blackList')}
        <h3>不拾取（模糊）</h3>
        ${p.listHtml(m.fuzzyBlackList, 'fuzzyBlackList')}
        <h3>拾取（优先放行）</h3>
        ${setting('pBlackAllowEnabled', '启用拾取规则', toggle('pBlackAllowEnabled', d.blacklistModePickEnabled))}
        ${p.listHtml(m.blackModeAllowList, 'blackModeAllowList')}`;
    },
    templateHtml: function(m) {
      const p = TE.pick, filter = p.filter;
      const colors = Array.from(new Set(m.templates.map(x => x.color).filter(Boolean))).sort();
      const categories = Array.from(new Set(m.templates.map(x => x.category || '未知'))).sort();
      const groups = TE.cloudDevice ? [] : TE.tree.groups || [];
      const groupOptions = groups.map(name =>
        `<option value="${TE.attr(name)}"${p.scope === name ? ' selected' : ''}>${TE.esc(name)}</option>`
      ).join('');
      const modes = [['blackList', '黑名单'], ['whiteList', '白名单']];
      return `<section class="card pick-template" aria-labelledby="pickTemplateTitle">
        <div class="body">
          <div class="pick-title">
            <h3 id="pickTemplateTitle">模板拾取</h3>
            <span id="pCount" class="meta" role="status"></span>
          </div>
          <div class="pick-scope" role="group" aria-label="模板名单范围">
            <button type="button" class="btn" id="pGlobalScope" aria-pressed="${!p.scope}">全局</button>
            <select id="pTemplateScope" aria-label="配置组" data-active="${!!p.scope}"${groups.length ? '' : ' disabled'}>
              <option value=""${p.scope ? '' : ' selected'} disabled>配置组</option>
              ${groupOptions}
            </select>
          </div>
          ${p.scope ? `<div class="pick-modes" role="group" aria-label="配置组模板名单">
            ${modes.map(([key, label]) =>
              `<button type="button" class="btn" data-template-mode="${key}" aria-pressed="${p.templateMode === key}">${label}</button>`
            ).join('')}
          </div>` : '<div class="pick-list-label">全局模板黑名单</div>'}
          <div class="pick-filter-bar">
            <input id="pSearch" aria-label="搜索模板物品" type="search" placeholder="搜索模板物品" value="${TE.attr(filter.q)}">
            ${filterSelect('pCategory', '物品大类别', '全部大类', categories, filter.category)}
            ${filterSelect('pRegion', '物品地区', '全部地区', regions, filter.region)}
            ${filterSelect('pColor', '物品颜色', '全部颜色', colors, filter.color, colorNames)}
          </div>
          <div class="desc">勾选后加入当前名单。</div>
          <div id="pTemplates" class="pick-template-list"></div>
        </div>
      </section>`;
    },
    renderTemplates:function(){
      var list=TE.pick.templateList();
      if(!list){TE.el('pCount').textContent='';TE.el('pTemplates').textContent='正在读取配置组模板名单…';return;}
      var rows=TE.pick.filteredTemplates(), exact=new Set(list);
      TE.el('pCount').textContent=rows.length+' / '+TE.pick.model.templates.length;
      TE.el('pTemplates').innerHTML=rows.map(function(x){
        var n=x.itemName||x.name, alternate=x.alternateItemName;
        var checked=exact.has(n)||(alternate&&exact.has(alternate));
        var aliasAttribute=alternate?' data-template-alternate="'+TE.attr(alternate)+'"':'';
        var tags=[x.category||'未知',x.region,colorNames[x.color]||x.color].filter(Boolean).map(TE.esc).join(' · ');
        return `<label class="pick-template-row">
          <span class="pick-item"><span>${TE.esc(x.displayName || n)}</span><small>${tags}</small></span>
          <input type="checkbox" data-template="${TE.attr(n)}"${aliasAttribute}${checked ? ' checked' : ''}>
        </label>`;
      }).join('') || '<div class="desc">没有匹配的模板</div>';
    },
    listHtml:function(items,key){
      items = TE.pick.arr(items);
      const placeholder = /fuzzy/i.test(key) ? '输入模糊匹配关键词' : '输入物品名称';
      return `<div class="pick-add-row">
        <input type="text" id="add-${key}" placeholder="${placeholder}" aria-label="${placeholder}">
        <button type="button" class="btn" data-add="${key}">添加</button>
      </div>
      <div class="pick-native-list">${items.map((name, index) => `<div class="pick-native-row">
        <span>${TE.esc(name)}</span>
        <button type="button" class="btn sm danger" data-del="${key}" data-index="${index}" aria-label="移除 ${TE.attr(name)}">移除</button>
      </div>`).join('')}</div>`;
    },
  });
})(window.TE);
""";
    }
}
