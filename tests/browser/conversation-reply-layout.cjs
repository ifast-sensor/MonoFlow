// Real page verification using records seeded only into an explicitly named QA database.
const {chromium}=require('playwright');
const {execFileSync}=require('node:child_process'),{randomUUID}=require('node:crypto');
const assert=require('node:assert/strict'),fs=require('node:fs'),path=require('node:path');
const database=process.env.MONOFLOW_QA_DATABASE,password=process.env.MONOFLOW_BROWSER_PASSWORD;
assert(database&&/^(monoflow_qa_|monoflow_qr_)/.test(database)&&password,'An isolated QA database and test password are required.');
const base=process.env.MONOFLOW_BASE_URL||'http://127.0.0.1:5198';
const sql=text=>execFileSync(process.env.MONOFLOW_PSQL||'psql',['-h',process.env.MONOFLOW_PG_HOST||'/tmp','-U','postgres','-d',database,'-v','ON_ERROR_STOP=1','-At','-c',text],{encoding:'utf8'}).trim();
const q=value=>"'"+String(value).replaceAll("'","''")+"'";
const owner=JSON.parse(sql("SELECT row_to_json(u) FROM (SELECT id,company_id FROM users WHERE login='admin') u"));
const guest=randomUUID();sql(`INSERT INTO users(id,company_id,login,name,password_hash) SELECT '${guest}',company_id,'layout-${guest}','蔡莉慧',password_hash FROM users WHERE id='${owner.id}'`);
function fixture(title){const id=randomUUID();sql(`INSERT INTO agent_conversations(id,company_id,owner_id,title,security_stamp,kind,message_sequence) VALUES('${id}','${owner.company_id}','${owner.id}',${q(title)},'','group',100); INSERT INTO conversation_members(company_id,conversation_id,user_id,joined_after) VALUES('${owner.company_id}','${id}','${owner.id}',0),('${owner.company_id}','${id}','${guest}',0)`);return {id,turns:[]};}
function add(f,input,{answer='',policy={},author=guest,invoke=false}={}){const id=randomUUID();f.turns.push({id,input,answer,policy,author,invoke});return id;}
function save(f){const values=f.turns.map((t,i)=>`('${t.id}','${owner.company_id}','${f.id}',${q(t.input)},${q(t.answer)},'ready',${q(JSON.stringify(t.policy))},'${t.author}',${t.invoke},${i+1},now()-interval '2 hours'+interval '${i} seconds',now()+interval '1 hour')`).join(',');sql(`INSERT INTO agent_turns(id,company_id,conversation_id,input,answer,state,policy_json,author_id,invoke_agent,sequence,created_at,deadline) VALUES ${values}`);}
const small=fixture('本轮问题归组验收');const first=add(small,'查一下这台电脑的配置和购买来源。',{author:owner.id});
const reply=add(small,'',{answer:'链接已找到，来自采购登记资料。\n\n**ThinkPad X1 Carbon**\n\n配置：i5 / 16 GB / 512 GB。\n\n蔡莉慧，电脑链接见本条回复中的采购来源。',invoke:true,author:owner.id,policy:{groupReply:'mentioned',groupMessageIds:[first]}});
const later=add(small,'电脑链接发我一下',{policy:{receivedByTurn:reply,inputReceived:true}});
const pending=add(small,'这句暂未纳入本轮',{policy:{receivedByTurn:reply,inputReceived:false}});save(small);
const history=fixture('历史分页归组验收');const hFirst=add(history,'历史原问题');const hReply=add(history,'',{answer:'历史问题的统一回复。',invoke:true,author:owner.id,policy:{groupReply:'mentioned',groupMessageIds:[hFirst]}});
for(let i=0;i<52;i++)add(history,'中间的独立讨论 '+(i+1));const hLater=add(history,'跨页的后续补充',{policy:{receivedByTurn:hReply,inputReceived:true}});save(history);
const live=fixture('滚动位置归组验收');const lFirst=add(live,'请给出详细说明');const lReply=add(live,'',{answer:Array.from({length:30},(_,i)=>`阅读定位第 ${i+1} 段。这里是用于验证消息插入时阅读位置保持不变的测试内容。`).join('\n\n'),invoke:true,author:owner.id,policy:{groupReply:'mentioned',groupMessageIds:[lFirst]}});
const lLater=add(live,'后来补充的问题，需要放到本轮回复前面。',{policy:{receivedByTurn:lReply,inputReceived:false}});const lSecond=add(live,'另一位成员的补充。',{author:owner.id,policy:{receivedByTurn:lReply,inputReceived:false}});save(live);
const out=path.resolve(__dirname,'../../artifacts/conversation-reply-layout');fs.mkdirSync(out,{recursive:true});
let browser,page;
const settle=page=>page.evaluate(()=>new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(resolve))));
const received=id=>sql(`UPDATE agent_turns SET policy_json=jsonb_set(policy_json::jsonb,'{inputReceived}','true'::jsonb)::text WHERE id='${id}'`);
(async()=>{
 browser=await chromium.launch({headless:true,executablePath:process.env.MONOFLOW_BROWSER_EXECUTABLE});page=await browser.newPage({viewport:{width:1280,height:1000}});page.on('dialog',d=>d.accept());const errors=[];page.on('pageerror',e=>errors.push(e.message));
 await page.goto(base+'/login');await page.getByLabel('登录账号',{exact:true}).fill('admin');await page.getByLabel('密码',{exact:true}).fill(password);await page.getByRole('button',{name:'登录',exact:true}).click();await page.waitForURL(base+'/');
 await page.goto(base+'/xiaoyi/'+small.id);await page.locator('.agent-answer').waitFor();
 const round=page.locator(`[data-reply-id="${reply}"]`);
 assert.deepEqual(await round.locator('.user-message').evaluateAll(items=>items.map(i=>i.id)),['message-'+first,'message-'+later]);
 assert.equal(await page.locator('#message-'+later).count(),1);assert((await page.locator('#message-'+later).innerText()).includes('本轮补充'));
 assert.equal(await page.locator('#message-'+pending).evaluate(el=>el.closest('article').dataset.replyId),pending);
 assert(await page.locator('#message-'+later).evaluate(el=>!!(el.compareDocumentPosition(el.closest('article').querySelector('.assistant-message'))&Node.DOCUMENT_POSITION_FOLLOWING)));
 await page.locator('#message-'+later).getByRole('button',{name:'引用消息',exact:true}).click();await page.waitForFunction(()=>document.querySelector('[data-conversation-input]').value.includes('电脑链接发我一下'));assert((await page.getByLabel('发给群聊',{exact:true}).inputValue()).includes('电脑链接发我一下'));await page.getByLabel('发给群聊',{exact:true}).fill('');
 await page.evaluate(()=>{document.activeElement?.blur();window.scrollTo(0,0);});await settle(page);await round.screenshot({path:path.join(out,'grouped-round.png')});await page.evaluate(()=>window.scrollTo(0,0));await settle(page);await page.screenshot({path:path.join(out,'desktop.png'),fullPage:true});await page.setViewportSize({width:390,height:844});await page.screenshot({path:path.join(out,'phone.png'),fullPage:true});assert(!await page.evaluate(()=>document.documentElement.scrollWidth>innerWidth));
 // A direct message link still lands on the moved bubble.
 await page.goto(base+'/xiaoyi/'+small.id+'?message='+later);await page.locator('#message-'+later).waitFor();const bounds=await page.locator('#message-'+later).boundingBox();assert(bounds.y<844&&bounds.y+bounds.height>0);
 // Loading earlier pages finds the owner without hiding or duplicating the late input.
 await page.setViewportSize({width:1280,height:1000});await page.goto(base+'/xiaoyi/'+history.id);await page.locator('#message-'+hLater).waitFor();assert.equal(await page.locator('#message-'+hLater).evaluate(el=>el.closest('article').dataset.replyId),hLater);
 for(let i=0;i<5&&await page.locator('[data-reply-id="'+hReply+'"]').count()===0;i++){
  const count=await page.locator('.user-message').count();await page.locator('[data-history-loader] button').evaluate(button=>button.click());await page.waitForFunction(n=>document.querySelectorAll('.user-message').length>n,count);
 }
 assert.equal(await page.locator('#message-'+hLater).count(),1);assert.equal(await page.locator('#message-'+hLater).evaluate(el=>el.closest('article').dataset.replyId),hReply);
 // While reading the middle of an answer, moving an input above it preserves the text position.
 await page.goto(base+'/xiaoyi/'+live.id);const paragraph=page.getByText('阅读定位第 10 段。这里是用于验证消息插入时阅读位置保持不变的测试内容。',{exact:true});await paragraph.waitFor();await paragraph.evaluate(el=>el.scrollIntoView({block:'center'}));await settle(page);
 const before=(await paragraph.boundingBox()).y;received(lLater);await page.locator(`[data-reply-id="${lReply}"] #message-${lLater}`).waitFor({state:'attached'});await page.waitForFunction(({text,top})=>{const p=[...document.querySelectorAll('.agent-answer p')].find(p=>p.textContent===text);return p&&Math.abs(p.getBoundingClientRect().top-top)<5;},{text:await paragraph.innerText(),top:before},{timeout:3000});await settle(page);const after=(await paragraph.boundingBox()).y;assert(Math.abs(after-before)<5,`reading position changed by ${after-before}px`);
 // Following the bottom remains enabled during the same relocation.
 await page.getByRole('button',{name:'回到底部',exact:true}).click();received(lSecond);await page.locator(`[data-reply-id="${lReply}"] #message-${lSecond}`).waitFor({state:'attached'});await settle(page);
 assert(await page.locator('.agent-main').evaluate(el=>el.getBoundingClientRect().bottom<=innerHeight+96));assert.deepEqual(errors,[]);
 fs.writeFileSync(path.join(out,'result.json'),JSON.stringify({small:small.id,history:history.id,live:live.id,readingDelta:after-before,checks:'group input order, single rendering, pending inputs, quote, message deep link, pagination, reading anchor and bottom following'},null,2));console.log('PASS reply layout: real group messages, pagination, quote, deep links and stable scrolling');
})().catch(async error=>{if(page&&!page.isClosed()){await page.screenshot({path:path.join(out,'failure.png'),fullPage:true});console.error((await page.locator('body').innerText()).slice(-1400));}console.error(error);process.exitCode=1;}).finally(async()=>await browser?.close());
