import assert from 'node:assert/strict';
import {readFileSync, readdirSync, existsSync} from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';

const source=readFileSync(new URL('../../src/MonoFlow.Web/wwwroot/reconnect.js',import.meta.url),'utf8');
function page(fetch, blazor={reconnect:async()=>true}, initialClass='') {
    const listeners=new Map(), documentListeners=new Map(), buttons=new Map();
    for(const id of ['reconnect-retry','reconnect-resume','reconnect-reload'])buttons.set(id,{disabled:false,addEventListener(name,handler){this[name]=handler;}});
    let observer, scheduled=false, className=initialClass, mutations=0;
    function changed(){if(!observer||scheduled)return;scheduled=true;queueMicrotask(()=>{scheduled=false;assert(++mutations<40,'Class observer must not loop');observer();});}
    const modal={open:false,opens:0,dataset:{},querySelectorAll:()=>[...buttons.values()],addEventListener:(name,handler)=>listeners.set(name,handler),showModal(){this.open=true;this.opens++;},close(){this.open=false;},
        get className(){return className;},set className(value){className=value;changed();},
        classList:{contains:value=>className.split(' ').includes(value),add(value){modal.className=[...new Set([...className.split(' ').filter(Boolean),value])].join(' ');},remove(...values){modal.className=className.split(' ').filter(value=>!values.includes(value)).join(' ');}}};
    const document={visibilityState:'visible',addEventListener:(name,handler)=>documentListeners.set(name,handler),getElementById(id){return id==='components-reconnect-modal'?modal:buttons.get(id);}};
    let check, reloads=0;
    const context=vm.createContext({document,fetch,AbortController,setTimeout,clearTimeout,setInterval(handler){check=handler;},Date,Blazor:blazor,location:{reload(){reloads++;}},MutationObserver:class{
        constructor(callback){this.callback=callback;}
        observe(target,options){assert.equal(target,modal);assert.equal(options.attributes,true);assert.deepEqual([...options.attributeFilter],['class']);observer=this.callback;}
    }});
    vm.runInContext(source,context);
    return {modal,document,context,buttons,check:()=>check(),get reloads(){return reloads;},
        state:state=>listeners.get('components-reconnect-state-changed')({detail:{state}}),
        classes(state){modal.classList.remove(...['show','hide','failed','rejected','retrying','paused','resume-failed'].map(s=>`components-reconnect-${s}`));modal.classList.add(`components-reconnect-${state}`);},
        click:id=>buttons.get(id).click(),visibility(state){document.visibilityState=state;documentListeners.get('visibilitychange')();}};
}
const flush=()=>new Promise(resolve=>setImmediate(resolve));

test('503 selects fixed unavailable text without reading or rendering server details',async()=>{
    let requests=0;
    const p=page(async(url,options)=>{
        requests++;assert.equal(url,'/service-status');assert.equal(options.cache,'no-store');
        return {status:503,text(){throw new Error('Must not read private server response');}};
    });
    p.state('show');await flush();
    assert.equal(p.modal.dataset.serviceUnavailable,'true');
    p.state('retrying');await flush();assert.equal(requests,1);
    p.state('hide');assert.equal(p.modal.open,false);assert.equal(p.modal.dataset.serviceUnavailable,undefined);
});
test('connected pages move to maintenance HTML without replaying an operation',async()=>{
    let active=false;
    const p=page(async()=>({status:200,ok:true,json:async()=>({maintenance:active})}));
    await p.check();assert.equal(p.reloads,0);
    active=true;await p.check();assert.equal(p.reloads,1);
});
test('a healthy status or network failure retains ordinary connection handling',async()=>{
    for(const response of [async()=>({status:204}),async()=>{throw new Error('offline');}]){
        const p=page(response);p.state('failed');await flush();
        assert.equal(p.modal.open,true);assert.equal(p.modal.className,'components-reconnect-failed');assert.equal(p.modal.dataset.serviceUnavailable,undefined);
    }
});
test('late maintenance result cannot reopen or contaminate a restored connection',async()=>{
    let complete;
    const p=page(()=>new Promise(resolve=>complete=resolve));
    p.state('show');p.state('hide');complete({status:503});await flush();
    assert.equal(p.modal.open,false);assert.equal(p.modal.dataset.serviceUnavailable,undefined);
});

