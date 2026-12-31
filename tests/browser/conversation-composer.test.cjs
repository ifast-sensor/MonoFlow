const vm=require('node:vm'),assert=require('node:assert/strict');
const source=require('../web/helpers/workspace-source.cjs')();
const start=source.indexOf('// Entry controls share IME protection'),end=source.indexOf('// Native paste reuses',start);
assert(start>=0&&end>start,'The actual composer controller must be exercised.');

function harness({touch=false,compact=touch}={}){
 const handlers=new Map(),timers=[],frames=[];let sent=0,selected=0,focused=0,committed=0,hasMenu=false;
 const style=()=>({setProperty(key,value){this[key]=value;},removeProperty(key){delete this[key];}});
 const send={disabled:false,hidden:false,click(){sent++;}};
 const menu={style:style(),scrollHeight:220,attributes:{},setAttribute(k,v){this.attributes[k]=v;},removeAttribute(k){delete this.attributes[k];},getBoundingClientRect(){return {height:Math.min(this.scrollHeight,parseFloat(this.style.maxHeight)||190)};}};
 const dock={style:style()},composerBox={getBoundingClientRect(){return this.rect||field.rect;}};
 const composer={contains:element=>element===field||element===candidate,closest:()=>dock,querySelector(selector){
  if(selector.includes('data-conversation-send'))return send;
  if(selector.includes('textarea'))return field;
  if(selector.includes('data-conversation-mention'))return hasMenu?candidate:null;
  if(selector==='.composer-mention-options')return hasMenu?menu:null;
  if(selector==='.composer-box')return composerBox;
  return null;
 },querySelectorAll:()=>hasMenu?[candidate]:[]};
 const candidate={disabled:false,complete:false,closest:selector=>selector==='.composer'?composer:candidate,hasAttribute:()=>candidate.complete,getAttribute:()=> 'true',scrollIntoView(){},click(){selected++;}};
 const field={isConnected:true,value:'',disabled:false,rect:{top:350,bottom:400,left:16,width:358},matches:selector=>selector.includes('textarea'),closest:()=>composer,getBoundingClientRect(){return this.rect;},focus(){focused++;document.activeElement=this;},dispatchEvent(event){emit(event.type);committed++;}};
 const document={activeElement:field,documentElement:{clientWidth:390},querySelectorAll:()=>[field],addEventListener(type,handler){if(!handlers.has(type))handlers.set(type,[]);handlers.get(type).push(handler);}};
 const viewport={offsetTop:0,offsetLeft:0,width:390,height:480,scale:1,addEventListener(){}};
 const window={innerHeight:844,visualViewport:viewport,matchMedia:query=>({matches:query.includes('max-width')?compact:touch,addEventListener(){}}),addEventListener(){}};
 const emit=(type,overrides={})=>{
  const event={type,target:field,key:'Enter',button:0,prevented:false,stopped:false,preventDefault(){this.prevented=true;},stopImmediatePropagation(){this.stopped=true;},...overrides};
  for(const handler of handlers.get(type)||[]){handler(event);if(event.stopped)break;}
  return event;
 };
 vm.runInNewContext(source.slice(start,end),{window,document,requestAnimationFrame:callback=>{frames.push(callback);return frames.length;},setTimeout:callback=>timers.push(callback),Event:class{constructor(type){this.type=type;}}});
 return {emit,field,send,candidate,menu,dock,composerBox,viewport,document,window,showMenu(){hasMenu=true;},layout(){window.monoComposer.layout(field);},flush(){while(timers.length)timers.shift()();while(frames.length)frames.shift()();},get sent(){return sent;},get selected(){return selected;},get focused(){return focused;},get committed(){return committed;}};
}

// Desktop shortcuts and in-progress supplements keep their original semantics.
{
 const h=harness();assert(h.emit('keydown').prevented);assert.equal(h.sent,1);
 for(const modifier of ['shiftKey','ctrlKey','altKey','metaKey','isComposing'])assert(!h.emit('keydown',{[modifier]:true}).prevented);
 assert(!h.emit('keydown',{keyCode:229}).prevented);assert.equal(h.sent,1);
 assert(h.emit('keydown',{repeat:true}).prevented);h.send.disabled=true;h.emit('keydown');assert.equal(h.sent,1);
 h.send.disabled=false;h.send.hidden=true;h.emit('keydown');assert.equal(h.sent,2);
 h.showMenu();h.emit('keydown');assert.equal(h.selected,1);assert.equal(h.sent,2);
 h.candidate.complete=true;h.emit('keydown');assert.equal(h.sent,3);
}

// Chinese composition must neither send nor pick a stale candidate; the final text commits once.
{
 const h=harness();h.showMenu();h.emit('compositionstart');
 assert(h.emit('input',{isComposing:true}).stopped);assert(h.emit('keydown').stopped);
 assert(h.emit('click',{target:h.candidate}).stopped);assert.equal(h.focused,0);
 h.emit('compositionend');assert(h.emit('keydown').stopped);h.emit('input');h.flush();assert.equal(h.committed,0);
 h.emit('compositionstart');h.emit('compositionend');h.flush();assert.equal(h.committed,1);assert.equal(h.sent,0);
}

// Phone return is a newline, including with an open list; selecting a person stays an explicit tap.
{
 const h=harness({touch:true});h.layout();assert.equal(h.field.enterKeyHint,'enter');
 h.showMenu();assert(!h.emit('keydown').prevented);assert.equal(h.selected,0);assert.equal(h.sent,0);
 assert(h.emit('mousedown',{target:h.candidate}).prevented);
 assert(!h.emit('click',{target:h.candidate}).stopped);assert.equal(h.focused,1);
 assert.equal(h.emit('touchstart',{target:h.candidate}).prevented,false);
 // Switching Stop to Send during a run must not change the phone keyboard action.
 h.send.hidden=true;h.layout();assert.equal(h.field.enterKeyHint,'enter');
 h.send.hidden=false;h.candidate.complete=true;h.layout();assert.equal(h.field.enterKeyHint,'enter');assert(!h.emit('keydown').prevented);assert.equal(h.sent,0);
 h.send.click();assert.equal(h.sent,1);
}

// The list stays inside the visual viewport, prefers above, and falls back below near the top.
{
 const h=harness({touch:true});h.showMenu();h.layout();
 assert.equal(h.dock.style['--composer-keyboard-inset'],'364px');
 assert.equal(h.menu.style.top,'152px');assert.equal(h.menu.style.maxHeight,'190px');
 h.composerBox.rect={top:300,bottom:450,left:8,width:374};h.layout();assert.equal(h.menu.style.top,'102px');h.composerBox.rect=null;
 h.field.rect={top:30,bottom:80,left:-20,width:500};h.layout();
 assert.equal(h.menu.style.top,'88px');assert.equal(h.menu.style.left,'8px');assert.equal(h.menu.style.width,'374px');
 h.viewport.offsetTop=100;h.viewport.offsetLeft=10;h.viewport.width=300;h.viewport.height=220;
 h.field.rect={top:220,bottom:270,left:0,width:358};h.layout();
 assert.equal(h.menu.style.top,'108px');assert.equal(h.menu.style.maxHeight,'112px');assert.equal(h.menu.style.left,'18px');
 h.document.activeElement=null;h.layout();assert.equal(h.dock.style['--composer-keyboard-inset'],'0px');
 const desktop=harness();desktop.showMenu();desktop.layout();assert.equal(desktop.field.enterKeyHint,'send');assert.equal(desktop.menu.attributes['data-positioned'],undefined);
}
console.log('Passed: desktop/live input, IME commit, touch selection/focus, soft keyboard actions, viewport positioning.');
