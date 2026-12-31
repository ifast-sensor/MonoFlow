using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 static async Task<(SalesDocument Order,Guid User,AgentService Agent,ShipmentBrain Model)> ShipmentSetup(Fixture f)
 {
  var sales=new SalesService(new FixedUser(f.User),f.Db);var draft=new OrderDraft{CustomerId=f.Customer,Terms="PRIVATE_PRICE_TERMS",Lines=[new(){ProductId=f.Product,Quantity=10,UnitPrice=100,DeliveryDate=BusinessDate.Today.AddDays(7)},new(){ProductId=f.Product,Quantity=5,UnitPrice=100,DeliveryDate=BusinessDate.Today.AddDays(7)}]};
  await sales.SaveDirectOrderAsync(draft,Guid.NewGuid());var order=await sales.OrderAsync(draft.Id);await sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));
  var user=await GroupUser(f,"ship-agent",[new("order.view",DataScope.Delivery),new("shipment.view",DataScope.Delivery),new("shipment.write",DataScope.Delivery),new("shipment.receive",DataScope.Delivery)]);
  order=await sales.OrderAsync(order.Id);await new ShipmentService(new FixedUser(f.User),f.Db).AssignAsync(new(order.Id,order.Version,Guid.NewGuid(),[user.Id],"安排分批交付"));
  order=await sales.OrderAsync(order.Id);var model=new ShipmentBrain(order);return(order,user.Id,new(new FixedUser(user.Id),f.Db,new ProposalRequestModel(model)),model);
 }
 [PostgreSqlFact]public Task Shipment_agent_prepares_without_prices_and_only_confirmation_saves_one_non_reserving_draft()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await ShipmentSetup(f);var c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),"先发第一行3台，第二行2台，准备草稿");var p=Assert.Single((await s.Agent.GetAsync(c)).Proposals);var preview=JsonSerializer.Deserialize<AgentShipmentPreview>(p.PreviewJson)!;
  Assert.Equal(s.User,preview.ExecutorId);Assert.Equal(new decimal[]{3,2},preview.Lines.Select(l=>l.Quantity));Assert.Equal(new decimal[]{10,5},preview.Lines.Select(l=>l.Remaining));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM shipments"));
  foreach(var forbidden in new[]{"unitPrice","gross","net","taxRate","PRIVATE_PRICE_TERMS"})Assert.DoesNotContain(forbidden,s.Model.ToolContext,StringComparison.OrdinalIgnoreCase);
  Assert.DoesNotContain("UnitPrice",p.PreviewJson);Assert.DoesNotContain("Amount",p.PreviewJson);var available=AgentService.AvailableTools(await f.Db.RunAsync(db=>db.ActorAsync(s.User)));Assert.Contains(available,t=>t.Name=="prepare_shipment");Assert.DoesNotContain(available,t=>t.Name=="prepare_order");Assert.True(await f.Sql.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM agent_tool_results WHERE tool='prepare_shipment')"));
  await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(c,p.Id,"wrong"));
  var saved=await Task.WhenAll(s.Agent.ConfirmAsync(c,p.Id,p.Hash),s.Agent.ConfirmAsync(c,p.Id,p.Hash));Assert.Equal(saved[0],saved[1]);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM shipments"));var ship=new ShipmentService(new FixedUser(s.User),f.Db);var document=await ship.GetAsync(saved[0]);Assert.Equal("draft",document.Status);Assert.Equal("上海测试路",document.Address);Assert.Equal(new decimal[]{3,2},document.Lines.Select(l=>l.Quantity));
  Assert.Equal(new decimal[]{0,0},(await ship.ProgressAsync(s.Order.Id)).Lines.Select(l=>l.ShippedQuantity));Assert.Equal("confirmed",(await s.Agent.GetAsync(c)).Proposals.Single(x=>x.Id==p.Id).State);
  await Assert.ThrowsAsync<RuleViolation>(()=>ship.ActAsync(new(document.Id,document.Version,Guid.NewGuid(),BusinessDate.Today),"post"));
 });
 [PostgreSqlFact]public Task Shipment_tool_rejects_unread_sources_bad_lines_extra_fields_and_text_confirmation()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await ShipmentSetup(f);
  foreach(var mode in new[]{"unread","guessed","duplicate","over","precision","extra","wrong-address"}){s.Model.Mode=mode;var c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),mode);var view=await s.Agent.GetAsync(c);AssertRejectedTurn(view,s.Model.Rejection);}
  s.Model.Mode="normal";var conversation=await s.Agent.CreateAsync();await s.Agent.SendAsync(conversation,Guid.NewGuid(),"准备");var p=(await s.Agent.GetAsync(conversation)).Proposals.Single();s.Model.Mode="text";await s.Agent.SendAsync(conversation,Guid.NewGuid(),"确认直接发货");Assert.Equal("pending",(await s.Agent.GetAsync(conversation)).Proposals.Single(x=>x.Id==p.Id).State);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM shipments"));
 });
 [PostgreSqlFact]public Task Shipment_confirmation_expires_on_changed_remaining_scope_policy_or_order()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await ShipmentSetup(f);var ship=new ShipmentService(new FixedUser(f.User),f.Db);
  async Task<(Guid,AgentProposal)> Prepare(){var c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),"准备");return(c,Assert.Single((await s.Agent.GetAsync(c)).Proposals));}
  var (c,p)=await Prepare();var policy=await ship.PolicyAsync();policy.RequireSignedContract=true;await ship.SavePolicyAsync(policy,Guid.NewGuid());await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(c,p.Id,p.Hash));Assert.Equal("superseded",(await s.Agent.GetAsync(c)).Proposals.Single(x=>x.Id==p.Id).State);
  (c,p)=await Prepare();Assert.True(JsonSerializer.Deserialize<AgentShipmentPreview>(p.PreviewJson)!.RequiresSignedContract);var id=await s.Agent.ConfirmAsync(c,p.Id,p.Hash);Assert.Equal("draft",(await ship.GetAsync(id)).Status); // signing gates dispatch, not draft save
  policy=await ship.PolicyAsync();policy.RequireSignedContract=false;await ship.SavePolicyAsync(policy,Guid.NewGuid());
  (c,p)=await Prepare();var other=new ShipmentDraft{OrderId=s.Order.Id,Recipient=s.Order.Recipient,Phone=s.Order.Phone,Address=s.Order.ShippingAddress,Lines=[new(){OrderItemId=s.Order.Lines[0].Id,Quantity=8}]};await ship.SaveAsync(other,Guid.NewGuid());var existing=await ship.GetAsync(other.Id);await ship.ActAsync(new(existing.Id,existing.Version,Guid.NewGuid(),BusinessDate.Today),"post");await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(c,p.Id,p.Hash));Assert.Equal("superseded",(await s.Agent.GetAsync(c)).Proposals.Single(x=>x.Id==p.Id).State);
  s.Model.Quantity=1;(c,p)=await Prepare();var order=await new SalesService(new FixedUser(f.User),f.Db).OrderAsync(s.Order.Id);await ship.AssignAsync(new(order.Id,order.Version,Guid.NewGuid(),[],"撤销交付经办"));Assert.All((await s.Agent.GetAsync(c)).Turns,t=>{Assert.True(t.ContentRestricted);Assert.Empty(t.Answer);});Assert.Empty((await s.Agent.GetAsync(c)).Events);await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(c,p.Id,p.Hash));
 });
 [PostgreSqlFact]public Task Group_shipment_draft_uses_designated_executor_and_common_delivery_scope()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await ShipmentSetup(f);var observer=await GroupUser(f,"ship-observer",[new("order.view",DataScope.Delivery),new("shipment.view",DataScope.Delivery)]);var ship=new ShipmentService(new FixedUser(f.User),f.Db);await ship.AssignAsync(new(s.Order.Id,s.Order.Version,Guid.NewGuid(),[s.User,observer.Id],"协同交付"));
  var request=new AgentService(new FixedUser(observer.Id),f.Db,new ProposalRequestModel(s.Model));await s.Agent.SetPreferenceAsync("direct");var group=await request.CreateGroupAsync(new(Guid.NewGuid(),"交付群",[s.User]));await request.SendAsync(group,Guid.NewGuid(),"请仓库准备这批发货",executorUserId:s.User);var p=Assert.Single((await request.GetAsync(group)).Proposals);Assert.Equal(s.User,p.ExecutorUserId);await Assert.ThrowsAsync<RuleViolation>(()=>request.ConfirmAsync(group,p.Id,p.Hash));var id=await s.Agent.ConfirmAsync(group,p.Id,p.Hash);Assert.Equal("draft",(await ship.GetAsync(id)).Status);Assert.Single((await request.GetAsync(group)).Proposals);
  await request.SendAsync(group,Guid.NewGuid(),"再准备一批",executorUserId:s.User);p=(await request.GetAsync(group)).Proposals.Last();var order=await new SalesService(new FixedUser(f.User),f.Db).OrderAsync(s.Order.Id);await ship.AssignAsync(new(order.Id,order.Version,Guid.NewGuid(),[s.User],"移出旁观者交付范围"));Assert.Empty((await request.GetAsync(group)).Proposals);await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(group,p.Id,p.Hash));
 });
 [PostgreSqlFact]public Task Receive_without_a_receipt_is_the_default_and_needs_only_date_and_note()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);await EnableOperations(f);var s=await ShipmentSetup(f);
  var draftChat=await s.Agent.CreateAsync();await s.Agent.SendAsync(draftChat,Guid.NewGuid(),"准备");var draftProposal=Assert.Single((await s.Agent.GetAsync(draftChat)).Proposals);var draftId=await s.Agent.ConfirmAsync(draftChat,draftProposal.Id,draftProposal.Hash);
  var ships=new ShipmentService(new FixedUser(f.User),f.Db);var draft=await ships.GetAsync(draftId);await ships.ActAsync(new(draft.Id,draft.Version,Guid.NewGuid(),BusinessDate.Today),"post");var posted=await ships.GetAsync(draftId);
  var brain=new OperationSequenceBrain(("get_shipment",new{id=posted.Id}),("prepare_business_action",new{kind="shipment",id=posted.Id,action="receive",date=BusinessDate.Today,note="周炜签收"}));
  var agent=new AgentService(new FixedUser(s.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"登记签收");
  var view=await agent.GetAsync(chat);Assert.True(Assert.Single(view.Turns).State=="ready",Assert.Single(view.Turns).Error);
  var p=Assert.Single(view.Proposals);Assert.Equal("action",p.Operation);Assert.Null(JsonSerializer.Deserialize<AgentActionPreview>(p.PreviewJson)!.FileId);
  await agent.ConfirmAsync(chat,p.Id,p.Hash);
  var received=await ships.GetAsync(posted.Id);Assert.Equal("received",received.Status);
  Assert.Empty(await new AttachmentService(new FixedUser(f.User),f.Db).ListAsync(new("shipment",received.Id)));
 });
 [PostgreSqlFact]public Task Direct_shipment_receipt_link_uses_the_source_rule_without_order_view()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  var grants=PermissionCatalog.All.Where(x=>x.Code.StartsWith("shipment.")).Select(x=>new Grant(x.Code,DataScope.Owner)).Concat([new("customer.view",DataScope.All),new("product.view",DataScope.All)]).ToList();
  var user=await GroupUser(f,"receipt-shipper",grants);var acting=new FixedUser(user.Id);var company=await f.Sql.ExecuteScalarAsync<Guid>("SELECT company_id FROM users WHERE id=@Id",new{Id=user.Id});
  var ships=new ShipmentService(acting,f.Db);var sku=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));
  var draft=new ShipmentDraft{SourceKind="direct",Purpose="sample",CustomerId=f.Customer,Recipient="现场",Address="现场地址",Lines=[new(){ProductId=f.Product,SpecificationId=sku.Id,Quantity=1}]};
  await ships.SaveAsync(draft,Guid.NewGuid());var s=await ships.GetAsync(draft.Id);
  await ships.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today),"post");s=await ships.GetAsync(s.Id);
  await ships.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today,"现场签收"),"receive");s=await ships.GetAsync(s.Id);
  var file=await new AttachmentService(acting,f.Db).UploadAsync(new(new("shipment",s.Id),s.Version,Guid.NewGuid(),"签字回单","",false,true),"signed.pdf",new MemoryStream("%PDF-1.7 receipt"u8.ToArray()));
  var brain=new OperationSequenceBrain(("get_shipment",new{id=s.Id}),("prepare_attachment_action",new{action="link_receipt",shipmentId=s.Id,fileId=file}));
  var agent=new AgentService(acting,f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"把签字回单登记为签收凭证");
  var view=await agent.GetAsync(chat);var turn=Assert.Single(view.Turns);Assert.True(turn.State=="ready",turn.Error);
  if(view.Proposals.Count!=1)Assert.Fail(string.Join("\n---\n",await f.Sql.QueryAsync<string>("SELECT tool||': '||result FROM agent_tool_results WHERE turn_id=@turn ORDER BY round",new{turn=turn.Id})));
  var p=view.Proposals[0];Assert.Equal("pending",p.State);
  await agent.ConfirmAsync(chat,p.Id,p.Hash);
  Assert.True(await f.Sql.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM shipment_receipt_files WHERE company_id=@company AND file_id=@file)",new{company,file}));
 });
 sealed class ShipmentBrain(SalesDocument order):IAgentModel
 {
  public string? Rejection;public string Mode="normal",ToolContext="";public decimal Quantity=3;public string[] Tools=[];
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   Rejection=RejectedReceiptStatus(messages);if(Rejection is not null)return Task.FromResult(new AgentModelReply("工具拒绝操作，未保存业务，请核对原因。"));
   if(PreparedReceipt(messages))return Task.FromResult(new AgentModelReply("已核对工具结果，请确认卡片，尚未保存。"));
   Tools=tools.Select(t=>t.Name).ToArray();var list=JsonSerializer.SerializeToElement(messages).EnumerateArray().ToArray();var start=Array.FindLastIndex(list,m=>m.GetProperty("role").GetString()=="user");var replies=list.Skip(start+1).Where(m=>m.GetProperty("role").GetString()=="tool").ToArray();var step=replies.Length;ToolContext=string.Join("\n",replies.Select(m=>m.GetProperty("content").GetString()));
   AgentModelReply Call(string name,object args)=>new("",new("ship-"+step,name,JsonSerializer.Serialize(args)));
   if(Mode=="text")return Task.FromResult(new AgentModelReply("请核对确认卡，本消息不保存或发货。"));
   if(step==0)return Task.FromResult(Call("search_orders",new{search=order.Number,page=1}));
   if(step==1&&Mode!="unread")return Task.FromResult(Call("get_order",new{id=order.Id}));
   object input=new{orderId=order.Id,date=BusinessDate.Today,plannedDate=BusinessDate.Today.AddDays(1),recipient=order.Recipient,phone=order.Phone,address=Mode=="wrong-address"?"变更地址":order.ShippingAddress,addressReason="",carrier="测试物流",trackingNo="",lines=new[]{new{orderItemId=Mode=="guessed"?Guid.NewGuid():order.Lines[0].Id,quantity=Mode=="over"?11:Mode=="precision"?1.005m:Quantity},new{orderItemId=Mode=="duplicate"?order.Lines[0].Id:order.Lines[1].Id,quantity=2m}}};
   if(Mode=="extra"){var dict=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(JsonSerializer.Serialize(input))!;dict["confirmDispatch"]=JsonSerializer.SerializeToElement(true);input=dict;}
   return Task.FromResult(Call("prepare_shipment",input));
  }
 }
}
