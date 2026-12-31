import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';
const source=readFileSync(new URL('../../src/MonoFlow.Web/wwwroot/browser-voice-input.js',import.meta.url),'utf8').replaceAll('export function','function');
function setup({supported=true,secure=true,prefixed=false,value='',start=value.length,end=start,maxLength=4000}={}) {
 class Target extends EventTarget { isConnected=true; disabled=false; }
 const button=new Target();button.dataset={language:'zh-CN'};
 const field=new Target();Object.assign(field,{value,selectionStart:start,selectionEnd:end,maxLength});
 field.setRangeText=(text,a,b)=>{field.value=field.value.slice(0,a)+text+field.value.slice(b);field.selectionStart=field.selectionEnd=a+text.length;};
 const document=new Target();Object.assign(document,{getElementById:()=>field,documentElement:{lang:'en-US'},body:{},hidden:false});
 const window=new Target();window.isSecureContext=secure;
 const instances=[],states=[],observers=[];
 class Recognition {
  constructor(){instances.push(this);}
  start(){this.started=true;}
  stop(){this.stopped=true;}
  abort(){this.aborted=true;}
  result(text,options={}){const result=[{transcript:text}];result.isFinal=options.final!==false;this.onresult?.({resultIndex:0,results:[result]});}
  error(error){this.onerror?.({error});}
  end(){this.onend?.();}
 }
 if(supported)window[prefixed?'webkitSpeechRecognition':'SpeechRecognition']=Recognition;
 class MutationObserver {constructor(callback){this.callback=callback;observers.push(this);}observe(){}disconnect(){this.disconnected=true;}}
 const context=vm.createContext({window,document,MutationObserver,Event});vm.runInContext(source+'\nglobalThis.api={initialize,dispose};',context);
 let inputs=0;field.addEventListener('input',()=>inputs++);
 const initialized=context.api.initialize(button,'input',{invokeMethodAsync:async(...args)=>states.push(args.slice(1))});
 return {button,field,window,document,instances,states,observers,initialized,inputs:()=>inputs,click:()=>button.dispatchEvent(new Event('click')),dispose:()=>context.api.dispose(button)};
}

test('unsupported/insecure browsers do not install recognition; prefixed API is supported',()=>{
 for(const options of [{supported:false},{secure:false}]){const b=setup(options);assert.equal(b.initialized,false);b.click();assert.equal(b.instances.length,0);}
 const b=setup({prefixed:true});assert.equal(b.initialized,true);b.click();assert(b.instances[0].started);assert.equal(b.instances[0].lang,'zh-CN');b.dispose();
});
test('final transcript replaces selection through input; interim and duplicate results do not repeat',()=>{
 const b=setup({value:'今天旧内容，归档',start:2,end:5});b.click();const r=b.instances[0];
 r.result('收到回单',{final:false});assert.equal(b.inputs(),0);
 r.result('收到回单');r.result('收到回单');assert.equal(b.field.value,'今天收到回单，归档');assert.equal(b.inputs(),1);
 r.end();assert.deepEqual(b.states.at(-1),[true,false,null]);b.dispose();
});
test('typing cancels recognition and stale callbacks cannot overwrite the draft',()=>{
 const b=setup({value:'已有说明'});b.click();const r=b.instances[0],late=r.onresult;
 b.field.value='手动修改';b.field.dispatchEvent(new Event('input'));assert(r.aborted);const result=[{transcript:'迟到内容'}];result.isFinal=true;late({resultIndex:0,results:[result]});assert.equal(b.field.value,'手动修改');b.dispose();
});
test('server-side draft changes are preserved even without a DOM input event',()=>{
 const b=setup({value:'已发送文字'});b.click();b.field.value='';b.instances[0].result('迟到内容');assert.equal(b.field.value,'');assert(b.instances[0].aborted);b.dispose();
});
test('ordinary typing does not add voice interop calls when recognition is idle',()=>{
 const b=setup();b.field.dispatchEvent(new Event('input'));assert.equal(b.states.length,0);
 b.click();b.instances[0].error('network');b.field.dispatchEvent(new Event('input'));const count=b.states.length;
 b.field.dispatchEvent(new Event('input'));assert.equal(b.states.length,count);assert.equal(b.states.at(-1)[2],null);b.dispose();
});
test('stop accepts final results; clicking again cancels a stalled stop',()=>{
 const b=setup();b.click();const r=b.instances[0];b.click();assert(r.stopped);assert.equal(b.states.at(-1)[2],'stopping');r.result('签收回单');r.end();assert.equal(b.field.value,'签收回单');
 b.click();const next=b.instances[1];b.click();b.click();assert(next.aborted);assert.equal(b.states.at(-1)[1],false);b.dispose();
});
test('recognition never silently truncates or deletes a selection at the input limit',()=>{
 const b=setup({value:'abcd',start:1,end:2,maxLength:5});b.click();b.instances[0].result('123');assert.equal(b.field.value,'abcd');assert.equal(b.inputs(),0);assert.equal(b.states.at(-1)[2],'limit');b.dispose();
});
test('permission/service/language failures disable voice; network and silence allow retry',()=>{
 for(const error of ['not-allowed','service-not-allowed','language-not-supported','network','no-speech']){
  const b=setup();b.click();b.instances[0].error(error);const blocked=['not-allowed','service-not-allowed','language-not-supported'].includes(error);
  assert.equal(b.states.at(-1)[0],!blocked);assert.equal(b.states.at(-1)[1],false);b.click();assert.equal(b.instances.length,blocked?1:2);b.dispose();
 }
});
test('disabled controls, hidden pages, composition, and disposal release the microphone',()=>{
 for(const action of ['disabled','hidden','composition','dispose','removed']){
  const b=setup();b.click();const r=b.instances[0];
  if(action==='disabled'){b.button.disabled=true;b.observers[0].callback();}
  if(action==='hidden'){b.document.hidden=true;b.document.dispatchEvent(new Event('visibilitychange'));}
  if(action==='composition')b.field.dispatchEvent(new Event('compositionstart'));
  if(action==='dispose')b.dispose();
  if(action==='removed'){b.field.isConnected=false;b.observers[0].callback();}
  assert(r.aborted,action);b.dispose();assert(b.observers[0].disconnected);b.click();assert.equal(b.instances.length,1);
 }
});
