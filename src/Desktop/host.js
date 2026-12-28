'use strict';

// Only the native host knows T3 routes, connection credentials and the SQLite path.
const channel=window.chrome.webview;
const post=(type,body={})=>channel.postMessage({type,...body});
let threads=[],threadById=new Map(),projects=[],syncText='',waitingCount=0,sortMode=0;
let displays={items:[],current:null,version:''};
const statusOf=id=>threadById.get(id)?.status??3;
function save(){
 const {tasks,blocks,view,widgets}=data;
 post('save',{state:{tasks,blocks,view,widgets}});
}

function sessionAction(type,id){
 if(!shade.hidden)closeDialog();
 post(type,{id});
}

function setCatalog(message){
 ({projects,sortMode,waitingCount=0}=message);
 threads=message.sessions;
 threadById=new Map(threads.map(t=>[t.id,t]));
 if(!data)return;
 // Update just the live rows and signals. Polling must never reset an editor,
 // an in-progress search, the user's scroll position or their selection.
 const list=$('.monitorList');
 if(list){
  const y=list.scrollTop;
  list.innerHTML=groups();
  list.scrollTop=y;
 }else{
  for(const node of $$('.linklist .thread')){
   const t=threadById.get(node.dataset.val);
   if(t)node.outerHTML=row(t,'linked',node.dataset.owner);
  }
 }
 const sort=$('#sessionSort');
 if(sort)sort.value=String(sortMode);
 for(const badge of $$('[data-links]'))badge.outerHTML=linkBadge(badge.dataset.links.split(' '));
 if($('#linkSearch'))$('#linkSearch').oninput();
}

// The native window is clipped to the visible cards. Keep the region in sync
// with resize, zoom and transient UI without observing the avatar's frames.
let scheduled=false,previousRegion='';
function movingRegions(d,{x,y,width,height},radius){
 // SetWindowRgn and WebView composition run independently. Leave room for
 // nearby frames and only recut the HWND when the panel nears that margin.
 const px=Math.min(96,(innerWidth-width)/4),py=Math.min(96,(innerHeight-height)/4);
 const anchor=d.clipAnchor;
 if(!anchor||Math.abs(x-anchor.x)>px/2||Math.abs(y-anchor.y)>py/2){
  d.clipAnchor={x,y};
  const left=Math.max(3,x-px),top=Math.max(3,y-py);
  d.clips=[[left,top,Math.min(innerWidth-3,x+width+px)-left,Math.min(innerHeight-3,y+height+py)-top,radius]];
  // A fast jump can skip the whole margin. Keep the preceding frame too.
  const [oldX,oldY]=d.lastPosition||d.box;
  if(Math.abs(x-oldX)>px||Math.abs(y-oldY)>py)d.clips.push([oldX,oldY,width,height,radius]);
 }
 d.lastPosition=[x,y];
 return d.clips;
}
function syncRegions(){
 if(scheduled)return;
 scheduled=true;
 requestAnimationFrame(()=>{
  scheduled=false;
  if(!innerWidth||!innerHeight)return;
  // Neither the modal backdrop nor a drag may turn the whole work area
  // into an input target. A hidden ancestor also removes its children's boxes.
  const rects=[];
  for(const node of $$('.widget,.dock,.dock .xhSprite,#dialog,.toast,.saveError,.ghost')){
   const rect=node.getBoundingClientRect(),{x,y,width,height}=rect;
   if(width>0&&height>0){
    const radius=node.matches('.widget,.dock')?parseFloat(getComputedStyle(node).borderTopLeftRadius):0;
    if(drag?.active&&drag.kind==='move'&&node.id===drag.id)rects.push(...movingRegions(drag,rect,radius));
    else rects.push([x,y,width,height,radius]);
   }
  }
  const region={width:innerWidth,height:innerHeight,rects},key=JSON.stringify(region);
  if(key!==previousRegion){post('regions',region);previousRegion=key}
 });
}
function watchRegions(){
 const resize=new ResizeObserver(syncRegions),attrs=new MutationObserver(syncRegions);
 for(const el of [desk,...desk.children,dialog]){
  resize.observe(el);
  attrs.observe(el,{attributes:true,attributeFilter:['hidden','style','class']});
 }
 syncRegions();
}
document.addEventListener('visibilitychange',()=>{
 if(document.hidden){pressedSession=null;cancelDrag();flushCatalog();return}
 previousRegion='';syncRegions();
});

const errorBar=document.createElement('div');
errorBar.className='saveError';errorBar.hidden=true;errorBar.setAttribute('role','alert');
desk.append(errorBar);
function reportFailure(message){
 errorBar.replaceChildren(document.createTextNode(message));
 function action(title,fn){
  const button=document.createElement('button');
  button.textContent=title;button.onclick=fn;errorBar.append(button);
 }
 if(data)action('重试保存',save);
 action(data?'重新读取':'重试读取',()=>{
  if(data)confirmAction('重新读取待办？','将放弃本次未保存的改动，读取磁盘上的最新数据。','重新读取',()=>post('reload'));
  else post('reload');
 });
 errorBar.hidden=false;
}

let day=today(),pendingCatalog,pressedSession=null;
window.addEventListener('pointerdown',e=>{
 if(e.button===0&&e.target.closest('.thread,.picker'))pressedSession=e.pointerId;
});
channel.addEventListener('message',({data:message})=>{
 switch(message.type){
  case 'state':
   if(data)closeDialog();
   data={...message.state,anchor:today()};
   chosen=blockId=undoState=null;errorBar.hidden=true;
   // Older layouts used absolute CSS pixels on the primary display.
   for(const widget of Object.values(data.widgets)){
    if(widget.box&&!widget.viewport)widget.viewport=[innerWidth,innerHeight];
   }
   draw();break;
  case 'displays':
   displays=message;
   renderDisplays();
   previousRegion='';syncRegions();
   break;
  case 'catalog':
   if(drag||pressedSession!==null||pendingCatalog)pendingCatalog=message;
   else setCatalog(message);
   break;
  case 'status':{
   syncText=message.text;
   const label=$('.connection span');
   if(label)label.textContent=syncText;
   break;
  }
  case 'saved':errorBar.hidden=true;break;
  case 'failure':reportFailure(message.text);break;
  case 'notice':notice(message.text);break;
  case 'cancelDrag':pressedSession=null;cancelDrag();flushCatalog();break;
  case 'input':companion?.activity(message.x,message.y);break;
 }
});
function flushCatalog(){
 if(!drag&&pendingCatalog){setCatalog(pendingCatalog);pendingCatalog=null}
}
// Replacing a pressed row on pointerup detaches the target before Chromium
// dispatches click. A real drop still flushes synchronously in the drag handler.
function releaseSession(e){
 if(e.type==='blur'||pressedSession===e.pointerId)pressedSession=null;
 if(pendingCatalog)setTimeout(()=>{if(pressedSession===null)flushCatalog()},0);
}
window.addEventListener('pointerup',releaseSession);
window.addEventListener('pointercancel',releaseSession);
window.addEventListener('blur',releaseSession);
setInterval(()=>{
 if(!data)return;
 const now=today();
 if(day!==now){
  if(data.anchor===day)data.anchor=now;
  day=now;renderCal();renderTasks();
 }else tick();
},30000);
watchRegions();
post('ready');
