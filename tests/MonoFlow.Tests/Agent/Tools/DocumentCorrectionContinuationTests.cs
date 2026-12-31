using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Document_correction_two_steps_reuse_saved_versions_for_all_four_kinds()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var family=await CorrectionFamily(f);var service=new DocumentCorrectionService(new FixedUser(f.User),f.Db);
  var loan=await new LoanService(new FixedUser(f.User),f.Db).CreateAsync(new(){CustomerId=f.Customer,LoanDate=BusinessDate.Today,DueDate=BusinessDate.Today.AddDays(10),Reason="借用",Lines=[new(){ProductId=f.Product,Quantity=1}]},Guid.NewGuid());
  foreach(var (kind,id,field) in new[]{("order",family.Order.Id,"documentId"),("contract",family.Contract.Id,"contractId"),("shipment",family.Shipment.Id,"shipmentId"),("loan",loan,"loanId")}){
   var original=await service.GetAsync(kind,id);
   object Args(int days)=>new Dictionary<string,object>{{field,id},{"correction",true},{"reason","核对原件"},{"changes",new{date=original.Date.AddDays(-days).ToString("yyyy-MM-dd")}}};
   var s=await PrepareSequence(f,("get_"+kind,new{id}),("prepare_operations",new{tool="prepare_"+kind+"_update",steps=new[]{new{key="first",arguments=Args(1)},new{key="second",arguments=Args(2)}}}));
   Assert.Equal(original.Date,(await service.GetAsync(kind,id)).Date);await s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash);
   var saved=await service.GetAsync(kind,id);Assert.Equal(original.Date.AddDays(-2),saved.Date);Assert.Equal(original.Version+2,saved.Version);
  }
 });
 [PostgreSqlFact]public Task Document_correction_linked_versions_refresh_without_rereading_and_external_changes_still_conflict()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var family=await CorrectionFamily(f);var target=await CorrectionTarget(f);var service=new DocumentCorrectionService(new FixedUser(f.User),f.Db);var original=await service.GetAsync("contract",family.Contract.Id);
  async Task<(AgentService Agent,Guid Chat,AgentProposal Proposal)> Prepare()=>await PrepareSequence(f,
   ("get_shipment",new{id=family.Shipment.Id}),("get_contract",new{id=family.Contract.Id}),("search_sales_skus",new{search=target.Sku.Code,page=1,includePrices=false}),
   ("prepare_operations",new{steps=new object[]{
    new{key="identity",tool="prepare_shipment_update",arguments=new{shipmentId=family.Shipment.Id,correction=true,reason="产品录错",changes=new{lineChanges=new[]{new{lineId=family.Shipment.Lines[0].Id,productId=target.Product.Id,specificationId=target.Sku.Id}}}}},
    new{key="date",tool="prepare_contract_update",arguments=new{contractId=family.Contract.Id,correction=true,reason="日期录错",changes=new{date=original.Date.AddDays(-1).ToString("yyyy-MM-dd")}}}
   }}));
  var prepared=await Prepare();await prepared.Agent.ConfirmAsync(prepared.Chat,prepared.Proposal.Id,prepared.Proposal.Hash);Assert.Equal(original.Date.AddDays(-1),(await service.GetAsync("contract",original.Id)).Date);
  Assert.Equal(target.Product.Id,(await new ShipmentService(new FixedUser(f.User),f.Db).GetAsync(family.Shipment.Id)).Lines[0].ProductId);
  var next=await PrepareSequence(f,("get_contract",new{id=original.Id}),("prepare_contract_update",new{contractId=original.Id,correction=true,reason="再核对日期",changes=new{date=original.Date.AddDays(-3).ToString("yyyy-MM-dd")}}));var current=await service.GetAsync("contract",original.Id);var change=new DocumentCorrectionInput{Kind="contract",Id=current.Id,Version=current.Version,Date=current.Date.AddDays(-2),Reason="其他人核对"};await service.SaveAsync(change,await service.PreviewAsync(change),Guid.NewGuid());
  await Assert.ThrowsAsync<RuleViolation>(()=>next.Agent.ConfirmAsync(next.Chat,next.Proposal.Id,next.Proposal.Hash));Assert.Equal(change.Date,(await service.GetAsync("contract",original.Id)).Date);
 });
}
