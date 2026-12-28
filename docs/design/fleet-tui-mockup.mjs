#!/usr/bin/env node
// Fleet TUI mockup. Run: node fleet-tui.mjs   (q quits, ? shows keys)
// Fleet TUI core: state -> cell grid, plus input. No I/O; frontends map theme tokens to colors.
const THEME={bg:'#0a0a0a',panel:'#141414',el:'#1e1e1e',sel:'#252a36',line:'#333333',tx:'#eeeeee',tx2:'#a8a8a8',tx3:'#6e6e6e',
 accent:'#829ff2',run:'#d6a04c',bad:'#e4716c',ok:'#69b582',inv:'#111111'};

const T=(id,s,title,o={})=>({id,s,title,size:'M',risk:'standard',p:50,tags:[],deps:0,...o});
const seed=()=>[
 T('T-0565','progress','Render Cancelled and Archived terminal lanes in the standalone board app',{p:70,owner:'fleet-worker',u:99}),
 T('T-0559','review','Provision OpenCode Desktop in the selected test VM for installed-panel GUI verification',{p:98,tags:['visual','gui','vm'],pr:472,ci:'pending',checks:[6,7],rv:'approved',u:98}),
 T('T-0554','ready','Redesign the plugin…',{p:96,tags:['visual','gui','design'],deps:2,u:97.5}),
 T('T-0557','ready','Clean host and fixture analyzer violations',{p:74,tags:['analyzer-cleanup'],deps:2,pr:473,ci:'ok',checks:[7,7],rv:'blocked',u:97}),
 T('T-0492','ready','Settings view: choose model and effort per role in GUI and TUI',{p:58,deps:5,pr:459,ci:'pending',rv:'pending',u:96}),
 T('T-0564','ready','Remove legacy plugin call acknowledgment and logging compatibility paths',{p:94,size:'S',deps:2,u:95}),
 T('T-0436','ready','TDD phase: show red/green phase on board card, GUI and TUI',{p:48,tags:['visual'],deps:4,pr:468,ci:'pending',rv:'blocked',u:94}),
 T('T-0563','ready','Remove remaining le…',{p:95,tags:['cleanup','gui'],deps:1,u:93.5}),
 T('T-0558','ready','Clean CommonJS GUI …',{p:50,u:93.2}),
 T('T-0569','backlog','Revise Fleet board design artifact for delivery review notes',{p:71,tags:['design','gui'],deps:1,u:93}),
 T('T-0568','backlog','Align installed-panel preflight failure wording in the TUI harness guide',{p:55,size:'XS',tags:['docs'],deps:1,u:92}),
 T('T-0358','backlog','Epic: oc-fleet design language and schema-driven UI foundation for GUI/TUI/board',{p:69,size:'L',u:91}),
 T('T-0259','backlog','Build a standalone cross-platform high-efficiency desktop app for the Fleet board',{p:75,size:'L',risk:'risky',verify:true,rounds:2,u:90}),
 T('T-0503','done','Consolidate the desktop GUI into one implementation and retire the duplicate',{p:89,tags:['gui','cleanup'],pr:476,ci:'ok',rv:'approved',u:89}),
 T('T-0567','done','Produce the Fleet board UI design artifact in the selected local design tool',{p:97,tags:['design','gui'],pr:475,ci:'ok',rv:'approved',u:88}),
 T('T-0566','done','Set up OpenPencil locally and the design-first UI workflow',{p:99,size:'S',tags:['design','tooling','gui'],pr:474,ci:'ok',rv:'approved',u:87}),
 T('T-0549','cancelled','Remove remaining hand-written analyzer suppressions and coverage exclusions',{p:92,tags:['analyzer-cleanup'],why:'Split into four file-disjoint slices: T-0550, T-0551, T-0552, T-0553.',u:86}),
 T('T-0463','cancelled','Enforce exactly one Fleet loop background session across engine restarts, model recovery, and host reloads',{p:100,tags:['bug'],why:'Duplicate umbrella of…',u:85}),
];
const LANES=[['progress','In progress','Active'],['review','Review','Review'],['blocked','Blocked','Blocked'],['ready','Ready','Ready'],['backlog','Backlog','Backlog'],['done','Done','Done'],['cancelled','Cancelled','Cancelled']];
const NAME=Object.fromEntries(LANES.map(l=>[l[0],l[1]]));
const BOARD=['backlog','ready','progress','review','blocked','done','cancelled'];
const GLYPH={backlog:['◌','tx3'],ready:['○','tx2'],progress:['◐','run'],review:['◕','accent'],blocked:['⊘','bad'],done:['●','ok'],cancelled:['✕','tx3']};

const CHECK=[
 ['Dec 26 22:16','Architect running · a1','run-20261226T2222Z-T-0557-a1. NEXT: Primary architect design for host/fixture analyzer cleanup using T-0555 inventory attachments.'],
 ['Dec 26 22:18','Architect running · a2','Scope split: host.js/init.js moved to T-0558 (depends on T-0557). NEXT: Architect a2 decision for refined scope.'],
 ['Dec 26 22:20','Architect decided · design','Clean fixture and coverage tooling under the pinned inventory profile. No exclusions, suppressions, rule disabling, or coverage weakening.'],
 ['Dec 27 19:05','Architect running · a4','Round-5 review BLOCK rework scope and expanded 23-file touches supersede a3. NEXT: Run fleet-architect a4.'],
 ['Dec 27 19:09','Architect needs decision · a4','Round-5 layout migration exceeds touches and overlaps T-0503. NEXT: Wait for T-0503, rebase fleet/T-0557, reconcile legacy Inbox removal, then run architect a5.']];
const ACT=[['Dec 27 19:09','review · fleet'],['Dec 27 18:57','submitted · worker'],['Dec 27 18:57','checkpoint · worker'],['Dec 27 18:45','checkpoint · worker'],['Dec 27 18:32','checkpoint · worker'],['Dec 27 18:31','session_attached · fleet'],['Dec 27 18:29','worktree_ready · fleet-worker'],['Dec 27 18:29','claimed · fleet-worker'],['Dec 27 11:47','refined · opencode'],['Dec 27 11:47','updated · opencode']];
const REVIEWS=[
 ['Blocked','primary','Round-4 rework still has legacy Inbox fixture paths, missing red/criterion map for HTTP change, source-literal CommonJS check, CI strict-lint enforcement gap, and build resolver exit-leak bugs.'],
 ['Approved with notes','primary','Approved round-3 analyzer cleanup at f91f37c; no S1/S2 blockers; VM outer artifact-copy and minor evidence notes remain advisory.'],
 ['Blocked','secondary','Typecheck regression and unscoped JS lint rule removal are S1; plus rebase conflict, provenance hash, external list, and strict-list omissions.'],
 ['Blocked','secondary','Strict analyzer config widens to all files and drops prior JS/TS rules, breaking CI lint gates; docs/scripts coverage gaps.']];
