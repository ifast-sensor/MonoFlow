// Entry controls share IME protection and delegate keys to their existing guarded buttons.
(() => {
 const composing=new WeakSet(),pendingComposition=new WeakMap();
 const input=target=>target?.matches?.('textarea[data-conversation-input],[data-product-tag-input],.quick-master-create input');
 const conversationInput=target=>target?.matches?.('textarea[data-conversation-input]');
 const touch=window.matchMedia('(pointer:coarse)'),compact=window.matchMedia('(max-width:600px), (pointer:coarse)');
 // Measure the visible viewport, including the space taken by a phone keyboard.
 const layout=field=>{
  if(!field?.isConnected)return;
  const composer=field.closest('.composer'),viewport=window.visualViewport;
  if(!composer)return;
  field.enterKeyHint=touch.matches?'enter':'send';
  const dock=composer.closest('[data-composer-dock]');
  const inset=touch.matches&&composer.contains(document.activeElement)&&viewport&&viewport.scale===1?Math.max(0,window.innerHeight-viewport.offsetTop-viewport.height):0;
  dock?.style.setProperty('--composer-keyboard-inset',inset+'px');
  const menu=composer.querySelector('.composer-mention-options');
  if(!menu)return;
  if(!compact.matches){
   ['left','top','width','max-height'].forEach(property=>menu.style.removeProperty(property));
   menu.removeAttribute('data-positioned');return;
  }
  const gap=8,top=viewport?.offsetTop||0,left=viewport?.offsetLeft||0;
  const width=viewport?.width||document.documentElement.clientWidth,height=viewport?.height||window.innerHeight;
  const anchor=(composer.querySelector('.composer-box')||field).getBoundingClientRect(),above=Math.max(0,anchor.top-top-gap),below=Math.max(0,top+height-anchor.bottom-gap);
  const upwards=above>=Math.min(190,menu.scrollHeight)||above>=below;
  const available=Math.min(190,upwards?above:below),menuWidth=Math.min(anchor.width,Math.max(0,width-gap*2));
  menu.style.width=menuWidth+'px';menu.style.maxHeight=available+'px';
  menu.style.left=Math.max(left+gap,Math.min(anchor.left,left+width-menuWidth-gap))+'px';
  const menuHeight=menu.getBoundingClientRect().height;
  menu.style.top=Math.max(top+gap,Math.min(upwards?anchor.top-gap-menuHeight:anchor.bottom+gap,top+height-menuHeight-gap))+'px';
  menu.setAttribute('data-positioned','');
 };
 window.monoComposer={layout};
 let layoutFrame=0;
 const scheduleLayout=()=>{if(!layoutFrame)layoutFrame=requestAnimationFrame(()=>{layoutFrame=0;document.querySelectorAll('textarea[data-conversation-input]').forEach(layout);});};
 window.addEventListener('resize',scheduleLayout,{passive:true});
 window.visualViewport?.addEventListener('resize',scheduleLayout,{passive:true});
 window.visualViewport?.addEventListener('scroll',scheduleLayout,{passive:true});
 document.addEventListener('scroll',scheduleLayout,{capture:true,passive:true});
 document.addEventListener('focusin',scheduleLayout);
 document.addEventListener('focusout',scheduleLayout);
 touch.addEventListener('change',scheduleLayout);
 // Keep focus during a click, but leave touch scrolling of the list to the browser.
 const mentionControl=target=>target?.closest?.('[data-conversation-mention],[data-conversation-remove-mention]');
 document.addEventListener('mousedown',event=>{
  const button=mentionControl(event.target);
  if(button&&!button.disabled&&event.button===0)event.preventDefault();
 },true);
 document.addEventListener('click',event=>{
  const button=mentionControl(event.target),field=button?.closest('.composer')?.querySelector('textarea[data-conversation-input]');
  if(!field||button.disabled)return;
  if(composing.has(field)||pendingComposition.has(field)){event.preventDefault();event.stopImmediatePropagation();return;}
  // Focus inside the user gesture; a later server response cannot reliably reopen a soft keyboard.
  field.focus({preventScroll:true});
 },true);
 document.addEventListener('compositionstart',event=>{if(input(event.target)){composing.add(event.target);pendingComposition.delete(event.target);}},true);
 document.addEventListener('compositionend',event=>{
  const target=event.target;composing.delete(target);if(!conversationInput(target))return;
  // Some IMEs don't emit a final non-composing input event. Let the native event win,
  // otherwise commit once after composition has finished.
  const pending={};pendingComposition.set(target,pending);setTimeout(()=>{
   if(pendingComposition.get(target)!==pending)return;pendingComposition.delete(target);
   if(target.isConnected&&!composing.has(target))target.dispatchEvent(new Event('input',{bubbles:true}));
  },0);
 },true);
 document.addEventListener('input',event=>{
  if(!conversationInput(event.target))return;
  // Keep unconfirmed pinyin in the browser; Blazor must not render it back into an active IME.
  if(event.isComposing||composing.has(event.target)){event.stopImmediatePropagation();return;}
  pendingComposition.delete(event.target);
 },true);
 document.addEventListener('keydown',event=>{
  if(!input(event.target))return;
  if(event.isComposing||event.keyCode===229||composing.has(event.target)||pendingComposition.has(event.target)){if(conversationInput(event.target))event.stopImmediatePropagation();return;}
  const target=event.target;
  // Phone return stays a newline as Stop switches to Send; live input uses the visible button.
  if(event.key==='Enter'&&conversationInput(target)&&touch.matches)return;
  if((event.key==='ArrowDown'||event.key==='ArrowUp')&&!event.shiftKey&&!event.ctrlKey&&!event.altKey&&!event.metaKey&&conversationInput(target)){
   const options=[...target.closest('.composer').querySelectorAll('[data-conversation-mention]')];
   if(options.length){event.preventDefault();const index=Math.max(0,options.findIndex(o=>o.getAttribute('aria-selected')==='true'));options[(index+(event.key==='ArrowDown'?1:-1)+options.length)%options.length].scrollIntoView({block:'nearest'});}
  }
  if((event.key==='Enter'||event.key==='Tab')&&!event.shiftKey&&!event.ctrlKey&&!event.altKey&&!event.metaKey&&target.matches('textarea[data-conversation-input]')){
   const mention=target.closest('.composer')?.querySelector('[data-conversation-mention][aria-selected="true"]')||target.closest('.composer')?.querySelector('[data-conversation-mention]');
   if(mention&&!mention.disabled&&(event.key==='Tab'||!mention.hasAttribute('data-conversation-mention-complete'))){event.preventDefault();if(!event.repeat)mention.click();return;}
  }
  if(event.key==='Tab'){
   if(!target.matches('textarea[data-conversation-input]')||target.disabled||target.value.length!==0||event.shiftKey||event.ctrlKey||event.altKey||event.metaKey)return;
   const accept=target.closest('.composer')?.querySelector('[data-conversation-accept]');
   if(!accept||accept.disabled)return;
   event.preventDefault();if(!event.repeat)accept.click();return;
  }
  if(event.key!=='Enter')return;
  let button;
  if(target.matches('[data-product-tag-input]'))button=target.closest('.product-tag-editor')?.querySelector('[data-product-tag-add]');
  else if(target.matches('textarea[data-conversation-input]')){
   if(event.shiftKey||event.ctrlKey||event.altKey||event.metaKey)return;
   button=target.closest('.composer,.assistant-compose')?.querySelector('[data-conversation-send]');
  }else{
   const editor=target.closest('.quick-master-create'),category=target.closest('.quick-category-entry');
   button=category?.querySelector('[data-quick-category-save]')||editor?.closest('dialog')?.querySelector('[data-quick-save]');
  }
  event.preventDefault();if(event.repeat)return;
  if(button&&!button.disabled)button.click();
 },true);
})();