test('.NET 8 class-only notifications open the dialog for lost and rejected connections',async()=>{
    const p=page(async()=>({status:204}));
    for(const state of ['show','failed','rejected']){
        p.classes(state);await flush();assert.equal(p.modal.open,true);assert.equal(p.modal.className,`components-reconnect-${state}`);
    }
    assert.equal(p.reloads,0);p.classes('hide');await flush();assert.equal(p.modal.open,false);
});
test('both notification mechanisms are idempotent and initial disconnection is detected',async()=>{
    const p=page(async()=>({status:204}),undefined,'components-reconnect-show');assert.equal(p.modal.open,true);assert.equal(p.modal.opens,1);
    p.state('show');p.classes('show');await flush();assert.equal(p.modal.opens,1);
    p.classes('hide');p.state('hide');await flush();assert.equal(p.modal.open,false);assert.equal(p.reloads,0);
});
test('manual retry reuses Blazor, prevents duplicate attempts and does not reload on success',async()=>{
    let release,calls=0;const p=page(async()=>({status:204}),{reconnect:()=>{calls++;return new Promise(resolve=>release=resolve);}});
    p.classes('failed');await flush();const retry=p.click('reconnect-retry');await p.click('reconnect-retry');
    assert.equal(calls,1);assert([...p.buttons.values()].every(b=>b.disabled));release(true);await retry;await flush();
    assert.equal(p.modal.open,false);assert.equal(p.reloads,0);assert([...p.buttons.values()].every(b=>!b.disabled));
});
test('rejected circuits require explicit reload; returning to the tab cannot replay anything',async()=>{
    let calls=0;const p=page(async()=>({status:204}),{reconnect:async()=>{calls++;return false;}});
    p.classes('failed');await flush();await p.click('reconnect-retry');await flush();
    assert.equal(p.modal.open,true);assert.equal(p.modal.className,'components-reconnect-rejected');assert.equal(p.reloads,0);
    p.visibility('hidden');p.visibility('visible');await flush();assert.equal(calls,1);assert.equal(p.reloads,0);
    p.click('reconnect-reload');assert.equal(p.reloads,1);
});
test('returning to a failed tab retries once, while hidden and connected tabs do not',async()=>{
    let calls=0;const p=page(async()=>({status:204}),{reconnect:async()=>{calls++;return true;}});
    p.classes('failed');await flush();p.visibility('hidden');assert.equal(calls,0);p.visibility('visible');await flush();
    assert.equal(calls,1);assert.equal(p.modal.open,false);p.visibility('visible');await flush();assert.equal(calls,1);assert.equal(p.reloads,0);
});
test('network failure keeps a usable retry prompt and re-enables controls',async()=>{
    const p=page(async()=>({status:204}),{reconnect:async()=>{throw new Error('offline');}});
    await p.click('reconnect-retry');await flush();assert.equal(p.modal.open,true);assert.equal(p.modal.className,'components-reconnect-failed');
    assert([...p.buttons.values()].every(b=>!b.disabled));assert.equal(p.reloads,0);
});
test('resume uses the native API when available and falls back safely on .NET 8',async()=>{
    for(const native of [false,true]){
        let reconnects=0,resumes=0;const blazor={reconnect:async()=>{reconnects++;return true;}};
        if(native)blazor.resumeCircuit=async()=>{resumes++;return true;};
        const p=page(async()=>({status:204}),blazor);p.state('paused');await p.click('reconnect-resume');await flush();
        assert.equal(reconnects,native?0:1);assert.equal(resumes,native?1:0);assert.equal(p.modal.open,false);assert.equal(p.reloads,0);
    }
});

// Exercise the published target's own display driver when its local runtime is
// available. This catches a future test harness accidentally assuming new APIs.
const runtimes=new URL('../../.runtime/dotnet/shared/Microsoft.AspNetCore.App/',import.meta.url);
const net8=existsSync(runtimes)?readdirSync(runtimes).filter(v=>v.startsWith('8.')).sort((a,b)=>a.localeCompare(b,undefined,{numeric:true})).at(-1):null;
test('actual .NET 8 Blazor display driver opens and closes the custom dialog',{skip:!net8&&'Local .NET 8 runtime not installed'},async()=>{
    const binary=readFileSync(new URL(`${net8}/Microsoft.AspNetCore.Components.Endpoints.dll`,runtimes)).toString('latin1');
    const name=binary.match(/([\w$]+)\.ShowClassName="components-reconnect-show"/)?.[1];assert(name,'Embedded .NET 8 reconnection driver missing');
    const start=binary.indexOf(`class ${name}{`),end=binary.indexOf(';class ',binary.indexOf(`${name}.ShowClassName=`,start));assert(start>=0&&end>start);
    const p=page(async()=>({status:204}));
    const driver=vm.runInContext(`${binary.slice(start,end+1)};new ${name}(document.getElementById('components-reconnect-modal'),8,document);`,p.context);
    for(const state of ['show','failed','rejected']){driver[state]();await flush();assert.equal(p.modal.open,true);assert.equal(p.modal.className,`components-reconnect-${state}`);}
    driver.hide();await flush();assert.equal(p.modal.open,false);assert.equal(p.reloads,0);
});
