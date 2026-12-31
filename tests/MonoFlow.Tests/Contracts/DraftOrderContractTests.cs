using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Document_pages_and_conversation_history_read_during_file_maintenance()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  var user=new FixedUser(f.User);var sales=new SalesService(user,f.Db);var contracts=new ContractService(user,f.Db);
  var order=new OrderDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100}]};
  await sales.SaveDirectOrderAsync(order,Guid.NewGuid());
  var contract=await contracts.SaveAsync(new(){OrderId=order.Id,Title="并发查询合同"},Guid.NewGuid());
  await sales.ConfirmAsync(new(order.Id,1,Guid.NewGuid()));
  var draft=new OrderDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100}]};
  await sales.SaveDirectOrderAsync(draft,Guid.NewGuid());
  var chat=await f.Agent.CreateAsync();
  await using var maintenance=await f.Sql.BeginTransactionAsync();
  await f.Sql.ExecuteAsync("SELECT pg_advisory_xact_lock(723628152)",transaction:maintenance);
  await Task.WhenAll(
   f.Workspace.MeAsync(),f.Workspace.CustomerPageAsync(new()),f.Workspace.ProductPageAsync(new()),
   sales.OrderAsync(order.Id),sales.ConfirmationSnapshotAsync(order.Id),sales.ConfirmationSnapshotAsync(draft.Id),sales.PageAsync(new(),true),contracts.GetAsync(contract),contracts.PageAsync(new()),
   new DocumentFlowService(user,f.Db).GetForDocumentAsync(new("order",order.Id)),
   f.Agent.ListPageAsync(),f.Agent.GetAsync(chat)
  ).WaitAsync(TimeSpan.FromSeconds(3));
  await maintenance.RollbackAsync();
 });
 [PostgreSqlFact]
 public Task Order_contract_links_respect_each_documents_scope_and_single_contract_slot()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  var user=new FixedUser(f.User);
  var sales=new SalesService(user,f.Db);
  var contracts=new ContractService(user,f.Db);
  var order=new OrderDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100}]};
  await sales.SaveDirectOrderAsync(order,Guid.NewGuid());
  Assert.Equal(new OrderContractLink(null,null,null,true),await contracts.MainContractLinkAsync(order.Id));
  var id=await contracts.SaveAsync(new(){OrderId=order.Id,Title="草稿"},Guid.NewGuid());
  var document=await contracts.GetAsync(id);
  Assert.Equal(new OrderContractLink(id,document.Number,"draft",false),await contracts.MainContractLinkAsync(order.Id));
  Assert.Equal(new SourceOrderLink(order.Id,document.OrderNumber,"draft"),await contracts.SourceOrderLinkAsync(order.Id));

  var owner=await f.Workspace.MeAsync();
  var other=new Actor(Guid.NewGuid(),owner.CompanyId,"业务员",true,
   [new("order.view",DataScope.All),new("order.amount.read",DataScope.All),new("contract.view",DataScope.Owner),
    new("contract.write",DataScope.Owner),new("contract.amount.read",DataScope.Owner)]);
  Assert.Equal(new OrderContractLink(null,null,null,false),await f.Db.RunAsync(db=>db.MainContractLinkAsync(other,order.Id)));
  var contractOnly=other with{Grants=[new("contract.view",DataScope.All),new("order.view",DataScope.Owner)]};
  Assert.Null(await f.Db.RunAsync(db=>db.SourceOrderLinkAsync(contractOnly,order.Id)));
  Assert.Null(await f.Db.RunAsync(db=>db.MainContractLinkAsync(contractOnly,order.Id)));
 });

 [PostgreSqlFact]
 public Task Draft_order_contract_tracks_commercial_changes_until_approval()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  var sales=new SalesService(new FixedUser(f.User),f.Db);
  var contracts=new ContractService(new FixedUser(f.User),f.Db);
  var order=new OrderDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100}]};
  await sales.SaveDirectOrderAsync(order,Guid.NewGuid());
  var chat=await f.Agent.CreateAsync();
  var brain=new OperationSequenceBrain(("get_order",new{id=order.Id}),("prepare_contract",new{orderId=order.Id,date=BusinessDate.Today,title="草拟合同",externalNumber="",effectiveFrom=(DateOnly?)null,effectiveTo=(DateOnly?)null,terms="双方商定条款",payments=Array.Empty<object>()}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));
  await agent.SendAsync(chat,Guid.NewGuid(),"根据订单草稿起草合同");
  var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);
  var id=await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  var contract=await contracts.GetAsync(id);
  Assert.True(contract.DraftOrderSource);
  Assert.False(contract.OrderLinesChanged);
  Assert.Equal("draft",contract.OrderStatus);
  Assert.Empty(contract.Payments);
  await Assert.ThrowsAsync<RuleViolation>(()=>contracts.SaveAsync(new(){OrderId=order.Id,Title="重复合同"},Guid.NewGuid()));
  Assert.Contains("付款", (await Assert.ThrowsAsync<RuleViolation>(()=>contracts.ActAsync(new(id,contract.Version,Guid.NewGuid()),"approve"))).Message);
  var change=(OrderDraft)await sales.EditableDraftAsync(order.Id,true);
  change.Title="订单备注性标题调整";
  await sales.SaveOrderDraftAsync(change,Guid.NewGuid());
  Assert.False((await contracts.GetAsync(id)).OrderLinesChanged);
  change=(OrderDraft)await sales.EditableDraftAsync(order.Id,true);
  change.Lines.Single().Quantity=2;
  await sales.SaveOrderDraftAsync(change,Guid.NewGuid());
  var current=await sales.OrderAsync(order.Id);
  await sales.ConfirmAsync(new(order.Id,current.Version,Guid.NewGuid()));
  contract=await contracts.GetAsync(id);
  Assert.True(contract.OrderLinesChanged);
  Assert.Equal(1,contract.Lines.Single().Quantity);
  Assert.Contains("明细已变化",(await Assert.ThrowsAsync<RuleViolation>(()=>contracts.ActAsync(new(id,contract.Version,Guid.NewGuid()),"approve"))).Message);
  var refresh=await contracts.EditableDraftAsync(id);
  refresh.ReviewedOrderVersion=current.Version;
  await Assert.ThrowsAsync<RuleViolation>(()=>contracts.SaveAsync(refresh,Guid.NewGuid()));
  current=await sales.OrderAsync(order.Id);

  var updateChat=await f.Agent.CreateAsync();
  var updateBrain=new OperationSequenceBrain(("get_contract",new{id}),("get_order",new{id=order.Id}),
   ("prepare_contract_update",new{contractId=id,changes=new{reviewedOrderVersion=current.Version,payments=new[]{new{label="合同款",trigger="签署后",dueDate=(DateOnly?)null,amount=current.Gross!.Value}}}}));
  var updater=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(updateBrain));
  await updater.SendAsync(updateChat,Guid.NewGuid(),"按最新订单更新合同明细和付款约定");
  var update=Assert.Single((await updater.GetAsync(updateChat)).Proposals);
  var preview=System.Text.Json.JsonSerializer.Deserialize<AgentContractUpdatePreview>(update.PreviewJson)!;
  Assert.Equal(1,preview.OrderReview!.PreviousLines.Single().Quantity);
  Assert.Equal(2,preview.OrderReview.ReviewedLines.Single().Quantity);
  Assert.Equal(2,preview.Lines.Single().Quantity);
  await updater.ConfirmAsync(updateChat,update.Id,update.Hash);
  var reviewed=await contracts.GetAsync(id);
  Assert.False(reviewed.OrderLinesChanged);
  Assert.Equal(2,reviewed.Lines.Single().Quantity);
  Assert.Equal("双方商定条款",reviewed.Terms);
  await contracts.ActAsync(new(id,reviewed.Version,Guid.NewGuid()),"approve");
  Assert.Equal("approved",(await contracts.GetAsync(id)).Status);
 });

 [PostgreSqlFact]
 public Task Draft_order_contract_supports_review_and_approval_but_signing_waits_for_order_confirmation()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  var user=new FixedUser(f.User);
  var flow=new DocumentFlowService(user,f.Db);
  var definition=await flow.GetDraftAsync("contract");
  var role=await f.Sql.QueryFirstAsync<Guid>("SELECT ur.role_id FROM user_roles ur JOIN role_grants g ON g.role_id=ur.role_id WHERE ur.user_id=@user AND g.permission='document.flow.act'",new{user=f.User});
  definition.Stages.Insert(1,new(){Key="review",Label="审核",Status="draft"});
  definition.Transitions.Single(t=>t.Action=="approve").From="review";
  definition.Transitions.Add(new(){Key="submit",From="draft",To="review",Label="送审",RoleId=role});
  definition.Transitions.Add(new(){Key="return",From="review",To="draft",Label="退回",RoleId=role});
  await flow.PublishAsync(definition,Guid.NewGuid());
  var sales=new SalesService(user,f.Db);
  var contracts=new ContractService(user,f.Db);
  var order=new OrderDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100}]};
  await sales.SaveDirectOrderAsync(order,Guid.NewGuid());
  var draft=new ContractDraft{OrderId=order.Id,Title="自定义审核合同",Terms="商定条款"};
  var id=await contracts.SaveAsync(draft,Guid.NewGuid());
  var actions=new DocumentActionService(user,f.Db);
  var submit=new DocumentActionCommand("contract",id,1,Guid.NewGuid(),"submit","核对合同");
  await Assert.ThrowsAsync<RuleViolation>(()=>actions.ExecuteAsync(submit));
  Assert.DoesNotContain(await flow.GetAvailableActionsAsync(new("contract",id)),a=>a.Key=="submit");

  var edit=await contracts.EditableDraftAsync(id);
  edit.Payments=[new(){Label="合同款",Amount=edit.Amount!.Value}];
  await contracts.SaveAsync(edit,Guid.NewGuid());
  var ready=await contracts.GetAsync(id);
  Assert.False(ready.OrderLinesChanged);
  Assert.Contains(await flow.GetAvailableActionsAsync(new("contract",id)),a=>a.Key=="submit");
  await actions.ExecuteAsync(submit with{Version=ready.Version,Key=Guid.NewGuid()});
  Assert.Equal("review",(await flow.GetForDocumentAsync(new("contract",id))).Instance.Stage);

  var changed=(OrderDraft)await sales.EditableDraftAsync(order.Id,true);
  changed.Lines.Single().Quantity=2;
  await sales.SaveOrderDraftAsync(changed,Guid.NewGuid());
  var reviewActions=await flow.GetAvailableActionsAsync(new("contract",id));
  Assert.DoesNotContain(reviewActions,a=>a.Code=="approve");
  Assert.Contains(reviewActions,a=>a.Key=="return");
  var inReview=await contracts.GetAsync(id);
  Assert.Contains("明细已变化",(await Assert.ThrowsAsync<RuleViolation>(()=>contracts.ActAsync(new(id,inReview.Version,Guid.NewGuid()),"approve"))).Message);
  changed=(OrderDraft)await sales.EditableDraftAsync(order.Id,true);
  changed.Lines.Single().Quantity=1;
  await sales.SaveOrderDraftAsync(changed,Guid.NewGuid());

  await EnableOperations(f);
  var brain=new OperationSequenceBrain(("get_contract",new{id}),("prepare_business_action",new{kind="contract",id,action="approve"}));
  var agent=new AgentService(user,f.Db,new ProposalRequestModel(brain));
  var chat=await agent.CreateAsync();
  await agent.SendAsync(chat,Guid.NewGuid(),"批准这份合同");
  var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  var approved=await contracts.GetAsync(id);
  Assert.Equal("approved",approved.Status);
  Assert.Equal("draft",approved.OrderStatus);

  var tokens=new PersonalApiTokens(user,f.Db);
  var token=await tokens.CreateAsync("签署回归");
  var identity=await f.Db.RunBusinessAsync(db=>db.FindPersonalTokenAsync(PersonalApiTokens.Digest(token)));
  var mcp=new AgentAccessBusiness(new(identity!),f.Db);
  async Task<string[]> Available()=>JsonSerializer.SerializeToElement(await mcp.CallAsync("contract_actions",JsonSerializer.SerializeToElement(new{id})),new JsonSerializerOptions(JsonSerializerDefaults.Web))
   .EnumerateArray().Select(x=>x.GetProperty("code").GetString()!).ToArray();
  var file=await contracts.UploadAsync(id,approved.Version,Guid.NewGuid(),"signed.pdf",new MemoryStream("%PDF-1.7 signed"u8.ToArray()));
  var version=(await contracts.GetAsync(id)).Version;
  Task<object> Sign()=>mcp.CallAsync("act_contract",JsonSerializer.SerializeToElement(new{requestId=Guid.NewGuid(),input=new{id,version,transition="sign",note="",date=BusinessDate.Today,fileId=file}}));
  Assert.DoesNotContain("sign",await Available());
  await Assert.ThrowsAsync<RuleViolation>(Sign);
  Assert.Contains("确认来源订单",(await Assert.ThrowsAsync<RuleViolation>(()=>contracts.ActAsync(new(id,version,Guid.NewGuid(),BusinessDate.Today,file),"sign"))).Message);
  var orderEdit=(OrderDraft)await sales.EditableDraftAsync(order.Id,true);
  orderEdit.Title="仅改内部标题";
  await sales.SaveOrderDraftAsync(orderEdit,Guid.NewGuid());
  await sales.ConfirmAsync(new(order.Id,(await sales.OrderAsync(order.Id)).Version,Guid.NewGuid()));
  Assert.Contains("sign",await Available());
  await Sign();
  Assert.Equal("signed",(await contracts.GetAsync(id)).Status);
 });

 [Fact]
 public void Draft_order_contract_with_mixed_payment_percentages_reports_a_validation_message()
 {
  var contract=new Contract{OrderId=Guid.NewGuid(),OrderStatus="draft",DraftOrderSource=true,Amount=100,
   Payments=[new(){Label="首款",Amount=40},new(){Label="尾款",Amount=60,Percentage=60}]};
  var issue=ContractService.SourceOrderActionIssue(contract,"advance",enteringReview:true);
  Assert.Contains("比例付款节点",issue);
  Assert.Equal(issue,ContractService.SourceOrderActionIssue(contract,"approve",enteringReview:false));
  Assert.Equal(40,contract.Payments[0].Amount);
 }
 [PostgreSqlFact]
 public Task Order_confirmation_checks_the_last_approved_contract_until_its_revision_is_approved()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  var user=new FixedUser(f.User);
  var sales=new SalesService(user,f.Db);
  var contracts=new ContractService(user,f.Db);
  var order=new OrderDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100}]};
  await sales.SaveDirectOrderAsync(order,Guid.NewGuid());
  var original=await sales.OrderAsync(order.Id);
  var id=await contracts.SaveAsync(new(){OrderId=order.Id,Title="数量约定",Terms="按清单交付",Payments=[new(){Label="全款",Amount=original.Gross!.Value}]},Guid.NewGuid());
  await contracts.ActAsync(new(id,1,Guid.NewGuid()),"approve");
  var approved=await contracts.GetAsync(id);
  var edit=(OrderDraft)await sales.EditableDraftAsync(order.Id,true);
  edit.Lines.Single().Quantity=2;
  await sales.SaveOrderDraftAsync(edit,Guid.NewGuid());
  var updated=await sales.OrderAsync(order.Id);
  var flows=new DocumentFlowService(user,f.Db);
  var target=new DocumentFlowTarget("order",order.Id);
  var view=await flows.GetForDocumentAsync(target);
  var blocker=Assert.Single(view.BlockedActions,b=>b.Code=="confirm");
  Assert.DoesNotContain(await flows.GetAvailableActionsAsync(target),a=>a.Code=="confirm");
  var actions=new DocumentActionService(user,f.Db);
  var command=new DocumentActionCommand("order",order.Id,updated.Version,Guid.NewGuid(),blocker.Key,"核对订单");
  Assert.Equal(blocker.Reason,(await Assert.ThrowsAsync<RuleViolation>(()=>actions.PreviewAsync(command))).Message);
  Assert.Equal(blocker.Reason,(await Assert.ThrowsAsync<RuleViolation>(()=>actions.ExecuteAsync(command))).Message);
  Task<Guid> Confirm()=>sales.ConfirmAsync(new(order.Id,updated.Version,Guid.NewGuid()));
  Assert.Contains("已批准的合同",(await Assert.ThrowsAsync<RuleViolation>(Confirm)).Message);
  await contracts.ActAsync(new(id,approved.Version,Guid.NewGuid()),"revise");
  var revision=await contracts.EditableDraftAsync(id);
  Assert.Contains("明细已变化",(await Assert.ThrowsAsync<RuleViolation>(()=>contracts.ActAsync(new(id,revision.Version,Guid.NewGuid()),"approve"))).Message);
  revision.ReviewedOrderVersion=updated.Version;
  revision.Amount=updated.Gross;
  revision.Payments=[new(){Label="全款",Amount=updated.Gross!.Value}];
  await contracts.SaveAsync(revision,Guid.NewGuid());
  await Assert.ThrowsAsync<RuleViolation>(Confirm);
  await contracts.ActAsync(new(id,(await contracts.GetAsync(id)).Version,Guid.NewGuid()),"approve");
  Assert.Contains(await flows.GetAvailableActionsAsync(target),a=>a.Code=="confirm");
  await Confirm();
  Assert.Equal(1,(await contracts.GetAsync(id,1)).Lines.Single().Quantity);
  Assert.Equal(2,(await contracts.GetAsync(id)).Lines.Single().Quantity);
  Assert.Equal("confirmed",(await sales.OrderAsync(order.Id)).Status);
 });
}
