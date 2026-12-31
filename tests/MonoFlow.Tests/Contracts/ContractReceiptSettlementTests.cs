using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MonoFlow.Web;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 static Task RevokeReceiptGrant(Fixture f,string permission)=>f.Sql.ExecuteAsync(
  "DELETE FROM role_grants WHERE role_id IN (SELECT role_id FROM user_roles WHERE user_id=@User) AND permission=@permission",new{f.User,permission});

 static async Task<Contract> ArchivedPaidContract(Fixture f,Contract contract)
 {
  var user=new FixedUser(f.User);
  var contracts=new ContractService(user,f.Db);
  var paid=await PaidContract(user,f.Db,contract);
  await contracts.ActAsync(new(paid.Id,paid.Version,Guid.NewGuid()){SettlementChecked=true},"archive");
  return await contracts.GetAsync(paid.Id);
 }

 static async Task<(AgentService Agent,Guid Chat,AgentProposal Proposal)> PrepareReceiptAndArchive(Fixture f,Contract c)
 {
  await EnableOperations(f);
  object[] steps=[
   new{key="collect",tool="prepare_receipt",arguments=new{contractId=c.Id,operation="record",amount=c.Amount,method="银行转账",receivedDate=BusinessDate.Today,referenceNo="HC-10618"}},
   new{key="archive",tool="prepare_business_action",arguments=new{kind="contract",id=c.Id,action="archive",@checked=true},dependsOn=new[]{"collect"}}
  ];
  var plan=await PrepareSequence(f,("get_contract",new{id=c.Id}),("prepare_operations",new{steps}));
  Assert.True(AgentService.RequiresAdjustmentConfirmation(plan.Proposal));
  Assert.Empty(plan.Proposal.ConfirmationBlockedReason);
  return plan;
 }

 [PostgreSqlFact]public Task Contract_receipt_batches_archive_then_reverse_repay_and_review_once()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var user=new FixedUser(f.User);
  var contracts=new ContractService(user,f.Db);var receipts=new ContractReceiptService(user,f.Db);
  var c=(await CorrectionFamily(f)).Contract;
  var p=await PrepareReceiptAndArchive(f,c);
  await p.Agent.ConfirmAsync(p.Chat,p.Proposal.Id,p.Proposal.Hash);
  c=await contracts.GetAsync(c.Id);Assert.Equal("archived",c.Status);
  var original=Assert.Single((await receipts.GetAsync(c.Id))!.Records);
  object[] adjust=[
   new{key="undo",tool="prepare_receipt",arguments=new{contractId=c.Id,operation="reverse",reversalOf=original.Id,note="原件有误"}},
   new{key="again",tool="prepare_receipt",arguments=new{contractId=c.Id,operation="record",amount=c.Amount,method="现金",receivedDate=BusinessDate.Today},dependsOn=new[]{"undo"}},
   new{key="paid",tool="prepare_receipt",arguments=new{contractId=c.Id,operation="settle"},dependsOn=new[]{"again"}}
  ];
  var fix=await PrepareSequence(f,("get_contract",new{id=c.Id}),("prepare_operations",new{steps=adjust}));
  Assert.True(AgentService.RequiresAdjustmentConfirmation(fix.Proposal));Assert.Empty(fix.Proposal.ConfirmationBlockedReason);
  Assert.Single((await receipts.GetAsync(c.Id))!.Records);
  await fix.Agent.ConfirmAsync(fix.Chat,fix.Proposal.Id,fix.Proposal.Hash);
  var ledger=(await receipts.GetAsync(c.Id))!;Assert.Equal("已结清",ledger.Balance.Status);Assert.Equal(3,ledger.Records.Count);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("select count(*) from audit_log where action='contract.receipt.settle'"));
 });

 [PostgreSqlFact]public Task Contract_receipt_revoked_archive_blocks_batch_without_partial_write()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var user=new FixedUser(f.User);
  var c=(await CorrectionFamily(f)).Contract;
  var p=await PrepareReceiptAndArchive(f,c);
  await RevokeReceiptGrant(f,"contract.archive");
  Assert.NotEmpty(Assert.Single((await p.Agent.GetAsync(p.Chat)).Proposals).ConfirmationBlockedReason);
  await Assert.ThrowsAsync<RuleViolation>(()=>p.Agent.ConfirmAsync(p.Chat,p.Proposal.Id,p.Proposal.Hash));
  Assert.Empty((await new ContractReceiptService(user,f.Db).GetAsync(c.Id))!.Records);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("select count(*) from audit_log where action='contract.receipt.record'"));
 });

 [PostgreSqlFact]public Task Contract_receipt_replaced_opening_invalidates_prior_settlement_card()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var user=new FixedUser(f.User);var (contracts,_,c,_)=await DirectArchivedContract(f);
  var service=new ContractReceiptService(user,f.Db);
  async Task Change(string operation,decimal? amount=null,Guid? original=null){
   await service.SaveAsync(new(){ContractId=c.Id,Version=(await contracts.GetAsync(c.Id)).Version,Amount=amount,Operation=operation,ReversalOf=original,Note=original.HasValue?"误录":""},Guid.NewGuid());
  }
  await Change("opening",100);await Change("reverse",null,Assert.Single((await service.GetAsync(c.Id))!.Records).Id);
  var b=(await service.GetAsync(c.Id))!.Balance;
  Assert.True(b.SettlementReviewRequired);Assert.Null(b.Outstanding);await Assert.ThrowsAsync<RuleViolation>(()=>Change("settle"));
  await Change("opening",100);Assert.True((await service.GetAsync(c.Id))!.Balance.SettlementReviewRequired);
  var p=await PrepareSequence(f,("get_contract",new{id=c.Id}),("prepare_receipt",new{contractId=c.Id,operation="settle"}));
  await Change("reverse",null,(await service.GetAsync(c.Id))!.Records.Single(r=>r.Kind=="opening"&&!r.Reversed).Id);
  await Change("opening",100);
  await Assert.ThrowsAsync<RuleViolation>(()=>p.Agent.ConfirmAsync(p.Chat,p.Proposal.Id,p.Proposal.Hash));
  Assert.True((await service.GetAsync(c.Id))!.Balance.SettlementReviewRequired);
 });

 [PostgreSqlFact]public Task Contract_receipt_correcting_archived_total_requires_fresh_settlement_after_top_up()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var user=new FixedUser(f.User);var contracts=new ContractService(user,f.Db);
  var draft=await FixedPriceReceiptContract(f,user);
  await MarkContractSigned(f,contracts,draft.Id);
  var c=await ArchivedPaidContract(f,await contracts.GetAsync(draft.Id));
  Assert.Equal(339m,c.Amount);
  var correction=new DocumentCorrectionService(user,f.Db);
  var input=new DocumentCorrectionInput{Kind="contract",Id=c.Id,Version=c.Version,Reason="更正原件价格",Lines=[new(){LineId=c.Lines[0].Id,UnitPrice=120}],Payments=[new(){Label="全款",Position=1,Percentage=100}]};
  var preview=await correction.PreviewAsync(input);
  await correction.SaveAsync(input,preview,Guid.NewGuid());c=await contracts.GetAsync(c.Id);
  Assert.Equal(406.80m,c.Amount);
  Assert.Equal("archived",c.Status);
  Assert.True(c.Balance!.SettlementReviewRequired);
  Assert.Equal(67.80m,c.Balance.Outstanding);
  var peer=await GroupUser(f,"receipt-only",[new("contract.view",DataScope.All),new("contract.amount.read",DataScope.All),new("contract.receipt.write",DataScope.All)]);
  var writer=new ContractReceiptService(new FixedUser(peer.Id),f.Db);
  await writer.SaveAsync(new(){ContractId=c.Id,Version=c.Version,Amount=c.Balance.Outstanding,ReceivedDate=BusinessDate.Today,Method="现金"},Guid.NewGuid());
  c=await contracts.GetAsync(c.Id);
  Assert.Equal(0,c.Balance!.Outstanding);
  Assert.Equal("结清待复核",c.Balance.Status);
  Assert.True(await f.Sql.ExecuteScalarAsync<bool>("SELECT settled_by IS NULL AND settled_at IS NULL FROM contracts WHERE id=@Id",new{c.Id}));
  var settle=new ContractReceiptInput{ContractId=c.Id,Version=c.Version,Operation="settle"};
  await Assert.ThrowsAsync<RuleViolation>(()=>writer.SaveAsync(settle,Guid.NewGuid()));
  var receipts=new ContractReceiptService(user,f.Db);
  await receipts.SaveAsync(settle,Guid.NewGuid());
  Assert.Equal("已结清",(await contracts.GetAsync(c.Id)).Balance!.Status);
  Assert.Equal(2,(await receipts.GetAsync(c.Id))!.Records.Count);
  Assert.Equal(f.User,await f.Sql.QuerySingleAsync<Guid>("SELECT settled_by FROM contracts WHERE id=@Id",new{c.Id}));
 });

 [PostgreSqlFact]public Task Contract_receipt_revoking_archive_blocks_xiaoyi_and_weixin_reversal_but_keeps_card_visible()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var c=await ArchivedPaidContract(f,(await CorrectionFamily(f)).Contract);
  var receipts=new ContractReceiptService(new FixedUser(f.User),f.Db);
  var original=Assert.Single((await receipts.GetAsync(c.Id))!.Records);
  var plan=await PrepareSequence(f,("get_contract",new{id=c.Id}),("prepare_receipt",new{contractId=c.Id,operation="reverse",reversalOf=original.Id,note="误录"}));
  using var services=new ServiceCollection().AddLogging().AddSingleton(new UiText(null!,null!,new LanguageNotifications(),null!,NullLogger<UiText>.Instance)).BuildServiceProvider();
  var summaries=new WeixinCardSummary(services,NullLoggerFactory.Instance);
  Assert.True((await summaries.DescribeAsync(plan.Proposal)).CanConfirm);
  await RevokeReceiptGrant(f,"contract.archive");
  var card=Assert.Single((await plan.Agent.GetAsync(plan.Chat)).Proposals);
  Assert.Equal("pending",card.State);Assert.True(card.ApprovalReady);
  Assert.NotEmpty(card.ConfirmationBlockedReason);
  Assert.False((await summaries.DescribeAsync(card)).CanConfirm);
  await Assert.ThrowsAsync<RuleViolation>(()=>plan.Agent.ConfirmAsync(plan.Chat,card.Id,card.Hash));
  Assert.False(Assert.Single((await receipts.GetAsync(c.Id))!.Records).Reversed);
 });
}
