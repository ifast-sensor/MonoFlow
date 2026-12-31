using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Dapper;
using Microsoft.AspNetCore.DataProtection;
using MonoFlow.Application;
using MonoFlow.Web;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Weixin_notification_waits_for_role_revocation_before_claiming_the_title()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var sent=new List<(string Peer,string Id,string Text)>();
  using var http=WeixinNotificationHttp(sent);
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var b=await PairWeixinNotificationUser(f,client,f.Agent,"recipient");
  await CreateAssignedNotice(f,"受权限保护的标题");
  var queued=Assert.Single(await WeixinNotifications(f,b));
  await using var provider=BackgroundProvider(f,f.Model,new(f.User));

  // Hold the same lock as role editing. Delivery has already started when the revocation commits.
  await using var edit=await f.Sql.BeginTransactionAsync();
  await f.Sql.ExecuteAsync("""
   SELECT pg_advisory_xact_lock(hashtextextended(company_id::text,42)) FROM users WHERE id=@User;
   DELETE FROM role_grants WHERE permission='workitem.complete'
   """,new{f.User},edit);
  var delivery=DeliverWeixin(f,provider,client,b);
  var wait=System.Diagnostics.Stopwatch.StartNew();
  var waited=false;
  while(!delivery.IsCompleted && wait.Elapsed<TimeSpan.FromSeconds(10)){
   waited=await f.Sql.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT FROM pg_locks WHERE NOT granted AND pg_backend_pid()=ANY(pg_blocking_pids(pid)))",transaction:edit);
   if(waited)break;
   await Task.Delay(20);
  }
  await edit.CommitAsync();
  await delivery;
  Assert.True(waited);
  Assert.Empty(sent);
  Assert.Equal("done",await f.Sql.ExecuteScalarAsync<string>("SELECT phase FROM weixin_messages WHERE id=@Id",queued));
 });

 [PostgreSqlFact]
 public Task Weixin_notification_acknowledges_old_attempt_when_new_connection_is_already_delivering()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var calls=0;
  using var http=new HttpClient(new WeixinHttp(async(req,ct)=>{
   Interlocked.Increment(ref calls);
   entered.TrySetResult();
   await release.Task.WaitAsync(ct);
   return WeixinResponse(new{ret=0,message_id="accepted"});
  }));
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var b=await PairWeixinNotificationUser(f,client,f.Agent,"recipient");
  await CreateAssignedNotice(f,"应只收到一次");
  var queued=Assert.Single(await WeixinNotifications(f,b));
  await using var provider=BackgroundProvider(f,f.Model,new(f.User));
  var delivery=DeliverWeixin(f,provider,client,b);
  try{
   await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
   await PauseNotificationBinding(f,b);
   var current=await ReconnectNotificationBinding(f,client,b);
   await DeliverWeixin(f,provider,client,current).WaitAsync(TimeSpan.FromSeconds(5));
   Assert.Equal(1,calls);
  }finally{release.TrySetResult();await delivery;}
  Assert.Equal("done",await f.Sql.ExecuteScalarAsync<string>("SELECT phase FROM weixin_messages WHERE id=@Id AND failure=''",queued));
  await DeliverWeixin(f,provider,client,(await f.Agent.MyWeixinAsync())!);
  Assert.Equal(1,calls);
 });

 [PostgreSqlFact]
 public Task Weixin_notification_reconnect_keeps_unattempted_items_and_leaves_offline_and_uncertain_items_in_inbox()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var sent=new List<(string Peer,string Id,string Text)>();
  var fail=true;
  using var http=WeixinNotificationHttp(sent,()=>fail);
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var b=await PairWeixinNotificationUser(f,client,f.Agent,"recipient");
  await CreateAssignedNotice(f,"旧连接尝试过");
  var retried=Assert.Single(await WeixinNotifications(f,b));
  await using var provider=BackgroundProvider(f,f.Model,new(f.User));
  await DeliverWeixin(f,provider,client,b);
  await CreateAssignedNotice(f,"在线时已排队");
  await PauseNotificationBinding(f,b);
  await CreateAssignedNotice(f,"离线期间产生");
  var current=await ReconnectNotificationBinding(f,client,b);
  fail=false;
  await DeliverWeixin(f,provider,client,current);
  Assert.Equal(2,sent.Count);
  Assert.Contains("在线时已排队",sent[1].Text);
  Assert.Equal("notification/unconfirmed",await f.Sql.ExecuteScalarAsync<string>("SELECT failure FROM weixin_messages WHERE id=@Id AND phase='failed'",retried));
  var inbox=await new BusinessInboxService(new FixedUser(f.User),f.Db).PageAsync(new(),tasks:true);
  foreach(var title in new[]{"旧连接尝试过","在线时已排队","离线期间产生"})Assert.Contains(inbox.Items,i=>i.Title==title);
 });

 [PostgreSqlFact]
 public Task Weixin_notification_interrupted_after_claim_is_settled_without_replaying()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  using var http=new HttpClient();
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var b=await PairWeixinNotificationUser(f,client,f.Agent,"recipient");
  await CreateAssignedNotice(f,"发送中断");
  var m=Assert.Single(await WeixinNotifications(f,b));
  Assert.NotNull(await f.Agent.ClaimWeixinNotificationAsync(b.Generation,m.Id,default));
  Assert.Null(await f.Agent.ClaimWeixinNotificationAsync(b.Generation,m.Id,default));
  Assert.Empty(await WeixinNotifications(f,b));
  await f.Sql.ExecuteAsync("UPDATE weixin_messages SET retry_after=now() WHERE id=@Id",m);
  Assert.Equal(1,await f.Db.RunBusinessAsync(w=>w.PruneWeixinMessagesAsync()));
  Assert.Equal("notification/unconfirmed",await f.Sql.ExecuteScalarAsync<string>("SELECT failure FROM weixin_messages WHERE id=@Id AND phase='failed'",m));
  Assert.False(await f.Db.RunBusinessAsync(w=>w.AcknowledgeWeixinNotificationAsync(Guid.NewGuid(),m.Id)));
 });

 [PostgreSqlFact]
 public Task Weixin_reconnect_with_an_unsettled_notification_allows_only_web_confirmation()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var accepted=new List<string>();
  using var http=new HttpClient(new WeixinHttp(async(req,ct)=>{
   using var json=JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
   var msg=json.RootElement.GetProperty("msg").GetProperty("item_list")[0].GetProperty("text_item").GetProperty("text").GetString()!;
   if(msg.StartsWith("新待办")){entered.SetResult();await release.Task.WaitAsync(ct);}
   accepted.Add(msg);
   return WeixinResponse(new{ret=0});
  }));
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var b=await PairWeixin(f,client);
  await f.Agent.SetWeixinNotificationsAsync(b.Generation,true);
  await f.Agent.SendAsync(b.ConversationId,Guid.NewGuid(),"准备报价");
  var proposal=Assert.Single((await f.Agent.GetAsync(b.ConversationId)).Proposals);
  await f.Db.RunBusinessAsync(w=>w.AddWeixinMessageAsync(new(Guid.NewGuid(),b.Id,"in/2",client.Seal(JsonSerializer.Serialize(new WeixinDelivery.Envelope("context",proposal.TurnId))),"answer",null)));
  var brain=new SemanticConfirmationModel(proposal){MessageText="就按这份确认"};
  await using var provider=BackgroundProvider(f,brain,new(f.User));
  await DeliverWeixin(f,provider,client,b,includeWelcome:true);
  await CreateAssignedNotice(f,"核对交付");
  var sending=DeliverWeixin(f,provider,client,b);
  try{
   await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
   await PauseNotificationBinding(f,b);
   await f.Agent.ConnectWeixinAsync(b.Generation,b.Peer,b.Bot,client.Seal("fresh-token"),b.Endpoint,b.Site,client.Seal("234567"));
   var pairing=(await f.Agent.MyWeixinAsync())!;
   await WeixinWorker.ReceiveAsync(f.Db,client,pairing,WxBatch("reconnected",WxInput(10,"234567",b.Peer)));
   b=(await f.Agent.MyWeixinAsync())!;
   await DeliverWeixin(f,provider,client,b,includeWelcome:true);
   var summary=accepted.Last();
   Assert.StartsWith("待确认",summary);
   Assert.Contains($"?message={proposal.TurnId}",summary);
   Assert.Contains("含税总额",summary);
   Assert.DoesNotContain("可回复",summary);
  }finally{release.TrySetResult();await sending;}
  Assert.StartsWith("新待办",accepted.Last());
  var reply=new{message_id=11,create_time_ms=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),message_type=1,from_user_id=b.Peer,context_token="context",item_list=new[]{new{text_item=new{text="就按这份确认"}}}};
  await WeixinWorker.ReceiveAsync(f.Db,client,b,WxBatch("confirm",reply));
  var input=Assert.Single(await f.Db.QueryAsync(w=>w.PendingWeixinAsync(b.Id)),m=>m.Phase=="input");
  Assert.Null(input.ProposalId);
  brain.MessageId=input.Id;
  await CloseWeixinWindow(f,11);
  await DeliverWeixin(f,provider,client,b);
  await WaitRun(provider.GetRequiredService<AgentRunService>(),b.ConversationId);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  Assert.Equal("pending",Assert.Single((await f.Agent.GetAsync(b.ConversationId)).Proposals,p=>p.Id==proposal.Id).State);
 });

 static async Task CreateAssignedNotice(Fixture f,string title){
  var order=await WeixinNotificationOrder(f);
  await new CollaborationService(new FixedUser(f.User),f.Db).CreateAsync(new(new("order",order.Id),order.Version,Guid.NewGuid(),f.User,title,null));
 }

 static Task PauseNotificationBinding(Fixture f,WeixinBinding b)=>f.Db.RunBusinessAsync(async w=>{await w.PauseWeixinAsync(b.Generation);return true;});

 static async Task<WeixinBinding> ReconnectNotificationBinding(Fixture f,WeixinClient client,WeixinBinding b){
  await f.Agent.ConnectWeixinAsync(b.Generation,b.Peer,"new-bot",client.Seal("new-token"),b.Endpoint,b.Site,client.Seal("234567"));
  var pairing=(await f.Agent.MyWeixinAsync())!;
  await WeixinWorker.ReceiveAsync(f.Db,client,pairing,WxBatch("reconnected",WxInput(10,"234567",b.Peer)));
  return (await f.Agent.MyWeixinAsync())!;
 }
}
