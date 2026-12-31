using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 internal static async Task<Contract> PaidContract(ICurrentUser current,IUnitOfWork db,Contract c)
 {
  await new ContractReceiptService(current,db).SaveAsync(new(){ContractId=c.Id,Version=c.Version,Amount=c.Amount,Method="银行转账",ReceivedDate=BusinessDate.Today},Guid.NewGuid());
  return await new ContractService(current,db).GetAsync(c.Id);
 }

 [PostgreSqlFact]public Task Contract_receipt_history_requires_verification_and_preserves_reversals()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var (contracts,_,c,_)=await DirectArchivedContract(f);
  var service=new ContractReceiptService(new FixedUser(f.User),f.Db);
  Assert.Null((await service.GetAsync(c.Id))!.Balance.Outstanding);
  var input=new ContractReceiptInput{ContractId=c.Id,Version=c.Version,Amount=40,Operation="opening"};
  var key=Guid.NewGuid();
  await service.SaveAsync(input,key);
  await service.SaveAsync(input,key);
  var ledger=(await service.GetAsync(c.Id))!;
  var opening=Assert.Single(ledger.Records);
  Assert.Equal(60m,ledger.Balance.Outstanding);
  input.Version=(await contracts.GetAsync(c.Id)).Version;
  await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(input,Guid.NewGuid()));
  var record=input with{Operation="record",Amount=61,Method="现金",ReceivedDate=BusinessDate.Today,ReferenceNo="123"};
  await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(record,Guid.NewGuid()));
  await service.SaveAsync(record with{Amount=30},Guid.NewGuid());
  var reverse=new ContractReceiptInput{ContractId=c.Id,Version=(await contracts.GetAsync(c.Id)).Version,Operation="reverse",ReversalOf=opening.Id,Note="核实有误"};
  await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(record with{Amount=1,Version=reverse.Version},Guid.NewGuid()));
  await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(reverse,Guid.NewGuid()));
  reverse.ReversalOf=(await service.GetAsync(c.Id))!.Records.Single(r=>r.Kind=="record").Id;
  var reversal=await PrepareSequence(f,("get_contract",new{id=c.Id}),("prepare_receipt",new{contractId=c.Id,operation="reverse",reversalOf=reverse.ReversalOf,note=reverse.Note}));
  await reversal.Agent.ConfirmAsync(reversal.Chat,reversal.Proposal.Id,reversal.Proposal.Hash);
  Assert.Equal(60m,(await service.GetAsync(c.Id))!.Balance.Outstanding);
  reverse.Version=(await contracts.GetAsync(c.Id)).Version;
  await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(reverse,Guid.NewGuid()));
  await service.SaveAsync(reverse with{ReversalOf=opening.Id},Guid.NewGuid());
  Assert.Null((await service.GetAsync(c.Id))!.Balance.Received);
 });

 [PostgreSqlFact]public Task Contract_receipt_agent_commit_updates_customer_and_settlement_gates_archive()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var c=(await CorrectionFamily(f)).Contract;
  var user=new FixedUser(f.User);
  var contracts=new ContractService(user,f.Db);
  var service=new ContractReceiptService(user,f.Db);
  await f.Sql.ExecuteAsync("UPDATE contract_payments SET due_date=current_date-1 WHERE version_id=@VersionId",new{c.VersionId});
  Assert.Equal(c.Amount,(await service.GetAsync(c.Id))!.Balance.Overdue);
  await Assert.ThrowsAsync<RuleViolation>(()=>contracts.ActAsync(new(c.Id,c.Version,Guid.NewGuid()){SettlementChecked=true},"archive"));
  var page=await contracts.PageAsync(new(){CollectionStatus="overdue"});
  Assert.Equal(c.Amount,Assert.Single(page.Items).Balance!.Outstanding);
  var plan=await PrepareSequence(f,("search_customers",new{search="",collectionStatus="overdue"}),("search_contracts",new{search="",collectionStatus="overdue",page=1}),("get_contract",new{id=c.Id}),("prepare_receipt",new{contractId=c.Id,operation="record",amount=c.Amount,method="银行转账",receivedDate=BusinessDate.Today}));
  Assert.True(AgentService.RequiresAdjustmentConfirmation(plan.Proposal));
  Assert.Empty((await service.GetAsync(c.Id))!.Records);
  await plan.Agent.ConfirmAsync(plan.Chat,plan.Proposal.Id,plan.Proposal.Hash);
  Assert.Single((await service.GetAsync(c.Id))!.Records);
  await f.Db.RunAsync(async db=>{
   var a=await db.ActorAsync(f.User);
   var totals=(await db.CustomerReceiptsAsync(a,[a],[c.CustomerId]))[c.CustomerId];
   Assert.Equal(c.Amount,totals.Received);
   Assert.Equal(0,totals.Outstanding);
   return true;
  });
  c=await contracts.GetAsync(c.Id);
  await Assert.ThrowsAsync<RuleViolation>(()=>contracts.ActAsync(new(c.Id,c.Version,Guid.NewGuid()),"archive"));
  await contracts.ActAsync(new(c.Id,c.Version,Guid.NewGuid()){SettlementChecked=true},"archive");
  Assert.Equal("archived",(await contracts.GetAsync(c.Id)).Status);
 });

 [PostgreSqlFact]public Task Contract_receipt_scope_applies_to_customer_filter_group_and_write()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var (_,_,c,_)=await DirectArchivedContract(f);
  var peer=await GroupUser(f,"receipt-reader",[new("customer.view",DataScope.All),new("contract.view",DataScope.All),new("contract.amount.read",DataScope.Owner),new("contract.receipt.write",DataScope.All)]);
  var other=new FixedUser(peer.Id);
  var limited=new ContractReceiptService(other,f.Db);
  Assert.Null(await limited.GetAsync(c.Id));
  await Assert.ThrowsAsync<RuleViolation>(()=>limited.SaveAsync(new(){ContractId=c.Id,Version=c.Version,Amount=0,Operation="opening"},Guid.NewGuid()));
  await f.Db.RunAsync(async db=>{
   var actor=await db.ActorAsync(f.User);
   var viewer=await db.ActorAsync(peer.Id);
   Assert.Single((await db.CustomerPageAsync(actor,new(){CollectionStatus="unknown"})).Items);
   Assert.Empty((await db.CustomerPageAsync(actor,new(){CollectionStatus="unknown",ReceiptAudience=[actor,viewer]})).Items);
   Assert.Empty((await db.ContractPageAsync(actor,new(){CollectionStatus="unknown",ReceiptAudience=[actor,viewer]})).Items);
   Assert.Empty(await db.CustomerReceiptsAsync(actor,[actor,viewer],[c.CustomerId]));
   return true;
  });
  var overview=await f.Workspace.CustomerBusinessOverviewAsync(c.CustomerId);
  Assert.Equal(1,overview.Summary.Receipts!.Unverified);
  Assert.Equal(0,overview.Summary.Receipts.Outstanding);
 });

 [PostgreSqlFact]public Task Contract_receipt_stale_card_cannot_overwrite_new_opening_or_duplicate_audit()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var (_,_,c,_)=await DirectArchivedContract(f);
  var plan=await PrepareSequence(f,("get_contract",new{id=c.Id}),("prepare_receipt",new{contractId=c.Id,operation="opening",amount=100}));
  var service=new ContractReceiptService(new FixedUser(f.User),f.Db);
  await service.SaveAsync(new(){ContractId=c.Id,Version=c.Version,Operation="opening",Amount=25},Guid.NewGuid());
  await Assert.ThrowsAsync<RuleViolation>(()=>plan.Agent.ConfirmAsync(plan.Chat,plan.Proposal.Id,plan.Proposal.Hash));
  Assert.Equal(75,(await service.GetAsync(c.Id))!.Balance.Outstanding);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='contract.receipt.opening' AND resource_id=@Id",new{c.Id}));
 });

 [PostgreSqlFact]public Task Contract_receipt_direct_archive_keeps_single_balance_for_verified_history()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var current=new FixedUser(f.User);
  var contracts=new ContractService(current,f.Db);
  var input=new ContractArchiveInput{CustomerId=f.Customer,Title="已收齐原件",Amount=100,OpeningReceived=100};
  await contracts.ArchiveAsync(input,Guid.NewGuid(),"history.pdf",EvidenceBytes("fully paid"));
  var ledger=(await new ContractReceiptService(current,f.Db).GetAsync(input.Id))!;
  Assert.Equal(0,ledger.Balance.Outstanding);
  Assert.Equal("opening",Assert.Single(ledger.Records).Kind);
  var overview=await f.Workspace.CustomerBusinessOverviewAsync(input.CustomerId);
  Assert.Equal(100,overview.Summary.Receipts!.Received);
  Assert.Equal(0,overview.Summary.Receipts.Unverified);
 });

 [PostgreSqlFact]public Task Contract_receipt_revision_keeps_last_signed_plan_and_blocks_reducing_below_receipts()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var user=new FixedUser(f.User);
  var contracts=new ContractService(user,f.Db);
  var c=await PaidContract(user,f.Db,(await CorrectionFamily(f)).Contract);
  await contracts.ActAsync(new(c.Id,c.Version,Guid.NewGuid()),"revise");
  var draft=await contracts.GetAsync(c.Id);
  Assert.Equal(2,draft.Revision);
  Assert.Equal(1,draft.Balance!.Revision);
  Assert.Equal(c.Amount,draft.Balance.Received);
  var totals=(await f.Workspace.CustomerBusinessOverviewAsync(c.CustomerId)).Summary.Receipts!;
  Assert.Equal(c.Amount,totals.Gross);
  Assert.Equal(c.Amount,totals.Received);
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Db.RunAsync(async db=>{
   await ContractReceiptService.CheckAmount(db,c.CompanyId,c.Id,c.Amount-1);
   return true;
  }));
 });

 [PostgreSqlFact]public Task Contract_receipt_revoked_permission_blocks_pending_card_and_write_cannot_reverse()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var (contracts,_,c,_)=await DirectArchivedContract(f);
  var writer=await GroupUser(f,"receipt-writer",[new("contract.view",DataScope.All),new("contract.amount.read",DataScope.All),new("contract.receipt.write",DataScope.All)]);
  var service=new ContractReceiptService(new FixedUser(writer.Id),f.Db);
  await service.SaveAsync(new(){ContractId=c.Id,Version=c.Version,Operation="opening",Amount=20},Guid.NewGuid());
  var row=Assert.Single((await service.GetAsync(c.Id))!.Records);
  c=await contracts.GetAsync(c.Id);
  await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(new(){ContractId=c.Id,Version=c.Version,Operation="reverse",ReversalOf=row.Id,Note="误录"},Guid.NewGuid()));
  var plan=await PrepareSequence(f,("get_contract",new{id=c.Id}),("prepare_receipt",new{contractId=c.Id,operation="record",amount=80,receivedDate=BusinessDate.Today,method="其他"}));
  await RevokeReceiptGrant(f,"contract.receipt.write");
  await Assert.ThrowsAsync<RuleViolation>(()=>plan.Agent.ConfirmAsync(plan.Chat,plan.Proposal.Id,plan.Proposal.Hash));
  Assert.Equal(80,(await service.GetAsync(c.Id))!.Balance.Outstanding);
 });

 [PostgreSqlFact]public Task Contract_receipt_xiaoyi_historical_import_preserves_confirmed_opening()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var current=new FixedUser(f.User);
  var chat=await f.Agent.CreateAsync();
  var file=await new ConversationAttachmentService(current,f.Db).UploadAsync(chat,Guid.NewGuid(),"合同.pdf",ArchivePdf());
  var brain=new OperationSequenceBrain(("search_customers",new{search="AGENT-C"}),("prepare_contract_archive",new{customerId=f.Customer,fileId=file,title="历史合同",amount=100,openingReceived=30,date=BusinessDate.Today}));
  var agent=new AgentService(current,f.Db,new ProposalRequestModel(brain));
  await agent.SendAsync(chat,Guid.NewGuid(),"历史合同仅留存，总额100，已收30元。");
  var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);
  Assert.True(AgentService.RequiresAdjustmentConfirmation(proposal));
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  var id=Assert.Single((await agent.GetAsync(chat)).Proposals).ResultId!.Value;
  Assert.Equal(70,(await new ContractReceiptService(current,f.Db).GetAsync(id))!.Balance.Outstanding);
 });

 [PostgreSqlFact] public Task Contract_receipt_virtual_archive_then_opening_in_one_batch()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
   await using var f=await Setup(cs);var current=new FixedUser(f.User);
   var chat=await f.Agent.CreateAsync();var file=await new ConversationAttachmentService(current,f.Db).UploadAsync(chat,Guid.NewGuid(),"合同.pdf",ArchivePdf());
   object[] steps=[new{key="arch",tool="prepare_contract_archive",arguments=new{customerId=f.Customer,fileId=file,title="历史合同",amount=100,date=BusinessDate.Today}},new{key="opening",tool="prepare_receipt",dependsOn=new[]{"arch"},arguments=new{contractId=new Dictionary<string,string>{{"$ref","arch.id"}},operation="opening",amount=40}}];
   var brain=new OperationSequenceBrain(("search_customers",new{search="AGENT-C"}),("prepare_operations",new{steps}));
   var agent=new AgentService(current,f.Db,new ProposalRequestModel(brain));
   await agent.SendAsync(chat,Guid.NewGuid(),"历史合同归档并确认历史已收金额为40元");
   var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);
   Assert.True(proposal.ApprovalReady);Assert.Empty(proposal.ConfirmationBlockedReason);
   Assert.True(AgentService.RequiresAdjustmentConfirmation(proposal));
   Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("select count(*) from contracts"));
   // Another contract can consume the provisional number before confirmation.
   await new ContractService(current,f.Db).ArchiveAsync(new(){CustomerId=f.Customer,Title="另一份合同"},Guid.NewGuid(),"other.pdf",EvidenceBytes("other"));
   await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
   var saved=Assert.Single((await agent.GetAsync(chat)).Proposals);
   Assert.Equal("confirmed",saved.State);
   var ledger=await new ContractReceiptService(current,f.Db).GetAsync(saved.ResultId!.Value);
   Assert.Equal(60,ledger!.Balance.Outstanding);
   Assert.Equal(40,Assert.Single(ledger.Records).Amount);
 });

 [PostgreSqlFact] public Task Contract_receipt_reversal_card_distinguishes_equal_payments()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
   await using var f=await Setup(cs);
   var user=new FixedUser(f.User);var service=new ContractReceiptService(user,f.Db);var contracts=new ContractService(user,f.Db);var c=(await CorrectionFamily(f)).Contract;
   foreach(var reference in new[]{"TX-101","TX-102"}){
    await service.SaveAsync(new(){ContractId=c.Id,Version=c.Version,Amount=150,Method="银行转账",ReceivedDate=BusinessDate.Today,ReferenceNo=reference},Guid.NewGuid());
    c=await contracts.GetAsync(c.Id);
   }
   var original=(await service.GetAsync(c.Id))!.Records.Single(r=>r.ReferenceNo=="TX-102");
   var plan=await PrepareSequence(f,("get_contract",new{id=c.Id}),("prepare_receipt",new{contractId=c.Id,operation="reverse",reversalOf=original.Id,note="登记有误"}));
   var preview=System.Text.Json.JsonSerializer.Deserialize<AgentMaintenancePreview>(plan.Proposal.PreviewJson)!;
   Assert.Equal("TX-102",preview.After.GetProperty("原流水号").GetString());
   Assert.Equal(original.Payer,preview.After.GetProperty("原付款方").GetString());
   Assert.Equal(original.ReceivedDate?.ToString("yyyy-MM-dd"),preview.After.GetProperty("原到账日").GetString());
   Assert.Equal("银行转账",preview.After.GetProperty("原收款方式").GetString());
   await plan.Agent.ConfirmAsync(plan.Chat,plan.Proposal.Id,plan.Proposal.Hash);
   var remaining=Assert.Single((await service.GetAsync(c.Id))!.Records,x=>x.Kind=="record"&&!x.Reversed);
   Assert.Equal("TX-101",remaining.ReferenceNo);
 });

 [PostgreSqlFact] public Task Contract_receipt_archived_reversal_requires_archive_permission_and_explicit_review()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var user=new FixedUser(f.User);
  var contracts=new ContractService(user,f.Db);
  var service=new ContractReceiptService(user,f.Db);
  var c=await ArchivedPaidContract(f,(await CorrectionFamily(f)).Contract);
  var original=Assert.Single((await service.GetAsync(c.Id))!.Records);
  var reverse=new ContractReceiptInput{ContractId=c.Id,Version=c.Version,Operation="reverse",ReversalOf=original.Id,Note="重复入账"};
  var peer=await GroupUser(f,"receipt-no-archive",[new("contract.view",DataScope.All),new("contract.amount.read",DataScope.All),new("contract.receipt.reverse",DataScope.All),new("contract.receipt.write",DataScope.All)]);
  var limited=new ContractReceiptService(new FixedUser(peer.Id),f.Db);
  await Assert.ThrowsAsync<RuleViolation>(()=>limited.PreviewAsync(reverse));
  await Assert.ThrowsAsync<RuleViolation>(()=>limited.SaveAsync(reverse,Guid.NewGuid()));
  await service.SaveAsync(reverse,Guid.NewGuid());
  c=await contracts.GetAsync(c.Id);
  Assert.Equal("archived",c.Status);
  Assert.Equal(c.Amount,c.Balance!.Outstanding);
  Assert.True(c.Balance.SettlementReviewRequired);
  var settle=new ContractReceiptInput{ContractId=c.Id,Version=c.Version,Operation="settle"};
  await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(settle,Guid.NewGuid()));
  c=await PaidContract(new FixedUser(peer.Id),f.Db,c);
  Assert.Equal(0,c.Balance!.Outstanding);
  Assert.Equal("结清待复核",c.Balance.Status);
  Assert.True(await f.Sql.ExecuteScalarAsync<bool>("SELECT settled_by IS NULL AND settled_at IS NULL FROM contracts WHERE id=@Id",new{c.Id}));
  Assert.Empty((await contracts.PageAsync(new(){CollectionStatus="settled"})).Items);
  Assert.Single((await contracts.PageAsync(new(){CollectionStatus="review"})).Items);
  Assert.Equal(1,(await f.Workspace.CustomerBusinessOverviewAsync(c.CustomerId)).Summary.Receipts!.PendingReview);
  settle.Version=c.Version;
  await Assert.ThrowsAsync<RuleViolation>(()=>limited.SaveAsync(settle,Guid.NewGuid()));
  var plan=await PrepareSequence(f,("get_contract",new{id=c.Id}),("prepare_receipt",new{contractId=c.Id,operation="settle"}));
  Assert.True(AgentService.RequiresAdjustmentConfirmation(plan.Proposal));
  await plan.Agent.ConfirmAsync(plan.Chat,plan.Proposal.Id,plan.Proposal.Hash);
  var ledger=(await service.GetAsync(c.Id))!;
  Assert.Equal("已结清",ledger.Balance.Status);
  Assert.Equal(3,ledger.Records.Count);
  Assert.Empty((await contracts.PageAsync(new(){CollectionStatus="review"})).Items);
  Assert.Single((await contracts.PageAsync(new(){CollectionStatus="settled"})).Items);
  Assert.Equal(f.User,await f.Sql.QuerySingleAsync<Guid>("SELECT settled_by FROM contracts WHERE id=@Id AND settled_at IS NOT NULL",new{c.Id}));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='contract.receipt.settle' AND resource_id=@Id",new{c.Id}));
  settle.Version=(await contracts.GetAsync(c.Id)).Version;
  await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(settle,Guid.NewGuid()));
 });

 [Fact]public void Contract_receipt_allocation_follows_position_and_keeps_unknown_distinct()
 {
  PaymentMilestone[] nodes=[new(){Position=2,Amount=70},new(){Position=1,Amount=30}];
  var plan=ContractReceiptCalculator.Allocate(nodes,45);
  Assert.Equal(30,plan[0].Received);
  Assert.Equal(55,plan[1].Outstanding);
  Assert.All(ContractReceiptCalculator.Allocate(nodes,null),x=>Assert.Null(x.Outstanding));
 }
}