const CRIT=['Zero analyzer, type or format warnings under the strict profile; no suppressions or exclusions','Pinned upstream host is a reproducible dependency artifact with verified MIT provenance','SDK/Psychoscript contracts, CommonJS loading, import guard, tests and 100% coverage stay green','Host does not run browser, desktop or TUI','Targeted commands and exit codes recorded','Conventional commit, no trailers or internal metadata','Worktree clean'];
const FILES={'docs':['testing-tui-harness.md','testing-visual-regression.md'],'plugin':['eslint.config.js','package-lock.json','package.json','tsconfig.json'],'plugin/scripts':['coverage-merge.mjs'],'plugin/src':['tui-format.ts'],'plugin/test':['coverage-merge.test.ts','tui.test.tsx'],'plugin/test/e2e':['desktop-interaction.test.tsx','desktop-solid-board.test.tsx','desktop-workflow.test.tsx'],'plugin/test/e2e/fixtures':['fake-browser.cjs','plugin-host.js','socket-peer.ts','solid-board-host.tsx','tui-host.tsx'],'plugin/test/e2e/fixtures/opencode-host':['README.md','build.mjs','host-entry.jsx','host.d.ts','host.js','opencode-tui-host-2.5.1.tgz','slot-provider.jsx']};
const NFILES=Object.values(FILES).flat().length;

const len=s=>[...s].length;
const fit=(s,w)=>w<=0?'':len(s)<=w?s:[...s].slice(0,w-1).join('')+'…';
const clean=s=>s.replace(/[\u0000-\u001f\u007f-\u009f\u1100-\u115f\u2e80-\ua4cf\uac00-\ud7a3\uf900-\ufaff\uff00-\uff60]|[\ud800-\udfff]/g,'');
function wrap(s,w,max=99){
 const out=[];let cur='';
 for(let word of s.split(/\s+/)){
  while(len(word)>w){if(cur){out.push(cur);cur=''}out.push(word.slice(0,w));word=word.slice(w)}
  if(!cur)cur=word;else if(len(cur)+1+len(word)<=w)cur+=' '+word;else{out.push(cur);cur=word}
 }
 if(cur)out.push(cur);
 if(out.length>max){out.length=max;out[max-1]=fit(out[max-1]+'…',w)}
 return out;
}
const seg=(t,fg='tx',o={})=>({t,fg,...o});
const L=(segs=[],o={})=>({segs,...o});

