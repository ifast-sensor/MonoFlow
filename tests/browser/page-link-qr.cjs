// Isolated QA users: an owner and a different user without access to the owner's private chats.
// Requires playwright and jsqr; set MONOFLOW_BASE_URL and MONOFLOW_BROWSER_PASSWORD.
const {chromium}=require('playwright'),jsQR=require(process.env.MONOFLOW_QR_DECODER||'jsqr');
const fs=require('node:fs'),path=require('node:path'),assert=require('node:assert/strict');
const root=path.resolve(__dirname,'../..'),out=path.join(root,'artifacts/page-link-qr');fs.mkdirSync(out,{recursive:true});
const base=process.env.MONOFLOW_BASE_URL||'http://127.0.0.1:5198',password=process.env.MONOFLOW_BROWSER_PASSWORD;
assert(password,'Use a test account in an isolated database.');let browser,page;
async function login(p,user='admin'){
 await p.getByLabel('登录账号',{exact:true}).fill(user);await p.getByLabel('密码',{exact:true}).fill(password);await p.getByRole('button',{name:'登录',exact:true}).click();
}
async function inline(p,expected,file){
 const image=p.locator('.page-link-thumbnail img:visible');await image.waitFor();
 const pixels=await image.evaluate(async img=>{await img.decode();const canvas=document.createElement('canvas');canvas.width=112;canvas.height=112;const ctx=canvas.getContext('2d');ctx.imageSmoothingEnabled=false;ctx.drawImage(img,0,0,112,112);return Array.from(ctx.getImageData(0,0,112,112).data);});
 assert.equal(jsQR(Uint8ClampedArray.from(pixels),112,112)?.data,expected,'inline QR decodes at displayed size');
 await p.locator('.page-link-inline:visible').getByRole('button',{name:'复制链接',exact:true}).click();
 await p.getByRole('status').filter({hasText:'已复制'}).waitFor();assert.equal(await p.evaluate(()=>navigator.clipboard.readText()),expected);
 assert(!await p.evaluate(()=>document.documentElement.scrollWidth>innerWidth),'no horizontal overflow');
 await p.screenshot({path:path.join(out,file),fullPage:true});
}
async function decode(p){
 const img=p.getByRole('dialog',{name:'手机扫码打开',exact:true}).getByAltText('手机访问二维码');await img.waitFor();
 const pixels=await img.evaluate(async image=>{await image.decode();const canvas=document.createElement('canvas');canvas.width=image.naturalWidth;canvas.height=image.naturalHeight;const ctx=canvas.getContext('2d');ctx.drawImage(image,0,0);return {width:canvas.width,height:canvas.height,data:Array.from(ctx.getImageData(0,0,canvas.width,canvas.height).data)};});
 const code=jsQR(Uint8ClampedArray.from(pixels.data),pixels.width,pixels.height);assert(code,'QR image can be decoded');assert.equal(code.data,await p.getByLabel('页面链接',{exact:true}).inputValue());return code.data;
}
(async()=>{
 browser=await chromium.launch({headless:true,executablePath:process.env.MONOFLOW_BROWSER_EXECUTABLE});
 const desktop=await browser.newContext({viewport:{width:1280,height:900},permissions:['clipboard-read','clipboard-write']});page=await desktop.newPage();const errors=[];page.on('pageerror',e=>errors.push(e.message));
 await page.goto(base+'/login');await inline(page,base+'/login?returnUrl=%2Fxiaoyi','login-inline.png');await page.getByRole('button',{name:'放大二维码',exact:true}).click();
 const entry=await decode(page);assert.equal(entry,base+'/login?returnUrl=%2Fxiaoyi');
 await page.screenshot({path:path.join(out,'login-qr.png'),fullPage:true});
 await page.getByRole('dialog').getByRole('button',{name:'复制链接',exact:true}).click();await page.getByRole('status').filter({hasText:'已复制'}).waitFor();assert.equal(await page.evaluate(()=>navigator.clipboard.readText()),entry);
 await page.getByRole('button',{name:'关闭',exact:true}).click();await page.getByRole('dialog').waitFor({state:'detached'});await login(page);await page.waitForURL(base+'/');await page.goto(base+'/xiaoyi');
 await inline(page,base+'/xiaoyi','xiaoyi-home-inline.png');assert.equal(await page.locator('.conversation-phone-link strong').innerText(),'手机打开小易');await page.getByRole('button',{name:'放大二维码',exact:true}).click();assert.equal(await decode(page),base+'/xiaoyi');await page.keyboard.press('Escape');await page.getByRole('dialog').waitFor({state:'detached'});
 await page.getByRole('button',{name:'新建会话',exact:true}).click();await page.waitForURL(/xiaoyi\/[a-f0-9-]{36}$/);const first=page.url();await page.locator('.composer').waitFor();
 await inline(page,first,'conversation-inline.png');await page.getByRole('button',{name:'放大二维码',exact:true}).click();const chat=await decode(page);assert.equal(chat,first);await page.screenshot({path:path.join(out,'conversation-qr.png'),fullPage:true});
 await page.getByRole('button',{name:'关闭',exact:true}).click();await page.getByRole('button',{name:'新建会话',exact:true}).click();await page.waitForURL(u=>u.href!==first&&/xiaoyi\/[a-f0-9-]{36}$/.test(u.href));
 const second=page.url();await inline(page,second,'conversation-switched-inline.png');await page.getByRole('button',{name:'放大二维码',exact:true}).click();assert.equal(await decode(page),second);assert.notEqual(second,first);
 await page.getByRole('button',{name:'关闭',exact:true}).click();await page.getByRole('dialog').waitFor({state:'detached'});
 for(const width of [1024,820,390]){
  await page.setViewportSize({width,height:900});assert(!await page.locator('.conversation-phone-link').isVisible());
  assert.equal(await page.getByRole('button',{name:'手机继续',exact:true}).isVisible(),width>760);
  assert(!await page.evaluate(()=>document.documentElement.scrollWidth>innerWidth),'no overflow at '+width);
  if(width===1024){await page.getByRole('button',{name:'手机继续',exact:true}).click();assert.equal(await decode(page),second);await page.keyboard.press('Escape');await page.getByRole('dialog').waitFor({state:'detached'});}
  await page.screenshot({path:path.join(out,'conversation-'+width+'.png'),fullPage:true});
 }
 await page.setViewportSize({width:1280,height:900});
 // A fresh mobile context simulates opening the decoded link after scanning.
 const mobile=await browser.newContext({viewport:{width:390,height:844},isMobile:true,hasTouch:true});const phone=await mobile.newPage();phone.on('pageerror',e=>errors.push(e.message));
 await phone.goto(chat);await phone.getByLabel('登录账号',{exact:true}).waitFor();assert.equal(new URL(phone.url()).searchParams.get('returnUrl'),new URL(chat).pathname);
 assert(!await phone.getByRole('button',{name:'放大二维码',exact:true}).isVisible(),'QR entry hidden on phone login');
 // The desktop login QR preserves an existing target as well.
 const targetLogin=await desktop.newPage();await targetLogin.goto(base+'/login?returnUrl='+encodeURIComponent(new URL(chat).pathname));await targetLogin.getByRole('button',{name:'放大二维码',exact:true}).click();const targetCode=await decode(targetLogin);assert.equal(new URL(targetCode).searchParams.get('returnUrl'),new URL(chat).pathname);await targetLogin.close();
 await login(phone);await phone.waitForURL(chat);await phone.locator('.composer').waitFor();assert(!await phone.getByRole('button',{name:'手机继续',exact:true}).isVisible(),'QR entry hidden on phone conversation');
 await phone.goto(second);await phone.locator('.composer').waitFor();assert.equal(phone.url(),second,'existing phone session opens conversation directly');await phone.screenshot({path:path.join(out,'phone-conversation.png'),fullPage:true});
 const guestContext=await browser.newContext({viewport:{width:390,height:844},isMobile:true,hasTouch:true});const guest=await guestContext.newPage();await guest.goto(chat);await login(guest,process.env.MONOFLOW_QR_GUEST||'qr-guest');await guest.waitForURL(chat);
 await guest.getByRole('alert').first().waitFor();assert.equal(await guest.locator('.composer').count(),0,'QR does not grant access to private conversation');
 const guestError=await guest.getByRole('alert').first().innerText();assert(guestError.length>0);await guest.screenshot({path:path.join(out,'unauthorized.png'),fullPage:true});
 assert.deepEqual(errors,[]);fs.writeFileSync(path.join(out,'result.json'),JSON.stringify({entry,chat,second,guestError,checks:'inline displayed-size decode, responsive layout, independent PNG decode, copy, default target, retained target, current conversation update, fresh phone login return, existing session, private conversation denial, phone entry hiding'},null,2));
 console.log('PASS page link QR: decoded images, login return, conversation switching, phone session and permission boundaries');
})().catch(async e=>{if(page&&!page.isClosed())await page.screenshot({path:path.join(out,'failure.png'),fullPage:true});console.error(e);process.exitCode=1;}).finally(async()=>await browser?.close());
