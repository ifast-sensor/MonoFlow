// Exact company-template regression fixtures: three trial scenarios and a saved test quotation.
const fs=require('fs'),path=require('path'),http=require('http'),assert=require('node:assert/strict'),crypto=require('crypto'),{chromium}=require('playwright');
const root=path.resolve(__dirname,'../..'),web=path.join(root,'src/MonoFlow.Web/wwwroot'),fixtures=path.join(root,'tests/fixtures/company-template-preview');
const scenarios=['single','multiple','long','saved'],documents=['shipment','parts','service','system','rental'],hash=b=>crypto.createHash('sha256').update(b).digest('hex');
const server=http.createServer((req,res)=>{
 const url=new URL(req.url,'http://localhost').pathname;
 if(url==='/'){res.setHeader('Content-Type','text/html');return res.end('<!doctype html><html><meta charset="utf-8"><body><div id="preview" style="width:900px"></div><script src="/template-preview.js"></script></body></html>');}
 const name=url.startsWith('/files/')?path.basename(url):null;
 const file=name&&(scenarios.some(s=>name===s+'.xlsx')||documents.some(s=>name===s+'.docx'))?path.join(fixtures,name):['/template-preview.js','/template-preview.css','/vendor/jszip.min.js','/vendor/exceljs.min.js','/vendor/docx-preview.min.js'].includes(url)?path.join(web,url):null;
 if(!file){res.writeHead(404);return res.end();}
 res.setHeader('Content-Type',url.endsWith('.js')?'application/javascript':url.endsWith('.css')?'text/css':'application/octet-stream');res.end(fs.readFileSync(file));
});
(async()=>{
 await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve));
 const base='http://127.0.0.1:'+server.address().port;
 const browser=await chromium.launch({headless:true,executablePath:process.env.MONOFLOW_BROWSER_EXECUTABLE});
 try{
  const page=await browser.newPage({viewport:{width:1200,height:950}}),errors=[];
  page.on('pageerror',e=>errors.push(e.message));await page.goto(base);
  for(const scenario of scenarios){
   const file=path.join(fixtures,scenario+'.xlsx'),before=hash(fs.readFileSync(file));
   await page.evaluate(async scenario=>{await monoTemplatePreview.xlsx(document.querySelector('#preview'),'/files/'+scenario+'.xlsx');},scenario);
   assert.equal(await page.locator('#preview .trial-xlsx-sheet').count(),1);
   assert.equal(await page.locator('#preview .trial-xlsx-head strong').count(),0,'single-sheet preview must not present the worksheet name as a document title');
   const text=await page.locator('#preview .trial-xlsx').innerText();
   assert(text.includes('含税单价'));assert(text.includes('含税合计'));
   if(scenario==='multiple')assert(text.includes('045'));
   if(scenario==='long')assert(text.includes('长长长'));
   if(scenario==='saved')assert(text.includes('4,200.00'));
   assert.equal(await page.locator('#preview .error').count(),0);
   assert.equal(hash(fs.readFileSync(file)),before,'preview modified the original');
   if(process.env.MONOFLOW_PREVIEW_OUTPUT){fs.mkdirSync(process.env.MONOFLOW_PREVIEW_OUTPUT,{recursive:true});await page.screenshot({path:path.join(process.env.MONOFLOW_PREVIEW_OUTPUT,scenario+'.png'),fullPage:true});}
   console.log('PASS',scenario,'real ExcelJS preview, values and unchanged original');
  }
  for(const name of documents){
   const file=path.join(fixtures,name+'.docx'),before=hash(fs.readFileSync(file));
   await page.evaluate(async name=>{await monoTemplatePreview.docx(document.querySelector('#preview'),'/files/'+name+'.docx');},name);
   const text=await page.locator('#preview .trial-docx').innerText();assert(text.includes(name==='shipment'?'DN-2026-':'CT-2026-'));
   if(name==='shipment'){assert(text.includes('业务标题：'));assert(!text.includes('项目：'));}
   assert.equal(await page.locator('#preview .error').count(),0);assert.equal(hash(fs.readFileSync(file)),before);
   if(process.env.MONOFLOW_PREVIEW_OUTPUT)await page.screenshot({path:path.join(process.env.MONOFLOW_PREVIEW_OUTPUT,name+'.png'),fullPage:true});
   console.log('PASS',name,'real Word preview and unchanged original');
  }
  // Ordinary workbooks and text resembling XML tags must survive without content rewriting.
  await page.evaluate(async()=>{
   const book=new ExcelJS.Workbook(),sheet=book.addWorksheet('普通工作表');
   sheet.getCell('A1').value='<x:sheet>原样显示</x:sheet>';sheet.getCell('A1').alignment={wrapText:true};
   await monoTemplatePreview.xlsxBuffer(document.querySelector('#preview'),await book.xlsx.writeBuffer());
  });
  assert((await page.locator('#preview .trial-xlsx').innerText()).includes('<x:sheet>原样显示</x:sheet>'));
  // Multi-sheet files still need names to distinguish their contents.
  await page.evaluate(async()=>{
   const book=new ExcelJS.Workbook();
   book.addWorksheet('报价明细').getCell('A1').value='明细';
   book.addWorksheet('商务条款').getCell('A1').value='条款';
   await monoTemplatePreview.xlsxBuffer(document.querySelector('#preview'),await book.xlsx.writeBuffer());
  });
  assert.deepEqual(await page.locator('#preview .trial-xlsx-head strong').allTextContents(),['报价明细','商务条款']);
  // The original failure is reproducible without the shared compatibility layer.
  const rawError=await page.evaluate(async()=>{try{const book=new ExcelJS.Workbook();await book.xlsx.load(await(await fetch('/files/long.xlsx')).arrayBuffer());return '';}catch(e){return e.message;}});
  assert.match(rawError,/sheets/);assert.deepEqual(errors,[]);
 }finally{await browser.close();server.close();}
})().catch(e=>{console.error(e);server.close();process.exitCode=1;});
