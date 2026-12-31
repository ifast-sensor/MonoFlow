const fs=require('fs'),path=require('path'),assert=require('node:assert/strict'),crypto=require('crypto'),{chromium}=require('playwright');
const base=process.env.MONOFLOW_BASE_URL||'http://127.0.0.1:5294',dir=process.env.MONOFLOW_PREVIEW_OUTPUT||'/private/tmp/monoflow-office-preview';
const seed=JSON.parse(fs.readFileSync(path.join(dir,'seed.json'))),hash=b=>crypto.createHash('sha256').update(b).digest('hex');
(async()=>{
 const browser=await chromium.launch({headless:true,executablePath:process.env.MONOFLOW_BROWSER_EXECUTABLE});
 try{
  const context=await browser.newContext({viewport:{width:1440,height:1000}}),page=await context.newPage(),errors=[];
  page.on('pageerror',e=>errors.push(e.message));
  await context.addInitScript(()=>{const descriptor=Object.getOwnPropertyDescriptor(HTMLIFrameElement.prototype,'contentWindow');Object.defineProperty(HTMLIFrameElement.prototype,'contentWindow',{configurable:true,get(){const w=descriptor.get.call(this);if(w)w.print=()=>{window.__printCalls=(window.__printCalls||0)+1;window.__printHtml=w.document.documentElement.outerHTML;};return w;}});});
  async function login(p,login){await p.goto(base+'/login');await p.getByLabel('登录账号',{exact:true}).fill(login);await p.getByLabel('密码',{exact:true}).fill(process.env.MONOFLOW_BROWSER_PASSWORD||'long-test-password');await p.getByRole('button',{name:'登录',exact:true}).click();await p.waitForURL(base+'/');}
  await login(page,'admin');
  for(const output of seed.outputs){
   const url=base+'/files/document-outputs/'+output.id+'/office',original=await (await page.request.get(url)).body();
   await page.goto(base+'/document-outputs/'+output.id+'/preview');
   await page.locator('.paged-preview-text').waitFor();await page.getByRole('button',{name:'完整预览与打印',exact:true}).click();
   const button=page.getByRole('button',{name:'打印',exact:true});await button.waitFor();await page.waitForFunction(()=>!Array.from(document.querySelectorAll('button')).find(b=>b.textContent==='打印')?.disabled);
   assert(await page.locator('.office-preview .trial-scale').count());
   const content=await page.locator('.office-preview .trial-docx,.office-preview .trial-xlsx').innerText();assert(!content.includes('SAMPLE_PRIVATE'));assert(content.includes('预览打印测试公司'));
   for(const width of [1440,390]){await page.setViewportSize({width,height:1000});await page.waitForTimeout(150);assert(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1),'page overflows');await page.screenshot({path:path.join(dir,output.kind+'-'+output.format+'-'+width+'.png')});}
   await page.setViewportSize({width:1440,height:1000});await button.click();await page.waitForFunction(()=>window.__printCalls>0);
   const printed=await page.evaluate(()=>window.__printHtml);assert(!printed.includes('class="sidebar"'));assert(printed.includes('预览打印测试公司'));assert(printed.includes(output.format==='docx'?'docx-wrapper':'trial-xlsx-grid'));
   fs.writeFileSync(path.join(dir,output.kind+'-'+output.format+'-print.html'),printed);
   assert.equal(hash(original),hash(await(await page.request.get(url)).body()));
   console.log('PASS',output.kind,output.format,'preview/print/mobile/original');
  }
  // Exercise the same real browser renderer with multiple sheets, print areas, a logo, formatting and hostile text.
  await page.evaluate(async()=>{
   const workbook=new ExcelJS.Workbook(),first=workbook.addWorksheet('可见一'),second=workbook.addWorksheet('可见二'),hidden=workbook.addWorksheet('不应显示',{state:'hidden'});
   first.getCell('A1').value='<script>window.bad=true</script>';first.getCell('A2').value=123.4;first.getCell('A2').numFmt='#,##0.00';first.mergeCells('A3:B3');first.getCell('A3').value='合并内容';first.pageSetup.printArea='A1:C4';
   const image=workbook.addImage({base64:'data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/X1cAAAAASUVORK5CYII=',extension:'png'});first.addImage(image,{tl:{col:1,row:1},ext:{width:30,height:30}});
   second.getCell('A1').value='第二个工作表';second.getCell('C3').value='第二块打印区域';second.getCell('E5').value='区域外内容';second.pageSetup.printArea='A1:A1&&C3:C3';second.pageSetup.orientation='landscape';hidden.getCell('A1').value='隐藏内容';
   window.__xlsx=await workbook.xlsx.writeBuffer();await monoTemplatePreview.xlsxBuffer(document.querySelector('.office-preview'),window.__xlsx);
  });
  const host=page.locator('.office-preview');const sheetContent=host.locator('.trial-xlsx');assert.equal(await host.locator('.trial-xlsx-sheet').count(),3);assert((await sheetContent.innerText()).includes('第二个工作表'));assert((await sheetContent.innerText()).includes('第二块打印区域'));assert(!(await sheetContent.innerText()).includes('区域外内容'));assert(!(await sheetContent.innerText()).includes('隐藏内容'));assert((await sheetContent.innerText()).includes('123.40'));assert.equal(await host.locator('img').count(),1);assert(await host.locator('img').evaluate(img=>img.complete&&img.naturalWidth>0));assert(!await page.evaluate(()=>window.bad));
  await page.evaluate(()=>monoTemplatePreview.print(document.querySelector('.office-preview')));assert((await page.evaluate(()=>window.__printHtml)).includes('第二个工作表'));
  // Cancelled or superseded fetches must not resurrect an old preview.
  await page.route('**/files/slow-preview',async route=>{await new Promise(r=>setTimeout(r,300));await route.fulfill({status:200,body:Buffer.from('invalid')}).catch(()=>{});});
  await page.evaluate(async()=>{const host=document.querySelector('.office-preview'),pending=monoTemplatePreview.xlsx(host,'/files/slow-preview');monoTemplatePreview.clear(host);await pending;});assert.equal(await host.innerText(),'');
  await page.evaluate(async()=>{const host=document.querySelector('.office-preview');let denied=false;try{await monoTemplatePreview.docx(host,'https://example.invalid/file.docx');}catch{denied=true;}if(!denied)throw Error('cross origin accepted');});
  await page.evaluate(async()=>{
   const saved=window.fetch;let aborted=false;window.fetch=async(url,options)=>new Promise((resolve,reject)=>options.signal.addEventListener('abort',()=>{aborted=true;reject(new DOMException('Cancelled','AbortError'));}));
   try{const box=document.createElement('div');document.body.appendChild(box);const request=monoTemplatePreview.part(box,'/files/cancel-on-close',1);box.remove();await request;if(!aborted)throw Error('Closing a paged preview did not cancel fetch');}finally{window.fetch=saved;}
  });
  const reader=await browser.newPage();await login(reader,'preview-reader');const quote=seed.outputs.find(o=>o.kind==='quotation');await reader.goto(base+'/document-outputs/'+quote.id+'/preview');await reader.getByRole('main').getByRole('alert').waitFor();assert.equal(await reader.locator('.office-preview').count(),0);assert.equal((await reader.request.get(base+'/files/document-outputs/'+quote.id+'/office?preview=true')).status(),404);
  assert.deepEqual(errors,[]);console.log('PASS multiple sheets/print areas/images/formats/cleanup/authorization');
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
