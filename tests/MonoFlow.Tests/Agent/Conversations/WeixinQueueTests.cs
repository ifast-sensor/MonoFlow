using System.Net;
using System.Security.Cryptography;
using Dapper;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using MonoFlow.Application;
using MonoFlow.Infrastructure;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 static async Task DeliverWeixin(Fixture f,ServiceProvider provider,WeixinClient client,WeixinBinding binding,bool media=false,WeixinTyping? typing=null,bool includeWelcome=false,CancellationToken ct=default){
  await using var scope=provider.CreateAsyncScope();
  var sp=scope.ServiceProvider;
  var delivery=new WeixinDelivery(f.Db,client,sp.GetRequiredService<AgentRunUser>(),sp.GetRequiredService<AgentService>(),
   sp.GetRequiredService<AgentRunService>(),new WordArtifactRenderer(),new OfficeTemplateRenderer(),sp.GetRequiredService<WeixinCardSummary>(),typing);
  var pending=await f.Db.QueryAsync(w=>w.PendingWeixinAsync(binding.Id,media));
  await delivery.ProcessAsync(binding,pending.Where(m=>includeWelcome||m.Phase!="welcome").ToArray(),ct);
 }
 [PostgreSqlFact]public Task Weixin_database_busy_retries_after_restart_and_at_other_conversation_capacity()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);f.Model.Mode="text";var sends=0;
  using var http=new HttpClient(new WeixinHttp((req,ct)=>{sends++;return Task.FromResult(WeixinResponse(new{ret=0}));}));
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var b=await PairWeixin(f,client,WxInput(2,"重启后收到的消息"));
  await CloseWeixinWindow(f,2);
  Guid[] old=[Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid()];
  await f.Agent.SendAsync(b.ConversationId,old[0],"网页上一轮");
  foreach(var id in old.Skip(1))await f.Agent.SendAsync(await f.Agent.CreateAsync(),id,"另一会话");
  await using var provider=BackgroundProvider(f,new ProposalRequestModel(f.Model),new(f.User));
  var input=Assert.Single(await f.Db.QueryAsync(w=>w.PendingWeixinAsync(b.Id)),x=>x.Phase=="input");
  foreach(var blockers in new[]{old[..1],old[1..]}){
   await f.Sql.ExecuteAsync("UPDATE agent_turns SET state='running',deadline=now()+interval '120 seconds' WHERE id=ANY(@blockers)",new{blockers});
   await DeliverWeixin(f,provider,client,b);
   Assert.False(await f.Agent.MessageSavedAsync(b.ConversationId,input.Id));Assert.Equal(0,sends);
   Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM weixin_messages WHERE id=@Id AND phase='input' AND retry_after>now() AND failures=0",input));
   await f.Sql.ExecuteAsync("UPDATE agent_turns SET deadline=now() WHERE id=ANY(@blockers);UPDATE weixin_messages SET retry_after=now() WHERE external_id='in/2'",new{blockers});
  }
  await DeliverWeixin(f,provider,client,b);await WaitRun(provider.GetRequiredService<AgentRunService>(),b.ConversationId);
  await DeliverWeixin(f,provider,client,b);Assert.True(await f.Agent.MessageSavedAsync(b.ConversationId,input.Id));Assert.Equal(1,sends);
 });
 [PostgreSqlFact]public Task Weixin_persistent_and_permanent_send_failures_release_the_next_input()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);f.Model.Mode="text";
  var status=HttpStatusCode.ServiceUnavailable;var calls=0;
  using var http=new HttpClient(new WeixinHttp((req,ct)=>{calls++;return Task.FromResult(new HttpResponseMessage(status));}));
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var b=await PairWeixin(f,client,WxInput(2,"第一条"),WxInput(3,"第二条"),WxInput(4,"第三条"));
  await using var provider=BackgroundProvider(f,new ProposalRequestModel(f.Model),new(f.User));
  foreach(var (external,attempts) in new[]{("in/2",5),("in/3",1)}){
   var input=Assert.Single(await f.Db.QueryAsync(w=>w.PendingWeixinAsync(b.Id)),x=>x.Phase=="input");
   Assert.Equal(external,input.ExternalId);
   await DeliverWeixin(f,provider,client,b);await WaitRun(provider.GetRequiredService<AgentRunService>(),b.ConversationId);
   for(var i=1;i<=attempts;i++){
    await DeliverWeixin(f,provider,client,b);
    if(i<attempts){
     Assert.DoesNotContain(await f.Db.QueryAsync(w=>w.PendingWeixinAsync(b.Id)),m=>m.Phase is "input" or "answer");
     await f.Sql.ExecuteAsync("UPDATE weixin_messages SET retry_after=now() WHERE id=@Id",input);
    }
   }
   Assert.Equal(attempts,await f.Sql.ExecuteScalarAsync<int>("SELECT failures FROM weixin_messages WHERE id=@Id AND phase='failed' AND completed_at IS NOT NULL AND payload=''",input));
   Assert.True(await f.Agent.MessageSavedAsync(b.ConversationId,input.Id));
   status=HttpStatusCode.BadRequest;
  }
  Assert.Equal(6,calls);Assert.Contains(await f.Db.QueryAsync(w=>w.PendingWeixinAsync(b.Id)),m=>m.ExternalId=="in/4");
 });
 [PostgreSqlFact]public Task Weixin_failed_reply_still_delivers_confirmation_receipt_without_reexecuting()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var calls=0;
  using var http=new HttpClient(new WeixinHttp((req,ct)=>Task.FromResult(++calls==1?new HttpResponseMessage(HttpStatusCode.BadRequest):WeixinResponse(new{ret=0}))));
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());var b=await PairWeixin(f,client,WxInput(2,"准备报价"));
  await CloseWeixinWindow(f,2);
  await using var provider=BackgroundProvider(f,new ProposalRequestModel(f.Model),new(f.User));
  await DeliverWeixin(f,provider,client,b);await WaitRun(provider.GetRequiredService<AgentRunService>(),b.ConversationId);
  await DeliverWeixin(f,provider,client,b);
  Assert.True((await f.Agent.MyWeixinAsync())!.HasFailures);
  var proposal=Assert.Single((await f.Agent.GetAsync(b.ConversationId)).Proposals);
  await f.Agent.ConfirmAsync(b.ConversationId,proposal.Id,proposal.Hash);await DeliverWeixin(f,provider,client,b);
  Assert.Equal(2,calls);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  Assert.Equal("done",await f.Sql.ExecuteScalarAsync<string>("SELECT phase FROM weixin_messages WHERE proposal_id=@Id",proposal));
 });
 [PostgreSqlFact]public Task Weixin_upgrade_recovers_legacy_inputs_and_does_not_redownload_an_accepted_message()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);f.Model.Mode="text";
  using var http=new HttpClient(new WeixinHttp((req,ct)=>{Assert.Equal(HttpMethod.Post,req.Method);return Task.FromResult(WeixinResponse(new{ret=0}));}));
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());var b=await PairWeixin(f,client);
  var pending=Guid.NewGuid();var accepted=Guid.NewGuid();
  await f.Agent.SendAsync(b.ConversationId,accepted,"已收件");
  var raw=client.Seal(System.Text.Json.JsonSerializer.Serialize(WxInput(2,"旧版排队文字")));
  var acceptedRaw=client.Seal(System.Text.Json.JsonSerializer.Serialize(WxFile(3,RandomNumberGenerator.GetBytes(16))));
  await f.Db.RunBusinessAsync(async w=>{
   await w.AddWeixinMessageAsync(new(pending,b.Id,"in/2",raw,"media",null));
   return await w.AddWeixinMessageAsync(new(accepted,b.Id,"in/3",acceptedRaw,"media",null));
  });
  await f.Sql.ExecuteAsync("UPDATE weixin_messages SET received_at=NULL WHERE id IN (@pending,@accepted)",new{pending,accepted});
  await using var provider=BackgroundProvider(f,new ProposalRequestModel(f.Model),new(f.User));
  await DeliverWeixin(f,provider,client,b,true);
  Assert.Equal("answer",await f.Sql.ExecuteScalarAsync<string>("SELECT phase FROM weixin_messages WHERE id=@accepted",new{accepted}));
  await DeliverWeixin(f,provider,client,b);await WaitRun(provider.GetRequiredService<AgentRunService>(),b.ConversationId);
  var view=await f.Agent.GetAsync(b.ConversationId);Assert.Equal("旧版排队文字",Assert.Single(view.Turns,t=>t.Id==pending).Input);Assert.Single(view.Turns,t=>t.Id==accepted);
 });
 static object WxFile(int id,byte[] key)=>new{message_id=id,message_type=1,from_user_id="peer",context_token="context",item_list=new[]{new{file_item=new{file_name="资料.txt",media=new{encrypt_query_param="file",aes_key=Convert.ToBase64String(key)}}}}};
 [PostgreSqlFact]public Task Weixin_media_prefetch_survives_restart_and_unavailable_media_requests_resend_in_order()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);f.Model.Mode="text";
  var data=Enumerable.Repeat((byte)'a',540000).ToArray();using var aes=Aes.Create();aes.Key=RandomNumberGenerator.GetBytes(16);
  var encrypted=aes.EncryptEcb(data,PaddingMode.PKCS7);var requests=0;
  using var http=new HttpClient(new WeixinHttp((req,ct)=>{
   if(req.Method==HttpMethod.Get)return Task.FromResult(++requests==1?new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(encrypted)}:new HttpResponseMessage(HttpStatusCode.Gone));
   return Task.FromResult(WeixinResponse(new{ret=0}));
  }));
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var b=await PairWeixin(f,client,WxInput(2,"先到"),WxFile(3,aes.Key),WxFile(4,aes.Key),WxInput(5,"最后"));
  await CloseWeixinWindow(f,2,seconds:20);await CloseWeixinWindow(f,3);
  await using(var first=BackgroundProvider(f,new ProposalRequestModel(f.Model),new(f.User))){
   await DeliverWeixin(f,first,client,b,true);
   Assert.Equal(2,requests);Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM weixin_media_chunks"));
   Assert.Equal("notice",await f.Sql.ExecuteScalarAsync<string>("SELECT phase FROM weixin_messages WHERE external_id='in/4'"));
  }
  await using var next=BackgroundProvider(f,new ProposalRequestModel(f.Model),new(f.User));
  foreach(var external in new[]{"in/2","in/3"}){
   var input=Assert.Single(await f.Db.QueryAsync(w=>w.PendingWeixinAsync(b.Id)),x=>x.Phase=="input");Assert.Equal(external,input.ExternalId);
   await DeliverWeixin(f,next,client,b);await WaitRun(next.GetRequiredService<AgentRunService>(),b.ConversationId);
   Assert.True(await f.Agent.MessageSavedAsync(b.ConversationId,input.Id));
   await DeliverWeixin(f,next,client,b);
  }
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM weixin_media_chunks"));
  var file=Assert.Single(await f.Db.QueryAsync(async w=>await w.ConversationFilesAsync(await w.ActorAsync(f.User),b.ConversationId)));
  Assert.Equal(Convert.ToHexString(SHA256.HashData(data)),file.Sha256);
  Assert.DoesNotContain(await f.Db.QueryAsync(w=>w.PendingWeixinAsync(b.Id)),x=>x.ExternalId=="in/5");
  await DeliverWeixin(f,next,client,b);
  Assert.Equal("failed",await f.Sql.ExecuteScalarAsync<string>("SELECT phase FROM weixin_messages WHERE external_id='in/4'"));
  Assert.Contains(await f.Db.QueryAsync(w=>w.PendingWeixinAsync(b.Id)),x=>x.ExternalId=="in/5");Assert.Equal(2,requests);
 });
}