// Native paste reuses the file input and its existing Blazor upload queue.
window.monoFileDrop={
 attach:(targetId,inputId)=>{
  const target=document.getElementById(targetId),input=document.getElementById(inputId);
  if(!target||!input||target._fileDrop?.input===input)return;
  window.monoFileDrop.dispose(targetId);
  let depth=0;
  const files=e=>Array.from(e.dataTransfer?.types||[]).includes('Files');
  const reset=()=>{depth=0;target.classList.remove('file-dragging');};
  const selectFiles=list=>{if(input.disabled||!list?.length)return;input.files=list;input.dispatchEvent(new Event('change',{bubbles:true}));};
  const enter=e=>{if(!files(e))return;e.preventDefault();if(input.disabled)return;depth++;target.classList.add('file-dragging');};
  const over=e=>{if(!files(e))return;e.preventDefault();e.dataTransfer.dropEffect=input.disabled?'none':'copy';};
  const leave=e=>{if(!files(e))return;e.preventDefault();if(--depth<=0)reset();};
  const drop=e=>{if(!files(e))return;e.preventDefault();reset();selectFiles(e.dataTransfer.files);};
  const paste=e=>{
   if(!e.target.matches?.('textarea[data-conversation-input]')||input.disabled||!e.clipboardData?.files.length)return;
   // Let the textarea insert any accompanying text at its native selection/caret.
   if(!e.clipboardData.getData('text/plain'))e.preventDefault();
   // Retain a separate FileList after the clipboard event releases its data store.
   const copied=new DataTransfer();for(const file of e.clipboardData.files)copied.items.add(file);
   selectFiles(copied.files);
  };
  for(const [event,handler] of [['dragenter',enter],['dragover',over],['dragleave',leave],['drop',drop],['paste',paste]])target.addEventListener(event,handler);
  target._fileDrop={input,dragenter:enter,dragover:over,dragleave:leave,drop,paste};
 },
 dispose:(targetId,inputId)=>{
  const target=document.getElementById(targetId),state=target?._fileDrop;
  if(!state||inputId&&state.input.id!==inputId)return;
  for(const event of ['dragenter','dragover','dragleave','drop','paste'])target.removeEventListener(event,state[event]);
  target.classList.remove('file-dragging');delete target._fileDrop;
 }
};

