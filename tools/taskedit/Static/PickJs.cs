using System;
namespace SoulLink.TaskEdit
{
    // BGI native AutoPick page. List/category controls are view aids; rules are all BGI's.
    internal static partial class TaskEditStatic
    {
        private const string PickJs = """
'use strict';
(function (TE) {
  TE.pick = {
    data: null, model: null, filter: { q: '', category: 'all', region: 'all', color: 'all' },
    open: function () {
      TE.busy(true, '读取 BGI 自动拾取设置…');
      var request=TE.api.get('/picklists');
      TE.pick.request=request;
      request.then(function (m) {
        if(TE.tabs.cur!=='pick'||TE.pick.request!==request)return;
        if (!m || m.ok === false) throw new Error((m && m.error) || '读取自动拾取设置失败');
        TE.pick.model=m; TE.pick.data=m.autoPickConfig||{};
        TE.pick.scope=""; TE.pick.templateMode="blackList"; TE.pick.groupLists=null;
        TE.pick.acceptSaved();
        TE.pick.filter={q:'',category:'all',region:'all',color:'all'};
        TE.pick.render();
      }).catch(function(e){if(TE.tabs.cur!=='pick'||TE.pick.request!==request)return;TE.el('canvas').innerHTML='<div class="banner err">读取失败：'+TE.esc(e.message)+'</div>';});
    },
    arr:function(v){return Array.isArray(v)?v.slice():[];},
    templateList:function(){
      var p=TE.pick;
      return p.scope?(p.groupLists && p.groupLists[p.templateMode]):p.model.templateBlackList;
    },
    groupPath:function(name){return '/picklists?group='+encodeURIComponent(name);},
    openScope:function(scope){
      var p=TE.pick;
      if(Object.keys(p.groupPayload()).length){
        TE.el('pTemplateScope').value=p.scope;
        TE.toast('请先保存当前配置组的模板名单','warn');
        return;
      }
      p.scope=scope;p.groupLists=null;p.templateMode='blackList';p.render();
      if(!scope)return;
      var request=TE.api.get(p.groupPath(scope));
      p.scopeRequest=request;
      request.then(function(data){
        if(TE.tabs.cur!=='pick'||scope!==p.scope||request!==p.scopeRequest)return;
        if(!data||data.ok!==true)throw new Error((data&&data.error)||'读取配置组模板名单失败');
        p.groupLists={blackList:p.arr(data.blackList),whiteList:p.arr(data.whiteList)};
        p.savedGroup=JSON.stringify(p.groupLists);
        p.render();
      }).catch(function(e){
        if(TE.tabs.cur!=='pick'||scope!==p.scope||request!==p.scopeRequest)return;
        TE.el('pTemplates').textContent=e.message;
      });
    },
    filteredTemplates:function(){
      var m=TE.pick.model,f=TE.pick.filter,query=f.q.toLowerCase();
      return (m.templates||[]).filter(function(x){
        var name=String(x.displayName||x.itemName||x.name||'').toLowerCase();
        return (!query||name.includes(query))
          && (f.category==='all'||(x.category||'未知')===f.category)
          && (f.region==='all'||x.region===f.region)
          && (f.color==='all'||x.color===f.color);
      });
    },
    listKeys:['blackList','fuzzyBlackList','blackModeAllowList','whiteModeAllowList','whiteModeExcludeList','whiteModeFuzzyExcludeList','templateBlackList'],
    acceptSaved:function(){
      var m=TE.pick.model;
      if(TE.pick.groupLists)TE.pick.savedGroup=JSON.stringify(TE.pick.groupLists);
      TE.pick.savedConfig=Object.assign({},TE.pick.data);
      TE.pick.savedLists={};
      m.templates=TE.pick.arr(m.templates);
      TE.pick.listKeys.forEach(function(k){m[k]=TE.pick.arr(m[k]);TE.pick.savedLists[k]=JSON.stringify(m[k]);});
    },
    toPayload:function(){
      var payload={}, auto={}, d=TE.pick.data, m=TE.pick.model;
      Object.keys(d).forEach(function(k){if(d[k]!==TE.pick.savedConfig[k])auto[k]=d[k];});
      if(Object.keys(auto).length)payload.autoPickConfig=auto;
      TE.pick.listKeys.forEach(function(k){if(JSON.stringify(m[k])!==TE.pick.savedLists[k])payload[k]=m[k];});
      return payload;
    },
    groupPayload:function(){
      var p=TE.pick;
      if(!p.groupLists)return {};
      var saved=JSON.parse(p.savedGroup), patch={};
      ['whiteList','blackList'].forEach(function(key){
        if(JSON.stringify(saved[key])!==JSON.stringify(p.groupLists[key]))patch[key]=p.groupLists[key];
      });
      return patch;
    },
    save:function(){
      var p=TE.pick, global=p.toPayload(), lists=p.groupPayload(), path=p.groupPath(p.scope);
      var first=Object.keys(global).length?TE.api.post('/picklists',global):Promise.resolve({ok:true});
      return first.then(function(result){
        if(!result||result.ok!==true||!Object.keys(lists).length)return result;
        return TE.api.post(path,lists);
      });
    },
    bind:function(){var d=TE.pick.data,m=TE.pick.model;function dirty(){TE.dirty.mark('pick');}
      TE.el('pEnabled').onchange=function(){d.enabled=this.checked;dirty();};TE.el('pMode').onchange=function(){d.mode=this.value;m.mode=this.value;TE.pick.render();dirty();};TE.el('pOcr').onchange=function(){d.ocrEngine=this.value;dirty();};TE.el('pFast').onchange=function(){d.fastModeEnabled=this.checked;dirty();};TE.el('pKey').onchange=function(){d.pickKey=this.value.toUpperCase().slice(0,1)||'F';TE.pick.render();dirty();};TE.el('pMojang').onchange=function(){d.mojangMatchEnabled=this.checked;dirty();};TE.el('pThreshold').onchange=function(){setNumber(this,'mojangMatchThreshold');};TE.el('pTest').onchange=function(){d.testModeEnabled=this.checked;dirty();};
      function setNumber(input,key){
        if(!input.value || !input.checkValidity()){
          input.value=d[key]==null?input.defaultValue:d[key];
          TE.toast('请输入有效的数值','warn');
          return;
        }
        d[key]=input.valueAsNumber;dirty();
      }
      TE.$$('[data-number]').forEach(function(e){e.onchange=function(){setNumber(e,e.getAttribute('data-number'));};});
      if(TE.el('pBlackAllowEnabled'))TE.el('pBlackAllowEnabled').onchange=function(){d.blacklistModePickEnabled=this.checked;dirty();};if(TE.el('pWhiteExcludeEnabled'))TE.el('pWhiteExcludeEnabled').onchange=function(){d.whitelistModeDoNotPickEnabled=this.checked;dirty();};
      TE.el('pGlobalScope').onclick=function(){if(TE.pick.scope)TE.pick.openScope('');};
      TE.el('pTemplateScope').onchange=function(){TE.pick.openScope(this.value);};
      TE.$$('[data-template-mode]').forEach(function(button){
        button.onclick=function(){
          TE.pick.templateMode=button.getAttribute('data-template-mode');
          TE.$$('[data-template-mode]').forEach(function(b){b.setAttribute('aria-pressed',String(b===button));});
          TE.pick.renderTemplates();
        };
      });
      TE.el('pSearch').oninput=function(){TE.pick.filter.q=this.value;TE.pick.renderTemplates();};
      TE.el('pCategory').onchange=function(){TE.pick.filter.category=this.value;TE.pick.renderTemplates();};
      TE.el('pRegion').onchange=function(){TE.pick.filter.region=this.value;TE.pick.renderTemplates();};
      TE.el('pColor').onchange=function(){TE.pick.filter.color=this.value;TE.pick.renderTemplates();};
      TE.el('pTemplates').onchange=function(event){
        var box=event.target,n=box.getAttribute('data-template');
        if(n===null)return;
        var a=TE.pick.templateList(),alternate=box.getAttribute('data-template-alternate');
        if(box.checked){
          if(!a.includes(n)&&!(alternate&&a.includes(alternate)))a.push(n);
        }else{
          for(var i=a.length-1;i>=0;i--){
            if(a[i]===n||a[i]===alternate)a.splice(i,1);
          }
        }
        TE.$$('[data-template]',this).forEach(function(other){
          if(other.getAttribute('data-template')===n||other.getAttribute('data-template-alternate')===n)
            other.checked=box.checked;
        });
        dirty();
      };
      TE.$$('[data-add]').forEach(function(b){b.onclick=function(){var key=b.getAttribute('data-add'),id='add-'+key,arr=m[key],v=TE.el(id).value.trim();if(v&&!arr.includes(v)){arr.push(v);TE.pick.render();dirty();}};});TE.$$('[data-del]').forEach(function(b){b.onclick=function(){m[b.getAttribute('data-del')].splice(+b.getAttribute('data-index'),1);TE.pick.render();dirty();};});
    }
  };
})(window.TE);
""";
    }
}
