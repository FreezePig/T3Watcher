'use strict';
// Keep the user's optional artwork separate from TODOs, their undo history and the app icon.
const poseOptions=[
 ['idle','常态','日常显示，建议用透明底'],
 ['look','看向鼠标','朝右看的画面，向左时镜像'],
 ['run','自主跑动','向右跑的动图，偶尔来回跑动'],
 ['reply','互动','点按或完成待办时播放']
];
const validPose=url=>typeof url==='string'&&/^data:image\/(png|gif|webp);base64,/i.test(url);
async function artworkStorage(){
 const db=await new Promise((resolve,reject)=>{
  const req=indexedDB.open('T3Watcher.dock',1);
  req.onupgradeneeded=()=>req.result.createObjectStore('graphics');
  req.onerror=()=>reject(req.error);req.onsuccess=()=>resolve(req.result);
 });
 const access=(mode,action)=>new Promise((resolve,reject)=>{
  const tx=db.transaction('graphics',mode),req=action(tx.objectStore('graphics'));
  tx.oncomplete=()=>resolve(req.result);tx.onabort=()=>reject(tx.error);
 });
 return {read:()=>access('readonly',s=>s.get('art')),write:art=>access('readwrite',s=>s.put(art,'art'))};
}
async function readPose(file){
 const url=await new Promise((resolve,reject)=>{
  const reader=new FileReader();reader.onerror=()=>reject(reader.error);
  reader.onload=()=>resolve(reader.result);reader.readAsDataURL(file);
 });
 if(!validPose(url))throw new Error('format');
 const img=new Image();img.src=url;await img.decode();
 return url;
}
const xhSequences={
 look:['look_up_left','look_up','look_up_right','look_right','look_left'],
 heixiu:['heixiu_peek','heixiu_watch','heixiu_idle','heixiu_tilt','heixiu_jump','heixiu_pair','heixiu_on_head']
};
const xhNames={...Object.fromEntries(xhMoves),look_up_left:'看向左上',look_up:'看向上方',look_up_right:'看向右上',look_left:'看向左侧',look_right:'看向右侧',
 heixiu_peek:'嘿咻探头',heixiu_watch:'好奇对视',heixiu_idle:'嘿咻相伴',heixiu_tilt:'嘿咻歪头',heixiu_jump:'嘿咻蹦起',heixiu_pair:'两只嘿咻',heixiu_on_head:'趴在头顶'};
const reducedMotion=matchMedia('(prefers-reduced-motion: reduce)');

