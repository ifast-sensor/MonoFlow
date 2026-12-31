// Apply before styles load, then bind the preference to the signed-in account.
(() => {
 const media=window.matchMedia('(prefers-color-scheme: dark)');
 let account='anonymous',preference='system';
 const valid=value=>['system','light','dark'].includes(value)?value:'system';
 const read=key=>{try{return valid(localStorage.getItem('monoflow.appearance.'+key));}catch{return 'system';}};
 const apply=()=>{
  document.documentElement.dataset.theme=preference==='system'?(media.matches?'dark':'light'):preference;
  document.documentElement.dataset.themePreference=preference;
 };
 try{account=localStorage.getItem('monoflow.appearance.account')||account;}catch{}
 preference=read(account);apply();
 media.addEventListener('change',()=>{if(preference==='system')apply();});
 window.addEventListener('storage',event=>{
  if(event.key==='monoflow.appearance.'+account){preference=read(account);apply();}
 });
 window.monoAppearance={
  bind:key=>{account=key;preference=read(key);try{localStorage.setItem('monoflow.appearance.account',key);}catch{}apply();return preference;},
  choose:(key,value)=>{account=key;preference=valid(value);try{localStorage.setItem('monoflow.appearance.'+key,preference);localStorage.setItem('monoflow.appearance.account',key);}catch{}apply();}
 };
})();
