'use strict';
const root=document.getElementById('watcher'), $=(s,base=root)=>base.querySelector(s), $$=(s,base=root)=>[...base.querySelectorAll(s)];
const desk=$('#desktop'), todo=$('#todo'),cal=$('#cal'),mon=$('#mon'),shade=$('#shade'),dialog=$('#dialog');
const names={todo:'待办清单',cal:'日历',mon:'会话关联'},keys=Object.keys(names);
const panelIcons={todo:'list-checks',cal:'calendar-days',mon:'messages-square'};
const esc=s=>String(s??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
icons['file-text']='<path d="M6 22a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h8a2.4 2.4 0 0 1 1.704.706l3.588 3.588A2.4 2.4 0 0 1 20 8v12a2 2 0 0 1-2 2z"/><path d="M14 2v5a1 1 0 0 0 1 1h5M10 9H8M16 13H8M16 17H8"/>';
icons.trash='<path d="M10 11v6M14 11v6M19 6v14a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2V6M3 6h18M8 6V4a2 2 0 0 1 2-2h4a2 2 0 0 1 2 2v2"/>';
const ic=(i,n=17)=>'<svg aria-hidden="true" viewBox="0 0 24 24" style="--size:'+n+'px">'+icons[i]+'</svg>';
const btn=(a,i,t,o='',n=16,cls='')=>`<button type="button" class="ic ${cls}" data-act="${a}" aria-label="${esc(t)}" ${o}>${ic(i,n)}</button>`;
const tag=(v)=>`data-val="${esc(v)}"`;
const round=(x,l,h)=>Math.min(Math.max(x,l),Math.max(l,h));
const str2=x=>String(x).padStart(2,'0');
const dayKey=d=>`${d.getFullYear()}-${str2(d.getMonth()+1)}-${str2(d.getDate())}`;
const dateOf=s=>new Date(s+'T12:00:00');
const plus=(d,n)=>{const t=dateOf(d);t.setDate(t.getDate()+n);return dayKey(t)};
const MD=s=>`${Number(s.slice(5,7))}月${Number(s.slice(8))}日`;
const weekday=d=>'周'+'日一二三四五六'[dateOf(d).getDay()];
const today=()=>dayKey(new Date());
const hm=m=>str2(Math.floor(m/60))+':'+str2(m%60);
const interval=b=>b.all?'全天':hm(b.start)+'–'+hm(b.end);
const clone=o=>JSON.parse(JSON.stringify(o));
const colors=['#7ecaff','#c0a6ff','#64d7be','#ffbd7d','#ff9faa','#a6d775'];
const agents=[['Codex','terminal',0],['Claude','asterisk',3],['Gemini','sparkles',1],['T3','messages-square',2]];
const labels=['运行中','处理中','已完成','离线'];
let data=null,chosen=null,blockId=null,tab=0,collapsed=new Set([2]),searching=false,query='',front=['todo','mon','cal'],layoutMap={},scrollMin=465;
const task=id=>data.tasks.find(t=>t.id===id),block=id=>data.blocks.find(b=>b.id===id);
const when=id=>data.blocks.filter(b=>b.t===id).sort((a,b)=>a.date.localeCompare(b.date)||Number(b.all)-Number(a.all)||a.start-b.start);
const state=t=>t.done?2:data.blocks.some(b=>b.t===t.id)?1:0;
function fresh(name,project='个人',color=0,description=''){
 const t={id:crypto.randomUUID(),name,project,color,links:[],done:false,description};data.tasks.unshift(t);return t;
}
function linkBadge(ids){
 if(!ids.length)return '';
 const counts=labels.map((_,i)=>ids.filter(id=>statusOf(id)===i).length);
 const label=counts.map((v,i)=>v?v+' 条'+labels[i]:'').filter(Boolean).join('，');
 const color=counts[0]?'#6ef1c2':counts[1]?'#ffcd78':null;
 return `<span class="links" data-links="${esc(ids.join(' '))}" aria-label="${label}">${color?'<i class="signal" style="--status:'+color+'"></i>':''}${ic('link-2',14)}${ids.length}</span>`;
}
function makeSlot(t,date,start=540,all=false,extra={}){
 const b={id:crypto.randomUUID(),t:t.id,title:'',done:false,date,start,end:Math.min(1440,start+90),all,...extra};
 data.blocks.push(b);return b;
}
let undoState=null,toastTimer;
function notice(msg,canUndo=false){
 const node=$('.toast');node.hidden=false;node.innerHTML=ic('check-circle-2',16)+'<span>'+esc(msg)+'</span>'+(canUndo?'<button data-act="undo">撤销</button>':'');
 clearTimeout(toastTimer);toastTimer=setTimeout(()=>node.hidden=true,canUndo?5500:2550);
 const bottom=Math.min(desk.offsetHeight,viewArea().bottom);
 node.style.top=(bottom-node.offsetHeight-96)+'px';
}
function change(fn,message){
 undoState={data:clone(data),tab,chosen,blockId};fn();save();draw();notice(message,true);
}
function defaultLayoutVisible(){
 return keys.every(k=>{
  const w=data.widgets[k];
  return !w.hidden&&!w.box&&!w.locked&&!w.pin;
 });
}
function toggleLayout(){
 const hide=defaultLayoutVisible();
 for(const k of keys){
  const widget=data.widgets[k];
  if(hide)widget.hidden=true;
  else Object.assign(widget,{hidden:false,box:null,viewport:null,locked:false,pin:false});
 }
 front=['todo','mon','cal'];
 $('.toast').hidden=true;
 draw();save();
}
function renderDock(){
 const dock=$('.dock');
 if(!companion){
  dock.innerHTML=`<button type="button" class="avatarStage" aria-keyshortcuts="F2 H S" aria-label="设置底栏形象"></button>
   <i class="sep"></i>${keys.map((k,i)=>`<button data-act="visible" ${tag(k)} aria-label="显示或隐藏${names[k]}">${ic(panelIcons[k],17)}${['待办','日历','会话'][i]}</button>`).join('')}
   <i class="sep"></i>${btn('layout','panels-top-left','恢复默认布局','',17)}${btn('settings','settings','设置','',18)}`;
  companion=initDockAvatar($('.avatarStage',dock));
 }
 const layout=$('[data-act=layout]',dock),hide=defaultLayoutVisible();
 layout.setAttribute('aria-label',hide?'隐藏全部视图':'恢复默认布局并显示三个视图');
 layout.setAttribute('aria-pressed',String(hide));
 for(const button of $$('[data-act=visible]',dock)){
  const on=!data.widgets[button.dataset.val].hidden;
  button.classList.toggle('on',on);
  button.setAttribute('aria-pressed',String(on));
 }
}
function viewArea(){
 const r=desk.getBoundingClientRect(),top=Math.max(0,-r.top),bottom=Math.min(r.height,window.innerHeight-r.top);
 return {top,bottom,height:bottom-top};
}
function resizeDesktop(){
 const w=desk.clientWidth,h=innerHeight,small=w<970;
 const pad=small?10:round(Math.round(w*.033),20,82),gap=small?8:round(w*.014,14,30);
 const span=Math.min(w-2*pad,1790),side=Math.round(round(span*.234,228,374));
 const mid=Math.max(394,span-2*(side+gap)),left=Math.round((w-span)/2);
 const ah=Math.round(Math.min(h-113,h*.79,960)),y=Math.max(20,Math.round((h-ah-71)*.55));
 const lh=Math.min(Math.round(ah*.86),625),rh=Math.min(Math.round(ah*.92),741);
 layoutMap={
  cal:[Math.round((w-mid)/2),y,mid,ah],
  todo:[left,y+Math.round((ah-lh)*.48),side,lh],
  mon:[left+span-side,y+Math.round((ah-rh)*.52),side,rh]
 };
 if(w<890){
  const half=Math.floor((w-2*pad-gap)/2),space=h-112;
  const calendar=Math.round(space*.54),below=pad+calendar+gap;
  layoutMap={cal:[pad,pad,w-2*pad,calendar],todo:[pad,below,half,space-calendar],mon:[w-pad-half,below,half,space-calendar]};
 }
 desk.style.height=h+'px';
 for(const id of keys)position(id);
 order();
}
function panelMinimum(k){
 // Moving a compact default panel or resizing just one axis must not
 // enlarge the other axis when the first manual box is saved.
 const [,,w,h]=layoutMap[k];
 return [Math.min(k==='cal'?394:228,w),Math.min(320,h)];
}
function boxFor(k){
 const W=desk.clientWidth,H=desk.clientHeight;
 const {box,viewport}=data.widgets[k];
 let [x,y,w,h]=box||layoutMap[k];
 const fit=box&&viewport&&(W!==viewport[0]||H!==viewport[1]);
 // Always project from the last manual placement, never from a rounded
 // intermediate screen. Returning to that display restores the exact box.
 if(fit){
  const [oldW,oldH]=viewport;
  if((W<890)!==(oldW<890))return layoutMap[k];
  const sx=W/oldW,sy=Math.max(1,H-90)/Math.max(1,oldH-90);
  x=Math.round(x*sx);y=Math.round(y*sy);
  w=Math.round(w*sx);h=Math.round(h*sy);
 }
 if(!box&&W<890)return layoutMap[k];
 const bottom=fit?Math.max(3,H-90):H-3;
 const [minW,minH]=panelMinimum(k);
 w=round(w,Math.min(W-6,minW),W-6);
 h=round(h,Math.min(minH,bottom-3),bottom-3);
 return [round(x,3,W-w-3),round(y,3,bottom-h),w,h];
}
function alpha(k,n=data.widgets[k].alpha){
 const el=$('#'+k);
 el.style.setProperty('--alpha',n/100);el.style.setProperty('--shine',Math.min(.23,n*.003));el.classList.toggle('clear',n===0);
 el.style.backdropFilter=n===0?'none':`blur(${Math.round(n*.34)}px) saturate(130%)`;
}
function position(k){
 const el=$('#'+k),conf=data.widgets[k], [x,y,w,h]=boxFor(k);
 el.hidden=conf.hidden;el.classList.toggle('locked',conf.locked);Object.assign(el.style,{left:x+'px',top:y+'px',width:w+'px',height:h+'px'});
 if(k==='todo')el.style.setProperty('--taskpad',round(Math.floor((h-165-5*45)/10),7,15)+'px');
 if(k==='mon')el.style.setProperty('--rowpad',round(Math.floor((h-193-6*41)/12),5,11)+'px');
 alpha(k);
}
function order(){front.forEach((k,i)=>$('#'+k).style.zIndex=i+1+(data.widgets[k].pin?20:0))}
function raise(id){front=front.filter(k=>k!==id).concat(id);order()}
function grip(id){return data.widgets[id].locked?'':`<div class="handle" data-resize="${id}"></div>`}
function header(id,i,name,extra='',prefix=''){
 return `<div class="head" data-move="${id}">${prefix||'<span class="icon">'+ic(i,20)+'</span>'}<span class="title clip">${name}</span><div class="f1"></div><div class="actions">${extra}</div></div>`;
}
let draft='';
const expandedNotes=new Set();
const hasDetails=t=>Boolean(t.description?.trim());
// Only these block markers and web links have meaning. Everything else stays literal.
const noteMarker=/^(#{1,3}|[-+*]|\d{1,9}[.)])[ \t]+/;
const noteLink=/\[([^\[\]\n]+)\]\((https?:\/\/(?:[^\s()<>]|\([^\s()<>]*\))+)\)/i;
function webAddress(raw){
 if(!/^https?:\/\/[^\s\\<>"\x00-\x1f\x7f]+$/i.test(raw))return '';
 try{return new URL(raw).href}catch{return ''}
}
function inlineNote(source,plain=false){
 const print=s=>plain?s:esc(s);
 const links=new RegExp(noteLink.source,'gi');
 let out='',last=0;
 for(const match of source.matchAll(links)){
  const href=webAddress(match[2]);
  if(!href)continue;
  out+=print(source.slice(last,match.index));
  out+=plain?match[1]:`<a target="_blank" rel="noopener noreferrer" href="${esc(match[2])}">${esc(match[1])}</a>`;
  last=match.index+match[0].length;
 }
 return out+print(source.slice(last));
}
function renderNote(source){
 let html='',list='';
 for(const line of source.split(/\r?\n/)){
  const marker=line.match(noteMarker),token=marker?.[1]||'';
  const group=!token||token.startsWith('#')?'':/^\d/.test(token)?'ol':'ul';
  if(list!==group){
   if(list)html+=`</${list}>`;
   list=group;
   if(list)html+=list==='ol'?`<ol start="${parseInt(token,10)}">`:'<ul>';
  }
  const content=inlineNote(line.slice(marker?.[0].length||0));
  if(list)html+=`<li>${content}</li>`;
  else if(token)html+=`<h${token.length}>${content}</h${token.length}>`;
  else html+=line.trim()?`<div>${content}</div>`:'<div class="blankLine"></div>';
 }
 return html+(list?`</${list}>`:'');
}
function noteContent(t){
 return `<div class="detailsCopy scroll">${renderNote(t.description)}</div>`;
}
function noteSummary(t){
 if(!hasDetails(t))return '';
 const open=expandedNotes.has(t.id);
 const excerpt=inlineNote(t.description.trim().split('\n',1)[0].replace(noteMarker,''),true);
 const label=open?'收起描述':'展开描述';
 return `<div class="noteLine ${open?'open':''}">
  <span class="excerpt clip" data-act="expandNote" ${tag(t.id)}>${open?'待办详情':esc(excerpt)}</span>
  ${btn('expandNote','chevron-down',label,tag(t.id)+' aria-expanded="'+open+'"',14)}</div>
  ${open?`<div class="taskBody">${noteContent(t)}</div>`:''}`;
}
function toggleNote(id){
 const item=task(id),el=$('[data-t="'+id+'"] .noteLine');
 if(!item||!el)return;
 const focus=el.contains(document.activeElement);
 if(expandedNotes.has(id))expandedNotes.delete(id);else expandedNotes.add(id);
 const before=el.getBoundingClientRect().top,container=el.parentElement;
 $('.taskBody',container)?.remove();el.outerHTML=noteSummary(item);
 const note=$('.noteLine',container),list=$('.taskList');
 if(focus)$('button',note).focus({preventScroll:true});
 if(expandedNotes.has(id)){
  const bounds=list.getBoundingClientRect();
  list.scrollTop+=Math.max(0,Math.min(before-bounds.top-30,container.getBoundingClientRect().bottom-bounds.bottom+8));
 }
}
function adjustQuick(){
 const field=$('#quick textarea');field.style.height='auto';field.style.height=field.scrollHeight+'px';
}
function renderTasks(){
 const old=$('.taskList')?.scrollTop||0;
 const lists=[0,1,2].map(x=>data.tasks.filter(t=>state(t)===x));
 todo.innerHTML=header('todo','list-checks','待办清单',btn('newTask','plus','新建待办','',19))+
 `<div class="tabs">${['待排期','已排期','已完成'].map((n,i)=>`<button class="${tab===i?'on':''}" data-act="tab" ${tag(i)} aria-pressed="${tab===i}">${n} <span class="tinyCount">${lists[i].length}</span></button>`).join('')}</div>
 <div class="taskList scroll">${lists[tab].map(t=>{
  const bs=when(t.id);
  return `<div class="task ${chosen===t.id?'selected':''} ${t.done?'done':''}" data-t="${t.id}" tabindex="0" role="button" aria-label="查看${esc(t.name)}的关联会话">
  ${btn('complete',t.done?'circle-check':'circle',t.done?'恢复待办':'完成待办',tag(t.id),18,'check')}
  <div class="f1"><div class="taskname clip">${esc(t.name)}</div>${noteSummary(t)}
  <div class="subline"><i class="dot" style="--c:${colors[t.color]}"></i><span class="clip">${esc(t.project)}</span>
  ${bs.length?`<span class="links">· ${bs.length} 个时段</span>`:''}<div class="f1"></div>${linkBadge(t.links)}</div></div>
  <button class="detailBtn" data-act="editTask" ${tag(t.id)} aria-label="待办详情 · ${esc(t.name)}">详情</button></div>`;
 }).join('')||`<div class="empty">${ic('list-checks',24)}${['待办都已安排','还没有排期','还没有已完成的待办'][tab]}</div>`}</div>
 <form class="addline" id="quick">${btn('newTask','plus','打开待办详情','',18)}<textarea rows="1" aria-label="添加待办" aria-keyshortcuts="Enter Control+Enter" placeholder="添加待办" autocomplete="off"></textarea><button class="ic" aria-label="提交待办">${ic('corner-down-left',15)}</button></form>${grip('todo')}`;
 $('#quick textarea').value=draft;adjustQuick();
 $('.taskList').scrollTop=old;
}
function days(){
 const d=data.anchor;
 if(data.view===3)return [plus(d,-1),d,plus(d,1)];
 const first=data.view===7?d:d.slice(0,8)+'01',lead=(dateOf(first).getDay()+6)%7;
 const last=new Date(dateOf(first).getFullYear(),dateOf(first).getMonth()+1,0).getDate();
 return Array.from({length:data.view===7?7:Math.ceil((lead+last)/7)*7},(_,i)=>plus(first,i-lead));
}
function entry(b,floating=false,style='',size=''){
 const t=task(b.t),label=b.title||t.name;
 const text=`<span class="eventTitle clip">${esc(label)}</span>`;
 const hint=esc(t.name+(b.title?' · '+b.title:'')+'  '+MD(b.date)+' '+interval(b));
 return `<div tabindex="0" role="button" data-b="${b.id}" aria-label="${hint}" class="${floating?'chip':'event'} ${size} ${blockId===b.id?'selected':chosen===b.t?'related':''} ${t.done||b.done?'finished':''}" style="--c:${colors[t.color]};${style}">${floating?`<span class="dot"></span>${text}`:`${text}<div class="line eventMeta"><span class="clip">${hm(b.start)}<span class="rangeEnd"> – ${hm(b.end)}</span></span></div><div class="extend"></div>`}</div>`
}
function events(list,unit){
 let clusters=[],end=-1,group;
 for(const b of list){
  if(b.start>=end){group={items:[],lanes:[]};clusters.push(group)}
  let lane=group.lanes.findIndex(last=>last<=b.start);if(lane<0)lane=group.lanes.length;
  group.lanes[lane]=b.end;group.items.push({b,lane});end=Math.max(end,b.end)
 }
 return clusters.map(g=>g.items.map(({b,lane})=>{
  const w=100/g.lanes.length,h=Math.max(15,(b.end-b.start)*unit/60-5);
  return entry(b,false,`left:calc(${w*lane}% + 4px);width:calc(${w}% - 8px);height:${h}px;top:${b.start*unit/60+2}px`,h<35?'tiny':h<56?'small short':h<60?'small':'')
 }).join('')).join('');
}
const sorted=d=>data.blocks.filter(b=>b.date===d).sort((a,b)=>Number(b.all)-Number(a.all)||a.start-b.start||b.end-a.end);
function renderCal(){
 const ds=days(),d=dateOf(data.anchor),mm=d.getMonth()+1,month=data.view===30;
 const title=d.getFullYear()+'年 '+mm+'月';
 const mode=['三天','周','月'].map((v,i)=>{const n=[3,7,30][i];return `<button class="${n===data.view?'on':''}" aria-pressed="${n===data.view}" data-act="view" ${tag(n)}>${v}</button>`}).join('');
 cal.classList.toggle('week',data.view===7);
 cal.innerHTML=`<div class="head calHead" data-move="cal"><span class="dateTitle">${title}</span><div class="actions">${btn('prev','chevron-left','上一个日期范围')}<button data-act="today" class="todayBtn">今天</button>${btn('next','chevron-right','下一个日期范围')}</div><div class="f1"></div><div class="seg">${mode}</div></div>`+(month?
 `<div class="months" style="--rows:${ds.length/7}">${Array.from('一二三四五六日').map(x=>`<div class="axisText">周${x}</div>`).join('')}
 ${ds.map(day=>`<div class="mc ${day===today()?'this':''} ${Number(day.slice(5,7))===mm?'':'out'}" data-date="${day}" data-type="month"><button class="num" data-act="day" ${tag(day)} aria-label="在三天视图查看 ${MD(day)}">${+day.slice(8)}</button>${sorted(day).map(b=>entry(b,true)).join('')}</div>`).join('')}</div>`:
 `<div class="calBody" style="--n:${ds.length}"><div class="cRow dates"><div class="axisText">${btn('visible','panel-left','展开或收起待办清单',tag('todo'),15)}</div>${ds.map(day=>`<button class="dayHead ${day===today()?'this':''}" data-act="newAt" ${tag(day)} aria-label="在 ${MD(day)} 添加排期"><span>${weekday(day)}</span><b>${+day.slice(8)}</b></button>`).join('')}</div>
 <div class="cRow all"><div class="axisText">全天</div>${ds.map(day=>`<div class="allSlot ${day===today()?'this':''}" data-date="${day}" data-type="all">${sorted(day).filter(b=>b.all).map(b=>entry(b,true)).join('')}</div>`).join('')}</div>
 <div class="timeline"><div class="grid"></div></div></div>`)+grip('cal');
 if(!month)renderGrid();
 else for(const cell of $$('.mc')){
  const chips=$$('.chip',cell),room=Math.max(0,cell.clientHeight-33);
  if(chips.length*21<=room)continue;
  const limit=Math.max(0,Math.floor((room-18)/21));
  chips.slice(limit).forEach(n=>n.classList.add('folded'));
  cell.insertAdjacentHTML('beforeend','<button class="more" data-act="day" data-val="'+cell.dataset.date+'">+'+(chips.length-limit)+' 项</button>');
 }
}
let unit=48;
function renderGrid(){
 const tl=$('.timeline');if(!tl||!tl.clientHeight)return;
 unit=round(Math.floor((tl.clientHeight-10)/10.5),35,83);
 const grid=$('.grid'),ds=days();
 grid.style.setProperty('--unit',unit+'px');
 grid.innerHTML=`<div class="axis" style="position:relative">${Array.from({length:24},(_,i)=>`<span class="hr" data-hour="${i}" style="top:${unit*i}px">${str2(i)}:00</span>`).join('')}</div>`+ds.map(d=>`<div class="slot ${d===today()?'this':''}" data-date="${d}" data-type="timed">${events(sorted(d).filter(b=>!b.all),unit)}</div>`).join('');
 tick();tl.scrollTop=scrollMin/60*unit+12;
 tl.onscroll=()=>{if(tl.isConnected&&tl.clientHeight)scrollMin=(tl.scrollTop-12)*60/unit}
}
function tick(){
 const line=$('.slot.this'),axis=$('.axis');if(!axis||!line)return;
 const d=new Date(),minute=d.getHours()*60+d.getMinutes(),top=minute*unit/60;
 $$('.current,.nowLabel').forEach(e=>e.remove());
 $$('.hr').forEach(e=>e.style.visibility=Math.abs(Number(e.dataset.hour)*unit-top)<14?'hidden':'');
 line.insertAdjacentHTML('beforeend',`<div class="current" style="top:${top}px"></div>`);
 axis.insertAdjacentHTML('beforeend',`<span class="nowLabel" style="top:${top}px">${hm(minute)}</span>`);
}
function agentIcon(t){const [,i,c]=agents[t.agent];return `<span class="boticon" style="--c:${colors[c]}">${ic(i,18)}</span>`}
function tasksByThread(){
 const map=new Map();
 for(const item of data.tasks)for(const id of item.links){
  if(!map.has(id))map.set(id,[]);
  map.get(id).push(item);
 }
 return map;
}
function row(t,mode='all',owner='',bound=[]){
 const status=t.status;
 const dragAttr=t.linkable||t.review?'data-th="'+esc(t.id)+'"':'';
 const indicator=['<span class="spin">'+ic('loader-circle',13)+'</span>',ic('circle-dot',12),ic('circle-check',13)][status];
 const badges=[t.unread?'待查看':'',status===3?'离线':'',t.outcome,t.activity].filter(Boolean)
  .map(text=>`<span class="sessionFlag ${text==='失败'?'failed':''}">${esc(text)}</span>`).join('');
 const todoNames=bound.map(item=>`<span class="boundTodo" style="--c:${colors[item.color]}">${ic('list-todo',13)}<span>${esc(item.name)}</span></span>`).join('');
 let action='';
 if(mode==='linked')action=`<button class="bindText" data-act="unlink" ${tag(t.id)} data-owner="${owner}" aria-label="解绑会话 ${esc(t.name)}">解绑</button>`;
 else if(t.linkable||bound.length)action=btn('pickTodo','link-2','绑定或解绑待办 · '+t.name,tag(t.id),16,bound.length?'active':'');
 return `<div class="thread" role="button" tabindex="0" ${dragAttr} data-act="open" ${tag(t.id)} data-owner="${owner}">
 ${agentIcon(t)}<div class="f1"><div class="tt clip">${esc(t.name)}</div>
 <div class="td">${indicator?`<span class="reading ${['run','pending',''][status]}" aria-label="${labels[status]}">${indicator}</span>`:''}<span class="clip">${esc(t.project)} · ${esc(t.agentName)}${t.elapsed?' · '+esc(t.elapsed):''}</span></div>
 ${badges?`<div class="sessionFlags">${badges}</div>`:''}${todoNames}</div>${action}</div>`;
}
function groups(){
 const q=query.trim().toLowerCase(),bindings=tasksByThread();
 const list=threads.filter(t=>t.status<3&&((t.name+t.project+t.agentName).toLowerCase().includes(q)||
  bindings.get(t.id)?.some(item=>item.name.toLowerCase().includes(q))));
 const empty=['暂无正在运行的会话','暂无处理中的会话','暂无已完成的会话'];
 return labels.slice(0,3).map((name,i)=>{
  const ts=list.filter(t=>t.status===i);
  if(q&&!ts.length)return '';
  const shut=collapsed.has(i)&&!q;
  const waiting=i===0&&waitingCount&&!q?`<span class="sessionFlag">等待响应 ${waitingCount}</span>`:'';
  const rows=shut?'':ts.map(t=>row(t,'all','',bindings.get(t.id))).join('')||`<div class="noSessions">${empty[i]}</div>`;
  return `<div class="tgroup" data-group="${i}"><div class="section"><button data-act="fold" ${tag(i)} aria-expanded="${!shut}">${ic(shut?'chevron-right':'chevron-down',13)}${name} <span class="tinyCount">${ts.length}</span>${waiting}</button></div>${rows}</div>`;
 }).join('')||'<div class="empty">暂无匹配的会话</div>';
}
function linkedSessions(item){
 return `<div class="tgroup"><div class="section"><span>已绑定会话</span><span class="tinyCount">${item.links.length}</span><div class="f1"></div>
  <button class="bindText" data-act="pick" ${tag(item.id)} aria-label="为待办绑定会话">${ic('plus',14)}绑定</button></div>
  ${item.links.map(id=>row(threadById.get(id),'linked',item.id)).join('')}</div>`;
}
function renderMon(){
 const t=task(chosen),b=block(blockId),pos=$('.monitorList')?.scrollTop||0;
 if(!t){
  mon.innerHTML=header('mon','messages-square','会话关联',btn('search','search','搜索会话','',16,searching?'active':''))+
  `<div class="searchline" ${searching?'':'hidden'}>${ic('search',15)}<input aria-label="搜索会话" id="find" placeholder="会话、待办、项目或模型" value="${esc(query)}">${btn('search','x','关闭搜索','',14)}</div><div class="monitorList scroll">${groups()}</div><button class="connection" data-act="connect"><span class="clip">${esc(syncText)}</span></button>`+grip('mon');
  $('.monitorList').scrollTop=pos;return;
 }
 const slots=when(t.id),sub=t.project+' · '+slots.length+' 个时段';
 mon.innerHTML=header('mon','','会话关联',btn('editTask','pencil','编辑待办',tag(t.id)),btn('back','arrow-left','返回全部会话'))+
 `<div class="contextHead">
 <div class="line"><i class="dot" style="--c:${colors[t.color]}"></i><div class="contextTitle">${esc(t.name)}</div></div>
 <div class="contextDesc clip">${esc(sub)}</div>
 ${b?`<button class="quiet selectedTime" data-act="editBlock" ${tag(b.id)}>${ic('calendar-days',13)}<span class="clip">${MD(b.date)} · ${interval(b)}${b.title?' · '+esc(b.title):''}${b.done?' · 已完成':''}</span></button>`:''}</div>
 <div class="linklist scroll"><div class="contextNote">
 <div class="line"><button data-act="editTask" ${tag(t.id)} class="quiet">${ic('file-text',14)}待办详情${ic('chevron-right',13)}</button>
 <span class="f1"></span><button class="quiet foldCopy" data-act="foldCopy" aria-expanded="false" hidden>展开全文</button></div>
  ${hasDetails(t)?noteContent(t):`<div class="muted mini">可在详情中添加待办描述</div>`}</div>
 ${linkedSessions(t)}
 ${!b&&slots.length?`<div class="taskTimes">${slots.map(slot=>`<button class="quiet" data-act="locate" ${tag(slot.id)}>${ic('calendar-days',13)}<span class="clip">${MD(slot.date)} · ${interval(slot)}${slot.title?' · '+esc(slot.title):''}</span></button>`).join('')}</div>`:''}</div>
 <div class="contextFoot"><button class="cta" data-act="schedule" ${tag(t.id)}>${ic('calendar-plus',15)} ${slots.length?'再安排一个时段':'安排时间'}</button></div>${grip('mon')}`;
 measurePreview();
}
function measurePreview(){
 const note=$('.contextNote'),text=$('.contextNote .detailsCopy');
 if(!note||!text||note.classList.contains('full'))return;
 $('.foldCopy',note).hidden=text.scrollHeight<=text.clientHeight+1;
}
new ResizeObserver(measurePreview).observe(mon);
function draw(){
 if(!task(chosen))chosen=blockId=null;if(!block(blockId))blockId=null;
 resizeDesktop();renderTasks();renderCal();renderMon();renderDock();
}
function context(id,bid=null){
 if(chosen===id&&blockId===bid)id=bid=null;
 const needsLayout=data.widgets.mon.hidden;
 chosen=id;blockId=bid;data.widgets.mon.hidden=false;raise('mon');
 if(needsLayout){resizeDesktop();save()}
 renderMon();renderDock();
 $$('[data-t]').forEach(n=>n.classList.toggle('selected',chosen===n.dataset.t));
 $$('[data-b]').forEach(n=>{
  n.classList.toggle('selected',n.dataset.b===blockId);
  n.classList.toggle('related',n.dataset.b!==blockId&&block(n.dataset.b).t===chosen);
 });
}
function jump(b){
 data.anchor=b.date;data.widgets.cal.hidden=false;
 if(!b.all)scrollMin=round(b.start-135,0,1210);if(data.view===30)data.view=3;
 chosen=b.t;blockId=b.id;tab=state(task(chosen));save();draw();raise('cal');

}
function moveDate(dir){
 if(data.view===30){const d=dateOf(data.anchor);d.setDate(1);d.setMonth(d.getMonth()+dir);data.anchor=dayKey(d)}
 else data.anchor=plus(data.anchor,data.view*dir);
 renderCal();save()
}
let lastFocus=null,noteView=null;
function detachEditor(){
 noteView?.destroy();noteView=null;
}
function openDialog(title,body){
 $('.toast').hidden=true;
 if(shade.hidden)lastFocus=document.activeElement;
 detachEditor();shade.hidden=false;
 dialog.innerHTML=`<div class="line" style="margin-bottom:13px"><h2 class="f1" id="dialogTitle">${esc(title)}</h2>${btn('close','x','关闭')}</div>`+body;
 const source=$('#noteSource',dialog);
 if(source)noteView=mountNoteEditor(source);
 dialog.scrollTop=0;placeDialog();
 const field=$('[data-first]',dialog)||$('button',dialog);
 field?.focus({preventScroll:true});
 if(field?.tagName==='INPUT'&&field.type==='text')field.select();
}
function placeDialog(){
 const view=viewArea(),top=view.top,dock=$('.dock.livePreview');
 let height=view.height;
 if(dock){
  const gap=(height<700?9:14);
  dock.style.setProperty('--live-bottom',(desk.clientHeight-view.bottom+gap)+'px');
  height-=dock.offsetHeight+gap;
 }
 dialog.style.setProperty('--room',height+'px');
 dialog.style.maxHeight=Math.max(180,height-24)+'px';dialog.style.top=(top+Math.max(12,(height-dialog.offsetHeight)/2))+'px';
}
function closeDialog(){
 // Commit a typed percentage before Escape removes the active input.
 if($('#panelSettings'))document.activeElement?.blur();
 detachEditor();
 // The dock is visible but inert during a live preview. Let F2 / Escape
 // return focus before the dialog's mutation observer detaches the preview.
 lastFocus?.closest?.('.dock.livePreview')?.removeAttribute('inert');
 shade.hidden=true;dialog.innerHTML='';lastFocus?.focus?.({preventScroll:true});lastFocus=null;
}
function footer(cmd,del='',text='删除'){
 return `<div class="msg" role="alert"></div><div class="footer">${del?`<button type="button" class="danger" data-act="${del}">${text}</button>`:''}<span class="f1"></span><button class="normal" data-act="close" type="button">取消</button><button class="primary" type="submit">${cmd}</button></div>`;
}
function confirmAction(title,body,ok,fn){
 openDialog(title,`<p>${esc(body)}</p><div class="footer"><button class="normal" data-act="close">取消</button><button class="primary" id="confirmed">${ok}</button></div>`);
 $('#confirmed').onclick=()=>{closeDialog();fn()};
}
function splitDraft(){
 const [first,...rest]=draft.trim().split(/\r?\n/);
 return {name:first.trim(),description:rest.join('\n').trim()};
}
// The editor and all three widgets share the same small Markdown dialect.
const noteSchema=new PM.Schema({
 nodes:{
  doc:{content:'block+'},
  paragraph:{group:'block',content:'text*',parseDOM:[{tag:'div'},{tag:'p'}],toDOM:()=>['div',0]},
  heading:{group:'block',content:'text*',attrs:{level:{default:1}},defining:true,
   parseDOM:[1,2,3].map(level=>({tag:'h'+level,attrs:{level}})),toDOM:n=>['h'+n.attrs.level,0]},
  bullet_list:{...PM.bulletList,group:'block',content:'list_item+'},
  ordered_list:{...PM.orderedList,group:'block',content:'list_item+'},
  list_item:{...PM.listItem,content:'paragraph'},
  text:{group:'inline'}
 },
 marks:{link:{attrs:{href:{}},inclusive:false,
  parseDOM:[{tag:'a[href]',getAttrs:a=>webAddress(a.getAttribute('href'))?{href:a.getAttribute('href')}:false}],
  toDOM:mark=>['a',{href:mark.attrs.href,target:'_blank',rel:'noopener noreferrer'},0]}}
});
function parseDescription(source){
 const node=document.createElement('div');
 node.innerHTML=renderNote(source);
 return PM.DOMParser.fromSchema(noteSchema).parse(node,{preserveWhitespace:true});
}
function serializeDescription(doc){
 const lines=[];
 function inline(block){
  let text='';
  block.forEach(node=>{
   const link=noteSchema.marks.link.isInSet(node.marks);
   text+=link?`[${node.text}](${link.attrs.href})`:node.text;
  });
  return text;
 }
 doc.forEach(node=>{
  if(node.isTextblock)lines.push((node.attrs.level?'#'.repeat(node.attrs.level)+' ':'')+inline(node));
  else node.forEach((item,offset,index)=>{
   const prefix=node.type===noteSchema.nodes.ordered_list?(node.attrs.order+index)+'. ':'- ';
   lines.push(prefix+inline(item.firstChild));
  });
 });
 return lines.join('\n');
}
function descriptionField(value,compact=false){
 return `<div class="field descriptionField"><div class="line"><span id="noteLabel" class="f1">待办描述</span><span class="guide">所有时段共享</span></div>
 <div class="mdEditor ${compact?'compactNote':''}">
  <input type="hidden" name="description" value="${esc(value)}">
  <div id="noteSource" class="noteEdit detailsCopy scroll"></div>
  <div class="mdLink" role="group" aria-label="插入网页链接" hidden>
   <div class="mdLabel">${ic('link-2',15)}网页链接</div>
   <input type="text" class="linkText" aria-label="链接文字" placeholder="链接文字" autocomplete="off">
   <input type="text" class="linkUrl" aria-label="网页地址" placeholder="https://" inputmode="url" autocomplete="off">
   <div class="line"><span role="alert"></span><button type="button" class="quiet" data-md="cancel">取消</button><button type="button" class="quiet" data-md="insert">确定</button></div>
  </div>
 </div></div>`;
}
function wholeNoteSelected(view){
 const selection=window.getSelection();
 if(!selection?.rangeCount||selection.isCollapsed)return false;
 const range=selection.getRangeAt(0);
 return view.dom.contains(range.commonAncestorContainer)&&range.toString()===view.dom.textContent;
}
function insertMarkdown(view,text){
 const {selection,tr}=view.state,{$from,$to}=selection;
 const parsed=parseDescription(text);
 if(wholeNoteSelected(view)){
  tr.replaceWith(0,tr.doc.content.size,parsed.content);
  tr.setSelection(PM.TextSelection.atEnd(tr.doc));
 }else if(parsed.childCount===1&&parsed.firstChild.type===noteSchema.nodes.paragraph){
  tr.replaceWith(selection.from,selection.to,parsed.firstChild.content);
 }else if($from.sameParent($to)&&$from.depth===1&&!$from.parent.content.size){
  tr.replaceWith($from.before(),$from.after(),parsed.content);
 }else{
  tr.replaceSelection(new PM.Slice(parsed.content,0,0));
 }
 view.dispatch(tr.scrollIntoView());
 return true;
}
function mountNoteEditor(element){
 const field=element.closest('form').elements.description;
 const source=field.value,initial=parseDescription(source),{heading,bullet_list,ordered_list,list_item,paragraph}=noteSchema.nodes;
 const rules=PM.inputRules({rules:[
  PM.textblockTypeInputRule(/^(#{1,3})\s$/,heading,m=>({level:m[1].length})),
  PM.wrappingInputRule(/^[-*+]\s$/,bullet_list),
  PM.wrappingInputRule(/^(\d{1,9})[.)]\s$/,ordered_list,m=>({order:+m[1]}),(m,node)=>node.attrs.order+node.childCount===+m[1]),
  new PM.InputRule(new RegExp(noteLink.source+'$','i'),(state,m,from,to)=>{
   if(!webAddress(m[2]))return null;
   const link=noteSchema.marks.link.create({href:m[2]});
   return state.tr.replaceWith(from,to,noteSchema.text(m[1],[link]));
  })
 ]});
 const keys=PM.keymap({
  'Mod-z':PM.undo,'Mod-y':PM.redo,'Shift-Mod-z':PM.redo,
  'Mod-k':()=>{openLinkEditor();return true},
  Backspace:PM.chainCommands(PM.undoInputRule,(s,dispatch)=>{
   const {$cursor}=s.selection;
   if(!$cursor||$cursor.parentOffset)return false;
   if($cursor.parent.type===heading)return PM.setBlockType(paragraph)(s,dispatch);
   if($cursor.depth>1)return PM.liftListItem(list_item)(s,dispatch);
   // The default join would wrap this paragraph back into the preceding list,
   // undoing the previous Backspace. Join the text at the last item's end instead.
   const cut=s.doc.resolve($cursor.before()),list=cut.nodeBefore;
   if(list?.type!==ordered_list&&list?.type!==bullet_list)return false;
   if(dispatch){
    const end=PM.TextSelection.findFrom(cut,-1,true).from;
    const tr=s.tr.delete(end,$cursor.pos);
    // Lifting a middle item splits the list. Reconnect it to continue numbering.
    const after=s.doc.resolve($cursor.after());
    if(after.nodeAfter?.type===list.type)tr.join(tr.mapping.map(after.pos));
    tr.setSelection(PM.TextSelection.create(tr.doc,end));
    dispatch(tr.scrollIntoView());
   }
   return true;
  }),
  Enter:PM.chainCommands(PM.splitListItem(list_item),PM.liftListItem(list_item)),
  'Shift-Enter':PM.chainCommands(PM.liftListItem(list_item),PM.baseKeymap.Enter)
 });
 const state=PM.EditorState.create({doc:initial,plugins:[rules,keys,PM.keymap(PM.baseKeymap),PM.history()]});
 return new PM.EditorView({mount:element},{
  state,
  attributes:({doc})=>({
   role:'textbox','aria-labelledby':'noteLabel','aria-multiline':'true',tabindex:'0',spellcheck:'false',
   'aria-placeholder':'写下任务和步骤，支持 Markdown 标题、链接和列表',
   ...(doc.childCount===1&&doc.firstChild.type===paragraph&&!doc.firstChild.content.size?{'data-empty':'true'}:{})
  }),
  dispatchTransaction(tr){
   const next=this.state.apply(tr);
   this.updateState(next);
   if(tr.docChanged)field.value=next.doc.eq(initial)?source:serializeDescription(next.doc);
  },
  handlePaste(view,e){
   const text=e.clipboardData?.getData('text/plain');
   return text?insertMarkdown(view,text):true;
  },
  handleDOMEvents:{
   // Some input methods insert several lines at once, without a paste event.
   beforeinput(view,e){
    const text=e.data;
    if(!e.cancelable||e.isComposing||view.composing||e.inputType!=='insertText'||!text||text.length<2)return false;
    if(!text.includes('\n')&&!noteMarker.test(text.trimEnd())&&!noteLink.test(text)&&!wholeNoteSelected(view))return false;
    e.preventDefault();
    return insertMarkdown(view,text);
   }
  },
  handleClick(view,pos,e){
   const anchor=e.target.closest('a');
   if(!anchor||!webAddress(anchor.href))return false;
   e.preventDefault();window.open(anchor.href,'_blank','noopener,noreferrer');return true;
  }
 });
}
function openLinkEditor(){
 const panel=$('.mdLink'),{from,to}=noteView.state.selection;
 const selected=noteView.state.doc.textBetween(from,to,'\n');
 if(selected.includes('\n'))return;
 panel.hidden=false;
 const label=$('.linkText',panel),url=$('.linkUrl',panel);
 $('[role=alert]',panel).textContent='';
 label.value=webAddress(selected)?'':selected;
 url.value=webAddress(selected)?selected:'';
 (label.value?url:label).focus();
}
function closeLinkEditor(){
 $('.mdLink').hidden=true;
 noteView.focus();
}
function insertPendingLink(){
 const panel=$('.mdLink');
 if(!panel||panel.closest('[hidden]'))return true;
 const label=$('.linkText',panel),url=$('.linkUrl',panel);
 const raw=url.value.trim(),text=label.value.trim()||raw,badUrl=!webAddress(raw);
 if(badUrl||/[\[\]]/.test(text)){
  $('[role=alert]',panel).textContent=badUrl?'请输入 http:// 或 https:// 网页地址':'链接文字不能包含方括号';
  (badUrl?url:label).focus();return false;
 }
 const href=raw.replace(/\(/g,'%28').replace(/\)/g,'%29');
 const {selection,tr}=noteView.state;
 noteView.dispatch(tr.replaceWith(selection.from,selection.to,noteSchema.text(text,[noteSchema.marks.link.create({href})])).scrollIntoView());
 closeLinkEditor();return true;
}
dialog.addEventListener('click',e=>{
 const action=e.target.closest('[data-md]')?.dataset.md;
 if(action==='cancel')closeLinkEditor();
 if(action==='insert')insertPendingLink();
});
dialog.addEventListener('keydown',e=>{
 if(!data||e.isComposing||e.keyCode===229)return;
 if(e.key==='Escape'&&$('.mdLink:not([hidden])',dialog)){
  e.preventDefault();e.stopPropagation();closeLinkEditor();
 }else if(e.key==='Enter'&&e.target.matches('.mdLink input')){
  e.preventDefault();insertPendingLink();
 }
});
function taskForm(t){
 const fields=t||splitDraft();
 openDialog(t?'待办详情':'新建待办',`<form id="taskForm">
 <div class="taskFields">
  <label class="field">标题<input name="name" type="text" maxlength="120" required ${fields.name?'':'data-first'} placeholder="想完成什么？" value="${esc(fields.name)}"></label>
  <label class="field">所属项目<input name="project" list="projects" maxlength="80" placeholder="个人" value="${esc(t?.project)}"><datalist id="projects">${projects.map(p=>`<option value="${esc(p)}"></option>`).join("")}</datalist></label>
 </div>
 ${descriptionField(fields.description)}
 <div class="choose" role="radiogroup" aria-label="任务颜色"><span>任务颜色</span>${colors.map((c,i)=>`<label><input type="radio" aria-label="${['蓝色','紫色','绿色','橙色','粉色','黄绿色'][i]}" name="color" value="${i}" ${(t?.color??0)===i?'checked':''}><span class="swatch" style="--c:${c}">${ic('check',16)}</span></label>`).join('')}</div>
 ${footer(t?'保存':'创建',t?'deleteTodo':'',ic('trash',15)+'删除')}
 ${t?`<div class="footer deleteCheck" hidden><span role="alert">确认删除待办${when(t.id).length?'及其 '+when(t.id).length+' 个时段':''}？关联会话会保留。</span><button class="normal" type="button" id="keepTask">取消</button><button class="danger" type="button" id="confirmed">确认删除</button></div>`:''}</form>`);
 const form=$('#taskForm');
 if(fields.name)noteView.focus();
 form.onsubmit=e=>{
  e.preventDefault();
  if($('.deleteCheck:not([hidden])')||!insertPendingLink())return;
  const f=new FormData(form),name=f.get('name').trim();
  if(!name||[...name].length>120){$('.msg').textContent='请填写 1 至 120 个字符的待办标题';form.elements.name.focus();return}
  const values={name,description:f.get('description').trim(),project:f.get('project').trim()||'个人',color:+f.get('color')};
  closeDialog();
  change(()=>{
   if(t)Object.assign(t,values);
   else{
    Object.assign(fresh(name),values);
    draft='';tab=0;data.widgets.todo.hidden=false;
   }
  },t?'已保存待办详情':'已添加到待排期清单');
  if(!t)$('.taskList').scrollTop=0;
 };
 if(!t)return;
 const del=$('[data-act=deleteTodo]'),check=$('.deleteCheck');
 function confirmDelete(show){
  del.closest('.footer').hidden=show;check.hidden=!show;
  (show?$('#keepTask'):del).focus();
 }
 del.onclick=()=>confirmDelete(true);
 $('#keepTask').onclick=()=>confirmDelete(false);
 $('#confirmed').onclick=()=>{
  closeDialog();
  change(()=>{data.tasks=data.tasks.filter(v=>v.id!==t.id);data.blocks=data.blocks.filter(v=>v.t!==t.id)},'已删除待办');
 };
}
function blockForm({b,t,date,start=540,all=false}={}){
 const current=b?task(b.t):t;
 date=b?.date||date||data.anchor;start=b?.start??start;all=b?.all??all;
 const end=b?.end??Math.min(1440,start+90);
 const choices=data.tasks.filter(q=>!q.done||q===current);
 openDialog(b?'编辑时间块':'添加排期',`<form id="blockForm">
 <label class="field">所属 TODO ${b?`<input disabled value="${esc(current.name)}">`:`<select name="parent" id="parent"><option value="">＋ 新建待办</option>${choices.map(q=>`<option value="${q.id}" ${q===current?'selected':''}>${esc(q.name)} · ${esc(q.project)}</option>`).join('')}</select>`}</label>
 <div id="newParent" ${current?'hidden':''}><label class="field">待办标题<input name="new" maxlength="120" type="text" ${current?'':'data-first'} placeholder="输入标题"></label>${descriptionField('',true)}</div>
 <div id="parentPreview" class="parentPreview" hidden></div>
 <label class="field"><span class="line"><span class="f1">时段说明</span><span class="guide">仅用于本时段</span></span><input type="text" name="title" maxlength="100" ${current?'data-first':''} value="${esc(b?.title)}" placeholder="可选，留空沿用待办标题"></label>
 <div class="line" style="gap:16px"><label class="field">日期<input name="date" type="date" value="${date}" required min="1900-01-01" max="9999-12-31"></label>
 <label class="line" style="padding-top:33px"><input name="all" id="allDay" type="checkbox" ${all?'checked':''}>全天</label></div>
 <div class="line" id="hours" ${all?'hidden':''}><label class="field">开始<input type="time" name="start" required value="${hm(start)}"></label><label class="field">结束<input type="time" name="end" required value="${hm(end%1440)}"></label></div>
 ${b?'<label class="slotStatus"><input type="checkbox" name="done" '+(b.done?'checked':'')+'>仅标记此时段已完成</label>':''}
 ${footer(b?'保存':'添加排期',b?'deleteBlock':'','移除时段')}</form>`);
 function previewParent(q){
  $('#newParent').hidden=!!q;
  const preview=$('#parentPreview');
  preview.hidden=!q?.description;
  preview.innerHTML=q?.description?`<div class="mini muted">待办描述 · 所有时段共享</div><div class="detailsCopy scroll">${renderNote(q.description)}</div>`:'';
  placeDialog();
 }
 previewParent(current);
 if(!b)$('#parent').onchange=e=>previewParent(task(e.target.value));
 $('#allDay').onchange=e=>{$('#hours').hidden=e.target.checked;$$('#hours input').forEach(i=>i.disabled=e.target.checked);placeDialog()};
 if(b)$('[data-act=deleteBlock]').onclick=()=>{closeDialog();unschedule(b)};
 $('#blockForm').onsubmit=e=>{
  e.preventDefault();if(!insertPendingLink())return;
  const f=new FormData(e.currentTarget),q=b?current:task(f.get('parent')),newName=f.get('new').trim(),full=f.has('all');
  const mins=s=>{const v=s.split(':');return Number(v[0])*60+Number(v[1])};
  const a=full?start:mins(f.get('start')),z=full?end:(mins(f.get('end'))||1440);
  if(!q&&!newName){$('.msg').textContent='请填写新待办标题或选择已有待办';placeDialog();return}
  if(!full&&z-a<15){$('.msg').textContent='请安排同一天内至少 15 分钟的时段，00:00 结束表示午夜。';placeDialog();return}
  closeDialog();
  change(()=>{
   const parent=q||fresh(newName,'个人',0,f.get('description').trim()),slot=b||makeSlot(parent,f.get('date'));
   Object.assign(slot,{title:f.get('title').trim(),date:f.get('date'),start:a,end:z,all:full,done:f.has('done')});
   data.anchor=slot.date;data.widgets.cal.hidden=false;data.widgets.mon.hidden=false;
   blockId=slot.id;chosen=slot.t;tab=state(parent);
   if(!full&&(a<scrollMin||z>scrollMin+590))scrollMin=round(a-90,0,1200);
  },b?'已更新此时段':'已安排新时段');
  raise('cal');
 };
}
function unschedule(b){
 change(()=>{
  data.blocks=data.blocks.filter(q=>q.id!==b.id);
  chosen=b.t;blockId=null;tab=state(task(chosen));
 },when(b.t).length===1&&!task(b.t).done?'已移回待排期，保留原待办':'已移除此时段，保留原待办');
}
function associate(tid,id){
 const target=task(id);
 if(!target||!threadById.get(tid)?.linkable)return;
 if(target.links.includes(tid)){notice('此会话已绑定该待办');return}
 change(()=>target.links.push(tid),'已绑定待办');
}
function unbind(tid,id){
 const target=task(id);
 if(!target?.links.includes(tid))return;
 change(()=>{target.links=target.links.filter(link=>link!==tid)},'已解绑待办');
}
function bindingDialog(title,subject,placeholder,rows,byProject=false){
 openDialog(title,`<div class="linkScope">${esc(subject)}</div>
 <label class="field"><input id="linkSearch" data-first type="text" placeholder="${placeholder}" aria-label="${placeholder}"></label>
 <div class="picker scroll ${byProject?'sessionPicker':''}"></div>
 ${byProject?'<div class="footer"><span class="mini muted f1" id="linkedCount" role="status"></span><button class="normal" data-act="close">完成</button></div>':''}`);
 const search=$('#linkSearch'),list=$('.picker');
 function fill(event){
  const y=event?0:list.scrollTop,focus=document.activeElement;
  const key=focus.closest('.projectGroup')?.dataset.project;
  const index=$$('.projectGroup[open] button',list).indexOf(focus);
  list.innerHTML=rows(search.value.trim().toLowerCase(),list);
  if(key){
   const group=$$('.projectGroup',list).find(g=>g.dataset.project===key);
   const choices=$$('.projectGroup[open] button',list);
   const target=index<0?group?.querySelector('summary'):
    choices.find(b=>b.dataset.val===focus.dataset.val)||choices[Math.min(index,choices.length-1)];
   (target||search).focus({preventScroll:true});
  }
  list.scrollTop=y;
  placeDialog();
 }
 search.oninput=fill;fill();
}
function picker(id){
 const item=task(id);
 if(!item)return;
 const expanded=new Map(),filtered=new Map();
 let previousQuery='';
 bindingDialog('绑定会话',item.name,'搜索项目或会话',(q,list)=>{
  const previous=previousQuery?filtered:expanded;
  for(const group of $$('.projectGroup',list))previous.set(group.dataset.project,group.open);
  if(q!==previousQuery)filtered.clear();
  previousQuery=q;
  $('#linkedCount').textContent='已绑定 '+item.links.length+' 条 · 仅显示未收尾会话';
  const groups=new Map(),nameCounts=new Map(),prefixes=new Set(),ambiguous=new Set(),linked=new Set(item.links);
  for(const t of threads){
   if(!t.linkable||linked.has(t.id))continue;
   const key=JSON.stringify([t.environmentId,t.projectId||t.project]);
   if(!groups.has(key)){
    nameCounts.set(t.project,(nameCounts.get(t.project)||0)+1);
    const short=(t.environmentId||'').slice(0,8)+' / '+(t.projectId||'').slice(0,8);
    const prefix=JSON.stringify([t.project,short]);
    if(prefixes.has(prefix))ambiguous.add(prefix);
    prefixes.add(prefix);
    groups.set(key,{name:t.project,short,prefix,rows:[]});
   }
   groups.get(key).rows.push(t);
  }
  if(!groups.size)return '<div class="empty">暂无可绑定的未收尾会话</div>';
  const sorted=[...groups].sort(([,a],[,b])=>Number(b.name===item.project)-Number(a.name===item.project)||
   a.name.localeCompare(b.name,'zh-CN'));
  return sorted.map(([key,{name,short,prefix,rows}])=>{
   const matches=name.toLowerCase().includes(q)?rows:rows.filter(t=>t.name.toLowerCase().includes(q));
   if(!matches.length)return '';
   const open=q?(filtered.get(key)??true):(expanded.get(key)??(groups.size===1||name===item.project));
   const {environmentId='',projectId=''}=rows[0];
   const identity=ambiguous.has(prefix)?environmentId+' / '+projectId:short;
   const suffix=nameCounts.get(name)>1?' · '+identity:'';
   const choices=matches.map(t=>`<button class="sessionChoice" data-act="addLink" ${tag(t.id)} data-owner="${id}">
    <span class="f1"><span class="choiceTitle">${esc(t.name)}</span>
     <span class="mini muted">${esc(labels[t.status])} · ${esc(t.agentName)}${t.elapsed?' · '+esc(t.elapsed):''}</span></span>
    <span class="bindText">${ic('plus',15)}绑定</span></button>`).join('');
   return `<details class="projectGroup" data-project="${esc(key)}" ${open?'open':''}>
    <summary>${ic('chevron-right',15)}<span class="f1">${esc(name+suffix)}</span><span class="mini">${matches.length}</span></summary>
    ${choices}</details>`;
  }).join('')||'<div class="empty">没有匹配的项目或会话</div>';
 },true);
}
function pickTodo(tid){
 const thread=threadById.get(tid);
 if(!thread)return;
 bindingDialog('关联待办',thread.name,'搜索待办或项目',q=>{
  const linkable=threadById.get(tid)?.linkable;
  const bound=[],available=[];
  for(const item of data.tasks){
   if(!(item.name+item.project).toLowerCase().includes(q))continue;
   const linked=item.links.includes(tid);
   if(!linked&&!linkable)continue;
   (linked?bound:available).push(`<button class="todoChoice" data-act="${linked?'unlink':'addLink'}" ${tag(tid)} data-owner="${item.id}">
    <i class="dot" style="--c:${colors[item.color]}"></i>
    <span class="f1"><span class="choiceTitle">${esc(item.name)}</span>
     <span class="mini muted">${esc(item.project)} · ${['待排期','已排期','已完成'][state(item)]}</span></span>
    <span class="bindText">${linked?'解绑':'绑定'}</span></button>`);
  }
  return bound.concat(available).join('')||`<div class="empty">${data.tasks.length?'没有匹配的待办':'请先在清单中添加待办'}</div>`;
 });
}
function renderDisplays(){
 const list=$('#displayList');
 if(!list)return;
 const focused=list.contains(document.activeElement);
 list.innerHTML=displays.items.map(d=>{
  const current=d.id===displays.current;
  return `<button class="displayChoice" data-act="display" ${tag(d.id)} aria-pressed="${current}">
   <span class="displayTitle"><span class="displayNumber">${d.number}</span>${d.primary?'主显示屏':'扩展屏'}${current?ic('check',14):''}</span>
   <span class="displayDetails">${d.width} × ${d.height} · ${d.scale}%</span></button>`;
 }).join('');
 if(focused)$('[aria-pressed=true]',list)?.focus({preventScroll:true});
 $('#appVersion').textContent=displays.version?'T3Watcher v'+displays.version:'T3Watcher';
 placeDialog();
}
function showSettings(){
 const options=[['pin','在组件中置顶'],['locked','锁定位置和大小'],['hidden','隐藏']];
 const panels=keys.map(k=>{
  const w=data.widgets[k],label=names[k]+'背景不透明度';
  return `<section class="panelPrefs" data-panel="${k}" aria-label="${names[k]}">
   <div class="prefMain"><h3>${ic(panelIcons[k],17)}${names[k]}</h3>
    <label for="alpha-${k}">背景不透明度</label>
    <input type="range" id="alpha-${k}" aria-label="${label}" min="0" max="100" step="1" value="${w.alpha}">
    <label class="percent"><input type="number" aria-label="${label}百分比" min="0" max="100" step="1" value="${w.alpha}">%</label>
   </div>
   <div class="prefToggles">${options.map(([name,text])=>`<label><input type="checkbox" role="switch" name="${name}" ${w[name]?'checked':''}>${text}</label>`).join('')}</div>
  </section>`;
 }).join('');
 openDialog('设置',`<div id="panelSettings">
  <section class="displayPrefs">
   <div class="line"><h3 class="f1">整体移动到</h3><button class="quiet" data-act="identifyDisplays">识别屏幕</button></div>
   <div id="displayList" role="group" aria-label="选择显示屏"></div>
  </section>${panels}
  <div class="sessionPrefs"><label for="sessionSort">会话排序</label>
   <select id="sessionSort"><option value="0">最近更新</option><option value="1">项目名称</option></select>
   <button class="quiet" data-act="refresh">刷新会话</button><button class="quiet" data-act="connect">连接设置</button>
  </div></div>
  <div class="footer"><span id="appVersion" class="f1 muted mini"></span><button class="primary" data-act="close">完成</button></div>`);
 renderDisplays();
 const sort=$('#sessionSort');
 sort.value=String(sortMode);
 sort.onchange=()=>{if(+sort.value!==sortMode)post('sort')};
 for(const panel of $$('.panelPrefs')){
  const k=panel.dataset.panel,w=data.widgets[k];
  const slider=$('[type=range]',panel),number=$('[type=number]',panel);
  function updateAlpha(input,commit){
   const n=Number.isFinite(input.valueAsNumber)?round(Math.round(input.valueAsNumber),0,100):w.alpha;
   slider.value=n;
   if(input===slider||commit)number.value=n;
   alpha(k,n);
   if(commit&&n!==w.alpha){w.alpha=n;save()}
  }
  for(const field of [slider,number]){
   field.oninput=()=>updateAlpha(field,false);
   field.onchange=()=>updateAlpha(field,true);
  }
  number.onkeydown=e=>{if(e.key==='Enter')number.blur()};
  for(const field of $$('[type=checkbox]',panel)){
   field.onchange=()=>{
    w[field.name]=field.checked;
    if((field.name==='pin'&&w.pin)||(field.name==='hidden'&&!w.hidden))raise(k);
    draw();save();
   };
  }
 }
}
function toggle(k){
 const w=data.widgets[k];w.hidden=!w.hidden;
 if(!w.hidden)raise(k);save();draw();
}
function clickAction(el){
 const {act:a,val:v,owner}=el.dataset;
 switch(a){
  case 'tab':tab=+v;renderTasks();$('.taskList').scrollTop=0;break;
  case 'complete':{
   const t=task(v);closeDialog();change(()=>{t.done=!t.done;if(chosen===v)chosen=blockId=null},t.done?'已恢复待办':'待办已完成，会话状态保持不变');if(t.done)companion.celebrate();break
  }
  case 'expandNote':toggleNote(v);break;
  case 'foldCopy':{
   const open=el.closest('.contextNote').classList.toggle('full');
   el.textContent=open?'收起':'展开全文';el.setAttribute('aria-expanded',String(open));
   if(!open)measurePreview();
   break;
  }
  case 'newTask':taskForm();break;
  case 'editTask':taskForm(task(v));break;
  case 'editBlock':blockForm({b:block(v)});break;
  case 'prev':moveDate(-1);break;
  case 'next':moveDate(1);break;
  case 'today':data.anchor=today();scrollMin=465;renderCal();save();break;
  case 'view':data.view=+v;renderCal();save();break;
  case 'newAt':blockForm({date:v});break;
  case 'day':data.anchor=v;data.view=3;renderCal();save();break;
  case 'visible':toggle(v);break;
  case 'settings':showSettings();break;
  case 'identifyDisplays':post('identifyDisplays');break;
  case 'display':
   if(v!==displays.current){save();post('display',{id:v})}
   break;
  case 'layout':toggleLayout();break;
  case 'undo':if(undoState){({data,tab,chosen,blockId}=undoState);undoState=null;closeDialog();save();draw();notice('已撤销')}break;
  case 'search':searching=!searching;query='';renderMon();if(searching)$('#find').focus();break;
  case 'fold':if(query){query='';$('#find').value=''}if(collapsed.has(+v))collapsed.delete(+v);else collapsed.add(+v);renderMon();break;
  case 'open':case 'refresh':case 'connect':sessionAction(a,v);break;
  case 'back':context(null);break;
  case 'locate':jump(block(v));break;
  case 'schedule':blockForm({t:task(v),date:block(blockId)?.date||data.anchor,start:block(blockId)&&block(blockId).end<=1350?block(blockId).end:540});break;
  case 'close':closeDialog();break;
  case 'pick':picker(v);break;
  case 'pickTodo':pickTodo(v);break;
  case 'unlink':if(!shade.hidden)closeDialog();unbind(v,owner);break;
  case 'addLink':
   // The candidate can settle between pointerdown and click.
   flushCatalog();
   if(!threadById.get(v)?.linkable)break;
   if(el.matches('.sessionChoice')){
    associate(v,owner);lastFocus=$('#mon [data-act=pick]');$('#linkSearch').oninput();
    // Only a deliberate bind should scroll to the next choice. A background
    // refresh can restore focus to a row the user has already scrolled past.
    if(document.activeElement.matches('.sessionChoice'))document.activeElement.scrollIntoView({block:'nearest'});
   }else{closeDialog();associate(v,owner)}
   break;
 }
}
function quickAdd(){
 const {name,description}=splitDraft();if(!name){$('#quick textarea').focus();return}
 if([...name].length>120){notice('标题限 120 个字符，按 Ctrl + Enter 换行写描述');return}
 draft='';change(()=>{fresh(name,'个人',data.tasks.length%colors.length,description);tab=0},'已添加到待排期清单');
 $('.taskList').scrollTop=0;$('#quick textarea').focus({preventScroll:true})
}
desk.addEventListener('input',e=>{
 if(e.target.matches('#quick textarea')){draft=e.target.value;adjustQuick()}
 if(e.target.id==='find'){query=e.target.value;$('.monitorList').innerHTML=groups()}
});
desk.addEventListener('submit',e=>{if(e.target.id==='quick'){e.preventDefault();quickAdd()}});
let swallowUntil=0;
desk.addEventListener('click',e=>{
 if(performance.now()<swallowUntil&&e.detail){e.preventDefault();return}
 if(e.target===shade){closeDialog();return}
 const el=e.target.closest('[data-act]');
 if(el){clickAction(el);return}
 const t=e.target.closest('[data-t]'),b=e.target.closest('[data-b]'),dt=e.target.closest('[data-date]');
 if(e.target.closest('.taskBody'))return;
 if(t){context(t.dataset.t);return}
 if(b){const obj=block(b.dataset.b);context(obj.t,obj.id);return}
 if(dt){const {date,start,all}=slotInfo(dt,e.clientY);blockForm({date,start,all});return}
 if(e.target.closest('.taskList'))$('#quick textarea').focus();
});
desk.addEventListener('dblclick',e=>{
 if(e.target.closest('button,input,textarea,[data-act],.taskBody'))return;
 const b=e.target.closest('[data-b]'),t=e.target.closest('[data-t]');
 if(b)blockForm({b:block(b.dataset.b)});else if(t)taskForm(task(t.dataset.t));
});
desk.addEventListener('contextmenu',e=>{
 if(e.target.closest('.thread')){e.preventDefault();return}
 if(e.target.closest('.taskBody'))return;
 const b=e.target.closest('[data-b]'),t=e.target.closest('[data-t]'),dt=e.target.closest('[data-date]');
 if(!b&&!t&&!dt)return;e.preventDefault();
 if(b)blockForm({b:block(b.dataset.b)});else if(t)taskForm(task(t.dataset.t));else blockForm(slotInfo(dt,e.clientY))
});
document.addEventListener('keydown',e=>{
 if(e.isComposing||e.keyCode===229)return;
 if(e.key==='Enter'&&e.target.matches('#quick textarea')){
  if(e.shiftKey)return;
  e.preventDefault();
  if(e.ctrlKey||e.metaKey){
   const field=e.target;field.setRangeText('\n',field.selectionStart,field.selectionEnd,'end');
   draft=field.value;adjustQuick();field.scrollTop=field.scrollHeight;
  }else quickAdd();
  return;
 }
 if(e.key==='Escape'){
  if($('.deleteCheck:not([hidden])')){$('#keepTask').click();return}
  if(drag)cancelDrag();else if(!shade.hidden)closeDialog();else if(chosen)context(null);else if(searching){searching=false;query='';renderMon()}else post('hide')
  return;
 }
 if(!shade.hidden&&e.key==='Tab'){
  const items=$$('summary,button:not(:disabled),input:not(:disabled),select:not(:disabled),textarea:not(:disabled),a[href],[tabindex="0"]',dialog).filter(x=>x.getClientRects().length);
  if(e.shiftKey&&document.activeElement===items[0]){items.at(-1).focus();e.preventDefault()}
  else if(!e.shiftKey&&document.activeElement===items.at(-1)){items[0].focus();e.preventDefault()}
 }
 if((e.key==='Enter'||e.key===' ')&&e.target.matches('[role="button"]')){e.preventDefault();e.target.click()}
 if(e.key==='F2'&&e.target.dataset?.t)taskForm(task(e.target.dataset.t));
});
function slotInfo(cell,y,offset=0,duration=90){
 const {type,date}=cell.dataset;
 const start=type==='timed'?round(Math.floor(((y-cell.getBoundingClientRect().top)*60/unit-offset+0.1)/15)*15,0,1440-duration):540;
 return {date,start,all:type!=='timed',type}
}
let drag=null;
const ghost=$('.ghost');
function clearTarget(){$$('.drop').forEach(e=>e.classList.remove('drop'));$$('.target').forEach(e=>e.remove())}
function reviewDestination(thread){
 if(!thread?.review)return null;
 return thread.status===1?2:thread.status===2?1:null;
}
function showReviewTarget(id){
 const dest=reviewDestination(threadById.get(id));
 if(dest===null)return;
 const group=$('[data-group="'+dest+'"]',mon);
 if(group){
  group.classList.add('canReview');
  const header=$('.section',group).getBoundingClientRect(),list=$('.monitorList').getBoundingClientRect();
  if(header.top>=list.top&&header.bottom<=list.bottom)return;
 }
 // Off-screen, filtered, and linked-only groups still need a reachable target.
 const edge=dest===1?'above':'below';
 mon.insertAdjacentHTML('beforeend',`<div class="reviewTarget ${edge}" data-group="${dest}">${dest===1?'↑':'↓'}　移至${labels[dest]}</div>`);
}
function endDrag(){
 if(drag?.kind==='move')$('#'+drag.id).style.transform='';
 drag=null;ghost.hidden=true;desk.classList.remove('dragging');clearTarget();
 $('.canReview',mon)?.classList.remove('canReview');
 $('.reviewTarget',mon)?.remove();
}
function cancelDrag(){
 if(!drag)return;
 if(desk.hasPointerCapture(drag.pid))desk.releasePointerCapture(drag.pid);
 if(drag?.active&&drag.kind==='resize'){
  Object.assign(data.widgets[drag.id],{box:drag.old,viewport:drag.viewport});
  position(drag.id);if(drag.id==='cal')renderCal()
 }
 if(drag?.active)swallowUntil=performance.now()+200;
 endDrag();
 flushCatalog();
}
function movedBox(d,e){
 const [x,y,w,h]=d.box,[width,height]=d.area;
 return [round(x+e.clientX-d.x,3,width-w-3),round(y+e.clientY-d.y,3,height-h-3),w,h];
}
function dropInfo(x,y,d){
 const el=document.elementFromPoint(x,y);
 if(!el||el.closest('.dock,.dialogShade'))return null;
 const b=el.closest('[data-b]'),t=el.closest('[data-t]'),dt=el.closest('[data-date]');
 if(d.kind==='extend'){
  const cell=d.node.closest('.slot'),bb=block(d.id);
  const end=round(Math.round((y-cell.getBoundingClientRect().top)*60/unit/15)*15,bb.start+15,1440);
  return {cell,date:bb.date,start:bb.start,end,type:'timed',all:false};
 }
 if(d.kind==='th'){
  const thread=threadById.get(d.id),group=el.closest('#mon [data-group]');
  if(group&&reviewDestination(thread)===+group.dataset.group)return {review:thread.review,cell:group};
  return thread?.linkable&&t?{link:t.dataset.t,cell:t}:null;
 }
 if(d.kind==='b'&&el.closest('#todo'))return {remove:true,cell:todo};
 if(!dt)return null;
 const obj=d.kind==='b'?block(d.id):null,duration=obj?obj.end-obj.start:90;
 const info=slotInfo(dt,y,d.offset,duration);
 if(info.type==='month'&&obj){info.start=obj.start;info.all=obj.all}
 return {...info,end:info.start+duration,cell:dt};
}
function previewDrop(x,y,d){
 clearTarget();
 const info=dropInfo(x,y,d),p=desk.getBoundingClientRect();
 const item=d.kind==='b'||d.kind==='extend'?block(d.id):null;
 let name=item?item.title||task(item.t).name:d.kind==='th'?threadById.get(d.id).name:task(d.id).name;
 if(info){
  if(info.review)name='移至'+labels[info.cell.dataset.group];
  else if(info.link)name='绑定到「'+task(info.link).name+'」';
  else if(info.remove)name='移除此时段，保留待办';
  else name=MD(info.date)+' · '+interval(info);
  if(info.type==='timed'){
   info.cell.insertAdjacentHTML('beforeend',`<div class="target" style="top:${info.start*unit/60}px;height:${Math.max((info.end-info.start)*unit/60,14)}px">${hm(info.start)}</div>`);
  }else info.cell.classList.add('drop');
 }
 ghost.hidden=false;ghost.textContent=name;
 ghost.style.left=round(x-p.left+12,3,p.width-ghost.offsetWidth-4)+'px';
 ghost.style.top=round(y-p.top+15,3,p.height-ghost.offsetHeight-4)+'px';
}
desk.addEventListener('pointerdown',e=>{
 swallowUntil=0;
 if(e.button!==0||drag||!shade.hidden)return;
 const el=e.target.closest('.widget'),k=el?.dataset.id;
 if(k)raise(k);
 if(!el||e.target.closest('button,input,select,textarea,form,.taskBody'))return;
 const n=e.target.closest('[data-resize],[data-move],[data-b],[data-t],[data-th]');
 if(!n)return;
 const kind=n.dataset.resize?'resize':n.dataset.move?'move':n.dataset.t?'t':n.dataset.th?'th':e.target.closest('.extend')?'extend':'b';
 const id=n.dataset.t||n.dataset.b||n.dataset.th||k;
 if(['resize','move'].includes(kind)&&data.widgets[k].locked)return;
 if(kind==='t'&&task(id).done)return;
 const rect=n.getBoundingClientRect();
 drag={id,kind,node:n,old:data.widgets[k].box,viewport:data.widgets[k].viewport,box:boxFor(k),area:[desk.clientWidth,desk.clientHeight],x:e.clientX,y:e.clientY,pid:e.pointerId,
  offset:kind==='b'&&n.closest('.slot')?Math.round((e.clientY-rect.top)*60/unit/15)*15:0,active:false};
});
document.addEventListener('pointermove',e=>{
 const d=drag;if(!d||d.pid!==e.pointerId)return;
 if(!(e.buttons&1)){cancelDrag();return}
 const x=e.clientX,y=e.clientY,dx=x-d.x,dy=y-d.y;
 if(!d.active){
  if(Math.hypot(dx,dy)<5)return;
  d.active=true;desk.classList.add('dragging');desk.setPointerCapture?.(d.pid);
  if(d.kind==='th')showReviewTarget(d.id);
 }
 e.preventDefault();
 if(d.kind==='move'){
  // Keep the original layout (including scroll positions) until release.
  const [x,y]=movedBox(d,e);
  $('#'+d.id).style.transform=`translate3d(${x-d.box[0]}px,${y-d.box[1]}px,0)`;
 }else if(d.kind==='resize'){
  const [a,b,w,h]=d.box,[minW,minH]=panelMinimum(d.id);
  data.widgets[d.id].viewport=[desk.clientWidth,desk.clientHeight];
  data.widgets[d.id].box=[a,b,round(w+dx,minW,desk.clientWidth-a-3),round(h+dy,minH,desk.clientHeight-b-3)];
  position(d.id);
 }else{
  const tl=$('.timeline'),r=tl?.getBoundingClientRect();
  if(r&&x>r.left&&x<r.right&&y>r.top&&y<r.bottom){if(y<r.top+18)tl.scrollTop-=9;if(y>r.bottom-18)tl.scrollTop+=9}
  previewDrop(x,y,d);
 }
},{passive:false});
document.addEventListener('pointerup',e=>{
 const d=drag;if(!d||d.pid!==e.pointerId)return;
 const info=d.active&&d.kind!=='move'&&d.kind!=='resize'?dropInfo(e.clientX,e.clientY,d):null;
 endDrag();
 if(!d.active)return;
 swallowUntil=performance.now()+230;
 if(d.kind==='move'){
  Object.assign(data.widgets[d.id],{box:movedBox(d,e),viewport:d.area});
  position(d.id);save();renderDock();return;
 }
 if(d.kind==='resize'){
  data.widgets[d.id].box=boxFor(d.id);save();renderDock();if(d.id==='cal')renderCal();return;
 }
 if(!info)return;
 if(d.kind==='th'){
  flushCatalog();
  if(info.review&&threadById.get(d.id)?.review===info.review)post('review',{id:d.id,action:info.review});
  else if(info.link)associate(d.id,info.link);
  return;
 }
 if(info.remove){unschedule(block(d.id));return}
 const {date,start,end,all}=info;
 if(d.kind==='t'){
  change(()=>{makeSlot(task(d.id),date,start,all);if(chosen===d.id)tab=1},'已排期 · 可从「已排期」再次拖入');return
 }
 const b=block(d.id);
 if(e.altKey&&d.kind==='b'){
  change(()=>makeSlot(task(b.t),date,start,all,{end,title:b.title}),'已新增时段');return
 }
 change(()=>Object.assign(b,{date,start,end,all}),d.kind==='extend'?'时长已调整':'排期已调整')
});
document.addEventListener('pointercancel',cancelDrag);
desk.addEventListener('lostpointercapture',e=>{if(e.target===desk&&e.pointerId===drag?.pid)cancelDrag()});
window.addEventListener('blur',cancelDrag);
let sizeTimer;
window.addEventListener('resize',()=>{
 if(drag?.kind==='move')cancelDrag();
 if(!data)return;clearTimeout(sizeTimer);sizeTimer=setTimeout(()=>{resizeDesktop();renderCal();if(!shade.hidden)placeDialog();syncRegions()},80)
});
window.addEventListener('scroll',()=>{if(!shade.hidden)placeDialog()},{passive:true});
