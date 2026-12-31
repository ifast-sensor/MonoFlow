using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.DataProtection;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Weixin_notifications_use_automation_policy_and_the_original_run_link()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var messages=new List<(string Peer,string Id,string Text)>();
  using var http=WeixinNotificationHttp(messages);
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var binding=await PairWeixin(f,client);
  Assert.False(binding.NotificationsEnabled);
  var schedules=new AgentScheduledTaskService(new FixedUser(f.User),f.Db);

  async Task<Guid> Run(string name,string mode="manual",bool fail=false,bool subscribed=false,string policy="all"){
   var draft=AutomationDraft() with{Name=name,ConfirmationMode=mode,NotificationPolicy=policy};
   await SaveAutomation(schedules,draft);
   var run=await schedules.RunNowAsync(draft.Id,Guid.NewGuid());
   var lease=Guid.NewGuid();
   var claimed=(await f.Db.RunBusinessAsync(w=>w.ClaimScheduledRunAsync(lease)))!;
   Assert.Equal(run,claimed.Id);
   if(subscribed){
    await schedules.SetWeixinSuccessAsync(draft.Id,true);
    Assert.Equal(f.User,await f.Db.RunBusinessAsync(w=>w.ScheduledRunUserAsync(run,lease)));
   }
   if(!fail){
    var agent=new AgentService(new ScheduledTestUser(f.Db,run,lease),f.Db,new ProposalRequestModel(f.Model));
    await agent.SendAsync(claimed.ConversationId!.Value,claimed.TurnId!.Value,"准备报价");
   }
   for(var i=0;i<2;i++)await f.Db.RunBusinessAsync(async w=>{await w.CompleteScheduledRunAsync(run,lease,fail?"internal-failure-detail":"");return true;});
   return run;
  }

  var disabled=await Run("关闭通知时失败",fail:true);
  Assert.Empty(await WeixinNotifications(f,binding));
  await f.Agent.SetWeixinNotificationsAsync(binding.Generation,true);
  Assert.True((await f.Agent.MyWeixinAsync())!.NotificationsEnabled);
  var pending=await Run("待确认的任务");
  var failed=await Run("未完成的任务",fail:true,policy:"attention");
  var missedDraft=AutomationDraft() with{Name="错过的任务"};
  await SaveAutomation(schedules,missedDraft);
  await f.Sql.ExecuteAsync("UPDATE agent_scheduled_tasks SET next_run_at=now()-interval '10 minutes' WHERE id=@Id",missedDraft);
  Assert.True(await f.Db.RunBusinessAsync(w=>w.EnqueueDueScheduleAsync()));
  var missed=Assert.Single((await schedules.RunsAsync(new(),missedDraft.Id,false)).Items);
  Assert.Equal("missed",missed.State);
  var silent=await Run("未订阅正常结果","automatic");
  var subscribed=await Run("已订阅正常结果","automatic",subscribed:true);

  Assert.Equal(4,(await WeixinNotifications(f,binding)).Count);
  await using var provider=BackgroundProvider(f,f.Model,new(f.User));
  await DeliverWeixin(f,provider,client,binding);
  await DeliverWeixin(f,provider,client,binding);
  Assert.Equal(4,messages.Count);
  foreach(var (id,status) in new[]{(pending,"待确认"),(failed,"未完成"),(missed.Id,"已错过"),(subscribed,"已完成")}){
   var sent=Assert.Single(messages,m=>m.Text.Contains($"/scheduled-tasks?view=runs&run={id}"));
   Assert.StartsWith($"自动化任务 · {status}\n",sent.Text);
   if(id==pending){Assert.Contains("新增报价草稿",sent.Text);Assert.Contains("含税总额",sent.Text);}
   else Assert.DoesNotContain("含税总额",sent.Text);
   Assert.DoesNotContain("可直接用自己的话回复",sent.Text);
   Assert.DoesNotContain("internal-failure-detail",sent.Text);
   Assert.Null((await schedules.GetRunAsync(id)).ReadAt);
  }
  Assert.DoesNotContain(messages,m=>m.Text.Contains(disabled.ToString())||m.Text.Contains(silent.ToString()));
  Assert.Equal("awaiting_confirmation",(await schedules.GetRunAsync(pending)).State);
  Assert.Empty(await f.Db.QueryAsync(w=>w.WeixinPendingConfirmationNoticesAsync(binding.Id)));

  var unsent=await Run("发送前关闭订阅","automatic",subscribed:true);
  Assert.Single(await WeixinNotifications(f,binding));
  await schedules.SetWeixinSuccessAsync((await schedules.GetRunAsync(unsent)).TaskId,false);
  await DeliverWeixin(f,provider,client,binding);
  Assert.Equal(4,messages.Count);
  Assert.Empty(await WeixinNotifications(f,binding));
 });

 [PostgreSqlFact]
 public Task Weixin_notifications_are_for_named_assignees_and_recheck_permissions_before_sending()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var messages=new List<(string Peer,string Id,string Text)>();
  using var http=WeixinNotificationHttp(messages);
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var senderBinding=await PairWeixin(f,client);
  await f.Agent.SetWeixinNotificationsAsync(senderBinding.Generation,true);
  var receiver=await GroupUser(f,"weixin-assignee");
  var binding=await PairWeixinNotificationUser(f,client,receiver.Agent,"assignee-peer");
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.SetWeixinNotificationsAsync(binding.Generation,false));
  var order=await WeixinNotificationOrder(f);
  var collaboration=new CollaborationService(new FixedUser(f.User),f.Db);
  var command=new WorkItemCreate(new("order",order.Id),order.Version,Guid.NewGuid(),receiver.Id,"核对交付安排",BusinessDate.Today);
  var work=await collaboration.CreateAsync(command);
  Assert.Equal(work,await collaboration.CreateAsync(command));
  await collaboration.CreateAsync(command with{Key=Guid.NewGuid(),Title="失去权限前指派"});
  Assert.Empty(await WeixinNotifications(f,senderBinding));
  var queued=await WeixinNotifications(f,binding);
  Assert.Equal(2,queued.Count);

  await f.Sql.ExecuteAsync("UPDATE weixin_messages SET retry_after=now()+interval '1 hour' WHERE id=@Id",queued[1]);
  await using var provider=BackgroundProvider(f,f.Model,new(f.User));
  await DeliverWeixin(f,provider,client,binding);
  var sent=Assert.Single(messages);
  Assert.Equal("assignee-peer",sent.Peer);
  Assert.Contains("核对交付安排",sent.Text);
  Assert.Contains($"https://example.test/orders/{order.Id}?section=activity",sent.Text);

  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='workitem.complete'; UPDATE weixin_messages SET retry_after=now() WHERE id=@Id",queued[1]);
  await DeliverWeixin(f,provider,client,binding);
  Assert.Single(messages);
  Assert.Empty(await WeixinNotifications(f,binding));
 });

 [PostgreSqlFact]
 public Task Weixin_delivery_assignments_notify_only_when_assigned_and_drop_unsent_old_assignments()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var messages=new List<(string Peer,string Id,string Text)>();
  using var http=WeixinNotificationHttp(messages);
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var first=await GroupUser(f,"weixin-dispatch-first");var second=await GroupUser(f,"weixin-dispatch-second");
  var old=await PairWeixinNotificationUser(f,client,first.Agent,"first-dispatch");
  var current=await PairWeixinNotificationUser(f,client,second.Agent,"second-dispatch");
  var order=await WeixinNotificationOrder(f);
  var user=new FixedUser(f.User);var sales=new SalesService(user,f.Db);
  await sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));order=await sales.OrderAsync(order.Id);
  await new ShipmentService(user,f.Db).AssignAsync(new(order.Id,order.Version,Guid.NewGuid(),[first.Id,second.Id],"测试交付指派"));
  var work=new DeliveryWorkService(user,f.Db);
  var item=new DeliveryWork{OrderId=order.Id,AssigneeId=first.Id,Title="核对交付资料"};
  await work.SaveAsync(item,Guid.NewGuid());
  Assert.Single(await WeixinNotifications(f,old));
  item=Assert.Single(await work.GetAsync(order.Id));item.Title="更新交付标题";
  await work.SaveAsync(item,Guid.NewGuid());Assert.Single(await WeixinNotifications(f,old));
  item=Assert.Single(await work.GetAsync(order.Id));item.AssigneeId=second.Id;
  await work.SaveAsync(item,Guid.NewGuid());
  Assert.Empty(await WeixinNotifications(f,old));Assert.Single(await WeixinNotifications(f,current));
  await using var provider=BackgroundProvider(f,f.Model,new(f.User));
  await DeliverWeixin(f,provider,client,old);await DeliverWeixin(f,provider,client,current);
  var sent=Assert.Single(messages);Assert.Equal("second-dispatch",sent.Peer);Assert.Contains("更新交付标题",sent.Text);
 });

 [PostgreSqlFact]
 public Task Weixin_notifications_retry_without_opening_a_confirmation_and_opt_out_cancels_pending_messages()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var messages=new List<(string Peer,string Id,string Text)>();
  var simulatedFailure=false;
  using var http=WeixinNotificationHttp(messages,()=>simulatedFailure);
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var binding=await PairWeixin(f,client);await f.Agent.SetWeixinNotificationsAsync(binding.Generation,true);
  await f.Agent.SendAsync(binding.ConversationId,Guid.NewGuid(),"准备报价");
  var proposal=Assert.Single((await f.Agent.GetAsync(binding.ConversationId)).Proposals);
  await f.Db.RunBusinessAsync(w=>w.AddWeixinMessageAsync(new(Guid.NewGuid(),binding.Id,"in/2",client.Seal(JsonSerializer.Serialize(new WeixinDelivery.Envelope("context",proposal.TurnId))),"answer",null)));
  await using var provider=BackgroundProvider(f,f.Model,new(f.User));
  await DeliverWeixin(f,provider,client,binding);
  var old=WeixinConfirmation.ReadReceipt(client,Assert.Single(await f.Db.QueryAsync(w=>w.WeixinPendingConfirmationNoticesAsync(binding.Id))))!.Offer!;

  var order=await WeixinNotificationOrder(f);
  var collaboration=new CollaborationService(new FixedUser(f.User),f.Db);
  var command=new WorkItemCreate(new("order",order.Id),order.Version,Guid.NewGuid(),f.User,"新待办",null);
  await collaboration.CreateAsync(command);
  var queued=Assert.Single(await WeixinNotifications(f,binding));
  simulatedFailure=true;
  await DeliverWeixin(f,provider,client,binding);
  Assert.Equal("notification",await f.Sql.ExecuteScalarAsync<string>("SELECT phase FROM weixin_messages WHERE id=@Id AND failures=1 AND retry_after>now()",queued));
  await f.Sql.ExecuteAsync("UPDATE weixin_messages SET retry_after=now() WHERE id=@Id",queued);
  simulatedFailure=false;
  await DeliverWeixin(f,provider,client,binding);
  var notices=messages.Where(m=>m.Id==queued.Id.ToString("N")).ToArray();
  Assert.Equal(2,notices.Length);Assert.Equal(notices[0],notices[1]);

  binding=(await f.Agent.MyWeixinAsync())!;
  Assert.True(binding.LastNotificationAt>=old.DeliveredAt);
  var reply=new{message_id=3,message_type=1,from_user_id=binding.Peer,create_time_ms=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),context_token="reply-context",item_list=new[]{new{text_item=new{text="就按这份确认"}}}};
  await WeixinWorker.ReceiveAsync(f.Db,client,binding,WxBatch("reply",reply));
  var input=Assert.Single(await f.Db.QueryAsync(w=>w.PendingWeixinAsync(binding.Id)),m=>m.Phase=="input");
  Assert.Null(input.ProposalId);

  await collaboration.CreateAsync(command with{Key=Guid.NewGuid()});
  Assert.Single(await WeixinNotifications(f,binding));
  await f.Agent.SetWeixinNotificationsAsync(binding.Generation,false);
  await f.Agent.SetWeixinNotificationsAsync(binding.Generation,true);
  Assert.Empty(await WeixinNotifications(f,binding));
 });

 static HttpClient WeixinNotificationHttp(List<(string Peer,string Id,string Text)> messages,Func<bool>? shouldFail=null)=>new(new WeixinHttp(async(req,ct)=>{
  var json=await req.Content!.ReadFromJsonAsync<JsonElement>(ct);var msg=json.GetProperty("msg");
  Assert.Equal("reply-context",msg.GetProperty("context_token").GetString());
  messages.Add((msg.GetProperty("to_user_id").GetString()!,msg.GetProperty("client_id").GetString()!,msg.GetProperty("item_list")[0].GetProperty("text_item").GetProperty("text").GetString()!));
  return shouldFail?.Invoke()==true?new HttpResponseMessage(HttpStatusCode.ServiceUnavailable):WeixinResponse(new{ret=0});
 }));

 static async Task<WeixinBinding> PairWeixinNotificationUser(Fixture f,WeixinClient client,AgentService agent,string peer)
 {
  await agent.ConnectWeixinAsync(null,peer,"bot",client.Seal("token"),WeixinClient.DefaultEndpoint,"https://example.test/",client.Seal("123456"));
  var binding=(await agent.MyWeixinAsync())!;
  await WeixinWorker.ReceiveAsync(f.Db,client,binding,WxBatch("paired",WxInput(1,"123456",peer)));
  await agent.SetWeixinNotificationsAsync(binding.Generation,true);
  return (await agent.MyWeixinAsync())!;
 }

 static async Task<IReadOnlyList<WeixinMessage>> WeixinNotifications(Fixture f,WeixinBinding binding)
  =>(await f.Db.QueryAsync(w=>w.PendingWeixinAsync(binding.Id))).Where(m=>m.Phase=="notification").ToArray();

 static async Task<SalesDocument> WeixinNotificationOrder(Fixture f)
 {
  var sales=new SalesService(new FixedUser(f.User),f.Db);
  var draft=new OrderDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100}]};
  await sales.SaveDirectOrderAsync(draft,Guid.NewGuid());
  return await sales.OrderAsync(draft.Id);
 }
}