function createApp(io={}){
 let tasks=seed(),W=92,H=40,g=[],hits=[],timers=[];
 const TOTAL={progress:1,review:1,blocked:0,ready:10,backlog:4,done:290,cancelled:26};
 const S={lane:null,view:'list',dense:false,q:'',typing:false,sort:'u',dir:-1,linked:true,local:{},tags:new Set(),risky:false,
  closed:new Set(['backlog','done','cancelled']),exp:new Set(),split:false,load:4,paused:false,tick:true,busy:false,spin:false,cur:'T-0565',open:null,hist:[],tab:0,focus:-1,
  scroll:0,dscroll:0,colScroll:{},follow:true,overlay:null,toast:null,hover:null,synced:'just now'};
 const redraw=()=>io.redraw&&io.redraw();
 const later=(ms,f)=>{timers.push(setTimeout(()=>{f();redraw()},ms))};
 const get=id=>tasks.find(t=>t.id===id);
 const filtering=()=>!!(S.q||S.tags.size||S.risky);
 const sortOf=s=>(!S.linked&&S.local[s])||[S.sort,S.dir];
 function visible(s){
  const q=S.q.toLowerCase(),[k,d]=sortOf(s);
  return tasks.filter(t=>t.s===s&&(!q||(t.id+' '+t.title+' '+t.tags.map(x=>'#'+x).join(' ')).toLowerCase().includes(q))
    &&(!S.tags.size||t.tags.some(x=>S.tags.has(x)))&&(!S.risky||t.risk==='risky'))
   .sort((a,b)=>d*(k==='id'?a.id.localeCompare(b.id):a[k]-b[k]));
 }
 const count=s=>filtering()?visible(s).length:TOTAL[s];

 /* ---- paint ---- */
 function put(x,y,t,fg='tx',bg,o={}){
  if(y<0||y>=H)return x;
  for(const ch of t){if(x>=W)break;if(x>=0){const c=g[y][x];c.ch=ch;c.fg=fg;if(bg)c.bg=bg;c.b=!!o.b;c.u=!!o.u}x++}
  return x;
 }
 function fill(x,y,w,h,bg){for(let j=Math.max(0,y);j<Math.min(H,y+h);j++)for(let i=Math.max(0,x);i<Math.min(W,x+w);i++)g[j][i]={ch:' ',fg:'tx',bg}}
 const hit=(x,y,w,fn,o={})=>hits.push({x,y,w,h:1,fn,...o});
 const over=(x,y,w)=>S.hover&&S.hover[1]===y&&S.hover[0]>=x&&S.hover[0]<x+w;
 function button(x,y,key,label,fn,solid){
  const w=len(label)+2+(key?len(key)+1:0),h=over(x,y,w);
  const bg=solid?(h?'tx2':'tx'):h?'el':undefined,fg=solid?'inv':'tx';
  let cx=put(x,y,' ',fg,bg);
  if(key)cx=put(cx,y,key+' ',solid?'inv':'accent',bg,{b:true});
  cx=put(cx,y,label+' ',solid?'inv':h?'tx':'tx2',bg,{b:solid});
  hit(x,y,w,fn);return cx;
 }
 function line(l,x,y,w){
  const h=l.fn&&over(x,y,w);
  if(l.bg||h){fill(x,y,w,1,l.bg||'el')}
  let cx=x;const rw=(l.right||[]).reduce((n,s)=>n+len(s.t),0),lim=x+w-(rw?rw+1:0);
  if(l.fn)hit(x,y,w,l.fn,{ctx:l.ctx});
  for(const s of l.segs){
   if(!s.t)continue;
   const t=fit(s.t,lim-cx);if(!t)break;
   const sh=s.fn&&(over(cx,y,len(t))||s.focused);
   const nx=put(cx,y,t,s.fg,sh?'sel':s.bg,{b:s.b,u:sh});
   if(s.fn)hit(cx,y,nx-cx,s.fn);cx=nx;
  }
  let rx=x+w-rw;for(const s of l.right||[])rx=put(rx,y,s.t,s.fg,undefined,{b:s.b});
 }

 /* ---- model helpers ---- */
 function stages(t){
  const done=t.s==='done';
  return [
   ['Work',done||t.pr?'ok':t.s==='progress'?'run':null,done||t.pr?'Submitted':t.s==='progress'?(t.owner||'fleet-worker'):'Not started'],
   ['CI',done||t.ci==='ok'?'ok':t.ci==='pending'?'run':null,t.checks?`${t.checks[0]}/${t.checks[1]} passing`:t.ci==='ok'?'Passing':t.ci?'Pending':'—'],
   ['Review',done?'ok':t.rv==='blocked'?'bad':t.s==='review'?'accent':t.rv==='approved'?'ok':t.rv?'run':null,t.rv==='blocked'?'Blocked':t.rv==='approved'?'Approved':t.rv?'Pending':'—'],
   ['Merge',done?'ok':null,done?'Integrated':t.id==='T-0557'?'Mergeable':'—']];
 }
 const rail=t=>stages(t).flatMap(([,c],i)=>[seg(c?'━':'─',c||'tx3'),seg(i<3?' ':'  ')]);
 function bits(t){
  const b=[];
  if(t.pr||t.s==='progress')b.push(...rail(t));
  if(t.pr)b.push(seg(`#${t.pr}  `,'tx3'));
  if(t.s!=='done'){
   if(t.rv==='blocked')b.push(seg('review blocked  ','bad'));
   else if(t.s==='progress')b.push(seg((t.owner||'fleet-worker')+'  ','run'));
   else if(t.ci==='pending')b.push(seg(t.checks?`CI ${t.checks[0]}/${t.checks[1]}  `:'CI pending  ','run'));
   if(t.s==='review'&&t.rv==='approved')b.push(seg('approved  ','accent'));
   if(t.deps)b.push(seg(`${t.deps} dep${t.deps>1?'s':''}  `,'tx3'));
  }
  if(t.risk==='risky')b.push(seg('risky  ','bad'));
  if(t.verify)b.push(seg('verify required  ','run'));
  b.push(seg(t.tags.map(x=>'#'+x).join(' '),'tx3'));
  return b;
 }

 /* ---- actions ---- */
 function toast(msg,undo){const id=Symbol();S.toast={msg,undo,id};later(4200,()=>{if(S.toast&&S.toast.id===id)S.toast=null})}
 const copy=v=>{io.copy&&io.copy(v);toast('Copied '+v)};
 const openPR=t=>t&&t.pr?toast(`Would open github.com/mmabdpr/oc-fleet/pull/${t.pr}`):toast('No pull request on this task');
 function open(id,push){if(!get(id))return;if(push&&S.open&&S.open!==id)S.hist.push(S.open);S.open=id;S.cur=id;S.dscroll=0;S.tab=0;S.focus=-1}
 function back(){if(S.hist.length){open(S.hist.pop())}else{S.open=null;S.follow=true}}
 function tick(){
  if(S.busy||!S.tick)return toast('Nothing is waiting for a tick');
  S.busy=true;
  later(900,()=>{
   const before=tasks.map(t=>({...t})),load=S.load,tot={...TOTAL};
   for(const id of ['T-0564','T-0554']){const t=get(id);if(t&&t.s==='ready'){t.s='progress';t.owner='fleet-worker';TOTAL.ready--;TOTAL.progress++;S.load++}}
   S.busy=false;S.tick=false;
   toast('Started T-0564 and T-0554 (simulated)',()=>{tasks=before;Object.assign(TOTAL,tot);S.load=load;S.tick=true});
  });
 }
 const pause=()=>{S.paused=!S.paused;toast(S.paused?'Loop paused':'Loop resumed')};
 const refresh=()=>{S.spin=true;later(700,()=>{S.spin=false;S.synced='just now';toast('Board refreshed')})};
 const setView=v=>{S.view=v;S.follow=true;S.scroll=0;if(!get(S.cur))S.cur='T-0565'};
 const toggleGroup=k=>{S.follow=true;if(S.closed.has(k)){S.closed.delete(k);const f=visible(k)[0];if(f)S.cur=f.id}else{S.closed.add(k);S.cur='lane:'+k}};
 const menu=(title,items,keep)=>{S.overlay={type:'menu',title,items,i:0,keep}};
 const restart=()=>{S.overlay={type:'confirm',title:'Restart the Fleet loop?',body:'The background loop session is replaced. Tasks stay where they are.',ok:'Restart loop',fn:()=>{S.paused=false;toast('Loop restarted')}}};
 const addTask=()=>{S.overlay={type:'form',f:0,title:'',desc:'',size:2,p:'50',err:''}};
 const taskMenu=id=>{const t=get(id);if(!t)return toast('Select a task first');menu(id,[
  ['Open','↵',()=>open(id)],['Copy ID','y',()=>copy(id)],['Copy branch name','b',()=>copy('fleet/'+id)],
  ['Open pull request','o',()=>openPR(t)],['Task actions…','a',()=>toast('Opens your existing task actions for '+id)]])};
 function sortMenu(lane){
  const [k,d]=lane?sortOf(lane):[S.sort,S.dir];
  const set=(k,d)=>{if(lane)S.local[lane]=[k,d];else{S.sort=k;S.dir=d;S.local={}}};
  const m=b=>b?'✓ ':'  ';
  menu(lane?'Sort '+NAME[lane]:'Sort',[
   ...[['u','Last changed','1'],['id','ID','2'],['p','Priority','3']].map(([v,n,key])=>[m(k===v)+n,key,()=>set(v,d)]),
   [m(d<0)+'Descending','d',()=>set(k,-1)],[m(d>0)+'Ascending','a',()=>set(k,1)],
   ...(lane?[]:[[m(S.linked)+'Same sort in every lane','l',()=>{S.linked=!S.linked;S.local={};toast(S.linked?'Lanes sort together':'Press S to sort the selected lane on its own')}]])]);
 }
 function filterMenu(i=0){
  const tags=[...new Set(tasks.flatMap(t=>t.tags))].sort(),m=b=>b?'✓ ':'  ';
  menu('Filter',[...tags.map(x=>[m(S.tags.has(x))+'#'+x,'',()=>S.tags.has(x)?S.tags.delete(x):S.tags.add(x)]),
   [m(S.risky)+'Risky only','!',()=>{S.risky=!S.risky}],['  Clear filters','x',()=>{S.tags.clear();S.risky=false;S.q=''}]],n=>filterMenu(n));
  S.overlay.i=i;
 }
 function commands(){
  return [['Loop','Run tick','t',tick],['Loop',S.paused?'Resume loop':'Pause loop','p',pause],['Loop','Restart loop','R',restart],['Loop','Open loop','',()=>toast('Opens the loop session')],
   ['Fleet','Add task','c',addTask],['Fleet','Refresh board','r',refresh],['Fleet','Workspace context','',()=>toast('Opens workspace context')],['Fleet','Orchestrator','',()=>toast('Opens the orchestrator')],
   ['Fleet','Task actions','a',()=>taskMenu(S.cur)],['Fleet','Open rules panel','',()=>toast('Opens the rules panel')],['Fleet','Project rules','',()=>toast('Opens project rules')],
   ['View','Toggle list / board','v',()=>setView(S.view==='list'?'board':'list')],['View','Toggle row spacing','d',()=>{S.dense=!S.dense;S.follow=true}],['View','Toggle split view','|',()=>{S.split=!S.split;if(S.split&&W<140)toast('Split view needs at least 140 columns')}],['View','About: plugin 0.8.23, engine 0.8.1, protocol 12','',()=>{}],['View','Keyboard help','?',help],['View','Close board','q',()=>io.quit&&io.quit()],
   ...tasks.map(t=>['Tasks',t.id+'  '+t.title,'',()=>open(t.id)])];
 }
 const palette=()=>{S.overlay={type:'palette',q:'',i:0}};
 const help=()=>{S.overlay={type:'help'}};
 const matches=q=>commands().filter(c=>q?c[1].toLowerCase().includes(q.toLowerCase()):c[0]!=='Tasks');

 /* ---- layout ---- */
 // One centered column: wide terminals get margins, not more columns of metadata.
 const column=()=>{const w=Math.min(W-4,100);return {x:Math.floor((W-w)/2),w}};
 const splitOn=()=>S.split&&W>=140&&S.view==='list';
 function header(x,w){
  let e=put(x+2,1,'oc-fleet','tx',undefined,{b:true})+3;
  const lbl=S.paused?'○ paused':'● running';
  put(e,1,lbl,S.paused?'run':'tx3');
  if(!S.paused)put(e,1,'●','ok');
  hit(e,1,len(lbl),()=>menu('Loop',[['Run tick','t',tick],[S.paused?'Resume':'Pause','p',pause],['Restart loop…','R',restart],['Open loop session','o',()=>toast('Opens the loop session')]]));
  const load=S.load+' of 7 busy',lx=x+w-len(load);
  put(lx,1,load,'tx3');
  hit(lx,1,len(load),()=>menu('Capacity 7 (auto)',[['CPU           14','',()=>{}],['Memory        36.0 GB','',()=>{}],['Free disk     313.8 GB','',()=>{}],['Tracked files 821','',()=>{}]]));
 }
 // A single context line: filter input, active filters, paused, or the tick prompt. Never more than one.
 function context(x,w,y){
  const cx=x+2;
  if(S.typing||S.q){
   let e=put(cx,y,'/ ','accent');e=put(e,y,S.q,'tx');if(S.typing)put(e,y,'▏','accent');
   put(x+w-9,y,'esc clear','tx3');hit(x,y,w,()=>{S.typing=true});
  }else if(S.tags.size||S.risky){
   put(cx,y,fit('Showing '+[...[...S.tags].map(t=>'#'+t),...(S.risky?['risky']:[])].join(' '),w-16),'tx2');put(x+w-9,y,'esc clear','tx3');
  }else if(S.busy){put(cx,y,'Running tick…','tx2')}
  else if(S.paused){let e=put(cx,y,'Loop paused. Press ','tx2');e=put(e,y,'p','accent',undefined,{b:true});put(e,y,' to resume.','tx2');hit(cx,y,w-4,pause)}
  else if(S.tick){let e=put(cx,y,'2 ready tasks can start. Press ','tx2');e=put(e,y,'t','accent',undefined,{b:true});put(e,y,'.','tx2');hit(cx,y,e-cx+1,tick)}
 }

 /* ---- list ---- */
 // The only status a row may show: the one thing you would act on or wait for.
 function note(t){
  if(t.s==='done'||t.s==='cancelled')return null;
  if(t.rv==='blocked')return ['review blocked','bad'];
  if(t.s==='progress')return [t.owner||'fleet-worker','run'];
  if(t.ci==='pending')return [t.checks?`CI ${t.checks[0]}/${t.checks[1]}`:'CI pending','run'];
  if(t.risk==='risky')return ['risky','bad'];
  return null;
 }
 function listLines(){
  const out=[];
  for(const [k,n] of LANES){
   const c=count(k);if(!c)continue;
   const closed=S.closed.has(k)&&!filtering(),items=visible(k),key='lane:'+k;
   if(closed){
    const on=S.cur===key;
    out.push(L([seg(on?'▌ ':'  ','accent'),seg('▸  ','tx3'),seg(n,on?'tx':'tx2'),seg('  '+c,'tx3')],{item:key,bg:on?'sel':undefined,fn:()=>toggleGroup(k),closed:true}));
    continue;
   }
   if(out.length&&out.at(-1).closed)out.push(L());
   out.push(L([seg('  '),seg(n,'tx',{b:true}),seg('  '+c,'tx3')],{fn:()=>toggleGroup(k)}),L());
   for(const t of items){
    const on=S.cur===t.id,[gl,gc]=GLYPH[t.s],nt=note(t);
    out.push(L([seg(on?'▌ ':'  ','accent'),seg(gl+'  ',gc),seg(t.id+'   ',on?'accent':'tx3'),seg(t.title,on?'tx':'tx2',{b:on})],
     {item:t.id,bg:on?'sel':undefined,fn:()=>open(t.id),ctx:()=>{S.cur=t.id;taskMenu(t.id)},right:nt?[seg('   '+nt[0]+'  ',nt[1])]:[]}));
    if(!S.dense)out.push(L());
   }
   const rest=filtering()?0:TOTAL[k]-items.length;
   if(rest>0)out.push(L([seg('     '+rest+' more','tx3')]));
   if(rest>0||S.dense)out.push(L());
  }
  if(!out.length)out.push(L([seg('  No tasks match. Press esc to clear.','tx3')]));
  return out;
 }
 function scroller(lines,x,y,w,h,off,follow){
  const max=Math.max(0,lines.length-h);
  if(follow){const a=lines.findIndex(l=>l.item===S.cur);if(a>=0){let b=a;while(lines[b+1]&&lines[b+1].item===S.cur)b++;
   if(a-2<off)off=a-2;if(b+1>=off+h)off=b-h+2}}
  off=Math.max(0,Math.min(max,off));
  for(let i=0;i<h&&lines[off+i];i++)line(lines[off+i],x,y+i,w);
  if(off<max)put(x+w-1,y+h-1,'↓','tx3');
  if(off>0)put(x+w-1,y,'↑','tx3');
  return off;
 }
 // Everything the row leaves out, for the selected task only, in a fixed place so nothing jumps.
 function peek(x,w,y){
  const t=get(S.cur);if(!t)return;
  put(x+2,y,'─'.repeat(w-4),'line');
  const facts=['P'+t.p,'size '+t.size,...(t.pr?['PR #'+t.pr]:[]),...(t.deps?[t.deps+(t.deps>1?' dependencies':' dependency')]:[]),...(t.risk==='risky'?['risky']:[]),...(t.verify?['verify required']:[])];
  put(x+2,y+1,fit(facts.join('   '),w-4),'tx2');
  const more=t.why||t.tags.map(z=>'#'+z).join(' ');
  put(x+2,y+2,fit(more,w-4),'tx3');
 }

 /* ---- board ---- */
 function board(x,y,w,h){
  const keys=BOARD.filter(k=>!(S.closed.has(k)&&k!=='backlog'&&!filtering())&&count(k));
  if(!keys.length){put(x+2,y,'No tasks match. Press esc to clear.','tx3');return}
  const n=Math.max(1,Math.min(keys.length,Math.floor(w/34)));
  const curT=get(S.cur),ci=Math.max(0,keys.indexOf(curT&&curT.s));
  S.first=Math.max(0,Math.min(S.first||0,keys.length-n));
  if(S.follow){if(ci<S.first)S.first=ci;if(ci>=S.first+n)S.first=ci-n+1}
  const cw=Math.floor(w/n);
  keys.slice(S.first,S.first+n).forEach((k,i)=>{
   const cx=x+i*cw,ww=cw-3;
   let e=put(cx+2,y,NAME[k],'tx',undefined,{b:true});put(e+2,y,String(count(k)),'tx3');
   const lines=[];
   for(const t of visible(k)){
    const on=S.cur===t.id,o={bg:on?'sel':undefined,item:t.id,fn:()=>open(t.id),ctx:()=>{S.cur=t.id;taskMenu(t.id)}},m=seg(on?'▌ ':'  ','accent'),nt=note(t);
    for(const s of wrap(t.title,ww-3,2))lines.push(L([m,seg(s,on?'tx':'tx2',{b:on})],o));
    lines.push(L([m,seg(t.id,on?'accent':'tx3'),...(nt?[seg('   '+nt[0],nt[1])]:[])],o),L());
   }
   const rest=filtering()?0:TOTAL[k]-visible(k).length;
   if(rest>0)lines.push(L([seg('  '+rest+' more','tx3')]));
   S.colScroll[k]=scroller(lines,cx,y+2,ww,h-2,S.colScroll[k]||0,S.follow&&curT&&curT.s===k);
  });
  if(S.first>0)put(x,y,'‹','accent');
  if(S.first+n<keys.length)put(x+w-1,y,'›','accent');
  S.cols={x,cw,keys:keys.slice(S.first,S.first+n)};
 }

 /* ---- detail ---- */
 const flip=k=>()=>{S.exp.has(k)?S.exp.delete(k):S.exp.add(k)};
 function detail(x,y,w,h){
  const t=get(S.open||S.cur);if(!t)return;
  const full=t.id==='T-0557',iw=w-4,head=[],nt=note(t);
  const row=(segs,o)=>head.push(L([seg('  '),...segs],o)),gap=()=>head.push(L());
  row([seg(S.open?'‹ esc    ':'','accent',S.open?{fn:back}:{}),seg(t.id,'tx3',{fn:()=>copy(t.id)})]);
  gap();
  for(const s of wrap(t.title,iw,3))row([seg(s,'tx',{b:true})]);
  row([seg(NAME[t.s],'tx3'),...(nt?[seg('   '+nt[0],nt[1])]:[]),...(t.pr?[seg('   PR #'+t.pr,'tx3',{fn:()=>openPR(t)})]:[])]);
  gap();
  if(t.s!=='cancelled'){
   const mark={ok:'✓',bad:'✕',run:'◐',accent:'◕'};
   row(stages(t).flatMap(([n,c])=>[seg((c?mark[c]:'·')+' ',c||'tx3'),seg(n+'     ',c?'tx2':'tx3')]));
   gap();
  }
  const next=full&&t.s==='ready'?['T-0503 has landed. Rebase, then run architect a5.','n','run architect']
   :t.s==='review'&&t.rv==='approved'?['Approved. Waiting for CI to finish.','o','open PR']:t.why?[t.why]:null;
  if(next){
   for(const s of wrap(next[0],iw,3))row([seg(s,'tx')]);
   if(next[1])row([seg(next[1],'accent',{b:true}),seg('  '+next[2],'tx2')],{fn:()=>next[1]==='n'?toast('Would record ARCHITECT RUNNING a5 and launch it'):openPR(t)});
   gap();
  }
  head.slice(0,h-4).forEach((l,i)=>line(l,x,y+i,w));
  const ty=y+Math.min(head.length,h-4);let tx=x+2;
  ['Overview','Reviews','Activity','Files'].forEach((n,i)=>{const on=S.tab===i;if(tx+len(n)>x+w)return;
   put(tx,ty,n,on?'tx':'tx3',undefined,{b:on});if(on)put(tx,ty+1,'─'.repeat(len(n)),'accent');hit(tx,ty,len(n),()=>{S.tab=i;S.dscroll=0;S.focus=-1});tx+=len(n)+4});

  const body=[];
  const B=(segs,o)=>body.push(L([seg('  '),...segs],o)),G=()=>body.push(L());
  const P=(s,fg='tx2',ind=0)=>wrap(s,Math.min(iw,76)-ind).forEach(z=>B([seg(' '.repeat(ind)+z,fg)]));
  const H=s=>{G();B([seg(s,'tx',{b:true})]);G()};
  const fold=(k,label,extra='')=>{B([seg((S.exp.has(k)?'▾ ':'▸ '),'tx3'),seg(label,'tx2',{fn:flip(k)}),seg(extra,'tx3')],{fn:flip(k)});return S.exp.has(k)};
  if(!full){G();if(t.tags.length)P(t.tags.map(z=>'#'+z).join(' '),'tx3');P(`P${t.p}   size ${t.size}   ${t.risk} risk`);G();P('Full detail is mocked for T-0557 only.','tx3');B([seg('Open T-0557','accent',{fn:()=>open('T-0557',true)})])}
  else if(S.tab===0){
   G();P('Added a dependency on T-0503, which retires the legacy Inbox code. Once it lands: rebase, reconcile the migration, and get a fresh architect decision.');
   H('Dependencies');
   for(const [id,title] of [['T-0503',get('T-0503').title],['T-0555','Inventory TypeScript and JavaScript analyzer diagnostics']])
    B([seg('✓ ','ok'),seg(id,'accent',{fn:()=>get(id)?open(id,true):toast('Not captured in this mockup')}),seg('   '+title,'tx2')]);
   G();
   if(fold('crit','Acceptance criteria','   '+CRIT.length))for(const c of CRIT){G();P(c,'tx2',2)}
   G();
   if(fold('props','Properties'))for(const [k,v] of [['Priority','P74'],['Size','M'],['Risk','standard'],['Parent','T-0519'],['Attempts','2'],['Updated','today 19:09'],['Head','7d2451574923'],['Branch','fleet/T-0557']])B([seg('  '+k.padEnd(12),'tx3'),seg(v,'tx2',k==='Branch'||k==='Head'?{fn:()=>copy(v)}:{})]);
  }else if(S.tab===1){
   REVIEWS.forEach(([v,who,txt],i)=>{G();const k='rev'+i;
    if(i===0){B([seg(v,v==='Blocked'?'bad':'ok',{b:true}),seg('   '+who+', latest','tx3')]);G();P(txt)}
    else if(fold(k,v,'   '+who)){G();P(txt,'tx2',2)}});
  }else if(S.tab===2){
   CHECK.slice().reverse().forEach(([when,title,text],i)=>{G();
    if(i===0){B([seg(title,'tx',{b:true}),seg('   '+when,'tx3')]);G();P(text)}
    else if(fold('chk'+i,title,'   '+when)){G();P(text,'tx2',2)}});
   G();if(fold('ev','Event log','   '+ACT.length)){G();for(const [when,e] of ACT)B([seg('  '+when+'   ','tx3'),seg(e,'tx2')])}
  }else{
   G();for(const [d,fs] of Object.entries(FILES)){if(fold('dir:'+d,d+'/','   '+fs.length))fs.forEach(f=>B([seg('    '+f,'tx2')]));G()}
   B([seg(NFILES+' files, plus 1 attachment','tx3')]);
  }
  const bh=y+h-(ty+2);
  S.links=[];body.forEach((l,i)=>l.segs.forEach(s=>{if(s.fn)S.links.push({s,i})}));
  if(S.focus>=S.links.length)S.focus=-1;
  if(S.focus>=0){const k=S.links[S.focus];k.s.focused=true;if(k.i<S.dscroll)S.dscroll=k.i;if(k.i>=S.dscroll+bh)S.dscroll=k.i-bh+1}
  if(bh>0)S.dscroll=scroller(body,x,ty+2,w,bh,S.dscroll,false);
 }

 /* ---- overlays ---- */
 function box(bw,bh,title){
  bw=Math.min(bw,W-4);bh=Math.min(bh,H-2);const x=Math.floor((W-bw)/2),y=Math.max(1,Math.floor((H-bh)/3));
  fill(x,y,bw,bh,'el');
  put(x,y,'╭'+'─'.repeat(bw-2)+'╮','line','el');put(x,y+bh-1,'╰'+'─'.repeat(bw-2)+'╯','line','el');
  for(let j=1;j<bh-1;j++){put(x,y+j,'│','line','el');put(x+bw-1,y+j,'│','line','el')}
  if(title)put(x+2,y,' '+title+' ','tx','el',{b:true});
  return {x,y,w:bw,h:bh};
 }
 function overlay(){
  const o=S.overlay;
  for(const row of g)for(const c of row){c.fg=c.fg==='tx'?'tx3':'line';if(c.bg!=='bg')c.bg='panel'}
  hits=[];
  if(o.type==='menu'){
   const b=box(Math.max(34,...o.items.map(i=>len(i[0])+10)),o.items.length+2,o.title),vis=b.h-2,off=Math.max(0,o.i-vis+1);
   o.items.slice(off,off+vis).forEach(([n,k],j)=>{const i=off+j,yy=b.y+1+j,on=i===o.i;if(on)fill(b.x+1,yy,b.w-2,1,'sel');
    put(b.x+2,yy,fit(n,b.w-8),'tx',on?'sel':'el');put(b.x+b.w-3-len(k),yy,k,'tx3',on?'sel':'el');hit(b.x+1,yy,b.w-2,()=>pick(i))});
  }else if(o.type==='palette'){
   const list=matches(o.q);o.i=Math.max(0,Math.min(o.i,list.length-1));
   const b=box(72,Math.min(22,H-4),'Actions and tasks');
   let e=put(b.x+2,b.y+1,'› ','accent','el');e=put(e,b.y+1,o.q,'tx','el');put(e,b.y+1,'▏','accent','el');
   if(!o.q)put(e+2,b.y+1,'type to search','tx3','el');
   put(b.x+1,b.y+2,'─'.repeat(b.w-2),'line','el');
   const lines=[];let grp='';
   list.forEach((c,i)=>{if(c[0]!==grp){grp=c[0];lines.push({h:grp})}lines.push({c,i})});
   const vis=b.h-4,at=lines.findIndex(l=>l.i===o.i),off=Math.max(0,Math.min(at-vis+2,lines.length-vis));
   lines.slice(off,off+vis).forEach((l,j)=>{const yy=b.y+3+j;if(l.h)return put(b.x+2,yy,l.h,'tx3','el');const on=l.i===o.i,bg=on?'sel':'el';
    if(on)fill(b.x+1,yy,b.w-2,1,'sel');put(b.x+3,yy,fit(l.c[1],b.w-10),'tx',bg);put(b.x+b.w-3-len(l.c[2]),yy,l.c[2],'tx3',bg);hit(b.x+1,yy,b.w-2,()=>{S.overlay=null;l.c[3]()})});
   if(!list.length)put(b.x+3,b.y+3,'No matches','tx3','el');
  }else if(o.type==='confirm'){
   const bw=Math.min(62,W-4),body=wrap(o.body,bw-4),b=box(bw,body.length+5,o.title);
   body.forEach((s,i)=>put(b.x+2,b.y+1+i,s,'tx2','el'));
   const by=b.y+b.h-2;button(b.x+b.w-len(o.ok)-6,by,'↵',o.ok,()=>{S.overlay=null;o.fn()},true);button(b.x+b.w-len(o.ok)-19,by,'esc','cancel',()=>{S.overlay=null});
  }else if(o.type==='form'){
   const b=box(72,15,'New task'),iw=b.w-4,x=b.x+2;
   const field=(i,y,label,val,ph,rows)=>{put(x,y,label,o.f===i?'accent':'tx3','el');fill(x,y+1,iw,rows,'panel');
    const ws=val?wrap(val,iw-3):[];const shown=ws.slice(-rows);shown.forEach((s,j)=>put(x+1,y+1+j,s,'tx','panel'));
    if(!val)put(x+2,y+1,fit(ph,iw-3),'tx3','panel');
    if(o.f===i)put(x+1+(shown.length?len(shown.at(-1))+(/\s$/.test(val)?1:0):0),y+Math.max(1,shown.length),'▏','accent','panel');
    for(let j=0;j<rows;j++)hit(x,y+1+j,iw,()=>{o.f=i})};
   field(0,b.y+1,'Title',o.title,'What needs doing?',1);
   field(1,b.y+3,'Description',o.desc,'What should be done, and how will you know it is done?',3);
   put(x,b.y+8,'Size',o.f===2?'accent':'tx3','el');let sx=x+6;['XS','S','M','L'].forEach((s,i)=>{const on=o.size===i;const e=put(sx,b.y+8,` ${s} `,on?'inv':'tx2',on?'tx':'el',{b:on});hit(sx,b.y+8,e-sx,()=>{o.size=i;o.f=2});sx=e+1});
   put(x,b.y+10,'Priority',o.f===3?'accent':'tx3','el');put(x+10,b.y+10,' '+o.p.padEnd(3)+(o.f===3?'▏':' '),'tx','panel');hit(x+10,b.y+10,6,()=>{o.f=3});
   put(x,b.y+12,o.err,'bad','el');button(b.x+b.w-22,b.y+12,'^s','add to backlog',create,true);put(x,b.y+13,'tab next field · ←→ size · esc cancel','tx3','el');
  }else if(o.type==='help'){
   const keys=[['↑↓ j k','move / scroll'],['←→ h l','section or tab'],['↵','open'],['esc','back, close'],['[ ]','previous / next task'],['tab','next link in detail'],['1-4','detail tabs'],['/','filter'],['f  s  S','filter, sort, sort lane'],['v  d  |','board, spacing, split'],['t  p  R','tick, pause, restart'],['c  r','add task, refresh'],['a','task actions'],['y  o','copy ID, open PR'],['u','undo'],['^k  :','all actions'],['q','close']];
   const b=box(50,keys.length+2,'Keys');keys.slice(0,b.h-2).forEach(([k,d],i)=>{put(b.x+2,b.y+1+i,k,'accent','el');put(b.x+14,b.y+1+i,d,'tx2','el')});
  }
 }
 function pick(i){const o=S.overlay,it=o.items[i];if(!it)return;S.overlay=null;it[2]();if(o.keep&&i<o.items.length-1&&!S.overlay)o.keep(i)}
 function create(){
  const o=S.overlay,title=o.title.trim();if(!title){o.err='Add a title';o.f=0;return}
  const id='T-0'+(Math.max(...tasks.map(t=>+t.id.slice(2)))+1);
  tasks.push(T(id,'backlog',title,{size:['XS','S','M','L'][o.size],p:Math.min(100,+o.p||0),u:100+tasks.length}));TOTAL.backlog++;
  S.overlay=null;S.cur=id;S.closed.delete('backlog');S.view='list';S.open=null;S.follow=true;
  toast(id+' added to backlog',()=>{tasks=tasks.filter(t=>t.id!==id);TOTAL.backlog--});
 }

 /* ---- frame ---- */
 function render(w,h){
  W=Math.max(50,w);H=Math.max(16,h);hits=[];
  g=Array.from({length:H},()=>Array.from({length:W},()=>({ch:' ',fg:'tx',bg:'bg'})));
  const col=column(),split=splitOn(),short=H<28;
  const full=S.view==='board'&&!S.open;
  const x=full||split?2:col.x,wd=full||split?W-4:col.w;
  header(x,wd);
  const foot=H-2;
  if(S.open&&!split)detail(col.x,3,col.w,foot-4);
  else{
   context(x,wd,3);
   const y=S.typing||S.q||S.tags.size||S.risky||S.busy||S.paused||S.tick?5:3;
   const showPeek=!short&&!split&&S.view==='list'&&get(S.cur);
   const bh=(showPeek?foot-5:foot-1)-y;
   if(S.view==='board')board(x,y,wd,foot-1-y);
   else{
    const lw=split?Math.floor(wd*.52):wd;
    S.scroll=scroller(listLines(),x,y,lw,bh,S.scroll,S.follow);
    if(split){for(let j=y;j<foot-1;j++)put(x+lw+2,j,'│','line');detail(x+lw+4,y,wd-lw-4,foot-1-y)}
    else if(showPeek)peek(x,wd,foot-4);
   }
  }
  if(S.toast){let e=put(x+2,foot,fit(S.toast.msg,wd-14),'tx');if(S.toast.undo)button(e+2,foot,'u','undo',undo)}
  else{
   let e=x+2;
   for(const [k,d,f] of [...(S.open?[['esc','back',back],['←→','section'],['tab','select']]:[['↵','open',()=>get(S.cur)&&open(S.cur)]]),['^k','actions',palette],['?','keys',help]]){
    const a=e;e=put(e,foot,k+' ','tx2');e=put(e,foot,d,'tx3');if(f)hit(a,foot,e-a,f);e+=4}
  }
  if(S.overlay)overlay();
  return g;
 }
 function undo(){if(S.toast&&S.toast.undo){S.toast.undo();S.toast=null}}

 /* ---- input ---- */
 const stops=()=>{
  if(S.view==='board'){const t=get(S.cur);return t?visible(t.s).map(z=>z.id):[]}
  return [...new Set(listLines().map(l=>l.item).filter(Boolean))];
 };
 function move(n){
  let ids=stops();
  if(!ids.length&&S.view==='board')ids=BOARD.flatMap(k=>visible(k).map(t=>t.id));
  if(!ids.length)return;
  const i=ids.indexOf(S.cur);S.cur=ids[i<0?0:Math.max(0,Math.min(ids.length-1,i+n))];S.follow=true;
 }
 // Left and right jump between sections (list) or columns (board).
 function jump(n){
  S.follow=true;
  if(S.view==='board'){const t=get(S.cur),keys=(S.cols?BOARD.filter(k=>visible(k).length&&(!S.closed.has(k)||k==='backlog')):[]);if(!keys.length)return;
   const row=t?visible(t.s).findIndex(z=>z.id===t.id):0,v=visible(keys[Math.max(0,Math.min(keys.length-1,(t?keys.indexOf(t.s):0)+n))]);S.cur=v[Math.max(0,Math.min(row,v.length-1))].id;return}
  const ids=stops(),sec=id=>id.startsWith('lane:')?id.slice(5):get(id)?.s;
  const firsts=ids.filter((id,i)=>i===0||sec(id)!==sec(ids[i-1]));if(!firsts.length)return;
  const i=firsts.findIndex(id=>sec(id)===sec(S.cur||firsts[0]));S.cur=firsts[Math.max(0,Math.min(firsts.length-1,(i<0?0:i)+n))];
 }
 function step(n){const ids=stops().filter(id=>get(id)),i=ids.indexOf(S.open),id=ids[Math.max(0,Math.min(ids.length-1,i+n))];if(id){const tab=S.tab;open(id);S.tab=tab}}
 function key(k){
  const o=S.overlay,ch=[...k].length===1?k:null;
  if(k==='ctrl+c')return io.quit&&io.quit();
  if(o){
   if(k==='esc'){S.overlay=null;return}
   if(o.type==='menu'){
    if(k==='up'||k==='k')o.i=(o.i+o.items.length-1)%o.items.length;else if(k==='down'||k==='j')o.i=(o.i+1)%o.items.length;
    else if(k==='enter'||k===' ')pick(o.i);else{const i=o.items.findIndex(it=>it[1]===k);if(i>=0)pick(i)}
   }else if(o.type==='palette'){
    if(k==='up')o.i--;else if(k==='down')o.i++;else if(k==='enter'){const c=matches(o.q)[o.i];if(c){S.overlay=null;c[3]()}}
    else if(k==='backspace'){o.q=o.q.slice(0,-1);o.i=0}else if(k==='ctrl+k')S.overlay=null;else if(ch){o.q+=clean(ch);o.i=0}
   }else if(o.type==='confirm'){if(k==='enter'){S.overlay=null;o.fn()}}
   else if(o.type==='form'){
    const name=['title','desc',null,'p'][o.f];
    if(k==='tab'||k==='down')o.f=(o.f+1)%4;else if(k==='shift+tab'||k==='up')o.f=(o.f+3)%4;
    else if(k==='ctrl+s'||(k==='enter'&&o.f!==1))create();else if(k==='enter')o.desc+=' ';
    else if(o.f===2){if(k==='left')o.size=Math.max(0,o.size-1);if(k==='right')o.size=Math.min(3,o.size+1)}
    else if(k==='backspace')o[name]=o[name].slice(0,-1);
    else if(ch){if(name==='p'){if(/\d/.test(ch))o.p=(o.p+ch).slice(-3)}else o[name]+=clean(ch);o.err=''}
   }else S.overlay=null;
   return;
  }
  if(S.typing){
   if(k==='esc'){S.typing=false;S.q=''}else if(k==='enter'){S.typing=false}else if(k==='backspace')S.q=S.q.slice(0,-1);
   else if(k==='up'||k==='down'){S.typing=false;move(k==='up'?-1:1)}else if(ch)S.q+=clean(ch);
   const ids=stops();if(ids.length&&!ids.includes(S.cur))S.cur=ids[0];S.follow=true;return;
  }
  const t=get(S.open||S.cur),detailOpen=!!S.open;
  const M={'ctrl+k':palette,':':palette,'?':help,t:tick,p:pause,R:restart,r:refresh,c:addTask,u:undo,
   a:()=>taskMenu(S.open||S.cur),y:()=>t&&copy(t.id),o:()=>openPR(t),n:()=>t&&t.id==='T-0557'&&toast('Would record ARCHITECT RUNNING a5 and launch it'),
   q:()=>io.quit&&io.quit()};
  if(M[k])return M[k]();
  if(detailOpen){
   if(k==='esc'||k==='backspace')back();else if(k==='up'||k==='k')S.dscroll--;else if(k==='down'||k==='j')S.dscroll++;
   else if(k==='pageup')S.dscroll-=10;else if(k==='pagedown'||k===' ')S.dscroll+=10;
   else if(k==='left'||k==='h'){S.tab=(S.tab+3)%4;S.dscroll=0;S.focus=-1}else if(k==='right'||k==='l'){S.tab=(S.tab+1)%4;S.dscroll=0;S.focus=-1}
   else if(/^[1-4]$/.test(k)){S.tab=+k-1;S.dscroll=0;S.focus=-1}else if(k==='['||k===']')step(k===']'?1:-1);
   else if(k==='tab'&&S.links.length)S.focus=(S.focus+1)%S.links.length;else if(k==='shift+tab'&&S.links.length)S.focus=(S.focus<=0?S.links.length:S.focus)-1;
   else if(k==='enter'&&S.links[S.focus])S.links[S.focus].s.fn();
   return;
  }
  if(k==='up'||k==='k')move(-1);else if(k==='down'||k==='j')move(1);else if(k==='pageup')move(-6);else if(k==='pagedown')move(6);
  else if(k==='left'||k==='h')jump(-1);else if(k==='right'||k==='l')jump(1);
  else if(k==='enter'){if(get(S.cur))open(S.cur);else if(S.cur.startsWith('lane:'))toggleGroup(S.cur.slice(5))}
  else if(k==='/')S.typing=true;else if(k==='f')filterMenu();else if(k==='s')sortMenu();else if(k==='S'&&t)sortMenu(S.linked?null:t.s);
  else if(k==='v')setView(S.view==='list'?'board':'list');else if(k==='d'){S.dense=!S.dense;S.follow=true}
  else if(k==='|'){S.split=!S.split;if(S.split&&W<140)toast('Split view needs at least 140 columns')}
  else if(k===' '){if(t)toggleGroup(t.s);else if(S.cur.startsWith('lane:'))toggleGroup(S.cur.slice(5))}
  else if(k==='esc'){S.q='';S.tags.clear();S.risky=false;S.follow=true}
 }
 function mouse(x,y,type){
  if(type==='move'){S.hover=[x,y];return}
  if(type==='wheelup'||type==='wheeldown'){
   const d=type==='wheelup'?-3:3;
   if(S.overlay){if(S.overlay.type==='palette')S.overlay.i+=d/3;return}
   S.follow=false;
   if(splitOn()){if(x>W*.52)S.dscroll+=d;else S.scroll+=d}
   else if(S.open)S.dscroll+=d;
   else if(S.view==='board'&&S.cols){const k=S.cols.keys[Math.floor((x-S.cols.x)/S.cols.cw)];if(k)S.colScroll[k]=(S.colScroll[k]||0)+d}
   else S.scroll+=d;
   return;
  }
  const h=[...hits].reverse().find(h=>y===h.y&&x>=h.x&&x<h.x+h.w);
  if(!h){if(S.overlay&&type==='down')S.overlay=null;return}
  S.typing=false;
  if(type==='right'){if(h.ctx)h.ctx()}else h.fn();
 }
 return {render,key,mouse,state:S,dispose:()=>timers.forEach(clearTimeout)};
}

