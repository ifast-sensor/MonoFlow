const vm=require('node:vm');const assert=require('node:assert/strict');
const source=require('../web/helpers/workspace-source.cjs')();
const handlers=new Map(),classes=new Set();let changes=0;
const makeInput=id=>({id,disabled:false,files:null,dispatchEvent(e){assert.equal(e.type,'change');changes++;}});let input=makeInput('first');
const target={classList:{add:c=>classes.add(c),remove:c=>classes.delete(c)},addEventListener:(n,h)=>handlers.set(n,h),removeEventListener:(n,h)=>{if(handlers.get(n)===h)handlers.delete(n);}};
const context={window:{},document:{getElementById:id=>id==='target'?target:input},Event:class{constructor(type,options){this.type=type;this.bubbles=options.bubbles;}},DataTransfer:class{files=[];items={add:file=>this.files.push(file)};}};
vm.runInNewContext(source.slice(source.indexOf('window.monoFileDrop='),source.indexOf('// Internal tabs use Blazor routing')),context);const drop=context.window.monoFileDrop;
const event=(types=['Files'])=>({dataTransfer:{types,files:[{name:'one.txt'},{name:'two.pdf'}]},prevented:false,preventDefault(){this.prevented=true;}});
drop.attach('target','first');assert.equal(handlers.size,5);
let e=event(['text/plain']);handlers.get('dragover')(e);assert.equal(e.prevented,false);
e=event();handlers.get('dragenter')(e);handlers.get('dragenter')(e);handlers.get('dragleave')(e);assert(classes.has('file-dragging'));
handlers.get('drop')(e);assert(e.prevented);assert.equal(input.files.length,2);assert.equal(changes,1);assert(!classes.has('file-dragging'));
// A fresh picker can append another batch while the previous input stays alive.
const previous=input;input=makeInput('second');drop.attach('target','second');assert.equal(handlers.size,5);drop.dispose('target','first');assert.equal(handlers.size,5);
e=event();handlers.get('drop')(e);assert.equal(input.files.length,2);assert.equal(previous.files.length,2);assert.equal(changes,2);
input.disabled=true;e=event();handlers.get('dragover')(e);assert(e.prevented);assert.equal(e.dataTransfer.dropEffect,'none');handlers.get('drop')(e);assert.equal(changes,2);
input.disabled=false;
for(const text of ['', '附带文字']){
 const files=[{name:'pasted.png'}],paste={target:{matches:()=>true},clipboardData:{files,getData:()=>text},prevented:false,preventDefault(){this.prevented=true;}};
 handlers.get('paste')(paste);assert.equal(paste.prevented,text==='');assert.notEqual(input.files,files);assert.equal(input.files[0],files[0]);
}
assert.equal(changes,4);
drop.attach('target','second');assert.equal(handlers.size,5);drop.dispose('target','second');assert.equal(handlers.size,0);assert(!classes.has('file-dragging'));
console.log('Passed: file drops and paste, subsequent batches, stale disposal, disabled picker, native text paste and cleanup.');
