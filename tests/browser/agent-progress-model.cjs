// Controlled SSE provider for the isolated agent-progress browser fixture. Not a real LLM.
const http=require('http');
const server=http.createServer(async(req,res)=>{
 if(req.url!='/v1/chat/completions'){res.writeHead(404).end();return;}
 let data='';for await(const chunk of req)data+=chunk;const body=JSON.parse(data),messages=body.messages;
 const lastUser=messages.findLastIndex(x=>x.role==='user'),user=messages[lastUser].content,results=messages.slice(lastUser+1).filter(x=>x.role==='tool').map(x=>JSON.parse(x.content));
 res.writeHead(200,{'Content-Type':'text/event-stream','Cache-Control':'no-cache'});
 const emit=(delta,finish=null)=>{if(!res.destroyed)res.write('data: '+JSON.stringify({id:'fixture-response',model:'controlled-fixture',choices:[{index:0,delta,finish_reason:finish}]})+'\n\n');};
 const later=(fn,ms)=>{const timer=setTimeout(fn,ms);res.on('close',()=>clearTimeout(timer));};
 const end=()=>{if(!res.destroyed){res.write('data: '+JSON.stringify({choices:[],usage:{prompt_tokens:100,completion_tokens:40}})+'\n\ndata: [DONE]\n\n');res.end();}};
 function tool(name,args){emit({content:'我先核对已授权的数据。'});later(()=>{const raw=JSON.stringify(args);emit({tool_calls:[{index:0,id:'call-'+results.length,type:'function',function:{name,arguments:raw.slice(0,4)}}]});emit({tool_calls:[{index:0,function:{arguments:raw.slice(4)}}]},'tool_calls');end();},1800);}
 function answer(text,delay=800){const chunks=text.match(/.{1,12}/gu)||[];chunks.forEach((text,i)=>later(()=>emit({content:text}),delay+i*200));later(()=>{emit({},'stop');end();},delay+chunks.length*200+200);}
 if(user.includes('停止')){answer('这是用于验证取消边界的受控回复。',15000);return;}
 if(user.includes('报价')){
  if(results.length===0)tool('search_customers',{search:'AGENT-C'});
  else if(results.length===1)tool('search_products',{search:'AGENT-P'});
  else if(results.length===2)tool('prepare_quotation',{customerCode:'AGENT-C',date:'2026-10-08',validUntil:'2026-11-07',terms:'测试条款',discountReason:'',negotiatedGross:null,lines:[{productCode:'AGENT-P',quantity:10,unitPrice:null,discountPercent:0,taxRate:13,deliveryDate:null}]});
  else answer('报价提案已准备：10台小易测试型号，采用系统未税阶梯价，税率13%。请核对卡片，点击确认后才保存。',6000);
 }else{
  if(results.length===0)tool('list_products',{search:'',status:'all',page:1});
  else if(results.length===1)tool('get_product',{id:results[0].items[0].id});
  else answer('当前授权目录共有'+results[0].total+'个型号。本次返回第一页20个型号，后续页仍有记录。小易测试型号的产品说明为“用于金属壁厚测量”；“支持高温”参数为否。其他型号尚无足够场景说明，需补查对应资料。');
 }
});
server.listen(5399,'127.0.0.1',()=>console.log('Controlled agent SSE fixture on 5399'));