// ---- terminal frontend ----
const out=process.stdout,inp=process.stdin;
if(!out.isTTY||!inp.isTTY){console.error('Run this in an interactive terminal.');process.exit(1)}
const rgb=h=>[1,3,5].map(i=>parseInt(h.slice(i,i+2),16)).join(';');
let prev=[],done=false;
function restore(){if(done)return;done=true;out.write('\x1b[?1003l\x1b[?1000l\x1b[?1006l\x1b[0m\x1b[?25h\x1b[?1049l');inp.setRawMode(false)}
function quit(){restore();app.dispose();process.exit(0)}
const app=createApp({redraw:()=>draw(),quit,copy:v=>out.write(`\x1b]52;c;${Buffer.from(v).toString('base64')}\x07`)});
function draw(){
 if(done)return;
 const cols=out.columns,rows=out.rows,grid=app.render(cols,rows);
 let buf='';
 grid.slice(0,rows).forEach((row,y)=>{
  let s='',last='';
  for(const c of row.slice(0,cols)){
   const st=`\x1b[0;${c.b?'1;':''}${c.u?'4;':''}38;2;${rgb(THEME[c.fg])};48;2;${rgb(THEME[c.bg])}m`;
   if(st!==last){s+=st;last=st}s+=c.ch;
  }
  if(prev[y]!==s){prev[y]=s;buf+=`\x1b[${y+1};1H${s}`}
 });
 if(buf)out.write(`\x1b[?2026h${buf}\x1b[0m\x1b[?2026l`);
}
const KEYS={'\x1b[A':'up','\x1b[B':'down','\x1b[C':'right','\x1b[D':'left','\x1bOA':'up','\x1bOB':'down','\x1bOC':'right','\x1bOD':'left',
 '\x1b[Z':'shift+tab','\x1b[5~':'pageup','\x1b[6~':'pagedown','\r':'enter','\n':'enter','\t':'tab','\x7f':'backspace','\b':'backspace',
 '\x1b':'esc','\x03':'ctrl+c','\x0b':'ctrl+k','\x13':'ctrl+s'};
inp.setRawMode(true);inp.setEncoding('utf8');
out.write('\x1b[?1049h\x1b[?25l\x1b[2J\x1b[?1000h\x1b[?1003h\x1b[?1006h');
inp.on('data',data=>{
 for(const tok of data.match(/\x1b\[<\d+;\d+;\d+[Mm]|\x1b\[[\d;]*[A-Za-z~]|\x1bO[A-D]|[\s\S]/gu)||[]){
  const m=tok.match(/^\x1b\[<(\d+);(\d+);(\d+)([Mm])$/);
  if(m){const b=+m[1],x=m[2]-1,y=m[3]-1;
   if(b&64)app.mouse(x,y,b&1?'wheeldown':'wheelup');else if(b&32)app.mouse(x,y,'move');
   else if(m[4]==='M'){app.mouse(x,y,'move');app.mouse(x,y,(b&3)===2?'right':'down')}
  }else if(KEYS[tok])app.key(KEYS[tok]);else if(tok>=' '&&!tok.startsWith('\x1b'))app.key(tok);
  draw();
 }
});
out.on('resize',()=>{prev=[];out.write('\x1b[2J');draw()});
process.on('exit',restore);process.on('SIGTERM',quit);
draw();