// The supplied SVGs remain the key poses. Cache their vector paths for
// Canvas and sample the outlines for in-between frames.
const xhRigs=new WeakMap(),xhPoses=new Map(),xhContours=new Map();
const xhRange=(min,max)=>min+Math.random()*(max-min);
const xhDurations={head_tilt:1980,look_back:2240,yawn:1900,stretch:1700,meow:820,pat:1060,scratch:1800,groom:1950,happy:1040,sleep:3600,lie_down:2350};
const xhBeats=[850,1000,800,930,1070,1100,1550];
const tau=Math.PI*2;
const ease=t=>(t=round(t,0,1),t*t*(3-2*t));
const mix=(a,b,t)=>a+(b-a)*t;
const xhPart=(svg,name)=>svg.querySelector('[data-part="'+name+'"]');
const xhMatrix=node=>DOMMatrix.fromMatrix(node.transform.baseVal.consolidate()?.matrix);
// The pack uses absolute M/L/Q/C/Z commands. Flatten each distinct curve
// once, then sample at equal arc distances without repeated SVG layout reads.
const xhSamples=56;
function xhContour(d,closed){
 if(xhContours.has(d))return xhContours.get(d);
 const line=[],lengths=[];
 let x=0,y=0,total=0;
 function add(px,py){
  if(line.length)total+=Math.hypot(px-x,py-y);
  lengths.push(total);line.push([px,py]);x=px;y=py;
 }
 for(const segment of d.match(/[MLQCZ][^MLQCZ]*/g)){
  const op=segment[0],v=segment.slice(1).trim().split(/\s+/).map(Number);
  if(op==='Z'){add(...line[0]);continue}
  if(op==='M'||op==='L'){add(...v);continue}
  const ox=x,oy=y;
  for(let j=1;j<=18;j++){
   const t=j/18,s=1-t;
   const point=(a,i)=>op==='Q'?s*s*a+2*s*t*v[i]+t*t*v[i+2]:
    s*s*s*a+3*s*s*t*v[i]+3*s*t*t*v[i+2]+t*t*t*v[i+4];
   add(point(ox,0),point(oy,1));
  }
 }
 let i=1;
 const contour=Array.from({length:xhSamples},(_,n)=>{
  const pos=total*n/(closed?xhSamples:xhSamples-1);
  while(i<lengths.length-1&&lengths[i]<pos)i++;
  const t=(pos-lengths[i-1])/(lengths[i]-lengths[i-1]||1);
  return [mix(line[i-1][0],line[i][0],t),mix(line[i-1][1],line[i][1],t)];
 });
 xhContours.set(d,contour);return contour;
}
function xhShape(el,root,mirror,axis){
 let m=new DOMMatrix();
 for(let p=el.parentNode;p!==root;p=p.parentNode)m=xhMatrix(p).multiply(m);
 if(mirror)m=new DOMMatrix([-1,0,0,1,axis,0]).multiply(m);
 const ellipse=el.localName==='ellipse',attr=k=>el.getAttribute(k);
 const cx=+attr('cx'),cy=+attr('cy'),rx=+attr('rx'),ry=+attr('ry');
 const d=ellipse?`M${cx-rx} ${cy}a${rx} ${ry} 0 1 0 ${rx*2} 0a${rx} ${ry} 0 1 0 ${-rx*2} 0Z`:attr('d');
 const closed=/z$/i.test(d),contour=ellipse?null:xhContour(d,closed);
 const points=[];
 for(let i=0;i<xhSamples;i++){
  const a=i*tau/xhSamples;
  const [x,y]=ellipse?[cx+rx*Math.cos(a),cy+ry*Math.sin(a)]:contour[i];
  points.push(m.a*x+m.c*y+m.e,m.b*x+m.d*y+m.f);
 }
 const path=new Path2D();
 path.addPath(new Path2D(d),m);
 return {d,points,closed,path,matrix:m.toString(),
  fill:attr('fill'),stroke:attr('stroke')||'none',width:+attr('stroke-width'),alpha:1};
}
function xhPose(key,mirror=false){
 const id=key+(mirror?'-left':'');
 if(xhPoses.has(id))return xhPoses.get(id);
 const div=document.createElement('div');div.innerHTML=xhArt[key];
 const svg=div.firstChild,head=xhPart(svg,'head'),parts={},joints={};
 const shapes=name=>Array.from(xhPart(svg,name)?.querySelectorAll('path,ellipse')||[]);
 function joint(name,node,axis=512){
  const m=xhMatrix(node);
  joints[name]=[mirror?axis-m.e:m.e,m.f,(mirror?-1:1)*Math.atan2(m.b,m.a)*360/tau,Math.hypot(m.a,m.b),Math.hypot(m.c,m.d)];
 }
 function put(name,el,root=svg){
  if(el)parts[name]=xhShape(el,root,mirror,root===svg?512:0);
 }
 if(head){
  joint('head',head);
  const [body,extra,third]=shapes('body'),[tail]=shapes('tail');
  const [farHind,farFront]=shapes('far-legs');
  put('farHind',farHind);put('farFront',farFront);
  put('tail',tail);
  if(key==='run'){
   // Separate the near hind leg so its paw can plant independently of the hip.
   const [core,hind]=body.getAttribute('d').split(' C 151 374');
   body.setAttribute('d',core+' Q 113 381 83 327 Z');
   extra.setAttribute('d','M 168 359 C 151 374'+hind.slice(0,-1));
   extra.setAttribute('fill','#000000');
   put(mirror?'pawR':'pawL',extra);put(mirror?'pawL':'pawR',third);
  }else if(key==='look_back'){
   put('farHind',body);put('seam',third);
  }else if(key==='scratch'){
   put('pawL',extra);put('pawR',third);put('scratch',shapes('raised-hind-paw')[0]);
  }else{
   put('seam',extra);
   const [l,r]=shapes(xhPart(svg,'forelegs')?'forelegs':'forepaws');
   put('pawL',l||shapes('left-paw')[0]);put('pawR',r);
   put('raised',shapes('raised-paw')[0]);
   shapes('tongue').forEach((el,i)=>put('tongue'+i,el,xhPart(svg,'tongue')));
  }
  put('body',key==='look_back'?extra:body);
  let [l,li,r,ri]=shapes('ears');
  const [face,detail]=shapes('face');
  if(key==='run'){[l,li]=shapes('near-ear');[r]=shapes('far-ear')}
  if(key==='look_back')[l,li,r,ri]=[li,detail,l,null];
  if(key==='stretch')[l,li,r,ri]=[r,ri,l,li];
  if(mirror)[l,li,r,ri]=[r,ri,l,li];
  put('earL',l,head);put('earR',r,head);
  put('innerL',li,head);put('innerR',ri,head);
  put('face',face,head);
  if(key==='head_tilt')put('chin',detail,head);
  const eyes=shapes(key==='run'?'eye':'eyes');
  // The two eyelids, whites and pupils are independent, including the wink.
  for(const el of eyes){
   const fill=el.getAttribute('fill');
   const kind=fill==='#FFFCD2'?'white':fill==='#000000'?'pupil':fill==='none'?'crease':'lid';
   const shape=xhShape(el,head,mirror,0);
   const x=shape.points.reduce((a,n,i)=>a+(i%2?0:n),0);
   // When turning right the left eye in the front view becomes the single
   // visible eye in profile. Keep its pupil attached throughout the turn.
   const left=key==='run'?!mirror:x<0;
   parts[kind+(left?'L':'R')]=shape;
  }
  let lip=0;
  for(const el of shapes('mouth')){
   // The two little teeth share one source path but move independently.
   for(const d of el.getAttribute('d').split(/(?=M)/)){
    el.setAttribute('d',d);put('mouth'+lip++,el,head);
   }
  }
 }
 for(const [name,part] of [['buddy','heixiu'],['buddy','heixiu-right'],['other','heixiu-left']]){
  const g=xhPart(svg,part);
  if(!g)continue;
  joint(name,g);
  shapes(part).forEach((el,i)=>put(name+i,el,g));
 }
 const pose={parts,joints};
 xhPoses.set(id,pose);return pose;
}
// Match winding and seam before blending contours. Mirrored paws and ears
// otherwise fold in half, and a different SVG start point twists the face.
function xhAlign(a,b,closed){
 const n=a.length;
 let best=Infinity,start=0,step=1;
 for(const dir of [1,-1])for(let s=dir===1||closed?0:n-2;s<n;s+=closed?2:n){
  let score=0;
  for(let i=0;i<n&&score<best;i+=2){
   const j=(s+dir*i+n)%n;
   score+=(a[i]-b[j])**2+(a[i+1]-b[j+1])**2;
  }
  if(score<best){best=score;start=s;step=dir}
 }
 return {start,step};
}
// The dock and the preview each use one transparent drawing surface. Only
// resize its backing store when the scene changes, never during a stride.
function xhRig(scene){
 const sprite=document.createElement('canvas');
 sprite.className='xhSprite';
 scene.replaceChildren(sprite);
 const rig={sprite,ctx:sprite.getContext('2d'),left:50,frame:null,room:0};
 function resize(){
  if(!sprite.isConnected){rig.observer?.disconnect();return}
  const w=scene.clientWidth,h=scene.clientHeight;
  if(!w||!h)return;
  // Supersampling stabilises small features such as the eyelids and paws.
  const scale=Math.min(3,Math.max(devicePixelRatio,scene.closest('.actionPick')?1.5:h<80?3:1.5));
  const height=Math.round(sprite.clientHeight*scale),width=Math.round(w*scale);
  // Only the dock has extra transparent headroom above its hit target.
  rig.room=Math.max(0,height-Math.round(h*scale));
  if(sprite.width===width&&sprite.height===height)return;
  sprite.width=width;sprite.height=height;
  if(rig.frame)xhPaint(rig,rig.frame);
 }
 resize();
 rig.observer=new ResizeObserver(resize);rig.observer.observe(sprite);
 xhRigs.set(scene,rig);return rig;
}
function xhRelease(scene){
 const rig=xhRigs.get(scene);
 if(!rig)return;
 rig.observer.disconnect();xhRigs.delete(scene);
}
function xhPaint(rig,frame){
 const {ctx,sprite,room}=rig,{width}=sprite,height=sprite.height-room;
 const {joints,parts,left}=frame;
 rig.left=left;rig.frame=frame;
 ctx.setTransform(1,0,0,1,0,0);ctx.clearRect(0,0,width,sprite.height);
 // Keep fractional positions through rasterisation, including horizontal travel.
 const edge=Math.min(.5,.50*height/width);
 const center=round(left/100,edge,1-edge);
 ctx.setTransform(height/512,0,0,height/512,width*center-height/2,room*(1-frame.leap));
 ctx.lineCap=ctx.lineJoin='round';
 function enter(id){
  const [x,y,r=0,sx=1,sy=1,ox=0,oy=0]=joints[id];
  ctx.save();ctx.translate(x+ox,y+oy);
  if(r)ctx.rotate(r*tau/360);
  if(sx!==1||sy!==1)ctx.scale(sx,sy);
  if(ox||oy)ctx.translate(-ox,-oy);
 }
 function draw(name,opacity=1){
  const shape=parts[name];
  if(!shape||!opacity||!shape.alpha)return;
  const {points,closed,fill,stroke,width,alpha}=shape;
  const path=shape.d&&shape.path;
  ctx.globalAlpha=opacity*alpha;
  if(!path){
   // Only interpolating outlines need fresh vertices. No path strings or DOM writes.
   ctx.beginPath();ctx.moveTo(points[0],points[1]);
   for(let i=2;i<points.length;i+=2)ctx.lineTo(points[i],points[i+1]);
   if(closed)ctx.closePath();
  }
  if(fill&&fill!=='none'){
   ctx.fillStyle=fill;
   if(path)ctx.fill(path);else ctx.fill();
  }
  if(stroke!=='none'&&width){
   ctx.strokeStyle=stroke;ctx.lineWidth=width;
   if(path)ctx.stroke(path);else ctx.stroke();
  }
 }
 function layer(id,...names){
  if(!joints[id]||!parts[names[0]]&&names.length===1)return;
  enter(id);
  for(const name of names)draw(name);
  ctx.restore();
 }
 enter('cat');
 layer('tail','tail');
 draw('farHind');draw('farFront');
 layer('body','body','seam');
 if(frame.curl){enter('tail');draw('tail',frame.curl);ctx.restore()}
 draw('pawL');draw('pawR');
 enter('head');
 layer('ears','earL','earR','innerL','innerR');
 draw('face');draw('chin');
 layer('eyes','whiteL','whiteR','pupilL','pupilR','creaseL','creaseR');
 draw('lidL');draw('lidR');
 layer('mouth','mouth0','mouth1','mouth2','mouth3');
 ctx.restore();
 layer('scratch','scratch');layer('raised','raised');
 layer('tongue','tongue0','tongue1');
 ctx.restore();
 for(const id of ['buddy','other']){
  if(!joints[id])continue;
  enter(id);for(let i=0;i<5;i++)draw(id+i);ctx.restore();
 }
}
// Extra vector drawings for the transition poses. Coordinates are in the
// original 512-unit rig, except the three local outlines of the little buddy.
const xhInk={
 reach:'M 309 345 C 318 372 346 369 359 351 C 372 334 395 339 398 355 C 404 380 365 412 330 409 C 293 406 274 385 271 361',
 fold:'M 308 345 Q 314 383 328 393 C 350 407 346 431 324 433 C 292 438 273 404 272 364',
 step:'M 297 332 C 305 367 323 390 346 391 C 374 392 386 424 359 435 C 324 448 270 408 257 362',
 crouch:'M 172 308 C 165 337 124 361 127 413 C 129 449 159 463 185 463 L 306 463 C 335 461 352 431 351 400 Q 352 330 311 282 Z',
 push:'M 152 340 C 138 376 150 414 139 432 C 122 457 143 469 164 465 C 197 460 203 406 210 369',
 elbow:'M 285 299 C 303 329 277 361 258 379 C 245 393 258 418 288 414 C 323 411 318 384 330 358 Q 343 315 305 285',
 hock:'M 167 349 Q 147 361 156 379 C 173 411 145 423 121 414 C 86 401 85 380 101 356 Q 112 338 94 320',
 down:'M 161 343 C 169 270 288 247 352 273 C 412 298 423 381 394 430 Q 369 465 293 459 L 185 459 Q 130 444 161 343 Z',
 slide:'M 173 348 Q 162 391 126 411 C 98 427 109 461 146 462 C 192 465 211 429 217 380',
 tuck:'M 250 382 Q 246 412 217 425 C 195 438 220 469 258 464 C 303 458 318 426 307 381',
 arch:'M 197 244 C 143 199 65 248 73 336 C 76 384 87 392 78 425 Q 72 463 108 459 C 149 451 105 392 147 370 C 173 358 204 447 258 459 Q 326 475 386 461 C 417 451 405 407 367 408 L 326 294 Q 240 279 197 244 Z',
 sweep:'M 312 389 C 363 411 401 390 400 342 C 395 308 385 289 406 279 C 432 265 460 297 457 353 C 454 427 385 464 301 441 Z',
 coil:'M -46 -20 Q -49 -47 -25 -34 Q -3 -41 23 -34 Q 50 -49 46 -20 C 65 -5 70 20 53 34 Q 40 44 0 43 Q -39 45 -56 34 C -70 20 -65 -5 -46 -20 Z',
 spring:'M -40 -26 Q -37 -48 -22 -37 Q 0 -45 21 -37 Q 41 -48 41 -26 C 54 1 48 25 23 40 Q -3 55 -25 40 C -46 22 -52 -1 -40 -26 Z',
 perch:'M -44 -21 Q -40 -52 -24 -37 Q -1 -43 24 -37 Q 40 -52 44 -21 C 61 -6 69 36 48 42 C 17 49 18 35 0 35 C -18 35 -17 49 -48 42 C -69 36 -61 -6 -44 -21 Z'
};
// Times in ms, then head offset (x,y), head angle, ear lag, tail sweep and paw lift.
// Each row describes a specific drawing beat, independent of monitor refresh rate.
const xhKeys={
 heixiu_peek:[[0,0,0,0,0,0,0],[190,-6,-8,-3,6,-9,0],[420,8,-14,4,-6,-18,.18],[645,18,8,8,-4,3,.43],[850,13,18,4,3,-5,.21]],
 heixiu_watch:[[0,0,0,0,0,0,0],[230,-7,-7,-5,-5,12,.52],[505,12,9,1,5,-6,1],[750,21,-5,-4,7,9,.63],[1000,6,-14,-6,-4,-7,.18]],
 heixiu_idle:[[0,0,0,0,0,0,0],[230,15,-20,-7,3,-16,.34],[466,26,4,8,-6,3,.13],[660,14,16,5,6,-10,0],[800,3,7,-1,2,-5,0]],
 heixiu_tilt:[[0,0,0,0,0,0,0],[210,-7,-10,-6,6,-13,.17],[500,14,7,13,-6,-4,.68],[730,23,15,17,3,3,.36],[930,9,4,6,-5,-8,0]],
 heixiu_jump:[[0,0,0,0,0,0,0],[110,11,15,4,-6,0,.1],[275,18,-17,-5,5,-18,.9],[514,11,16,5,-6,3,.15],[812,20,-14,-4,6,-18,1],[1060,8,14,4,-3,2,.2]],
 heixiu_pair:[[0,0,0,0,0,0,0],[212,-4,-18,-6,5,-15,.1],[465,-24,11,-11,7,-4,0],[676,-14,17,-6,-4,3,.25],[913,16,9,9,-6,-16,.8],[1100,25,18,12,4,-8,.36]],
 heixiu_on_head:[[0,0,0,0,0,0,0],[145,9,21,6,-6,2,.13],[375,19,-11,-3,5,-11,.85],[580,10,-19,-8,4,-16,.54],[760,-5,-6,-5,0,-9,.08],[895,0,20,2,-7,3,0],[1065,0,-6,-2,4,-11,.14],[1280,7,4,5,-4,-2,0],[1540,-9,-4,-5,3,-12,0]],
 run:[[0,0,0,0,0,0,0],[89,-9,7,-5,6,-5,0],[185,-12,29,-3,11,-21,0],[302,8,7,-6,7,3,0],[441,0,0,0,0,0,0]],
 brake:[[0,0,0,0,0,0,0],[97,9,16,3,-4,-6,0],[210,6,24,5,-6,9,0],[358,-7,-7,-3,7,-16,0],[557,0,0,0,0,0,0]],
 lie_down:[[0,0,0,0,0,0,0],[158,-8,-15,-6,6,-13,0],[376,-14,2,-5,4,-9,0],[650,-5,12,3,-6,0,0],[843,7,-9,-2,4,0,0],[1110,-10,2,-5,-3,0,0],[1430,0,0,0,0,0,0]],
 sleep:[[0,0,0,0,0,0,0],[260,19,-13,6,-3,0,0],[535,-13,10,-3,5,0,0],[862,-6,17,-5,-3,0,0],[1250,0,0,0,0,0,0]],
 stretch:[[0,0,0,0,0,0,0],[202,-9,-26,4,7,-8,0],[486,-16,-22,-6,3,-14,0],[830,7,6,3,-5,4,0],[1170,17,-11,-3,5,-7,0],[1530,0,-19,-4,0,-3,0]],
 head_tilt:[[0,0,0,0,0,0,0],[148,-9,-7,-8,5,-10,0],[438,9,7,4,-6,-3,.18],[845,5,-10,-6,4,-12,.73],[1200,14,8,3,-4,1,.44],[1640,-5,-8,-8,4,-12,.13],[1930,0,0,0,0,0,0]],
 look_back:[[0,0,0,0,0,0,0],[143,-13,-6,-4,6,-8,0],[450,10,6,4,-4,4,0],[863,20,-10,6,-4,-7,0],[1333,6,12,-5,7,6,0],[1750,-11,7,-6,-5,-4,0],[2170,0,0,0,0,0,0]],
 pat:[[0,0,0,0,0,0,0],[146,-7,4,-6,-7,-11,0],[368,10,-12,4,7,-3,.45],[605,-10,6,-6,-8,-11,.7],[862,9,-12,4,7,-4,.45],[1050,0,0,0,0,0,0]],
 meow:[[0,0,0,0,0,0,0],[188,-7,10,-4,5,-9,.12],[436,11,-11,6,-5,-13,.59],[679,5,7,1,4,-3,.17],[816,0,1,0,0,0,0]],
 happy:[[0,0,0,0,0,0,0],[125,-5,14,-6,5,-4,0],[267,8,4,3,-5,3,0],[515,-6,14,-4,6,-6,0],[777,-7,5,1,-3,5,0],[1030,0,6,1,3,-5,0]],
 scratch:[[0,0,0,0,0,0,0],[295,8,-7,4,-5,-6,0],[541,-10,7,-4,6,-13,0],[885,4,-5,3,-4,-6,0],[1262,-8,8,-3,6,-16,0],[1718,3,-4,2,-5,-4,0]],
 groom:[[0,0,0,0,0,0,0],[312,11,4,5,-4,-10,0],[677,-4,-5,-3,5,-7,0],[1139,10,5,4,-6,-14,0],[1548,-1,-5,-3,3,-8,0],[1910,0,0,0,0,0,0]],
 yawn:[[0,0,0,0,0,0,0],[253,-13,13,-7,6,-9,0],[590,8,-4,2,-4,-15,.3],[982,14,-12,6,-6,-19,.83],[1364,-4,2,-1,5,-10,.59],[1693,-11,17,-7,-4,2,.17],[1890,0,3,0,0,0,0]]
};
// Vertical positions use the same paw line as the source art. The buddy
// stretches on take-off and widens on contact, then regains its proportions.
const xhBuddyKeys={
 // ms, offset along the ground, height coordinate, rotation, width, height
 heixiu_jump:[[0,0,420,-19,1,1],[88,-11,431,-9,1.13,.76],[156,-5,386,1,.89,1.13],[274,20,335,13,1,.99],[404,24,377,6,.94,1.07],[490,13,432,-7,1.16,.66],[551,9,414,-3,1,.95],[658,-7,361,4,.89,1.13],[785,-27,310,-14,.98,1.02],[936,-22,361,-5,.9,1.15],[1024,-9,433,4,1.17,.66],[1070,0,417,0,1,.94]],
 heixiu_pair:[[0,0,0,0,1,1],[335,12,-31,9,.9,1.12],[625,1,5,-5,1.12,.81],[770,9,-13,7,1,.98],[945,22,-5,9,1,1],[1100,8,7,-8,1.11,.78]],
 // ms, x and y relative to the 512-unit drawing, rotation, width, height
 heixiu_on_head:[[0,420,433,-8,1.11,.78],[109,426,438,-11,1.18,.69],[188,447,386,9,.87,1.16],[356,483,208,16,.9,1.12],[505,465,105,6,.96,1],[646,391,56,-11,1,.95],[757,310,50,-9,1,.88],[877,256,84,4,1.16,.71],[1008,256,55,-2,.97,.94],[1170,256,56,0,1.03,.86]],
 dismount:[[0,256,56,0,1,.86],[125,333,52,14,1,.92],[335,440,111,21,.94,1.06],[553,461,303,-6,.87,1.15],[665,438,435,4,1.13,.73],[742,411,414,-8,.88,.9],[910,348,435,3,0,0]]
};
// Piecewise cubic Hermite interpolation. Share slopes at each knot, stopping
// only at a local extremum so an intermediate drawing does not introduce a pause.
function xhCurve(track,t){
 const last=track.length-1;
 let k=0;
 while(k<last-1&&t>track[k+1][0])k++;
 const a=track[k],b=track[k+1],dt=b[0]-a[0],s=round((t-a[0])/dt,0,1);
 function slope(i,c){
  if(i===0||i===last)return 0;
  const p=track[i-1],q=track[i],r=track[i+1];
  const l=(q[c]-p[c])/(q[0]-p[0]),h=(r[c]-q[c])/(r[0]-q[0]);
  return l*h>0?2*l*h/(l+h):0;
 }
 const out=[];
 for(let i=1;i<a.length;i++){
  out.push(mix(a[i],b[i],ease(s))+dt*s*(1-s)*((1-s)*slope(k,i)-s*slope(k+1,i)));
 }
 return out;
}
function xhBetween(frame,clip,t,dir,align,start,keepBuddy){
 const {joints:j,parts:p}=frame;
 const peak=(a,b,c)=>t<b?ease((t-a)/(b-a)):1-ease((t-b)/(c-b));
 // Use the source part's stroke, fill and winding. Only its contour changes.
 function ink(slot,name,weight,side=dir){
  const src=p[slot];
  if(!src||weight<=0)return;
  const d=xhInk[name],closed=d.endsWith('Z'),contour=xhContour(d,closed);
  const id=slot+'/'+name;
  if(!align[id]){
   const points=contour.flatMap(([x,y])=>[side<0?(slot==='buddy0'?0:512)-x:x,y]);
   const match=xhAlign(src.points,points,src.closed&&closed);
   const n=points.length;
   align[id]=points.map((_,i)=>points[(match.start+match.step*(i-i%2)+n)%n+i%2]);
  }
  const points=src.points.map((v,i)=>mix(v,align[id][i],weight));
  p[slot]={...src,points,d:null,matrix:null};
 }
 const key=xhKeys[clip];
 if(key){
  const [dx,dy,tilt,ear,tail,lift]=xhCurve(key,t);
  j.head[0]+=dx*dir;j.head[1]+=dy;j.head[2]+=tilt*dir;
  j.ears[2]+=ear*dir;j.tail[2]+=tail*dir;
  if(clip==='groom'){
   j.tongue[0]+=dx;j.tongue[1]+=dy;j.tongue[2]+=tilt;
   j.raised[0]+=dx*.72;j.raised[1]+=dy*.72;
  }
  if(lift){
   ink(dir>0?'pawR':'pawL',['yawn','pat','meow'].includes(clip)?'fold':'reach',lift);
  }
 }
 if(clip==='run'||clip==='brake'){
  const load=clip==='run'?peak(0,164,344):peak(0,237,434);
  ink('body','crouch',load);
  ink(dir>0?'pawL':'pawR','push',load);
  ink(dir>0?'pawR':'pawL','step',load);
 }else if(clip==='lie_down'){
  ink('body','down',peak(55,374,675));
  ink('pawL','slide',peak(58,308,570));ink('pawR','tuck',peak(133,459,719));
 }else if(clip==='sleep'){
  ink('pawR','tuck',peak(19,267,581));
 }else if(clip==='stretch'){
  ink('body','arch',peak(75,482,835));
 }else if(clip==='head_tilt'||clip==='pat'||clip==='yawn'){
  ink('tail','sweep',peak(90,clip==='pat'?472:788,clip==='pat'?1020:1660)*.78);
 }
 if(!j.buddy)return;
 // Lead with the pupils as the second buddy arrives, then anticipate the jump.
 if(clip==='heixiu_pair'||clip==='heixiu_peek'){
  const f=clip==='heixiu_pair'?ease((t-535)/445):peak(28,475,989);
  for(const name of ['pupilL','pupilR']){
   const eye=p[name];
   if(!eye||!f)continue;
   const points=eye.points.map((v,i)=>v+f*(i%2?(clip==='heixiu_pair'?-8:16):dir*(clip==='heixiu_pair'?31:13)));
   p[name]={...eye,points,d:null,matrix:null};
  }
 }
 const buddy=j.buddy;
 if(clip==='heixiu_jump'){
  const [x,y,rot,w,h]=xhCurve(xhBuddyKeys[clip],t);
  const f=ease(t/130);
  buddy[0]+=dir*x;buddy[1]=mix(buddy[1],y,f);buddy[2]=mix(buddy[2],dir*rot,f);
  buddy[3]=mix(buddy[3],w,f);buddy[4]=mix(buddy[4],h,f);
  ink('buddy0','coil',Math.max(peak(0,90,166),peak(396,490,579),peak(935,1024,1090)));
  ink('buddy0','spring',Math.max(peak(105,178,289),peak(552,655,790)));
 }else if(clip==='heixiu_pair'){
  const [x,y,r,w,h]=xhCurve(xhBuddyKeys[clip],t);
  buddy[0]+=dir*x;buddy[1]+=y;buddy[2]+=r*dir;buddy[3]*=w;buddy[4]*=h;
  const hop=peak(540,781,982);
  j.other[0]-=dir*14*hop;j.other[1]-=56*hop;j.other[2]-=16*dir*hop;
  ink('buddy0','coil',ease((t-923)/177));
 }else if(clip==='heixiu_on_head'||clip==='dismount'){
  const landing=clip==='heixiu_on_head';
  const [x,y,r,w,h]=xhCurve(xhBuddyKeys[clip],t);
  const first=start?.joints.buddy,entry=first?1-ease(t/230):0;
  const ref=xhBuddyKeys[clip][0];
  const joint=[256+dir*(x-256),y,r*dir,w,h];
  if(first){
   const origin=[256+dir*(ref[1]-256),ref[2],dir*ref[3],ref[4],ref[5]];
   for(let i=0;i<5;i++)joint[i]+=(first[i]-origin[i])*entry;
  }
  if(landing){
   const sit=ease((t-708)/177),angle=j.head[2]*tau/360;
   joint[0]=mix(joint[0],j.head[0]+Math.sin(angle)*145,sit);
   joint[1]=mix(joint[1],j.head[1]-120*j.head[4]-39*h,sit);
   joint[2]+=j.head[2]*sit;
   ink('buddy0','coil',peak(-90,104,210));
   ink('buddy0','spring',peak(136,280,519));
   ink('buddy0','perch',ease((t-755)/137));
  }else{
   ink('buddy0','spring',peak(259,529,648));ink('buddy0','coil',peak(549,665,760));
   // When the sequence repeats, land directly in the next pose. The
   // small companion should only disappear when leaving the sequence.
   if(keepBuddy){
    const settle=ease((t-665)/240);
    for(let i=0;i<5;i++)joint[i]=mix(joint[i],buddy[i],settle);
   }
  }
  if(!first){
   const reveal=ease(t/235);joint[3]*=reveal;joint[4]*=reveal;
  }
  j.buddy=joint;
 }
}
// Distance, body bob and the four paws use one clock. During stance a paw
// stays fixed on the ground. During recovery it lifts, flexes and reaches.
function xhStride(parts,distance,dir,bob){
 function leg(name,ox,oy,px,py,offset){
  const path=parts[name],u=(distance/352+offset)%1;
  const swing=Math.max(0,(u-.5)*2),lift=Math.sin(Math.PI*swing)**2;
  const dx=u<.5?88-352*u:176*(2*ease(swing)-swing)-88;
  const targetY=440-54*lift-bob;
  const a=Math.atan2(py-oy,px-ox),b=Math.atan2(targetY-oy,dx),c=Math.cos(b-a),s=Math.sin(b-a);
  const points=[],norm=(px-ox)**2+(py-oy)**2;
  for(let i=0;i<path.points.length;i+=2){
   const x=(path.points[i]-256)*dir+256-ox,y=path.points[i+1]-oy;
   // Rotate about the joint and distribute extension along the limb, leaving
   // the pad round. The knee bends behind the advancing foot.
   const f=round((x*(px-ox)+y*(py-oy))/norm,0,1);
   const tx=ox+x*c-y*s+f*(dx-(px-ox)*c+(py-oy)*s)-64*f*(1-f)*lift;
   const ty=oy+x*s+y*c+f*(targetY-oy-(px-ox)*s-(py-oy)*c);
   points.push(256+dir*(tx-256),ty);
  }
  // The near legs fold differently at the passing position. Keep the pad
  // on the same continuous trajectory while changing the knee silhouette.
  if(lift>0&&(name==='pawL'||name==='pawR')){
   const bend=xhContour(ox<200?xhInk.hock:xhInk.elbow,false);
   const amount=lift*lift*.89;
   for(let i=0;i<points.length;i+=2){
    const [x,y]=bend[i/2],pad=ease((y-325)/65);
    const bx=x+dx*pad,by=y+(targetY-392)*pad;
    points[i]=mix(points[i],256+dir*(bx-256),amount);
    points[i+1]=mix(points[i+1],by,amount);
   }
  }
  parts[name]={...path,d:null,matrix:null,points};
 }
 leg(dir>0?'pawL':'pawR',124,319,48,402,.5);leg(dir>0?'pawR':'pawL',292,306,433,405,0);
 leg('farHind',164,305,179,419,0);leg('farFront',292,311,236,442,.5);
}
// Sample each interval once per player. The dock and its mirror share one
// frame, while the thumbnails need not blink or twitch in unison.
function xhReflex(minGap,maxGap,duration){
 let at=xhRange(minGap,maxGap),span=duration;
 return time=>{
  if(time<at)return 0;
  if(time>=at+span){
   at=time+xhRange(minGap,maxGap);
   span=duration*xhRange(.86,1.14);
   return 0;
  }
  return Math.sin(Math.PI*(time-at)/span)**2;
 };
}
function xhFrame(pose,key,t,clock,dir,distance,animated){
 const parts={...pose.parts},joints={...pose.joints};
 const wave=period=>animated?Math.sin(tau*(clock.time+clock.phase)/period):0;
 const pulse=(period,n)=>animated&&t<period*n ? .5-.5*Math.cos(tau*t/period) : 0;
 // Plant, push off and cushion the landing. Adjacent hops have matching
 // velocity at ground contact, including the last frame before settling.
 const beat=(period,n)=>{
  if(!animated||t>=period*n)return 0;
  const u=(t%period)/period;
  return Math.sin(Math.PI*u)**2;
 };
 const breath=wave(3280),low=key==='sleep'||key==='lie_down',running=key==='run';
 const stride=distance*tau/352,pat=key==='pat'?pulse(520,2):0;
 const leap=animated&&key==='happy'?beat(510,2):0;
 const jump=key==='happy'?42*(1-leap):0;
 const bob=running&&animated?6*Math.cos(2*stride):jump;
 const [x,y,angle,sx,sy]=joints.head;
 let nod=0,lean=0,turn=0;
 if(key==='head_tilt'){
  turn=4*pulse(1100,1)-2*pulse(1960,1);
  lean=7*pulse(1680,1);
 }
 if(key==='look_back'){turn=-5*pulse(1540,1);lean=-13*pulse(1900,1)}
 if(key==='heixiu_watch'){turn=dir*4*pulse(1120,1);lean=dir*6*pulse(1040,1)}
 if(key==='heixiu_jump')nod=-9*beat(520,2);
 if(key==='stretch'){nod=12*pulse(1500,1);lean=13*pulse(1500,1);turn=4*pulse(1500,1)}
 if(key==='pat'){nod=32*pat;turn=8*pat;lean=12*pat}
 const lick=key==='groom'?(animated?pulse(460,4):1):0;
 const mouth=!animated?1:key==='yawn'?pulse(1870,1):key==='meow'?pulse(800,1):1;
 if(key==='yawn'||key==='meow'){nod=11-16*mouth;turn=-2*mouth}
 if(running&&animated){turn=dir*2.1*Math.sin(stride);xhStride(parts,distance,dir,bob)}
 joints.cat=[0,bob];
 joints.head=[x+lean,y+nod+6*lick+(running?-bob*.42:5*breath),angle+turn,sx,sy];
 joints.body=[0,0,0,1,1-(low ? .022 : .012)*breath-(key==='stretch' ? .05*pulse(1500,1) : 0),256,463];
 const flick=animated?clock.flick(clock.time):0;
 joints.ears=[0,0,-4*flick-6*pat,1,1-.16*pat,0,-12];
 const blink=animated&&!low&&!running?clock.blink(clock.time):0;
 joints.eyes=[0,0,0,1,1-.98*blink,0,9];
 joints.mouth=[0,0,0,.42+.58*mouth,.06+.94*mouth,0,key==='yawn'?4:28];
 joints.scratch=[0,0,10*pulse(300,6),1,1,163,426];
 joints.raised=[0,0,-8*lick,1,1,300,416];
 joints.tongue=[...joints.head.slice(0,3),1,.18+.82*lick,0,0];
 joints.tongue[1]+=73*(1-joints.tongue[4]);
 // Keep the head and lifted paw engaged between licks, including at dock size.
 if(key==='groom'&&animated){
  const reach=10*lick;
  joints.head[1]+=reach;joints.head[2]-=4*lick;
  joints.tongue[1]+=reach;joints.tongue[2]-=4*lick;
  joints.raised[0]-=9*lick;joints.raised[1]-=14*lick;
  joints.raised[2]-=7*lick;
 }
 if(low&&animated){
  joints.head[1]+=4*breath;joints.head[2]+=1.4*wave(3410);
  joints.body[4]-=.018*breath;
 }
 const anchor=parts.tail.points;
 const wag=!animated?0:low?1.6*wave(2950):running?7*Math.sin(stride-.7):-7+7*wave(2540)-6*pat;
 joints.tail=[0,0,dir*wag,1,1,anchor[0],anchor[1]];
 // A single continuous tail passes from behind the torso to across its feet.
 const curl=low||key==='look_back'?1:0;
 for(const id of ['buddy','other']){
  if(!joints[id])continue;
  const [bx,by,r,w,h]=joints[id];
  const hop=animated&&key==='heixiu_jump'?71*(1-beat(520,2)):0;
  const perched=key==='heixiu_on_head';
  joints[id]=[bx,by+hop+(perched?5*breath:3*wave(1250)),r+4*wave(id==='other'?1130:1290),w,h];
 }
 return {parts,joints,curl,leap,profile:running?dir:0};
}
// Build each transition from the last painted frame, including a partially
// completed gesture. Motion layers have their own lead and follow-through.
function xhBlend(start,end,t,align){
 const profile=end.profile||start.profile;
 const u=ease(t),head=ease(t*1.08),eyes=profile?head:ease(t*1.27);
 end.leap=mix(start.leap,end.leap,u);
 end.profile=mix(start.profile,end.profile,u);
 const {parts,joints}=end;
 end.curl=mix(start.curl,end.curl,end.curl?ease((t-.48)/.52):ease(t/.52));
 for(const name of new Set([...Object.keys(start.joints),...Object.keys(joints)])){
  let a=start.joints[name],b=joints[name];
  const buddy=name==='buddy'||name==='other';
  if(buddy){
   const shrink=([x,y,r])=>[x,y+34,r,0,0];
   if(!a)a=shrink(b);
   if(!b)b=shrink(a);
  }
  const f=name==='eyes'?eyes:name==='head'?head:u;
  const joint=joints[name]=b.map((v,i)=>mix(a[i],v,f));
  if(buddy){
   if(Math.abs(a[1]-b[1])>240){
    // Go up beside the ear before crossing the crown. Reverse on the way down.
    const [floor,top,v]=a[1]>b[1]?[a,b,u]:[b,a,1-u];
    const side=Math.sign(floor[0]-top[0]);
    joint[0]=mix(floor[0],top[0],ease((v-.57)/.43))+side*74*Math.sin(Math.PI*v);
    joint[1]=mix(floor[1],top[1]-8,1-(1-Math.min(1,v/.8))**2)+8*ease((v-.8)/.2);
   }else joint[1]-=4*u*(1-u)*Math.min(78,Math.abs(b[0]-a[0])*.41);
  }
 }
 for(const name of new Set([...Object.keys(start.parts),...Object.keys(parts)])){
  const a=start.parts[name],b=parts[name];
  if(a===b)continue;
  const eye=/^(white|pupil|crease)/.test(name);
  const f=eye?eyes:name.startsWith('lid')?(b?ease((t-.35)*2.6):ease(t*3.8)):
   name.startsWith('mouth')&&(!a||!b)?(b?ease((t-.3)*1.6):ease(t*3.8)):
   /^(face|chin|inner|ear)/.test(name)?head:u;
  if(!a||!b){
   const shape=a||b;
   if(/^(buddy|other)/.test(name)){parts[name]=shape;continue}
   const alpha=mix(a?.alpha||0,b?.alpha||0,f);
   if(alpha<=0){delete parts[name];continue}
   if(alpha>=1){parts[name]=shape;continue}
   if(name.startsWith('inner')){
    const points=shape.points.map((v,i)=>mix(i%2?-84:name==='innerL'?-99:99,v,b?f:1-f));
    parts[name]={...shape,d:null,matrix:null,points,alpha};
   }else if(name==='farHind'||name==='farFront'||name==='scratch'||name==='raised'){
    const amount=b?f:1-f;
    const points=shape.points.map((v,i)=>mix(i%2?365:256,v,amount));
    parts[name]={...shape,d:null,matrix:null,points,alpha:shape.alpha*ease(amount*4)};
   }else if(profile&&eye&&name.endsWith(profile>0?'R':'L')){
    // The far eye recedes around the side, without flashing both eyes shut.
    const amount=b?f:1-f;
    const edge=profile>0?129:-129;
    const height=amount**.72;
    const points=shape.points.map((v,i)=>i%2?mix(8,v,height):mix(edge,v,amount));
    parts[name]={...shape,d:null,matrix:null,points,alpha:shape.alpha*ease((amount-.13)*2.7)};
   }else if(eye||name.startsWith('mouth')){
    // Close each eyelid over the pupil before the new expression opens.
    const y=eye?12:20;
    const points=shape.points.map((v,i)=>i%2?mix(y,v,b?f:1-f):v);
    parts[name]={...shape,d:null,matrix:null,points,alpha:shape.alpha*ease((b?f:1-f)*2)};
   }else parts[name]={...shape,alpha};
   continue;
  }
  if(f>=1||a.d&&a.d===b.d&&a.matrix===b.matrix&&a.alpha===1)continue;
  // Hold the same vertex correspondence throughout a turn, even while
  // a running paw is being redrawn. Reversing it mid-stride causes a kick.
  const match=align[name]??=xhAlign(a.points,b.points,a.closed&&b.closed);
  const points=[],n=a.points.length;
  for(let i=0;i<n;i+=2){
   const j=(match.start+match.step*i+n)%n;
   points.push(mix(a.points[i],b.points[j],f),mix(a.points[i+1],b.points[j+1],f));
  }
  parts[name]={...b,d:null,matrix:null,points,closed:f<.5?a.closed:b.closed,
   alpha:mix(a.alpha,b.alpha,f),width:mix(a.width,b.width,f)};
 }
}
function xhTravel(scene,left,right){
 const ratio=scene.clientWidth/Math.max(1,scene.clientHeight);
 const edge=Math.min(49,Math.max(19,Math.ceil(52/ratio)));
 const to=right?100-edge:edge;
 // Keep a consistent speed in body lengths per second at both display sizes.
 return {to,ms:Math.round(244+Math.abs(to-left)*ratio*8.3)};
}
// Build the next action from the last frame actually shown. All views of
// one player receive the very same joints and paths, including when interrupted.
function xhMotion(key,previous,start,from,to,duration,ratio){
 const running=key==='run';
 const low=id=>['sleep','lie_down','stretch'].includes(id);
 const turn=previous==='run'&&!running;
 const drop=previous==='heixiu_on_head'&&key!==previous&&start?.joints.buddy?.[1]<138;
 const clip=drop?'dismount':turn?'brake':key;
 const ms=drop||key==='heixiu_on_head'?910:key===previous&&!running?155:
  low(key)||low(previous)?655:key==='heixiu_jump'?320:
  key.startsWith('heixiu_')||previous.startsWith('heixiu_')?565:
  running?355:turn?340:key==='pat'||key==='happy'?260:
  key.startsWith('look_')&&key!=='look_back'?340:445;
 const dir=(running&&to<from)||(key.startsWith('heixiu_')&&from>50)?-1:1;
 const facing=turn?Math.sign(start?.profile||1):drop&&from>50?-1:dir;
 const pose=xhPose(key,dir<0),align={};
 let source=pose;
 if(!pose.joints.head){
  const companion=xhPose(dir>0?'look_right':'look_left');
  const buddy=pose.joints.buddy.slice();
  buddy[0]+=dir*Math.min(292,ratio*144);
  source={parts:{...companion.parts,...pose.parts},joints:{...companion.joints,buddy}};
 }
 return (t,clock)=>{
  const progress=running?round((t-150)/(duration-150),0,1):0;
  const ramp=.17,q=Math.min(progress,1-progress);
  const s=q/ramp,leg=(q<ramp?ramp*s*s*s*(1-s/2):q-ramp/2)/(1-ramp);
  const left=mix(from,to,progress<.5?leg:1-leg);
  const distance=Math.abs(left-from)*ratio*5.12;
  const frame=xhFrame(source,key,t,clock,dir,distance,true);
  frame.left=left;
  if(start&&t<ms){
   xhBlend(start,frame,t/ms,align);
   if(running||turn){
    const dip=Math.sin(Math.PI*round((t/ms-.04)/.77,0,1))**2;
    frame.joints.head[1]+=12*dip;
   }
  }
  xhBetween(frame,clip,t,facing,align,start,!!source.joints.buddy);
  return frame;
 };
}
// One refresh callback for all visible actions. Time stops while paused
// or hidden. A slow frame never skips the entire transition into a new pose.
const xhLive=new Set();
let xhTickId=0;
function xhTick(now){
 xhTickId=0;
 for(const p of xhLive)p.tick(now);
 if(xhLive.size)xhTickId=requestAnimationFrame(xhTick);
}
function xhPlayer(scene){
 const rig=xhRig(scene);
 const clock={time:0,phase:xhRange(0,4000),blink:xhReflex(2100,5100,226),flick:xhReflex(2600,7500,420)};
 let motion=null,elapsed=0,stamp=null,done=null,end=0,mirror=null;
 function render(){
  const frame=motion(elapsed,clock);
  xhPaint(rig,frame);
  if(mirror)xhPaint(mirror,frame);
 }
 const p={
  scene,key:'',id:'',index:0,change:null,
  attach(view){
   if(mirror){xhRelease(mirror.sprite.parentNode);mirror=null}
   if(!view)return;
   mirror=xhRig(view);
   view.dataset.pose=p.key;
   if(rig.frame)xhPaint(mirror,rig.frame);
  },
  enable(enabled){
   if(enabled===xhLive.has(p))return;
   stamp=null;
   if(enabled){
    xhLive.add(p);
    if(!xhTickId)xhTickId=requestAnimationFrame(xhTick);
   }else xhLive.delete(p);
  },
  play(key,ms,next,offset=0,speed=1){
   const from=rig.left,previous=p.key;
   let to=from;
   if(key==='run')({to,ms}=xhTravel(scene,from,from<=50));
   const ratio=scene.clientWidth/Math.max(1,scene.clientHeight);
   const sample=xhMotion(key,previous,rig.frame,from,to,ms,ratio);
   motion=(t,clock)=>sample(t*speed,clock);
   elapsed=offset;end=ms/speed;done=next;
   p.key=key;scene.dataset.pose=key;
   if(mirror)mirror.sprite.parentNode.dataset.pose=key;
   p.change?.(p);
   if(!rig.frame||offset)render();
  },
  tick(now){
   if(!rig.sprite.isConnected){p.destroy();return}
   const dt=stamp===null?0:round(now-stamp,0,50);
   stamp=now;clock.time+=dt;elapsed+=dt;
   if(done&&elapsed>=end){
    const next=done,over=elapsed-end;done=null;next();
    elapsed+=over;
   }
   render();
  },
  destroy(){p.enable(false);p.attach(null);xhRelease(scene);motion=done=null}
 };
 return p;
}
// A gesture may contain several poses. Returning to the neutral sitting
// pose is an explicit choice, never a mandatory step between two gestures.
// Keep a consistent tempo through every pose of a single gesture.
function xhPerform(player,id,finish,index=0,offset=0,speed=id==='heixiu'?xhRange(.82,1):xhRange(.94,1.06)){
 const poses=xhSequences[id]||[id],key=poses[index];
 player.id=id;player.index=index;
 const duration=id==='heixiu'&&index===0&&player.key==='heixiu_on_head'?1020:
  id==='heixiu'?xhBeats[index]:id==='look'?640:id==='idle'?xhRange(4400,8750):xhDurations[id];
 let next=finish;
 if(index<poses.length-1)next=()=>xhPerform(player,id,finish,index+1,0,speed);
 else if(id==='run')next=()=>{
  const look=xhRigs.get(player.scene)?.left>50?'look_left':'look_right';
  player.play(look,335,finish);
 };
 player.play(key,duration,next,offset,speed);
}
function xhLoop(player,id,index=0,offset=0){
 const sustained=['idle','sleep','lie_down'].includes(id);
 const again=sustained?null:()=>xhPerform(player,id,again);
 xhPerform(player,id,again,index,offset);
}
function initDockAvatar(stage){
 const store=artworkStorage().catch(()=>null);
 const defaultIcon=document.querySelector('link[rel=icon]').href;
 const image=new Image();image.className='pose';image.alt='';image.draggable=false;
 const scene=document.createElement('span');scene.className='xhScene';scene.ariaHidden='true';
 const gestures=['head_tilt','groom','look_back','scratch','stretch'];
 let art={},skin='lxh',changed=false,lastPoint=null,position=50,token=0;
 let player=null,panel=null,sleeping=false,petTimer=0;
 let idleSince,sleepAt,nextLook,nextBuddy,nextRun;
 function activity(){
  idleSince=Date.now();sleepAt=0;
 }
 function readyForNap(now){
  // Choose one deadline for this quiet spell, even across visibility changes.
  if(!sleepAt)sleepAt=idleSince+xhRange(150000,200000);
  return now>=sleepAt;
 }
 function startDay(){
  sleeping=false;activity();
  nextLook=idleSince+xhRange(12000,23000);
  nextBuddy=idleSince+xhRange(4000,10500);
  nextRun=idleSince+xhRange(27000,51000);
 }
 const timers=new Set();
 function later(fn,ms){
  const id=setTimeout(()=>{timers.delete(id);fn()},ms);timers.add(id);
 }
 function pause(){for(const id of timers)clearTimeout(id);timers.clear()}
 function active(){return skin!=='logo'&&!document.hidden&&shade.hidden}
 function gaze(){
  const box=(player?scene:image).getBoundingClientRect();
  const center=player?xhRigs.get(scene).left/100:.5;
  return {dx:lastPoint.x-box.left-box.width*center,dy:lastPoint.y-box.top-box.height/2};
 }
 // Manual actions also count towards the wait for the next spontaneous visit.
 function playOnce(id,index=0){
  if(id==='heixiu')nextBuddy=Date.now()+xhRange(21000,30000);
  if(id==='run')nextRun=Date.now()+xhRange(42000,68000);
  xhPerform(player,id,natural,index);
 }
 function natural(){
  const now=Date.now(),last=player.id;
  if(readyForNap(now)){nap();return}
  // Settle after a crossing or a visit. A drawn-out gesture finishes before
  // the next one starts, so neither companion is cut off in mid-air.
  if(!last||last==='heixiu'||last==='run'){playOnce('idle');return}
  if(now>=nextBuddy){playOnce('heixiu');return}
  if(now>=nextRun){playOnce('run');return}
  if(!panel&&lastPoint&&now>=nextLook){
   // Sample once. Movement after this point cannot steer the gaze or the run.
   const {dx,dy}=gaze(),side=dx<0?'left':'right';
   const up=dy<-18&&-dy>Math.abs(dx)*.32,high=up&&Math.abs(dx)<Math.max(26,-dy*.4);
   const key=high?'look_up':(up?'look_up_':'look_')+side;
   nextLook=now+xhRange(17000,33000);
   player.id='look';player.index=xhSequences.look.indexOf(key);
   player.play(key,xhRange(950,1650),natural);
   return;
  }
  if(last!=='idle'&&Math.random()<.68){playOnce('idle');return}
  const choices=gestures.filter(id=>id!==last);
  playOnce(choices[Math.floor(Math.random()*choices.length)]);
 }
 function nap(){
  sleeping=true;
  xhPerform(player,'yawn',()=>xhPerform(player,'lie_down',()=>xhLoop(player,'sleep')));
 }
 function wake(){
  startDay();
  xhPerform(player,'stretch',natural);
 }
 function heixiu(){
  clearTimeout(petTimer);
  if(!player||!active())return;
  sleeping=false;activity();
  playOnce('heixiu');
 }
 function reply(complete=false){
  clearTimeout(petTimer);
  if(!active())return;
  if(player){
   if(sleeping&&!complete){wake();return}
   sleeping=false;activity();
   xhPerform(player,complete?'happy':'pat',()=>xhPerform(player,'meow',natural));
  }else{pause();display('reply');later(rest,art.reply?1800:550)}
 }
 // The optional uploaded-image skin retains its own file and timing behaviour.
 function display(mode='idle',dir=1,tilt=0){
  stage.dataset.mode=mode;
  const src=art[mode]||art.idle;
  if(image.getAttribute('src')!==src)image.src=src;
  image.style.left=position+'%';
  image.style.setProperty('--face',dir);
  image.style.setProperty('--tilt',tilt+'deg');
 }
 function rest(){
  pause();
  if(skin!=='custom'||player)return;
  display();
  if(!active()||reducedMotion.matches)return;
  later(glance,14000+Math.random()*14000);
  if(art.run)later(run,32000+Math.random()*20000);
 }
 function glance(){
  if(!active())return;
  if(lastPoint&&stage.dataset.mode==='idle'){
   const {dx,dy}=gaze();
   display('look',dx<0?-1:1,art.look?0:round(4-Math.atan2(dy,Math.abs(dx))*2,2,7));
   later(()=>display(),1400+Math.random()*800);
  }
  later(glance,16000+Math.random()*16000);
 }
 function run(){
  if(!active())return;
  if(stage.dataset.mode!=='idle'){later(run,3000);return}
  pause();
  const right=position===50?Math.random()>.5:position<50;
  position=right?81:19;
  display('run',right?1:-1);later(rest,1160);
 }
 function mount(next){
  pause();
  stage.dataset.skin=next;
  if(next==='lxh'){
   if(!player){
    stage.replaceChildren(scene);
    player=xhPlayer(scene);
    player.change=p=>{stage.dataset.mode=p.key;panel?.caption()};
    startDay();natural();
   }
   stage.setAttribute('aria-label','罗小黑 · 单击摸头，双击叫出嘿咻，右键预览动作');
  }else{
   player?.destroy();player=null;
   if(next==='logo'){
    image.removeAttribute('src');stage.dataset.mode='default';
    const icon=new Image();icon.alt='';icon.src=defaultIcon;icon.className='defaultMark';
    stage.replaceChildren(icon,'T3Watcher');stage.setAttribute('aria-label','设置底栏形象');
   }else{
    stage.replaceChildren(image);stage.setAttribute('aria-label','点击互动，右键更换底栏形象');
   }
  }
 }
 function refresh(){
  if(panel&&!panel.form.isConnected){
   const closing=panel;panel=null;closing.dispose();
  }
  if(panel){panel.sync();return}
  // The dock owns the only resident animation. A clipped viewport or a
  // modal must not disable it. The browser pauses hidden documents.
  if(player){
   player.enable(!document.hidden);
   if(!document.hidden&&!sleeping&&readyForNap(Date.now()))nap();
  }
  else rest();
 }
 function apply(next){
  art=Object.fromEntries(poseOptions.filter(([key])=>validPose(next?.[key])).map(([key])=>[key,next[key]]));
  skin=['lxh','logo'].includes(next?.skin)?next.skin:art.idle?'custom':'lxh';
  // Older versions also saved the preview's action and pause flag.
  // Restore only the selected skin and uploaded artwork.
  position=50;
  mount(skin);refresh();
 }
 function configure(){
  if(panel)return;
  clearTimeout(petTimer);
  const draft={...art};
  let choice=skin;
  const rows=poseOptions.map(([key,label,hint])=>`<div class="slotChoice" data-pose="${key}">
   <button class="pickImage" type="button" aria-label="选择${label}素材"></button>
   <div class="f1"><b>${label}</b><span class="mini">${hint}</span></div>
   <input type="file" accept="image/png,image/gif,image/webp" aria-label="${label}" hidden>
   <button class="quiet" type="button" data-pick></button>
   <button class="ic" type="button" data-remove aria-label="移除${label}" hidden>${ic('x',14)}</button>
  </div>`).join('');
  const picks=xhMoves.map(([id,label])=>`<button class="actionPick" type="button" data-move-id="${id}" aria-pressed="false"><span class="xhScene" aria-hidden="true"></span>${label}</button>`).join('');
  openDialog('底栏形象',`<form class="avatarForm">
   <div class="seg skinTabs" role="group" aria-label="选择底栏形象">
    <button type="button" data-choice="lxh">罗小黑</button><button type="button" data-choice="custom">自定义</button><button type="button" data-choice="logo">原标识</button>
   </div>
   <div data-page="lxh">
    <div class="portrait">
     <div class="xhScene" aria-hidden="true"></div>
     <div class="caption">
      <button type="button" class="playToggle" data-motion><svg aria-hidden="true" viewBox="0 0 16 16"><path class="pauseIcon" d="M4 3v10M11 3v10" stroke-width="3"/><path class="playIcon" fill="currentColor" stroke="none" d="M3 2L14 8L3 14Z"/></svg><span>暂停</span></button>
      <div class="poseCaption">
       <button class="ic" type="button" data-step="-1" aria-label="上一姿态">${ic('chevron-left',15)}</button>
       <span class="poseName"></span>
       <button class="ic" type="button" data-step="1" aria-label="下一姿态">${ic('chevron-right',15)}</button>
      </div>
      <span class="syncState">底栏同步</span>
     </div>
    </div>
    <div class="poseGrid" role="group" aria-label="动作预览">${picks}</div>
   </div>
   <div data-page="custom" hidden>
    <p>先选常态图，动作可选。支持 PNG、GIF 和 WebP。</p>
    ${rows}
    <p>偶尔在原地看一眼鼠标。跑动的时机和方向与鼠标无关。</p>
   </div>
   <div data-page="logo" hidden>
    <div class="brandSample"><img alt="" src="${esc(defaultIcon)}">T3Watcher</div>
    <p>底栏只显示原图标和名称。已选的自定义素材会保留。</p>
   </div>
   <div class="msg" role="alert"></div>
    <div class="footer">
     <span class="f1"></span><button class="normal" type="button" data-act="close">取消</button><button class="primary" type="submit">应用</button>
    </div>
  </form>`);
  const form=$('.avatarForm'),msg=$('.msg',form),submit=$('.primary',form);
  const demo=$('.portrait .xhScene',form),dock=stage.parentElement;
  let playing=true;
  const tiles=$$('.actionPick',form);
  const examples=[];
  let loading=0,mirroring=false;
  function caption(){
   if(!player||choice!=='lxh')return;
   const current=player.id,poses=xhSequences[current];
   for(const button of tiles){
    const on=button.dataset.moveId===current;
    button.classList.toggle('on',on);button.setAttribute('aria-pressed',String(on));
   }
   const label=poses?xhNames[poses[player.index]]+' · '+(player.index+1)+' / '+poses.length:xhNames[current];
   $('.poseName',form).textContent=label;
   for(const button of $$('[data-step]',form))button.disabled=!poses;
   const toggle=$('[data-motion]',form);
   toggle.setAttribute('aria-label',playing?'暂停动画':'播放动画');
   toggle.dataset.playing=playing?'yes':'no';
   $('span',toggle).textContent=playing?'暂停':'播放';
   $('.syncState',form).textContent=playing?'底栏同步':'已暂停';
   form.classList.toggle('paused',!playing);
  }
  function sync(){
   const show=choice==='lxh';
   dock.classList.toggle('livePreview',show);
   dock.inert=show;
   if(show&&!mirroring){
    mount('lxh');
    player.attach(demo);mirroring=true;
    // Give thumbnails distinct points in their own clips, not identical
    // sitting posters. The selected action always plays on the real dock.
    for(const [i,button] of tiles.entries()){
     const id=button.dataset.moveId,thumb=xhPlayer($('.xhScene',button));
     const offset=id==='run'?270:id==='heixiu'?470:id==='look'?110:210+(i*139)%440;
     xhLoop(thumb,id,0,offset);examples.push(thumb);
    }
    caption();
   }
   const animate=show&&playing&&!document.hidden;
   player?.enable(animate);
   for(const p of examples)p.enable(animate);
   if(!show)detach();
  }
  function detach(){
   if(!mirroring)return;
   player.attach(null);demo.replaceChildren();mirroring=false;
   for(const p of examples){p.destroy();p.scene.replaceChildren()}
   examples.length=0;
  }
  function dispose(){
   detach();
   dock.classList.remove('livePreview');dock.inert=false;
   dock.style.removeProperty('--live-bottom');
   if(stage.dataset.skin!==skin){mount(skin);return}
   if(!player)return;
   if(sleeping)wake();else activity();
  }
  function choose(id,index=0){
   playing=true;sleeping=false;activity();
   playOnce(id,index);
   sync();
  }
  panel={form,caption,sync,dispose};
  $('[data-motion]',form).onclick=()=>{
   playing=!playing;
   sync();caption();
  };
  function update(){
   for(const row of $$('.slotChoice',form)){
    const key=row.dataset.pose,src=draft[key],thumb=$('.pickImage',row);
    if(src){const img=new Image();img.alt='';img.src=src;thumb.replaceChildren(img)}
    else thumb.innerHTML=ic('plus',16);
    $('[data-pick]',row).textContent=src?'更换':'选择';
    $('[data-remove]',row).hidden=!src;
   }
   submit.disabled=loading>0||(choice==='custom'&&!draft.idle);
   placeDialog();
  }
  function switchSkin(next){
   choice=next;msg.textContent='';
   for(const tab of $$('[data-choice]',form)){
    const on=tab.dataset.choice===choice;
    tab.classList.toggle('on',on);tab.setAttribute('aria-pressed',String(on));
   }
   for(const pane of $$('[data-page]',form))pane.hidden=pane.dataset.page!==choice;
   sync();
   update();
  }
  for(const tab of $$('[data-choice]',form))tab.onclick=()=>switchSkin(tab.dataset.choice);
  for(const button of tiles)button.onclick=()=>choose(button.dataset.moveId);
  for(const button of $$('[data-step]',form))button.onclick=()=>{
   const total=xhSequences[player.id].length;
   choose(player.id,(player.index+total+Number(button.dataset.step))%total);
  };
  for(const row of $$('.slotChoice',form)){
   const key=row.dataset.pose,input=$('input',row);
   $('.pickImage',row).onclick=$('[data-pick]',row).onclick=()=>input.click();
   $('[data-remove]',row).onclick=()=>{delete draft[key];msg.textContent='';update()};
   input.onchange=async()=>{
    const file=input.files[0];if(!file)return;
    input.value='';msg.textContent='';loading++;submit.disabled=true;
    try{draft[key]=await readPose(file)}
    catch{msg.textContent='无法读取这张图片，请选择有效的 PNG、GIF 或 WebP 文件。'}
    finally{loading--;if(form.isConnected)update()}
   };
  }
  form.onsubmit=async e=>{
   e.preventDefault();if(submit.disabled)return;
   changed=true;
   const current=++token,config={...draft,skin:choice};
   skin=choice;art=draft;
   closeDialog();refresh();

   try{const db=await store;if(!db)throw new Error();await db.write(config)}
   catch{if(current===token)notice('底栏形象仅在本次打开期间有效')}
  };
  switchSkin(skin);
 }
 stage.addEventListener('click',e=>{
  if(skin==='logo'){configure();return}
  if(!player||!e.detail){reply();return}
  clearTimeout(petTimer);
  // Give a double click a chance to summon Heixiu without petting first.
  if(e.detail===1)petTimer=setTimeout(()=>reply(),230);
 });
 stage.addEventListener('dblclick',e=>{
  if(!player)return;
  e.preventDefault();heixiu();
 });
 stage.addEventListener('contextmenu',e=>{e.preventDefault();configure()});
 stage.addEventListener('keydown',e=>{
  if(e.key==='F2'){e.preventDefault();configure();return}
  if(!player||e.repeat||e.ctrlKey||e.metaKey||e.altKey)return;
  if(e.key.toLowerCase()==='s'){e.preventDefault();clearTimeout(petTimer);sleeping?wake():nap()}
  if(e.key.toLowerCase()==='h'){e.preventDefault();heixiu()}
 });
 window.addEventListener('pointermove',e=>{
  activity();
  if(skin!=='logo'&&e.pointerType==='mouse')lastPoint={x:e.clientX,y:e.clientY};
 },{passive:true});
 for(const type of ['keydown','pointerdown','wheel']){
  window.addEventListener(type,activity,{passive:true});
 }
 const forget=()=>{lastPoint=null};
 document.documentElement.addEventListener('pointerleave',forget);
 window.addEventListener('blur',forget);
 new MutationObserver(refresh).observe(shade,{attributes:true,attributeFilter:['hidden']});
 document.addEventListener('visibilitychange',refresh);
 reducedMotion.addEventListener('change',()=>{if(skin==='custom')refresh()});
 apply({skin:'lxh'});
 store.then(db=>db?.read()).then(saved=>{if(saved&&!changed&&!panel)apply(saved)}).catch(()=>{});
 return {celebrate:()=>reply(true),activity(x,y){
  activity();
  if(skin!=='logo')lastPoint={x,y};
 }};
}
let companion;
