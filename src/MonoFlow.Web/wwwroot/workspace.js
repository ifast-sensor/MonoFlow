window.monoTabs={
 read:account=>{try{const a=JSON.parse(sessionStorage.getItem('monoflow.tabs.'+account)||'[]');return Array.isArray(a)?a.filter(x=>typeof x==='string'&&x.length<250).slice(0,100):[]}catch{return[]}},
 write:(account,urls)=>{try{sessionStorage.setItem('monoflow.tabs.'+account,JSON.stringify(urls))}catch{}},
 guard:(dirty,message)=>{window.monoTabs.dirty=dirty;window.monoTabs.message=message;}
};
window.addEventListener('beforeunload',e=>{if(window.monoTabs.dirty){e.preventDefault();e.returnValue='';}});
document.addEventListener('submit',e=>{
 if(!e.target.matches('form[action="/auth/logout"]'))return;
 if(window.monoTabs.dirty&&!window.confirm(window.monoTabs.message)){e.preventDefault();return;}
 window.monoTabs.dirty=false;
 try{for(const key of Object.keys(sessionStorage))if(key==='monoflow.tabs'||key.startsWith('monoflow.tabs.'))sessionStorage.removeItem(key);}catch{}
});

/* Shared disclosure behavior. Use native keyboard activation; no business side effects. */
(() => {
 const floating = '.conversation-menu,[data-floating-menu]';
 const floatingOpen = '.conversation-menu[open],[data-floating-menu][open]';
 const disclosures = '.account-menu[open],.workspace-more[open],' + floatingOpen;
 const close = (menu, restoreFocus) => { menu.open = false; if (restoreFocus) menu.querySelector('summary')?.focus(); };
 // Shared positioning keeps list and composer menus inside the viewport without changing layout.
 const positionFloatingMenu = menu => {
  const popup = menu.querySelector('.account-popup'), trigger = menu.querySelector('summary');
  if (!popup || !trigger) return;
  const margin = 8, gap = 6, viewportWidth = document.documentElement.clientWidth, viewportHeight = window.innerHeight;
  Object.assign(popup.style, { position: 'fixed', right: 'auto', bottom: 'auto', maxHeight: Math.max(0, viewportHeight - margin * 2) + 'px' });
  const anchor = trigger.getBoundingClientRect(), width = popup.getBoundingClientRect().width, height = popup.getBoundingClientRect().height;
  const beside = menu.closest('.conversation-row') && anchor.right + gap + width <= viewportWidth - margin;
  const above = menu.dataset.menuPlacement === 'above';
  const left = beside ? anchor.right + gap : above ? anchor.left : anchor.right - width;
  let top = above ? anchor.top - gap - height : beside ? anchor.top : anchor.bottom + gap;
  if (above && top < margin && anchor.bottom + gap + height <= viewportHeight - margin) top = anchor.bottom + gap;
  if (!above && !beside && top + height > viewportHeight - margin) top = anchor.top - gap - height;
  popup.style.left = Math.max(margin, Math.min(left, viewportWidth - width - margin)) + 'px';
  popup.style.top = Math.max(margin, Math.min(top, viewportHeight - height - margin)) + 'px';
 };
 document.addEventListener('toggle', event => {
  const menu = event.target;
  if (!menu.open && menu.matches('.account-menu') && menu.querySelector('.weixin-menu-panel'))
   menu.dispatchEvent(new Event('menudismissed', { bubbles: true }));
  if (!menu.matches(floating)) return;
  if (menu.open) {
   document.querySelectorAll(disclosures).forEach(other => { if (other !== menu) close(other, false); });
   positionFloatingMenu(menu);
  } else {
   const popup = menu.querySelector('.account-popup');
   ['position','right','bottom','left','top','max-height'].forEach(property => popup?.style.removeProperty(property));
  }
 }, true);
 document.addEventListener('click', event => {
  document.querySelectorAll(disclosures).forEach(menu => {
   if (!menu.contains(event.target)) close(menu, false);
   else if (event.target.closest('.account-popup a,.workspace-menu a')) close(menu, false);
   else if (event.target.closest('.workspace-menu button,.conversation-menu button,[data-floating-menu] button')) close(menu, true);
  });
 });
 document.addEventListener('keydown', event => {
  if (event.key !== 'Escape') return;
  document.querySelectorAll(disclosures).forEach(menu => close(menu, menu.contains(document.activeElement)));
 });
 document.addEventListener('scroll', event => {
  document.querySelectorAll(floatingOpen).forEach(menu => {
   if (!menu.querySelector('.account-popup')?.contains(event.target)) close(menu, false);
  });
 }, true);
 window.addEventListener('resize', () => document.querySelectorAll(floatingOpen).forEach(menu => close(menu, false)));
})();
window.monoSidebar={read:account=>{try{return localStorage.getItem('monoflow.sidebar.'+account)==='collapsed'}catch{return false}},write:(account,collapsed)=>{try{localStorage.setItem('monoflow.sidebar.'+account,collapsed?'collapsed':'expanded')}catch{}}};
(() => {
 let dialog=null,previous=null;
 window.monoDialogs={open:element=>{previous=document.activeElement;dialog=element;element?.querySelector('input:not(:disabled),button:not(:disabled)')?.focus();},close:()=>{dialog=null;if(previous?.isConnected)previous.focus();previous=null;}};
 document.addEventListener('keydown',event=>{
  if(event.key!=='Tab'||!dialog?.isConnected)return;
  const items=[...dialog.querySelectorAll('input:not(:disabled),button:not(:disabled),a[href]')];if(!items.length)return;
  if(event.shiftKey&&(document.activeElement===items[0]||!dialog.contains(document.activeElement))){event.preventDefault();items.at(-1).focus();}
  else if(!event.shiftKey&&(document.activeElement===items.at(-1)||!dialog.contains(document.activeElement))){event.preventDefault();items[0].focus();}
 });
})();

