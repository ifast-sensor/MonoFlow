using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 static async Task<(SalesDocument Order,Guid User,AgentService Agent,ContractBrain Model)> ContractSetup(Fixture f)
 {
  var sales=new SalesService(new FixedUser(f.User),f.Db);
  var user=await GroupUser(f,"contract-agent",[new("order.view",DataScope.All),new("order.amount.read",DataScope.All),new("contract.view",DataScope.Owner),new("contract.write",DataScope.Owner),new("contract.amount.read",DataScope.Owner)]);
  var draft=new OrderDraft{OwnerId=user.Id,CustomerId=f.Customer,Terms="订单既定条款",Lines=[new(){ProductId=f.Product,Quantity=10,UnitPrice=100,DeliveryDate=BusinessDate.Today.AddDays(7)}]};
  await sales.SaveDirectOrderAsync(draft,Guid.NewGuid());var order=await sales.OrderAsync(draft.Id);await sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));order=await new SalesService(new FixedUser(user.Id),f.Db).OrderAsync(order.Id);
  var model=new ContractBrain(order);return(order,user.Id,new(new FixedUser(user.Id),f.Db,new ProposalRequestModel(model)),model);
 }
 [PostgreSqlFact]public Task Order_owner_selected_in_preview_survives_group_confirmation()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var owner=await GroupUser(f,"order-owner",[]);var confirmer=await GroupUser(f,"order-confirmer");await confirmer.Agent.SetPreferenceAsync("direct");
  var calls=new (string Tool,object Args)[]{("search_customers",new{search="AGENT-C"}),("search_products",new{search="AGENT-P"}),("search_people",new{search="order-owner"}),("prepare_order",new{ownerId=owner.Id,customerCode="AGENT-C",date=BusinessDate.Today,terms="",discountReason="",negotiatedGross=(decimal?)null,lines=new[]{new{productCode="AGENT-P",quantity=1,unitPrice=100,discountPercent=0,taxRate=13,deliveryDate=(DateOnly?)null}}})};
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(new OperationSequenceBrain(calls)));var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"订单负责人核对",[confirmer.Id]));await agent.SendAsync(group,Guid.NewGuid(),"按负责人准备订单",executorUserId:f.User);
  var proposal=Assert.Single((await confirmer.Agent.GetAsync(group)).Proposals);var preview=JsonSerializer.Deserialize<AgentQuotePreview>(proposal.PreviewJson)!;Assert.Equal(owner.Id,preview.OwnerId);Assert.Equal(f.User,preview.ExecutorId);Assert.Equal(owner.Id,JsonSerializer.Deserialize<OrderDraft>(proposal.PayloadJson)!.OwnerId);
  var id=await confirmer.Agent.ConfirmAsync(group,proposal.Id,proposal.Hash);var saved=await new SalesService(new FixedUser(f.User),f.Db).OrderAsync(id);var people=await f.Sql.QueryAsync<(Guid Id,string Name)>("SELECT id,name FROM users WHERE id=ANY(@ids)",new{ids=new[]{owner.Id,confirmer.Id,f.User,saved.OwnerId}});Assert.True(owner.Id==saved.OwnerId,$"owner={owner.Id} confirmer={confirmer.Id} user={f.User} saved={saved.OwnerId} people={string.Join(",",people)}");Assert.Equal(confirmer.Id,await f.Sql.ExecuteScalarAsync<Guid>("SELECT created_by FROM orders WHERE id=@id",new{id}));
 });
 [PostgreSqlFact]public Task Order_conversion_inherits_the_quote_owner_without_using_the_operator()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var owner=await GroupUser(f,"quote-owner");var sales=new SalesService(new FixedUser(f.User),f.Db);var draft=new QuoteDraft{OwnerId=owner.Id,CustomerId=f.Customer,Terms="报价条款",Lines=[new(){ProductId=f.Product,Quantity=2,UnitPrice=100}]};await sales.SaveQuoteAsync(draft,Guid.NewGuid());
  var quote=await sales.QuoteAsync(draft.Id);await sales.ActAsync(new(quote.Id,quote.Version,Guid.NewGuid()),"issue");quote=await sales.QuoteAsync(quote.Id);await sales.ActAsync(new(quote.Id,quote.Version,Guid.NewGuid(),"客户确认"),"accept");quote=await sales.QuoteAsync(quote.Id);
  var orderId=await sales.ConvertAsync(new(quote.Id,quote.Version,Guid.NewGuid(),BusinessDate.Today,BusinessDate.Today.AddDays(7)));var order=await sales.OrderAsync(orderId);
  Assert.Equal(owner.Id,order.OwnerId);Assert.Equal(f.User,await f.Sql.ExecuteScalarAsync<Guid>("SELECT created_by FROM orders WHERE id=@id",new{id=orderId}));
 });
 [PostgreSqlFact]public Task Contract_without_explicit_owner_inherits_the_order_owner()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var sales=new SalesService(new FixedUser(f.User),f.Db);var orderDraft=new OrderDraft{CustomerId=f.Customer,Terms="订单条款",Lines=[new(){ProductId=f.Product,Quantity=5,UnitPrice=100}]};await sales.SaveDirectOrderAsync(orderDraft,Guid.NewGuid());var order=await sales.OrderAsync(orderDraft.Id);await sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));order=await sales.OrderAsync(order.Id);
  var editor=await GroupUser(f,"contract-inherit-agent",[new("order.view",DataScope.All),new("order.amount.read",DataScope.All),new("contract.view",DataScope.All),new("contract.write",DataScope.All),new("contract.amount.read",DataScope.All)]);var draft=new ContractDraft{OrderId=order.Id,Date=BusinessDate.Today,Title="继承负责人合同",ExternalNumber="",Terms="",Payments=[new(){Label="全款",Trigger="签署后",Amount=order.Gross!.Value}]};
  var id=await new ContractService(new FixedUser(editor.Id),f.Db).SaveAsync(draft,Guid.NewGuid());var saved=await new ContractService(new FixedUser(f.User),f.Db).GetAsync(id);Assert.Equal(f.User,saved.OwnerId);Assert.NotEqual(editor.Id,saved.OwnerId);
 });
 [PostgreSqlFact]public Task Contract_owner_selected_from_source_material_is_saved_without_using_the_operator()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await ContractSetup(f);var owner=await GroupUser(f,"contract-owner");var calls=new (string Tool,object Args)[]{("search_orders",new{search=s.Order.Number,page=1}),("get_order",new{id=s.Order.Id}),("search_people",new{search="contract-owner"}),("prepare_contract",new{orderId=s.Order.Id,ownerId=owner.Id,date=BusinessDate.Today,title="销售合同",externalNumber="",effectiveFrom=BusinessDate.Today,effectiveTo=BusinessDate.Today.AddDays(60),terms="按订单交付",payments=new[]{new{label="全款",trigger="签署后",dueDate=(DateOnly?)null,amount=s.Order.Gross}}})};
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(new OperationSequenceBrain(calls)));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"按附件负责人准备合同");var p=Assert.Single((await agent.GetAsync(chat)).Proposals);var preview=JsonSerializer.Deserialize<AgentContractPreview>(p.PreviewJson)!;Assert.Equal(owner.Id,preview.OwnerId);Assert.Equal(f.User,preview.ExecutorId);Assert.Equal(owner.Id,JsonSerializer.Deserialize<ContractDraft>(p.PayloadJson)!.OwnerId);Assert.Equal(s.Order.OwnerName,preview.DifferentOrderOwnerName);
  var scopedError=await Assert.ThrowsAsync<RuleViolation>(()=>new ContractService(new FixedUser(s.User),f.Db).SaveAsync(JsonSerializer.Deserialize<ContractDraft>(p.PayloadJson)!,Guid.NewGuid()));
  Assert.Equal("access_denied",scopedError.Code);
  var nowPreview=await f.Db.RunAsync(async db=>JsonSerializer.Serialize(await ContractService.PrepareAgentDraftAsync(db,await db.ActorAsync(f.User),JsonSerializer.Deserialize<ContractDraft>(p.PayloadJson)!)));Assert.Equal(p.PreviewJson,nowPreview);
  var id=await agent.ConfirmAsync(chat,p.Id,p.Hash);var saved=await new ContractService(new FixedUser(f.User),f.Db).GetAsync(id);Assert.Equal(owner.Id,saved.OwnerId);Assert.Equal("contract-owner",saved.HandlerName);Assert.Equal(s.Order.OwnerId,(await new SalesService(new FixedUser(f.User),f.Db).OrderAsync(s.Order.Id)).OwnerId);
 });
 [PostgreSqlFact]public Task Contract_agent_inherits_order_and_confirmation_saves_only_one_draft()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await ContractSetup(f);var c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),"按订单准备合同，签署后付300，验收后付700，正文为指定交付约定");var p=Assert.Single((await s.Agent.GetAsync(c)).Proposals);var preview=JsonSerializer.Deserialize<AgentContractPreview>(p.PreviewJson)!;
  Assert.Equal(s.Order.Gross,preview.Amount);Assert.Equal(preview.Amount,preview.Payments.Sum(p=>p.Amount));Assert.Equal(s.User,preview.ExecutorId);Assert.Equal(s.User,preview.OwnerId);Assert.Equal("用户明确提供的交付条款",preview.Terms);Assert.Equal(10,preview.Lines.Single().Quantity);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));Assert.Contains("prepare_contract",s.Model.Tools);Assert.DoesNotContain("prepare_order",s.Model.Tools);
  await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(c,p.Id,"bad hash"));var ids=await Task.WhenAll(s.Agent.ConfirmAsync(c,p.Id,p.Hash),s.Agent.ConfirmAsync(c,p.Id,p.Hash));Assert.Equal(ids[0],ids[1]);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));var contracts=new ContractService(new FixedUser(s.User),f.Db);var saved=await contracts.GetAsync(ids[0]);Assert.Equal("draft",saved.Status);Assert.Equal(preview.Amount,saved.Amount);Assert.Equal(preview.Terms,saved.Terms);Assert.Equal(2,saved.Payments.Count);Assert.Equal(preview.Lines.Single().Gross,saved.Lines.Single().Gross);Assert.Equal(s.User,saved.OwnerId);Assert.Equal(s.Order.Version,saved.SourceOrderVersion);
  await Assert.ThrowsAsync<RuleViolation>(()=>contracts.ActAsync(new(saved.Id,saved.Version,Guid.NewGuid()),"approve"));Assert.Null(saved.SignedDate);
  var actor=await new WorkspaceService(new FixedUser(s.User),f.Db).MeAsync();Assert.False(actor.Has("customer.view"));Assert.False(actor.Has("product.price.read"));
 });
 [PostgreSqlFact]public Task Contract_agent_rejects_unknown_sources_unbalanced_payments_and_undeclared_actions()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await ContractSetup(f);
  foreach(var mode in new[]{"unread","guessed","under","negative","precision","trigger","due","dates","extra","null","many"}){s.Model.Mode=mode;var c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),mode);var view=await s.Agent.GetAsync(c);AssertRejectedTurn(view,s.Model.Rejection);if(mode=="null")Assert.Contains("未明确",view.Turns.Single().Answer);Assert.Empty(view.Proposals);}
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));
  s.Model.Mode="blank";var valid=await s.Agent.CreateAsync();await s.Agent.SendAsync(valid,Guid.NewGuid(),"稍后上传合同正文，先准备草稿");var p=Assert.Single((await s.Agent.GetAsync(valid)).Proposals);var id=await s.Agent.ConfirmAsync(valid,p.Id,p.Hash);var service=new ContractService(new FixedUser(f.User),f.Db);var saved=await service.GetAsync(id);Assert.Equal("",saved.Terms);await Assert.ThrowsAsync<RuleViolation>(()=>service.ActAsync(new(saved.Id,saved.Version,Guid.NewGuid()),"approve"));
 });
 [PostgreSqlFact]public Task Contract_confirmation_invalidates_when_order_changes_or_main_contract_already_exists()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await ContractSetup(f);var c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),"准备");var p=Assert.Single((await s.Agent.GetAsync(c)).Proposals);
  await new ShipmentService(new FixedUser(f.User),f.Db).AssignAsync(new(s.Order.Id,s.Order.Version,Guid.NewGuid(),[f.User],"调整交付关系"));await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(c,p.Id,p.Hash));Assert.Equal("superseded",(await s.Agent.GetAsync(c)).Proposals.Single(x=>x.Id==p.Id).State);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));
  c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),"重新准备");p=Assert.Single((await s.Agent.GetAsync(c)).Proposals);var manual=new ContractService(new FixedUser(f.User),f.Db);await manual.SaveAsync(new(){OrderId=s.Order.Id,Title="人工已建合同",Terms="已核对",Payments=[new(){Label="尾款",Amount=1000}]},Guid.NewGuid());await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(c,p.Id,p.Hash));Assert.Equal("superseded",(await s.Agent.GetAsync(c)).Proposals.Single(x=>x.Id==p.Id).State);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));
  c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),"重复建合同");Assert.Empty((await s.Agent.GetAsync(c)).Proposals);
 });
 [PostgreSqlFact]public Task Contract_history_and_tools_respect_amount_permissions_and_current_scope()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await ContractSetup(f);var c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),"准备");var p=Assert.Single((await s.Agent.GetAsync(c)).Proposals);
  var role=(await f.Workspace.RolesAsync()).Single(r=>r.Name=="contract-agent");role.Grants.RemoveAll(g=>g.Permission=="contract.amount.read");await f.Workspace.SaveRoleAsync(role);Assert.All((await s.Agent.GetAsync(c)).Turns,t=>{Assert.True(t.ContentRestricted);Assert.Empty(t.Answer);});Assert.Empty((await s.Agent.GetAsync(c)).Events);await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(c,p.Id,p.Hash));var actor=await new WorkspaceService(new FixedUser(s.User),f.Db).MeAsync();Assert.DoesNotContain(AgentService.AvailableTools(actor),t=>t.Name=="prepare_contract");
  role=(await f.Workspace.RolesAsync()).Single(r=>r.Id==role.Id);role.Grants.Add(new("contract.amount.read",DataScope.Owner));role.Grants.RemoveAll(g=>g.Permission=="order.amount.read");role.Grants.Add(new("order.amount.read",DataScope.Owner));await f.Workspace.SaveRoleAsync(role);await f.Sql.ExecuteAsync("UPDATE orders SET owner_id=@owner WHERE id=@id",new{owner=f.User,id=s.Order.Id});c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),"无源金额范围");AssertRejectedTurn(await s.Agent.GetAsync(c),s.Model.Rejection);Assert.DoesNotContain("1000",s.Model.Context);
 });
 [PostgreSqlFact]public Task Contract_group_requires_shared_amount_access_and_designated_executor()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await ContractSetup(f);var viewer=await GroupUser(f,"contract-viewer",[new("order.view",DataScope.All),new("order.amount.read",DataScope.All),new("contract.view",DataScope.All),new("contract.amount.read",DataScope.All)]);await s.Agent.SetPreferenceAsync("direct");var request=new AgentService(new FixedUser(viewer.Id),f.Db,new ProposalRequestModel(s.Model));var group=await request.CreateGroupAsync(new(Guid.NewGuid(),"合同核对",[s.User]));await request.SendAsync(group,Guid.NewGuid(),"请合同经办准备草稿",executorUserId:s.User);var p=Assert.Single((await request.GetAsync(group)).Proposals);await Assert.ThrowsAsync<RuleViolation>(()=>request.ConfirmAsync(group,p.Id,p.Hash));var id=await s.Agent.ConfirmAsync(group,p.Id,p.Hash);Assert.Equal(s.User,(await new ContractService(new FixedUser(s.User),f.Db).GetAsync(id)).OwnerId);Assert.Single((await request.GetAsync(group)).Proposals);
  var role=(await f.Workspace.RolesAsync()).Single(r=>r.Name=="contract-viewer");role.Grants.RemoveAll(g=>g.Permission=="contract.amount.read");await f.Workspace.SaveRoleAsync(role);var hidden=await request.GetAsync(group);Assert.Empty(hidden.Proposals);Assert.All(hidden.Turns,t=>Assert.Empty(t.Answer));
 });
 sealed class ContractBrain(SalesDocument order):IAgentModel
 {
  public string? Rejection;public string Mode="normal",Context="";public string[] Tools=[];
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   // 记录按需加载后每次请求中实际可用的定义。
   Tools=tools.Select(t=>t.Name).ToArray();
   Rejection=RejectedReceiptStatus(messages);if(Rejection is not null)return Task.FromResult(new AgentModelReply("必要信息未明确或操作被拒绝，未保存业务，请核对原因。"));
   if(PreparedReceipt(messages))return Task.FromResult(new AgentModelReply("已核对工具结果，请确认卡片，尚未保存。"));
   var list=JsonSerializer.SerializeToElement(messages).EnumerateArray().ToArray();var start=Array.FindLastIndex(list,m=>m.GetProperty("role").GetString()=="user");var replies=list.Skip(start+1).Where(m=>m.GetProperty("role").GetString()=="tool").ToArray();var step=replies.Length;Context=string.Join("\n",replies.Select(m=>m.GetProperty("content").GetString()));
   AgentModelReply Call(string name,object args)=>new("",new("contract-"+step,name,JsonSerializer.Serialize(args)));
   if(step==0)return Task.FromResult(Call("search_orders",new{search=order.Number,page=1}));if(step==1&&Mode!="unread")return Task.FromResult(Call("get_order",new{id=order.Id}));
   object[] payments=[new{label="预付款",trigger=Mode=="trigger"?"自动收款":Mode=="due"?"约定日期":"签署后",dueDate=(DateOnly?)null,amount=Mode=="negative"?-300:Mode=="precision"?300.001m:300m},new{label="尾款",trigger="验收后",dueDate=(DateOnly?)null,amount=Mode=="under"?600:700}];if(Mode=="many")payments=Enumerable.Repeat(payments[0],21).ToArray();
   object input=new{orderId=Mode=="guessed"?Guid.NewGuid():order.Id,date=BusinessDate.Today,title="销售合同",externalNumber="客户合同号 C-001",effectiveFrom=BusinessDate.Today,effectiveTo=Mode=="dates"?BusinessDate.Today.AddDays(-1):BusinessDate.Today.AddDays(60),terms=Mode=="null"?null:Mode=="blank"?"":"用户明确提供的交付条款",payments};
   if(Mode=="extra"){var dict=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(JsonSerializer.Serialize(input))!;dict["approve"]=JsonSerializer.SerializeToElement(true);input=dict;}
   return Task.FromResult(Call("prepare_contract",input));
  }
 }
}
