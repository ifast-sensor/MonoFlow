const fs=require('fs'),path=require('path'),assert=require('node:assert/strict'),crypto=require('crypto'),{chromium}=require('playwright');
const base=process.env.MONOFLOW_BASE_URL||'http://127.0.0.1:5296',dir=process.env.MONOFLOW_ATTACHMENT_PREVIEW_OUTPUT||'/private/tmp/mf-attachment-preview';
const seed=JSON.parse(fs.readFileSync(path.join(dir,'seed.json'),'utf8')),hash=b=>crypto.createHash('sha256').update(b).digest('hex');
(async()=>{
 const browser=await chromium.launch({headless:true,executablePath:process.env.MONOFLOW_BROWSER_EXECUTABLE});
 try{
  const context=await browser.newContext({viewport:{width:1440,height:1000}}),page=await context.newPage(),errors=[],requests=[];page.on('request',r=>requests.push(r.url()));
  page.on('pageerror',e=>errors.push(e.message));
  await context.addInitScript(()=>{const descriptor=Object.getOwnPropertyDescriptor(HTMLIFrameElement.prototype,'contentWindow');Object.defineProperty(HTMLIFrameElement.prototype,'contentWindow',{configurable:true,get(){const w=descriptor.get.call(this);if(w&&this.title==='打印文件')w.print=()=>{window.__printCalls=(window.__printCalls||0)+1;};return w;}});});
  async function login(p,name){await p.goto(base+'/login');await p.getByLabel('登录账号',{exact:true}).fill(name);await p.getByLabel('密码',{exact:true}).fill(process.env.MONOFLOW_BROWSER_PASSWORD||'long-test-password');await p.getByRole('button',{name:'登录',exact:true}).click();await p.waitForURL(base+'/');}
  await login(page,'admin');
  for(const file of seed.attachments){
   const url=base+'/files/attachments/'+file.id+'/download',original=await page.request.get(url);assert.equal(original.status(),200);const bytes=await original.body();
   requests.length=0;await page.goto(base+'/attachments/'+file.id+'/preview');
   await page.getByRole('heading',{name:file.kind+'-preview.'+file.format,exact:true}).waitFor();
   const office=['docx','xlsx'].includes(file.format);
   if(office){await page.locator('.paged-file-preview pre').waitFor();assert(!requests.some(u=>new URL(u).pathname==='/files/attachments/'+file.id+'/preview'&&!new URL(u).searchParams.has('previewPage')));await page.getByRole('button',{name:'完整预览与打印',exact:true}).click();await page.waitForFunction(()=>{const b=Array.from(document.querySelectorAll('button')).find(b=>b.textContent==='打印');return b&&!b.disabled;});assert(await page.locator('.office-preview .trial-scale').count());assert((await page.locator('.office-preview .trial-docx,.office-preview .trial-xlsx').innerText()).includes('SAMPLE_PRIVATE'));}
   else if(file.format==='pdf'){await page.locator('.paged-preview-image').waitFor();await page.getByText('第 1 / 48 页',{exact:true}).waitFor();assert.equal(await page.locator('iframe.pdf-preview').count(),0);assert(requests.some(u=>u.includes('previewPage=1')));assert(!requests.some(u=>new URL(u).pathname==='/files/attachments/'+file.id+'/preview'&&!new URL(u).searchParams.has('previewPage')));await page.getByRole('button',{name:'下一页',exact:true}).click();await page.getByText('第 2 / 48 页',{exact:true}).waitFor();}
   else if(file.format==='png'){await page.waitForFunction(()=>{const img=document.querySelector('.file-image-preview img');return img&&img.complete&&img.naturalWidth>0;});await page.getByRole('button',{name:'放大图片',exact:true}).click();await page.getByRole('dialog',{name:'图片预览'}).waitFor();await page.getByRole('button',{name:'关闭',exact:true}).click();}
   const reloaded=page.waitForResponse(r=>r.url().includes('/files/attachments/'+file.id+'/preview'));
   await page.getByRole('button',{name:'重新加载预览',exact:true}).click();assert.equal((await reloaded).status(),200);
   if(office)await page.waitForFunction(()=>{const b=Array.from(document.querySelectorAll('button')).find(b=>b.textContent==='打印');return b&&!b.disabled;});
   for(const width of [1440,390]){await page.setViewportSize({width,height:1000});await page.waitForTimeout(120);assert(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1),'preview overflow '+file.format);if(file.kind==='order')await page.screenshot({path:path.join(dir,file.format+'-'+width+'.png')});}
   await page.setViewportSize({width:1440,height:1000});
   if(office){await page.getByRole('button',{name:'打印',exact:true}).click();await page.waitForFunction(()=>window.__printCalls>0);}
   assert.equal(hash(bytes),hash(await(await page.request.get(url)).body()));console.log('PASS',file.kind,file.format,'preview/reload/layout/original');
  }
  for(const source of seed.knowledge||[]){
   await page.goto(base+'/knowledge/'+source.id);await page.locator('.knowledge-versions').getByRole('button',{name:'预览原件',exact:true}).first().click();
   if(source.format==='pdf'){await page.locator('.paged-preview-image').waitFor();await page.getByText('第 1 / 48 页',{exact:true}).waitFor();await page.getByRole('button',{name:'下一页',exact:true}).click();await page.getByText('第 2 / 48 页',{exact:true}).waitFor();}
   else await page.locator('.paged-file-preview').filter({hasText:/资料预览内容|SAMPLE_PRIVATE/}).waitFor();
   await page.locator('.knowledge-preview').getByRole('button',{name:'收起',exact:true}).click();await page.locator('.knowledge-preview').waitFor({state:'detached'});console.log('PASS knowledge',source.format,'paged/close');
  }
  const order=seed.attachments.find(f=>f.kind==='order');await page.goto(base+'/orders/'+order.document+'?section=files');
  for(const file of seed.attachments.filter(f=>f.kind==='order'))await page.locator('.attachment-entry').filter({hasText:'order-preview.'+file.format}).getByRole('link',{name:'预览',exact:true}).evaluate((a,id)=>{if(a.getAttribute('href')!=='attachments/'+id+'/preview')throw Error('preview entry is not unified');},file.id);
  const reader=await context.browser().newPage();await login(reader,'attachment-preview-reader');await reader.goto(base+'/attachments/'+order.id+'/preview');await reader.getByRole('main').getByRole('alert').waitFor();assert.equal(await reader.locator('.office-preview,.pdf-preview,.file-image-preview').count(),0);assert.equal((await reader.request.get(base+'/files/attachments/'+order.id+'/preview?previewPage=1')).status(),404);assert.equal((await reader.request.get(base+'/files/attachments/'+order.id+'/download')).status(),404);
  await page.goto(base+'/attachments/'+seed.removed+'/preview');await page.getByRole('main').getByRole('alert').waitFor();assert.equal(await page.locator('.office-preview,.pdf-preview,.file-image-preview').count(),0);assert.equal((await page.request.get(base+'/files/attachments/'+seed.removed+'/preview?previewPage=1')).status(),404);
  await page.goto(base+'/xiaoyi/help?topic=attachments');await page.getByText('PDF 默认按页加载，Word / Excel 按内容分段预览；查看图片、完整排版或打印时打开完整预览。Office 排版允许近似，复杂版式请下载原件核对。预览和打印不改变单据状态，签署与签收仍须单独办理。',{exact:true}).waitFor();
  assert.deepEqual(errors,[]);console.log('PASS unified entries, permissions, removed files and synchronized help');
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