window.monoLanguage={readGuest:()=>{try{return localStorage.getItem('monoflow.guest.language')}catch{return null}},saveGuest:value=>{try{localStorage.setItem('monoflow.guest.language',value)}catch{}},setDocument:value=>{document.documentElement.lang=value}};

// Blazor owns the tab nodes and events. This controller only measures and hides overflow.
(() => {
 const states=new WeakMap();
 const measure=state=>{
  const {host}=state;if(!host.isConnected)return;
  const list=host.querySelector('.workspace-tab-list'),more=host.querySelector('[data-tab-more]');
  if(!list||!more)return;
  const tabs=[...list.children],focused=document.activeElement;
  tabs.forEach(tab=>{tab.hidden=false;tab.style.maxWidth='';});
  const gap=parseFloat(getComputedStyle(list).columnGap)||0;
  let widths=tabs.map(tab=>tab.getBoundingClientRect().width);
  let used=widths.reduce((a,b)=>a+b,0)+gap*Math.max(0,tabs.length-1);
  if(used>list.clientWidth){
   for(let i=tabs.length-1;i>=0&&used>list.clientWidth;i--){
    if(tabs[i].classList.contains('active'))continue;
    tabs[i].hidden=true;used-=widths[i]+gap;
   }
   const active=tabs.find(tab=>tab.classList.contains('active'));
   if(active)active.style.maxWidth=Math.max(0,list.clientWidth)+'px';
  }
  const hidden=new Set(tabs.filter(tab=>tab.hidden).map(tab=>tab.dataset.tabKey));
  host.querySelectorAll('[data-menu-key]').forEach(item=>item.hidden=!hidden.has(item.dataset.menuKey));
  const count=more.querySelector('[data-tab-overflow-count]'),overflow=more.querySelector('[data-tab-overflow]');
  if(count){count.textContent=String(hidden.size);count.hidden=hidden.size===0;}
  if(overflow)overflow.hidden=hidden.size===0;
  const menu=more.querySelector('.workspace-menu'),trigger=more.querySelector('summary');
  if(menu&&trigger){
   const width=Math.min(parseFloat(getComputedStyle(menu).width)||270,window.innerWidth-24),rect=trigger.getBoundingClientRect(),center=rect.left+rect.width/2;
   const inside=Math.max(12+width/2,Math.min(center,window.innerWidth-12-width/2));
   menu.style.setProperty('--tab-menu-shift',(inside-center)+'px');
  }
  if(tabs.some(tab=>tab.hidden&&tab.contains(focused)))more.querySelector('summary').focus();
 };
 const schedule=state=>{if(state.frame)cancelAnimationFrame(state.frame);state.frame=requestAnimationFrame(()=>{state.frame=0;measure(state);});};
 window.monoTabs.layout=host=>{
  if(!host)return;let state=states.get(host);
  if(!state){state={host,frame:0};state.observer=new ResizeObserver(()=>schedule(state));state.observer.observe(host);states.set(host,state);document.fonts?.ready.then(()=>{if(states.has(host))schedule(state);});}
  schedule(state);
 };
 window.monoTabs.dispose=host=>{const state=states.get(host);if(!state)return;state.observer.disconnect();if(state.frame)cancelAnimationFrame(state.frame);states.delete(host);};
})();

