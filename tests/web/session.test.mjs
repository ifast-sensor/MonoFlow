import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import vm from 'node:vm';
const source=fs.readFileSync(new URL('../../src/MonoFlow.Web/wwwroot/session.js',import.meta.url),'utf8');
function fixture(status=200){
 let now=0,tick;const requests=[],handlers=new Map();
 const dialog={open:false,showModal(){this.open=true;},addEventListener(){},removeEventListener(){}};
 const document={visibilityState:'visible',addEventListener(name,fn){handlers.set(name,fn);},removeEventListener(name){handlers.delete(name);}};
 const host={dataset:{sessionId:'session-1'},querySelector(selector){return selector==='dialog'?dialog:{value:'csrf-token'};}};
 const context={window:{},document,Date:class {static now(){return now;}},URLSearchParams,AbortController,
  setInterval(fn){tick=fn;return 1;},clearInterval(){tick=null;},setTimeout(){return 2;},clearTimeout(){},
  async fetch(url,options){requests.push({url,options});return {status};}};
 vm.runInNewContext(source,context);context.window.monoSession.start(host);
 return {context,document,host,dialog,requests,handlers,advance(ms){now+=ms;},async tick(){await tick?.();},async settle(){await new Promise(setImmediate);}};
}
test('visible user activity renews with CSRF and the bound session; idle polling does not',async()=>{
 const f=fixture();await f.settle();assert.equal(f.requests[0].options.body.get('active'),'true');assert.equal(f.requests[0].options.body.get('__RequestVerificationToken'),'csrf-token');assert.equal(f.requests[0].options.body.get('sessionId'),'session-1');
 f.advance(360000);await f.tick();assert.equal(f.requests.at(-1).options.body.get('active'),'false');
 f.handlers.get('pointerdown')({isTrusted:false});await f.tick();assert.equal(f.requests.at(-1).options.body.get('active'),'false');
 f.handlers.get('keydown')({isTrusted:true});await f.tick();assert.equal(f.requests.at(-1).options.body.get('active'),'true');
});
test('hidden tabs do not keep login alive and disposal removes listeners',async()=>{
 const f=fixture();await f.settle();f.document.visibilityState='hidden';await f.tick();assert.equal(f.requests.length,1);
 f.context.window.monoSession.stop(f.host);assert.equal(f.handlers.size,0);await f.tick();assert.equal(f.requests.length,1);
});
test('401 opens one reauthentication prompt and stops repeated requests',async()=>{
 const f=fixture(401);await f.settle();assert.equal(f.dialog.open,true);await f.tick();assert.equal(f.requests.length,1);
});
for(const status of [403,503])test(`${status} is not misreported as login expiry`,async()=>{
 const f=fixture(status);await f.settle();assert.equal(f.dialog.open,false);await f.tick();assert.equal(f.requests.length,2);
});
