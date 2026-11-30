'use strict';
const legacyFlower='来自何处的待放之', fullFlower='来自何处的待放之花';
const db = {
  '/version': {channel:'TeaBag', productVersion:'1.0', root:'C:/Fixture/BGI'}, '/groups': ['Demo', '演示路线', '每周任务'], '/onedragons': ['Flow'],
  '/groups/Demo': {name:'Demo', config:{}, projects:[{name:'test', type:'Javascript', status:'Disabled', allowJsHTTPHash:'abc', custom:7,jsScriptSettingsObject:{label:'first'}},{name:'test',type:'Javascript',jsScriptSettingsObject:{label:'other'}},{name:'solo',type:'SoloTask',soloTaskSettings:{count:2,unknown:[1]}},{name:'route.json',folderName:'route',type:'Pathing'}]},
  '/jssettings': {ok:true,declared:true,settingsUi:[{type:'input-text',name:'label',label:'Label'}]},
  '/onedragons/Flow': {Name:'Flow', Period:'每日', PartyName:'演示队伍', DomainName:'演示秘境', MinResinToKeep:20, TaskDefinitions:{a:'First', b:'Second'}, TaskOrder:['a','b'], TaskEnabledList:{a:false,b:true}, NextTaskId:'', custom:7},
  '/picklists': {ok:true,enabled:true,mode:'Blacklist',blacklistModePickEnabled:false,whitelistModeDoNotPickEnabled:false,blackList:[],fuzzyBlackList:[],autoPickConfig:{enabled:true,mode:'Blacklist',customNative:9}},
  '/templatelists': {ok:true,blackList:['北陆长柄武器原胚'],whiteList:['精锻用魔矿'],mode:'Blacklist',templates:[
    {itemName:'北陆长柄武器原胚',color:'purple',category:'武器材料',region:'通属地区'},
    {itemName:'精锻用魔矿',color:'blue',category:'武器强化材料',region:'通属地区'},
    {itemName:'精锻用良矿',color:'green',category:'武器强化材料',region:'通属地区'},
    {itemName:'松茸',color:'green',category:'食材',region:'通属地区'},
    {itemName:'夜泊石',color:'green',category:'地方特产',region:'璃月'},
    {itemName:'风车菊',color:'green',category:'地方特产',region:'蒙德'},
    {name:'金鱼草',color:'green',category:'食材',region:'蒙德'},
    {itemName:legacyFlower,displayName:fullFlower,alternateItemName:fullFlower,color:'green',category:'怪物掉落',region:'通属地区'},
    {itemName:fullFlower,displayName:fullFlower,alternateItemName:legacyFlower,color:'blue',category:'怪物掉落',region:'通属地区'}
  ]}
};
db['/picklists'].templates=db['/templatelists'].templates;
db['/picklists'].templateBlackList=['北陆长柄武器原胚',legacyFlower];
if(location.search.includes('viewport=desktop-group')){
 for(let i=1;i<=40;i++)db['/groups'].push('测试配置组 '+i);
}
const groupTemplates={ok:true,blackList:['松茸',fullFlower],whiteList:[]};
const requests=[]; const operations=[]; const errors=[]; let state='stopped',fault='',relaunch=false;
const rejected=error=>Response.json({ok:false,error},{status:503});
window.addEventListener('error',e=>errors.push(e.message)); window.addEventListener('unhandledrejection',e=>errors.push(String(e.reason)));
const account='Fixture User'; localStorage.setItem('te.account','Stale Fixture');
const initialTheme=location.search.includes('viewport=mobile')?'light':'dark'; localStorage.setItem('soullink-theme',initialTheme);
window.fetch=async(url,opt={})=>{
 const target=new URL(url,'https://fixture.invalid'); requests.push(target);
 if(target.pathname==='/api/sessions'&&!new URLSearchParams(location.search).has('account')) return Response.json({sessions:[{user:account,bound:true},{user:'Unbound Fixture',bound:false}]});
 const operation=target.pathname.replace('/api/bgi/editor/','');
 if(['start','stop'].includes(operation)){const body=JSON.parse(opt.body);if(opt.method!=='POST'||body.account!==account||!Object.hasOwn(body,'name'))throw Error('Unsafe runtime payload');operations.push(operation+':'+body.name);if(fault===operation)return rejected('fixture '+fault);state=operation==='start'?'running':'stopped';return Response.json({ok:true,account,state});}
 if(target.searchParams.get('account')!==account)throw Error('Wrong account: '+url);
 const key=target.pathname.replace('/taskedit/api','');
 if(operation==='status')return fault==='status'?rejected('fixture status'):Response.json({ok:true,account,state});
 if(opt.method==='POST'&&key==='/templatelists'){const body=JSON.parse(opt.body);if(body.blackList)db[key].blackList=body.blackList;if(body.whiteList)db[key].whiteList=body.whiteList;return Response.json({ok:true});}
 if(key==='/picklists'&&target.searchParams.has('group')){if(target.searchParams.get('group')!=='Demo')throw Error('Wrong group');if(opt.method==='POST')Object.assign(groupTemplates,JSON.parse(opt.body));return Response.json(groupTemplates);}
 if(opt.method==='POST'&&key==='/picklists'){const body=JSON.parse(opt.body);db[key]=Object.assign({},db[key],body,{autoPickConfig:Object.assign({},db[key].autoPickConfig,body.autoPickConfig)});return Response.json({ok:true});}
 if(opt.method==='POST'&&key.startsWith('/onedragons')){const body=JSON.parse(opt.body),[, ,oldName,action]=key.split('/');operations.push(key);if(state!=='stopped'||fault==='save')return rejected('fixture write');if(action&&!body.confirmReferences)return Response.json({ok:false,code:'references',references:['Timer <daily>']},{status:409});if(!oldName||action){const obj=body.configuration||db['/onedragons/'+oldName]||{};if(oldName){delete db['/onedragons/'+oldName];db['/onedragons']=db['/onedragons'].filter(n=>n!==oldName);}if(action!=='delete'){db['/onedragons/'+body.name]={...obj,Name:body.name};db['/onedragons'].push(body.name);}return Response.json({ok:true,name:body.name||oldName});}if(relaunch)state='running';}
 if(!(key in db))throw Error('Unexpected request '+key);if(opt.method==='POST')db[key]=JSON.parse(opt.body);return new Response(JSON.stringify(opt.method==='POST'?{ok:true}:db[key]));
};
window.addEventListener('load',()=>setTimeout(async()=>{
 const output=document.body.appendChild(document.createElement('output'));output.id='fixture-result';output.hidden=true;const q=s=>document.querySelector(s);const tick=()=>new Promise(r=>setTimeout(r,20));const check=(v,m)=>{if(!v)throw Error(m);};
 try{
  check(!errors.length,errors.join(' | '));
  if(!new URLSearchParams(location.search).has('account')){const choices=Array.from(q('#accountSelect').options,o=>o.value).filter(Boolean);check(choices.length===1&&choices[0]===account,'only bound accounts offered');check(requests.length&&requests.every(u=>u.pathname==='/api/sessions'),'no unscoped editor reads');output.textContent='PASS';return;}
  const viewport=new URLSearchParams(location.search).get('viewport');
  if(viewport.endsWith('picker')){
    for(let i=0;i<60&&q('[data-tab=pick]').disabled;i++)await tick();
    q('[data-tab=pick]').click();for(let i=0;i<30&&!q('#pCategory');i++)await tick();
    check(q('#pCategory')&&q('#pRegion')&&q('#pColor')&&q('#pEnabled').checked,'native configuration and filter controls');
    const [searchBounds,categoryBounds,regionBounds,colorBounds]=['#pSearch','#pCategory','#pRegion','#pColor'].map(id=>q(id).getBoundingClientRect());
    check(regionBounds.top===categoryBounds.top&&colorBounds.top===categoryBounds.top,'all three filter controls share a row');
    check(viewport==='mobile-picker'?categoryBounds.top>=searchBounds.bottom:Math.abs(searchBounds.top-categoryBounds.top)<=2,'search fits desktop filter row and wraps on mobile');
    const rows=Array.from(document.querySelectorAll('.pick-template-row'),row=>row.getBoundingClientRect());
    const firstRowCount=rows.filter(row=>Math.abs(row.top-rows[0].top)<1).length;
    check(firstRowCount>=(viewport==='wide-picker'?6:viewport==='picker'?3:1)&&
      (viewport!=='mobile-picker'||firstRowCount===1),'template columns adjust to available width');
    function change(selector,value){const el=q(selector);el.value=value;el.dispatchEvent(new Event('change',{bubbles:true}));}
    const visible=()=>Array.from(document.querySelectorAll('[data-template]'),el=>el.dataset.template).join();
    check(Array.from(q('#pRegion').options,o=>o.value).join()==='all,蒙德,璃月,稻妻,须弥,枫丹,纳塔,挪德卡莱,至冬,通属地区','all nine region options');
    change('#pRegion','蒙德');
    check(visible()==='风车菊,金鱼草','region filters independently');
    change('#pCategory','地方特产');change('#pColor','green');
    check(visible()==='风车菊','category, region and color intersect');
    change('#pColor','blue');
    check(!visible(),'an incompatible color empties the filtered list');
    change('#pColor','all');change('#pRegion','all');
    check(visible()==='夜泊石,风车菊','clearing region and color preserves category');
    change('#pCategory','all');change('#pRegion','通属地区');
    check(visible()===['北陆长柄武器原胚','精锻用魔矿','精锻用良矿','松茸',legacyFlower,fullFlower].join(),'common region filters independently');
    change('#pCategory','武器强化材料');
    check(visible()==='精锻用魔矿,精锻用良矿','common region intersects category');
    change('#pColor','blue');
    const search=q('#pSearch');search.focus();
    function typeSearch(value){const input=q('#pSearch');input.value=value;input.dispatchEvent(new Event('input',{bubbles:true}));}
    typeSearch('良矿');
    check(!visible(),'search does not match a template excluded by color');
    typeSearch('魔矿');
    check(visible()==='精锻用魔矿'&&q('#pCount').textContent==='1 / 9','search and filters combine with accurate counts');
    check(q('#pSearch')===search&&document.activeElement===search,'search retains focus');
    check(!TE.dirty.any(),'filters do not dirty native settings');
    q('[data-template="精锻用魔矿"]').click();
    change('#pMode','Whitelist');
    check(q('#pRegion').value==='通属地区','render preserves the selected region');
    check(q('[data-template="精锻用魔矿"]').checked,'OCR mode must not change template selections');
    change('#pTemplateScope','Demo');await tick();
    check(!q('[data-template="精锻用魔矿"]').checked,'group blacklist independent of global');
    q('[data-template-mode="whiteList"]').click();q('[data-template="精锻用魔矿"]').click();
    q('[data-template-mode="blackList"]').click();
    check(!q('[data-template="精锻用魔矿"]').checked,'white selection must not appear in black list');
    q('#saveBtn').click();await tick();
    const saved=db['/picklists'];
    check(saved.blackList.length===0&&saved.templateBlackList.includes('精锻用魔矿')&&saved.templateBlackList.includes(legacyFlower),'global template list saved separately from OCR with its original keys');
    check(groupTemplates.whiteList.includes('精锻用魔矿')&&groupTemplates.blackList.join()===['松茸',fullFlower].join(),'group modes persisted separately');
    check(saved.autoPickConfig.mode==='Whitelist'&&saved.autoPickConfig.customNative===9,'native config save');
    check(!TE.dirty.any()&&Object.keys(TE.pick.groupPayload()).length===0,'saved snapshot reset');
    change('#pTemplateScope','');change('#pTemplateScope','Demo');await tick();
    q('[data-template-mode="whiteList"]').click();
    check(q('[data-template="精锻用魔矿"]').checked,'group white selection restored from disk model');
    change('#pTemplateScope','');change('#pCategory','怪物掉落');change('#pColor','all');typeSearch('之花');
    check(visible()===[legacyFlower,fullFlower].join(),'complete name finds both catalog spellings');
    const flowerBox=name=>q('[data-template="'+name+'"]');
    check(flowerBox(legacyFlower).parentNode.textContent.includes(fullFlower),'legacy catalog key displays complete name');
    check(flowerBox(legacyFlower).checked&&flowerBox(fullFlower).checked,'legacy selection matches both spellings');
    flowerBox(fullFlower).click();
    check(!flowerBox(legacyFlower).checked&&!flowerBox(fullFlower).checked,'clearing either spelling clears both rows');
    flowerBox(fullFlower).click();
    q('#saveBtn').click();await tick();
    check(db['/picklists'].templateBlackList.includes(fullFlower)&&!db['/picklists'].templateBlackList.includes(legacyFlower),'new catalog writes its exact key');
    change('#pTemplateScope','Demo');await tick();
    check(flowerBox(legacyFlower).checked&&flowerBox(fullFlower).checked,'complete selection matches both spellings');
    flowerBox(legacyFlower).click();flowerBox(legacyFlower).click();
    q('#saveBtn').click();await tick();
    check(groupTemplates.blackList.includes(legacyFlower)&&!groupTemplates.blackList.includes(fullFlower),'legacy catalog writes its exact key');
    change('#pTemplateScope','');change('#pCategory','all');change('#pRegion','all');typeSearch('');
    check(document.documentElement.scrollWidth<=innerWidth,'picker fits viewport');
    check(!errors.length,errors.join(' | '));output.textContent='PASS';return;
  }
  const click=id=>q('#'+id).click();
  const confirm=async()=>{click('modalOk');await tick();};
  const menuItem=label=>Array.from(document.querySelectorAll('#ctxMenu .item')).find(e=>e.textContent.trim().startsWith(label));
  const manage=label=>{click('dManage');menuItem(label).click();};
  const runtimeLocked=()=>q('#dTaskControls')?.disabled===true;
  for(let i=0;i<60&&(!q('[data-den=a]')||TE.dragonOps.state==='unknown');i++)await tick();
  if(viewport==='operations'){
    const run=async()=>{click('dRun');await tick();await confirm();};
    const stop=async()=>{click('dStop');await confirm();};
    const count=k=>operations.filter(v=>v===k).length;
    state='running';click('dRefresh');await tick();
    check(!runtimeLocked()&&!q('#dCreate').disabled&&!q('#dConfigControls').disabled,'running BGI permits editing and creating');
    q('[data-den=a]').click();
    click('saveBtn');await tick();
    check(q('#modalTitle').textContent==='关闭 BGI 并保存？'&&count('/onedragons/Flow')===0&&TE.draft.load('dragon:Flow').TaskEnabledList.a,'running save asks and preserves draft');
    click('modalCancel');check(!operations.length&&q('[data-den=a]').checked,'cancel save keeps draft without stopping BGI');
    fault='stop';click('saveBtn');await tick();await confirm();
    check(!q('#dStop').hidden&&!runtimeLocked()&&count('/onedragons/Flow')===0,'stop failure blocks save without locking editor');
    fault='status';click('dRefresh');await tick();
    click('saveBtn');await tick();
    check(!runtimeLocked()&&q('#dStop').hidden&&count('/onedragons/Flow')===0,'unknown BGI state blocks writes only');
    fault='';await stopAfterRefresh();
    async function stopAfterRefresh(){click('dRefresh');await tick();await stop();}
    fault='';click('dRefresh');await tick();fault='save';await run();
    check(!count('start:Flow')&&TE.dirty.any(),'failed save blocks execution');
    TE.tree.show('dragon','Flow');await tick();check(q('[data-den=a]').checked&&TE.dirty.any(),'reopened draft');
    fault='';relaunch=true;await run();
    check(!count('start:Flow')&&!q('#dStop').hidden&&db['/onedragons/Flow'].TaskEnabledList.a,'relaunch after successful write blocks execute');
    relaunch=false;await stop();fault='start';await run();
    check(count('start:Flow')===1&&!runtimeLocked(),'start failure recoverable');
    fault='';click('dRun');await tick();click('modalCancel');check(count('start:Flow')===1,'cancel execute');
    click('dRun');await tick();click('modalOk');TE.dragonOps.save(true);await tick();
    check(count('start:Flow')===2&&!q('#dStop').hidden,'single successful retry');
    state='running';click('dRefresh');await tick();
    click('dCreate');q('#dName').value='New';await confirm();
    check(TE.dragon.name==='New'&&TE.dragon.isNew&&count('/onedragons')===0&&state==='running','new profile is a local draft while BGI runs');
    const resin=q('[data-dk="MinResinToKeep"]');
    resin.value='42';resin.dispatchEvent(new Event('input',{bubbles:true}));
    TE.tree.show('dragon');await tick();
    check(TE.dragon.isNew&&q('[data-dk="MinResinToKeep"]').value==='42','new draft restores with its fields');
    click('saveBtn');await tick();await confirm();
    check(!TE.dragon.isNew&&state==='stopped'&&count('/onedragons')===1&&db['/onedragons/New'].MinResinToKeep===42&&!TE.draft.load('dragon-new'),'confirmed close and save creates edited profile atomically');
    manage('重命名');q('#dName').value='Renamed';await confirm();
    check(q('#modalBody').textContent.includes('Timer <daily>')&&!q('#modalBody daily'),'escaped reference');
    click('modalCancel');check(TE.dragon.name==='New','cancel reference warning');
    manage('重命名');q('#dName').value='Renamed';await confirm();await confirm();check(TE.dragon.name==='Renamed','confirmed rename');
    manage('删除配置');click('modalCancel');check(!count('/onedragons/Renamed/delete'),'cancel deletion');
    manage('删除配置');await confirm();await confirm();check(TE.dragon.name==='Flow'&&db['/onedragons'].length===1,'confirmed delete');
    manage('删除配置');await confirm();await confirm();check(q('#dCreate')&&q('#dRun').hidden,'empty account can create');
    state='running';click('dRefresh');await tick();const stopCount=count('stop:');await stop();
    check(count('stop:')===stopCount+1,'empty account close');
    check(!errors.length,errors.join(' | '));output.textContent='PASS';return;
  }

  const mobile=viewport.startsWith('mobile');
  const bounds=el=>el.getBoundingClientRect();
  const visible=el=>!!el&&el.getClientRects().length>0;
  check(mobile?innerWidth===390&&innerHeight===844:innerWidth>=1400,'viewport width '+innerWidth);
  check(q('#accountLabel').textContent.includes(account),'account card label');
  check(q('[data-den=a]'),'default dragon opens first object');
  const page=document.documentElement;
  check(page.dataset.theme===initialTheme,'inherit main site theme');
  const ink=getComputedStyle(document.body).color;
  click('themeBtn');
  const changed=initialTheme==='light'?'dark':'light';
  check(page.dataset.theme===changed&&localStorage.getItem('soullink-theme')===changed,'theme persistence');
  check(getComputedStyle(document.body).color!==ink,'theme changes rendered text color');
  click('themeBtn');
  const [tasks,settings]=Array.from(q('.dragon-layout').children);
  const resin=q('[data-dk="MinResinToKeep"]');
  if(mobile){
    check(visible(tasks)&&!visible(settings),'mobile order shown first');
    click('dConfigView');
    check(!visible(tasks)&&visible(settings)&&q('#dConfigView').getAttribute('aria-pressed')==='true','mobile config view reachable');
  }else check(bounds(settings).left>=bounds(tasks).right-1,'desktop dragon columns');
  const dragonCards=[...q('#dConfigControls').querySelectorAll(':scope > details.card')];
  check(getComputedStyle(dragonCards[0]).backgroundColor!==getComputedStyle(dragonCards[1]).backgroundColor,'dragon peer surface depth');
  dragonCards[1].querySelector('summary').click();
  check(dragonCards[1].open&&!dragonCards[0].open,'dragon peers collapse');
  dragonCards[1].querySelector('.body').click();
  check(!dragonCards[1].open,'dragon whole-card collapse');
  resin.closest('details').open=true;
  resin.click();check(resin.closest('details').open,'dragon field click does not close the card');
  resin.value='21';resin.dispatchEvent(new Event('input',{bubbles:true}));
  if(mobile)click('dOrderView');
  const rowMenu=id=>q('[data-id="'+id+'"] [data-dragon-menu]').click();
  rowMenu('a');
  check(menuItem('下次从此执行').disabled,'disabled task cannot be marked');
  check(q('#ctxMenu').classList.contains('sheet')===mobile,'menu aligned to device');
  check(['下次从此执行','清除标记','删除任务'].every(label=>menuItem(label)),'dragon contextual actions');
  document.dispatchEvent(new KeyboardEvent('keydown',{key:'Escape',bubbles:true}));
  q('[data-den=a]').click();
  q('[data-tab=group]').click();
  check(q('#modalMask').classList.contains('open'),'guard unsaved edits on tab switch');
  click('modalCancel');check(q('[data-den=a]').checked,'cancel keeps edited dragon');
  rowMenu('a');menuItem('下次从此执行').click();
  check(q('[data-id=a] .dragon-start-mark'),'start marker displayed');
  rowMenu('a');menuItem('清除标记').click();
  rowMenu('b');menuItem('下次从此执行').click();
  const handle=q('[data-id=b] [data-drag-handle]');
  if(mobile){
    const list=q('#dTasks');
    const start=bounds(handle),target=bounds(q('[data-id=a]'));
    const x=start.left+start.width/2;
    list.setPointerCapture=()=>{};
    const touch=(kind,y)=>new PointerEvent(kind,{pointerType:'touch',isPrimary:true,pointerId:31,clientX:x,clientY:y,bubbles:true,cancelable:true});
    handle.dispatchEvent(touch('pointerdown',start.top+start.height/2));
    list.dispatchEvent(touch('pointermove',target.top+5));
    check(q('.task-drag-ghost')&&q('[data-id=a]').classList.contains('drop-before'),'touch drag previews insertion');
    list.dispatchEvent(touch('pointerup',target.top+5));
    check(!q('.task-drag-ghost'),'touch drop clears drag preview');
  }else handle.dispatchEvent(new KeyboardEvent('keydown',{key:'ArrowUp',bubbles:true,cancelable:true}));
  check(q('#dTasks [data-id]').dataset.id==='b','task order changes through the drag handle');
  click('dAdd');await tick();
  Array.from(document.querySelectorAll('[data-add-task]')).find(input=>input.parentElement.textContent.startsWith('Demo')).click();
  await confirm();click('saveBtn');await tick();
  const d=db['/onedragons/Flow'];
  check(d.NextTaskId==='b'&&d.TaskEnabledList.a===true&&d.TaskEnabledList.b===true&&d.custom===7&&d.MinResinToKeep===21&&!('_status'in d),'dragon POST');
  const added=d.TaskOrder[2];
  check(d.TaskOrder.join()==='b,a,'+added&&/^[0-9a-f-]{36}$/.test(added)&&d.TaskDefinitions[added]==='Demo'&&d.TaskEnabledList[added],'add group and save order');
  rowMenu(added);menuItem('删除任务').click();await confirm();click('saveBtn');await tick();
  check(db['/onedragons/Flow'].TaskOrder.join()==='b,a'&&db['/onedragons/Flow'].TaskDefinitions[added]===undefined,'delete task persisted');

  q('[data-tab=group]').click();await tick();
  check(q('#dRun').hidden&&visible(q('#gList'))&&!q('[data-group-enable]').checked,'group keeps distinct layout and footer');
  check(Array.from(q('#gChoose').options).length===db['/groups'].length&&visible(q('#gChoose'))===mobile,'responsive group picker');
  if(viewport==='desktop-group'){
    const sidebar=q('.group-library'),choices=Array.from(sidebar.querySelectorAll('.group-choice'));
    check(sidebar.scrollHeight>sidebar.clientHeight&&choices.every(option=>bounds(option).height>=36),'overflow scroll keeps all group labels at normal height');
    choices.at(-1).scrollIntoView({block:'nearest'});
    check(bounds(choices.at(-1)).bottom<=bounds(sidebar).bottom,'last group scrolls into view');
    sidebar.scrollTop=0;
  }
  check(!mobile||!visible(q('#gInspector')),'mobile row list uses full width');
  click('gSet');check(visible(q('#gBack'))&&!q('#gList'),'group settings are separate from task settings');
  const groupCards=[...q('#sec-config').querySelectorAll(':scope > details.card')];
  groupCards[0].querySelector('summary').click();
  groupCards[1].querySelector('summary').click();
  check(groupCards[1].open&&!groupCards[0].open&&getComputedStyle(groupCards[0]).backgroundColor!==getComputedStyle(groupCards[1]).backgroundColor,'group settings peer selection and theme surfaces');
  click('gBack');
  const groupMenu=index=>q('[data-project="'+index+'"] [data-group-menu]').click();
  const closeMenu=()=>document.dispatchEvent(new KeyboardEvent('keydown',{key:'Escape',bubbles:true}));
  groupMenu(0);
  check(menuItem('修改JS脚本自定义配置')&&menuItem('打开所在目录')&&!menuItem('修改独立任务配置')&&!menuItem('根据文件夹移除'),'JS menu matches task type');
  menuItem('修改JS脚本自定义配置').click();await tick();
  const label=q('[data-js="label"]');
  label.value='roundtrip';label.dispatchEvent(new Event('input',{bubbles:true}));
  if(mobile)q('[data-inspector-back]').click();
  groupMenu(2);
  check(menuItem('修改独立任务配置')&&!menuItem('修改JS脚本自定义配置')&&!menuItem('打开所在目录'),'solo menu matches task type');
  menuItem('修改独立任务配置').click();
  check(visible(q('#gInspector')),'solo inspector reachable');
  const solo=q('[data-solo="count"]');
  solo.value='5';solo.dispatchEvent(new Event('input',{bubbles:true}));solo.dispatchEvent(new Event('change',{bubbles:true}));
  if(mobile)q('[data-inspector-back]').click();
  groupMenu(3);
  check(menuItem('根据文件夹移除')&&menuItem('打开所在目录')&&!menuItem('修改独立任务配置'),'pathing menu matches task type');
  closeMenu();q('[data-group-enable]').click();
  click('saveBtn');await tick();
  const saved=(await TE.api.get('/groups/Demo')).projects;
  const p=saved[0];
  check(p.status==='Enabled'&&p.allowJsHTTPHash==='abc'&&p.custom===7&&!('enabled'in p),'group POST');
  check((p.jsScriptSettingsObject||p.JsScriptSettingsObject).label==='roundtrip'&&saved[1].jsScriptSettingsObject.label==='other','JS instance roundtrip');
  check(saved[2].soloTaskSettings.count===5&&Array.isArray(saved[2].soloTaskSettings.unknown),'solo settings roundtrip');
  check(requests.length&&requests.every(u=>u.searchParams.get('account')===account),'all editor requests scoped');
  if(!viewport.endsWith('-group')){q('[data-tab=dragon]').click();await tick();check(q('[data-den=a]').checked,'return to saved dragon');}
  if(viewport==='mobile-config'){
    click('dConfigView');
    q('[data-dk="MinResinToKeep"]').closest('details').open=true;
  }
  check(bounds(q('.editor-footer')).bottom<=innerHeight+1,'footer remains on screen');
  check(document.documentElement.scrollWidth<=innerWidth,'page overflow');
  check(!errors.length,errors.join(' | '));output.textContent='PASS';

 }catch(e){output.textContent=String(e.stack||e);}finally{if(parent!==window)parent.postMessage(output.textContent,'*');}
},25));
