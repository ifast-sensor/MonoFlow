// Uses a simulated browser recognition service on the real app. It does not
// measure microphone accuracy or the availability of a vendor's speech service.
const {chromium}=require('playwright');
const assert=require('node:assert/strict'),fs=require('node:fs'),path=require('node:path');
const base=process.env.MONOFLOW_BASE_URL||'http://127.0.0.1:5198',password=process.env.MONOFLOW_BROWSER_PASSWORD;
assert(password,'Use an isolated database and test account.');
const out=path.resolve(__dirname,'../../artifacts/browser-voice-input');fs.mkdirSync(out,{recursive:true});
let browser;
async function openChat(context){
 const page=await context.newPage();page.on('dialog',d=>d.accept());
 await page.goto(base+'/login');await page.getByLabel('登录账号',{exact:true}).fill('admin');await page.getByLabel('密码',{exact:true}).fill(password);await page.getByRole('button',{name:'登录',exact:true}).click();await page.waitForURL(base+'/');await page.goto(base+'/xiaoyi');await page.getByRole('button',{name:'新建会话',exact:true}).click();await page.waitForURL(/xiaoyi\/[a-f0-9-]{36}$/);await page.locator('.composer').waitFor();return page;
}
async function photo(page){
 const picker=page.locator('.composer [data-file-source-picker]');await picker.locator('summary').click();await picker.locator('input[type=file]:not(:disabled)[aria-label="拍照"]').setInputFiles(path.resolve(__dirname,'../MonoFlow.Tests/Fixtures/product.jpg'));await page.locator('.file-state').filter({hasText:'待发送'}).waitFor();
}
(async()=>{
 browser=await chromium.launch({headless:true,executablePath:process.env.MONOFLOW_BROWSER_EXECUTABLE});
 for(const supported of [true,false]){
  const context=await browser.newContext({viewport:{width:390,height:844},isMobile:true,hasTouch:true});
  await context.addInitScript(enabled=>{
   window.__voices=[];
   class Recognition {
    constructor(){window.__voices.push(this);}
    start(){this.started=true;}
    stop(){this.stopped=true;}
    abort(){this.aborted=true;}
    result(text){const result=[{transcript:text}];result.isFinal=true;this.onresult?.({resultIndex:0,results:[result]});}
    end(){this.onend?.();}
    error(code){this.onerror?.({error:code});}
   }
   Object.defineProperty(window,'SpeechRecognition',{configurable:true,value:undefined});
   Object.defineProperty(window,'webkitSpeechRecognition',{configurable:true,value:enabled?Recognition:undefined});
  },supported);
  const page=await openChat(context),errors=[];page.on('pageerror',error=>errors.push(error.message));
  const voice=page.locator('.voice-button'),input=page.getByLabel('发给小易',{exact:true});
  await photo(page);await page.locator('.composer-voice-hint').waitFor();
  if(!supported){
   assert(!await voice.isVisible());assert((await page.locator('.composer-voice-hint').innerText()).includes('手机键盘'));await input.fill('使用键盘输入');assert.equal(await input.inputValue(),'使用键盘输入');await input.fill('');
   await page.screenshot({path:path.join(out,'unsupported-phone.png'),fullPage:true});
  }else{
   await voice.waitFor();assert((await page.locator('.composer-voice-hint').innerText()).includes('麦克风'));
   await page.screenshot({path:path.join(out,'supported-phone.png'),fullPage:true});
   await voice.click();await page.getByRole('button',{name:'结束语音输入',exact:true}).waitFor();assert(await page.locator('[data-conversation-send]').isDisabled());
   await page.screenshot({path:path.join(out,'listening-phone.png'),fullPage:true});
   await page.evaluate(()=>window.__voices.at(-1).result('这是今天的签收回单，请归档。'));
   await page.waitForFunction(()=>document.querySelector('[data-conversation-input]').value==='这是今天的签收回单，请归档。');
   await page.evaluate(()=>window.__voices.at(-1).end());await page.getByRole('button',{name:'语音输入',exact:true}).waitFor();
   assert.equal(await input.inputValue(),'这是今天的签收回单，请归档。','transcript survives the server render');
   assert.equal(await page.locator('.conversation-upload-item').count(),1,'attachment stays in draft');assert.equal(await page.locator('.message.user').count(),0,'voice never sends automatically');
   await input.fill('已有说明');await input.evaluate(field=>field.setSelectionRange(field.value.length,field.value.length));await voice.click();await page.getByRole('button',{name:'结束语音输入',exact:true}).waitFor();await voice.click();await page.getByText('正在识别，再点一次取消。',{exact:true}).waitFor();
   await page.evaluate(()=>{window.__voices.at(-1).result('，补充签收日期');window.__voices.at(-1).end();});await page.waitForFunction(()=>document.querySelector('[data-conversation-input]').value==='已有说明，补充签收日期');
   await voice.click();await page.getByRole('button',{name:'结束语音输入',exact:true}).waitFor();await input.fill('手动修改的说明');await page.waitForFunction(()=>window.__voices.at(-1).aborted);assert.equal(await input.inputValue(),'手动修改的说明');
   await page.setViewportSize({width:1280,height:900});await page.screenshot({path:path.join(out,'supported-desktop.png'),fullPage:true});
   // Detaching the old composer stops the service before a late callback can change a new draft.
   await voice.click();await page.getByRole('button',{name:'结束语音输入',exact:true}).waitFor();await page.evaluate(()=>{window.__old=window.__voices.at(-1);window.__late=window.__old.onresult;});
   const previous=page.url();await page.getByRole('button',{name:'新建会话',exact:true}).click();await page.waitForURL(url=>url.href!==previous&&/xiaoyi\/[a-f0-9-]{36}$/.test(url.href));await page.waitForFunction(()=>window.__old.aborted);
   await page.evaluate(()=>{const result=[{transcript:'不应进入新会话'}];result.isFinal=true;window.__late({resultIndex:0,results:[result]});});assert.equal(await input.inputValue(),'');
   await photo(page);await voice.waitFor();await voice.click();await page.getByRole('button',{name:'结束语音输入',exact:true}).waitFor();await page.evaluate(()=>window.__voices.at(-1).error('not-allowed'));await voice.waitFor({state:'hidden'});
   await page.setViewportSize({width:390,height:844});await page.getByText('麦克风未获授权，可使用键盘语音或打字。',{exact:true}).waitFor();assert((await page.locator('.composer-voice-hint').innerText()).includes('手机键盘'));await page.screenshot({path:path.join(out,'permission-fallback.png'),fullPage:true});
   await input.fill('改用键盘输入');assert.equal(await input.inputValue(),'改用键盘输入');
  }
  assert(!await page.evaluate(()=>document.documentElement.scrollWidth>innerWidth));assert.deepEqual(errors,[]);await context.close();
 }
 console.log('PASS real composer with simulated speech: progressive display, transcript input, draft preservation, stop, typing, navigation, permission fallback, mobile and desktop layouts');
})().catch(error=>{console.error(error);process.exitCode=1;}).finally(async()=>await browser?.close());
