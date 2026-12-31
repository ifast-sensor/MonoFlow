// Run against an isolated database with an editable order and an attachment-authorized test user.
// Set MONOFLOW_BASE_URL, MONOFLOW_BROWSER_PASSWORD and MONOFLOW_QA_ORDER_ID.
const { chromium }=require('playwright');
const assert=require('node:assert/strict'),fs=require('node:fs'),path=require('node:path');
const root=path.resolve(__dirname,'../..'),out=path.join(root,'artifacts/mobile-upload');
const base=process.env.MONOFLOW_BASE_URL||'http://127.0.0.1:5199',order=process.env.MONOFLOW_QA_ORDER_ID;
assert(order&&process.env.MONOFLOW_BROWSER_PASSWORD,'Provide an isolated QA order and login password.');
fs.mkdirSync(out,{recursive:true});
const photo=path.join(root,'tests/MonoFlow.Tests/Fixtures/product.jpg'),album=path.join(root,'tests/MonoFlow.Tests/Fixtures/product.png');
const input=(scope,label)=>scope.locator(`input[type=file]:not(:disabled)[aria-label="${label}"]`);
let browser,page;
(async()=>{
 browser=await chromium.launch({headless:true,executablePath:process.env.MONOFLOW_BROWSER_EXECUTABLE});const results=[];
 for(const width of [390,1280]){
  const context=await browser.newContext({viewport:{width,height:900},isMobile:width<600,hasTouch:width<600});page=await context.newPage();const errors=[];
  page.on('pageerror',e=>errors.push(e.message));page.on('dialog',d=>d.accept());
  await page.goto(base+'/login');await page.getByLabel('登录账号',{exact:true}).fill(process.env.MONOFLOW_BROWSER_USER||'admin');await page.getByLabel('密码',{exact:true}).fill(process.env.MONOFLOW_BROWSER_PASSWORD);await page.getByRole('button',{name:'登录',exact:true}).click();await page.waitForURL(base+'/');
  await page.goto(base+'/xiaoyi');await page.getByRole('button',{name:'新建会话',exact:true}).click();await page.waitForURL(/xiaoyi\/[a-f0-9-]{36}$/);await page.locator('.composer').waitFor();const chat=page.url();
  const picker=page.locator('.composer [data-file-source-picker]'),summary=picker.locator('summary');
  await summary.click();await input(picker,'拍照').waitFor({state:'visible'});assert.equal(await input(picker,'拍照').getAttribute('capture'),'environment');assert.equal(await input(picker,'相册').getAttribute('capture'),null);
  await page.screenshot({path:path.join(out,`menu-${width}.png`),fullPage:true});
  const menuBox=await picker.locator('.file-source-options').boundingBox();assert(menuBox.x>=0&&menuBox.x+menuBox.width<=width,'menu within viewport');
  await page.keyboard.press('Escape');assert.equal(await picker.locator('details').getAttribute('open'),null);
  await summary.click();await input(picker,'拍照').setInputFiles(photo);await page.locator('.file-state').filter({hasText:'待发送'}).waitFor();
  assert.equal(await picker.locator('details').getAttribute('open'),null,'picker closes after selection');
  await summary.click();await input(picker,'相册').setInputFiles([]);assert.equal(await page.locator('.conversation-upload-item').count(),1,'cancelling keeps first photo');
  await input(picker,'相册').setInputFiles(album);await page.locator('.file-state').filter({hasText:'待发送'}).nth(1).waitFor();
  await summary.click();await input(picker,'文件').setInputFiles({name:'微信文件.txt',mimeType:'text/plain',buffer:Buffer.from('mobile file import')});await page.locator('.file-state').filter({hasText:'待发送'}).nth(2).waitFor();
  await page.getByLabel('发给小易',{exact:true}).fill('这是客户回单，请核对');
  assert.equal(await page.locator('.upload-thumb').count(),2);assert.equal(await page.locator('.composer input[type=file]').count(),3,'completed inputs released');
  await page.screenshot({path:path.join(out,`files-${width}.png`),fullPage:true});assert(!await page.evaluate(()=>document.documentElement.scrollWidth>innerWidth),'no horizontal overflow');
  // Selecting the same content again is still handled by the existing queue deduplication.
  await summary.click();await input(picker,'相册').setInputFiles(album);
  await page.waitForFunction(()=>document.querySelectorAll('.conversation-upload-item').length===3&&document.querySelectorAll('.composer input[type=file]').length===3);
  await page.getByRole('button',{name:'移除文件 微信文件.txt',exact:true}).click();await page.getByRole('button',{name:'移除文件 微信文件.txt',exact:true}).waitFor({state:'detached'});assert.equal(await page.locator('.conversation-upload-item').count(),2);
  // The guidance opens separately so the unsent draft stays in the conversation.
  await summary.click();const popupTask=page.waitForEvent('popup');await picker.getByRole('link',{name:'查看方法',exact:true}).click();const help=await popupTask;await help.getByRole('heading',{name:'手机拍照与文件上传',exact:true}).waitFor();await help.close();assert.equal(await page.getByLabel('发给小易',{exact:true}).inputValue(),'这是客户回单，请核对');
  // Save via the existing conversation-file service, then verify persistence after reload.
  await page.goto(chat+'/files');const upload=page.locator('.conversation-upload');await input(upload,'相册').waitFor({state:'visible'});
  const name=`mobile-${width}-${Date.now()}.txt`;await input(upload,'文件').setInputFiles({name,mimeType:'text/plain',buffer:Buffer.from('saved mobile upload')});await page.getByRole('button',{name:'上传附件',exact:true}).click();await page.locator('tbody').getByText(name,{exact:true}).waitFor();await page.reload();await page.locator('tbody').getByText(name,{exact:true}).waitFor();
  // Same picker on an actual order, with the existing attachment save path.
  await page.goto(base+'/orders/'+order);await page.getByRole('tab',{name:'附件',exact:true}).click();const attachments=page.locator('.attachment-panel');await input(attachments,'拍照').waitFor({state:'visible'});
  const beforeStatus=await page.locator('.document-header .tag').allTextContents();assert(beforeStatus.length>0,'document status rendered');
  const receipt=`mobile-receipt-${width}-${Date.now()}.jpg`;await input(attachments,'拍照').setInputFiles({name:receipt,mimeType:'image/jpeg',buffer:fs.readFileSync(photo)});await attachments.getByRole('button',{name:'上传附件',exact:true}).click();await attachments.locator('.attachment-entry').filter({hasText:receipt}).waitFor();
  assert.deepEqual(await page.locator('.document-header .tag').allTextContents(),beforeStatus,'upload does not change document status');
  await page.reload();await page.getByRole('tab',{name:'附件',exact:true}).click();await page.locator('.attachment-entry').filter({hasText:receipt}).waitFor();
  assert(!await page.evaluate(()=>document.documentElement.scrollWidth>innerWidth),'document no horizontal overflow');await page.screenshot({path:path.join(out,`order-${width}.png`),fullPage:true});
  assert.deepEqual(errors,[]);results.push({width,chat,checks:'native picker attributes, cancellation, multi-source queue, thumbnails, dedup, release, guidance, saved conversation and order attachments, layout'});await context.close();
 }
 fs.writeFileSync(path.join(out,'result.json'),JSON.stringify(results,null,2));console.log('PASS mobile upload: phone and desktop, shared picker, queue and persistence');
})().catch(async e=>{if(page&&!page.isClosed()){await page.screenshot({path:path.join(out,'failure.png'),fullPage:true});console.error((await page.locator('body').innerText()).slice(-2000));}console.error(e);process.exitCode=1;}).finally(async()=>{await browser?.close();});