// Internal tabs use Blazor routing for history/deep links. Only keyboard focus lives in JS.
(() => {
 let pending=null;
 const reveal=host=>{const selected=host?.querySelector('[role="tab"][aria-selected="true"]');if(!selected)return;const outer=host.getBoundingClientRect(),inner=selected.getBoundingClientRect();if(inner.left<outer.left)host.scrollLeft-=outer.left-inner.left;else if(inner.right>outer.right)host.scrollLeft+=inner.right-outer.right;};
 const restore=host=>{
  if(!pending)return false;
  const tab=document.getElementById(pending);
  if(!tab||host&&!host.contains(tab)||tab.getAttribute('aria-selected')!=='true')return false;
  tab.focus({preventScroll:true});reveal(tab.parentElement);pending=null;return true;
 };
 document.addEventListener('click',event=>{
  const tab=event.target.closest('.internal-tabs [role="tab"]');
  if(tab&&!tab.disabled&&tab.getAttribute('aria-selected')!=='true')pending=tab.id;
  else if(event.target.closest('a[href]'))pending=null;
 });
 document.addEventListener('keydown',event=>{
  const tab=event.target.closest('.internal-tabs [role="tab"]');if(!tab||event.altKey||event.ctrlKey||event.metaKey)return;
  const tabs=[...tab.parentElement.querySelectorAll('[role="tab"]:not(:disabled)')];
  const index=tabs.indexOf(tab);if(index<0)return;
  let next;
  if(event.key==='ArrowRight')next=tabs[(index+1)%tabs.length];
  else if(event.key==='ArrowLeft')next=tabs[(index+tabs.length-1)%tabs.length];
  else if(event.key==='Home')next=tabs[0];
  else if(event.key==='End')next=tabs.at(-1);
  else return;
  event.preventDefault();next.focus({preventScroll:true});next.click();
 });
 window.addEventListener('popstate',()=>{pending=null;});
 window.addEventListener('resize',()=>document.querySelectorAll('.internal-tabs').forEach(reveal));
 window.monoInternalTabs={
  sync:host=>{restore(host);reveal(host);},
  focusPage:()=>{if(restore()||pending||document.activeElement?.matches('.internal-tabs [role="tab"][aria-selected="true"]'))return;const heading=document.querySelector('main h1');if(heading){heading.setAttribute('tabindex','-1');heading.focus({preventScroll:true});}}
 };
})();

// Close the native source menu locally; opening a camera/file picker stays a direct user gesture.
(() => {
 const menus=()=>document.querySelectorAll('[data-file-source-picker].compact details[open]');
 document.addEventListener('change',event=>{
  if(!event.target.matches?.('input[type=file]')||!event.target.files?.length)return;
  const menu=event.target.closest('[data-file-source-picker].compact details');
  if(menu)menu.open=false;
 });
 document.addEventListener('click',event=>{
  const summary=event.target.closest?.('[data-file-source-picker] summary[aria-disabled=true]');
  if(summary)event.preventDefault();
  for(const menu of menus())if(!menu.contains(event.target))menu.open=false;
 });
 document.addEventListener('keydown',event=>{
  if(event.key!=='Escape')return;
  for(const menu of menus()){menu.open=false;menu.querySelector('summary')?.focus();}
 });
})();

window.monoMessages={
 copy:async text=>{try{await navigator.clipboard.writeText(text);return true;}catch{return false;}}
};

window.monoDocumentFocus=label=>{const field=Array.from(document.querySelectorAll("main [aria-label]")).find(e=>e.getAttribute("aria-label")===label);if(field){field.scrollIntoView({block:"center"});field.focus({preventScroll:true});}};

window.monoFeedback={focus:element=>{if(element){element.scrollIntoView({block:"nearest"});element.focus({preventScroll:true});}}};

window.monoContactEditor={open:element=>element?.querySelector("select:not(:disabled),input:not(:disabled)")?.focus(),close:element=>element?.focus({preventScroll:true})};