window.monoSelection={partial:(input,value)=>{if(input)input.indeterminate=value;}};

// Scroll positions stay in this browser window's memory; query and business input do not enter storage.
(() => {
 const positions=new Map();let active=null;
 window.addEventListener('scroll',()=>{if(active)positions.set(active,window.scrollY);},{passive:true});
 window.monoTabs.pauseList=()=>{active=null;};
 window.monoTabs.list=(key,restore)=>{active=key;if(restore)requestAnimationFrame(()=>{if(active===key)window.scrollTo(0,positions.get(key)||0);});};
})();

// Both exports and authorized downloads use the same browser save/URL cleanup path.
(() => {
 const saveBlob=(blob,name,releaseAfter)=>{
  const url=URL.createObjectURL(blob),link=document.createElement('a');
  try{link.href=url;link.download=name;document.body.appendChild(link);link.click();}
  finally{link.remove();setTimeout(()=>URL.revokeObjectURL(url),releaseAfter);}
 };
 window.monoAuditExport=json=>saveBlob(new Blob([json],{type:'application/json;charset=utf-8'}),'monoflow-audit-page.json',1000);
 window.monoFiles={download:async path=>{
  const url=new URL(path,document.baseURI);if(url.origin!==location.origin||!url.pathname.startsWith('/files/'))return 'access';
  const controller=new AbortController(),timeout=setTimeout(()=>controller.abort(),45000);
  try{
   const response=await fetch(url,{credentials:'same-origin',signal:controller.signal});
   if(response.status===401||response.status===403||response.redirected)return 'access';
   if(!response.ok)return 'error';
   if((response.headers.get('content-type')||'').includes('text/html'))return 'access';
   const blob=await response.blob(),disposition=response.headers.get('content-disposition')||'';
   let name=url.pathname.split('/').pop()||'download';
   const encoded=disposition.match(/filename\*=UTF-8''([^;]+)/i),plain=disposition.match(/filename="([^"]+)"|filename=([^;]+)/i);
   if(encoded){try{name=decodeURIComponent(encoded[1]);}catch{}}else if(plain)name=plain[1]||plain[2];
   saveBlob(blob,name,60000);return 'ok';
  }catch{return 'error';}finally{clearTimeout(timeout);}
 }};
})();

window.monoDrawer={
 unlock:dialog=>{const state=dialog?._drawer;if(state?.locked){document.documentElement.style.overflow=state.overflow;state.locked=false;}},
 close:dialog=>{if(dialog?.open)dialog.close();window.monoDrawer.unlock(dialog);if(dialog?._drawer?.previous?.isConnected)dialog._drawer.previous.focus();},
 open:(dialog,reference)=>{const previous=document.activeElement;const cancel=e=>{e.preventDefault();reference.invokeMethodAsync('RequestClose');};const backdrop=e=>{if(e.target!==dialog)return;const r=dialog.getBoundingClientRect();if(e.clientX<r.left||e.clientX>r.right||e.clientY<r.top||e.clientY>r.bottom)reference.invokeMethodAsync('RequestClose');};dialog._drawer={previous,cancel,backdrop,overflow:document.documentElement.style.overflow,locked:true};dialog.addEventListener('cancel',cancel);dialog.addEventListener('click',backdrop);dialog.showModal();document.documentElement.style.overflow='hidden';},
 dispose:dialog=>{const state=dialog?._drawer;if(!state)return;dialog.removeEventListener('cancel',state.cancel);dialog.removeEventListener('click',state.backdrop);window.monoDrawer.close(dialog);delete dialog._drawer;}
};
