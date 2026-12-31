using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 static Task CloseWeixinWindow(Fixture f,int message,int seconds=10)=>f.Sql.ExecuteAsync(
  "UPDATE weixin_messages SET received_at=now()-@seconds*interval '1 second' WHERE external_id=@external",new{seconds,external="in/"+message});

 [PostgreSqlFact]public Task Weixin_attachment_then_description_share_one_reply()=>CheckWeixinAttachmentPair(true);
 [PostgreSqlFact]public Task Weixin_description_then_attachment_share_one_reply()=>CheckWeixinAttachmentPair(false);

 static Task CheckWeixinAttachmentPair(bool fileFirst)=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  using var aes=Aes.Create();aes.Key=RandomNumberGenerator.GetBytes(16);
  var encrypted=aes.EncryptEcb("sample contents"u8.ToArray(),PaddingMode.PKCS7);
  var replies=new List<string>();var downloads=0;
  using var http=new HttpClient(new WeixinHttp(async(req,ct)=>{
   if(req.Method==HttpMethod.Get){downloads++;return new(HttpStatusCode.OK){Content=new ByteArrayContent(encrypted)};}
   using var body=JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
   replies.Add(body.RootElement.GetProperty("msg").GetProperty("item_list")[0].GetProperty("text_item").GetProperty("text").GetString()!);
   return WeixinResponse(new{ret=0});
  }));
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var file=WxFile(2,aes.Key);
  var description=WxInput(3,"请核对这份资料");
  var b=await PairWeixin(f,client,fileFirst?file:description);
  var brain=new LiveInputBrain();brain.Release.SetResult();
  await using var provider=BackgroundProvider(f,brain,new(f.User));

  await DeliverWeixin(f,provider,client,b,media:true);
  await DeliverWeixin(f,provider,client,b);
  Assert.Empty((await f.Agent.GetAsync(b.ConversationId)).Turns);
  await WeixinWorker.ReceiveAsync(f.Db,client,b,WxBatch("second",fileFirst?description:file));
  b=(await f.Agent.MyWeixinAsync())!;
  if(!fileFirst){
   await DeliverWeixin(f,provider,client,b);
   Assert.Empty((await f.Agent.GetAsync(b.ConversationId)).Turns);
  }

  await DeliverWeixin(f,provider,client,b,media:true);
  await DeliverWeixin(f,provider,client,b);
  Assert.Empty((await f.Agent.GetAsync(b.ConversationId)).Turns);
  // Both source IDs stay deduplicated across another poll and a new delivery scope.
  await WeixinWorker.ReceiveAsync(f.Db,client,b,WxBatch("replayed",file,description));
  await DeliverWeixin(f,provider,client,b);
  await WaitRun(provider.GetRequiredService<AgentRunService>(),b.ConversationId);
  await DeliverWeixin(f,provider,client,b);
  await DeliverWeixin(f,provider,client,b);
  var turns=(await f.Agent.GetAsync(b.ConversationId)).Turns;
  var phases=await f.Sql.QueryAsync<string>("SELECT external_id||':'||phase||':'||failure FROM weixin_messages ORDER BY sequence");
  Assert.True(turns.Count==1,$"Expected one turn. Queue: {string.Join(", ",phases)}. Replies: {string.Join(", ",replies)}");
  var turn=turns[0];
  Assert.Equal("请核对这份资料",turn.Input);
  Assert.Equal("资料.txt",Assert.Single(turn.Attachments).Name);
  Assert.Single(brain.Requests);Assert.Equal(1,downloads);
  Assert.Contains($"?message={turn.Id}",Assert.Single(replies));
 });

 [PostgreSqlFact]
 public Task Weixin_description_after_attachment_starts_uses_the_existing_turn_without_a_second_reply()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  using var aes=Aes.Create();aes.Key=RandomNumberGenerator.GetBytes(16);var encrypted=aes.EncryptEcb("sample contents"u8.ToArray(),PaddingMode.PKCS7);var replies=0;
  using var http=new HttpClient(new WeixinHttp((req,ct)=>{
   if(req.Method==HttpMethod.Get)return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(encrypted)});
   replies++;
   return Task.FromResult(WeixinResponse(new{ret=0}));
  }));
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var b=await PairWeixin(f,client,WxFile(2,aes.Key));
  await CloseWeixinWindow(f,2);
  var brain=new LiveInputBrain();
  await using var provider=BackgroundProvider(f,brain,new(f.User));
  var runs=provider.GetRequiredService<AgentRunService>();
  try{
   await DeliverWeixin(f,provider,client,b,media:true);
   await DeliverWeixin(f,provider,client,b);
   await brain.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
   await WeixinWorker.ReceiveAsync(f.Db,client,b,WxBatch("second",WxInput(3,"加一句说明")));
   await DeliverWeixin(f,provider,client,b);
   // Simulate recovery after the appended message was persisted but its queue row was not completed.
   await f.Sql.ExecuteAsync("UPDATE weixin_messages SET phase='input',completed_at=NULL,payload=@payload WHERE external_id='in/3'",
    new{payload=client.PackInput(JsonSerializer.SerializeToElement(WxInput(3,"加一句说明")),[])});
   brain.Release.TrySetResult();await WaitRun(runs,b.ConversationId);
   await DeliverWeixin(f,provider,client,b);
   await DeliverWeixin(f,provider,client,b);
   var turns=(await f.Agent.GetAsync(b.ConversationId)).Turns;
   var root=Assert.Single(turns,t=>t.InvokeAgent);var addition=Assert.Single(turns,t=>!t.InvokeAgent);
   Assert.Equal(root.Id,ConversationTurnMetadata.AppendedTo(addition));
   Assert.True(ConversationTurnMetadata.InputReceived(addition));
   Assert.Contains("加一句说明",UserInputs(brain.Requests.Last()));
   Assert.Equal(1,replies);
   Assert.Equal("done",await f.Sql.ExecuteScalarAsync<string>("SELECT phase FROM weixin_messages WHERE external_id='in/3'"));
  }finally{brain.Release.TrySetResult();await WaitRun(runs,b.ConversationId);}
 });
}
