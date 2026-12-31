using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 static async Task<Contract> FixedPriceReceiptContract(Fixture f,FixedUser user)
 {
  var sales=new SalesService(user,f.Db);var draft=new OrderDraft{CustomerId=f.Customer,DiscountReason="原件约定价",Lines=[new(){ProductId=f.Product,Quantity=3,UnitPrice=100,TaxRate=13}]};await sales.SaveDirectOrderAsync(draft,Guid.NewGuid());var order=await sales.OrderAsync(draft.Id);if(order.NeedsReview){await sales.ReviewOrderAsync(new(order.Id,order.Version,Guid.NewGuid(),"核对价格"));order=await sales.OrderAsync(order.Id);}await sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));order=await sales.OrderAsync(order.Id);
  var contracts=new ContractService(user,f.Db);var cd=new ContractDraft{OrderId=order.Id,Title="原件合同",Payments=[new(){Label="全款",Amount=339}]};await contracts.SaveAsync(cd,Guid.NewGuid());return await contracts.GetAsync(cd.Id);
 }
 [PostgreSqlFact]public Task Document_correction_contract_fixed_payments_require_explicit_reviewed_amounts()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var user=new FixedUser(f.User);var sales=new SalesService(user,f.Db);var contracts=new ContractService(user,f.Db);
  var contract=await FixedPriceReceiptContract(f,user);var service=new DocumentCorrectionService(user,f.Db);
  var input=new DocumentCorrectionInput{Kind="contract",Id=contract.Id,Version=contract.Version,Reason="原件单价录错",Lines=[new(){LineId=contract.Lines[0].Id,UnitPrice=120}]};Assert.Contains("固定付款计划",(await Assert.ThrowsAsync<RuleViolation>(()=>service.PreviewAsync(input))).Message);
  input.Payments=[new(){Position=1,Label="全款",Amount=406.80m}];var preview=await service.PreviewAsync(input);Assert.Equal(406.80m,Assert.Single(preview.Documents,d=>d.Kind=="contract").Amount);await service.SaveAsync(input,preview,Guid.NewGuid());contract=await contracts.GetAsync(contract.Id);var order=await sales.OrderAsync(contract.OrderId!.Value);Assert.Equal(406.80m,contract.Amount);Assert.Equal(contract.Amount,Assert.Single(contract.Payments).Amount);Assert.Equal(contract.Amount,order.Gross);Assert.Equal("manual",order.Lines[0].PriceSource);
 });
 [PostgreSqlFact]public Task Document_correction_independent_rental_quantity_preserves_rent_and_payments()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var user=new FixedUser(f.User);var sku=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));var contracts=new ContractService(user,f.Db);
  var draft=new ContractDraft{IndependentRental=true,CustomerId=f.Customer,Title="设备租赁",Amount=1000,Lines=[new(){ProductId=f.Product,SpecificationId=sku.Id,SpecificationVersion=sku.Version,Quantity=2}],Payments=[new(){Label="租金",Amount=1000}]};await contracts.SaveAsync(draft,Guid.NewGuid());var contract=await contracts.GetAsync(draft.Id);var service=new DocumentCorrectionService(user,f.Db);
  var input=new DocumentCorrectionInput{Kind="contract",Id=contract.Id,Version=contract.Version,Reason="设备数量录错，租金未变",Lines=[new(){LineId=contract.Lines[0].Id,Quantity=3}]};var preview=await service.PreviewAsync(input);await service.SaveAsync(input,preview,Guid.NewGuid());contract=await contracts.GetAsync(contract.Id);Assert.Equal(3,contract.Lines[0].Quantity);Assert.Equal(1000,contract.Amount);Assert.Equal(0,contract.Lines[0].UnitPrice);Assert.Equal(1000,Assert.Single(contract.Payments).Amount);
  input.Version=contract.Version;input.Lines=[new(){Add=true,LineId=Guid.NewGuid(),ProductId=f.Product,SpecificationId=sku.Id,SpecificationVersion=sku.Version,Quantity=1}];preview=await service.PreviewAsync(input);await service.SaveAsync(input,preview,Guid.NewGuid());contract=await contracts.GetAsync(contract.Id);Assert.Equal(2,contract.Lines.Count);Assert.All(contract.Lines,l=>Assert.Equal(0,l.Gross));
 });
}
public sealed class DocumentCorrectionRulesTests
{
 [Theory][InlineData("order","confirmed","order.recording.correct")][InlineData("contract","signed","contract.recording.correct")][InlineData("shipment","received","shipment.recording.correct")][InlineData("loan","returned","loan.recording.correct")]
 public void Document_correction_uses_independent_scoped_permissions_and_supported_final_states(string kind,string state,string permission){Assert.True(DocumentCorrectionService.Supports(kind,state));Assert.Equal(permission,DocumentCorrectionService.Permission(kind));Assert.Contains(PermissionCatalog.All,p=>p.Code==permission&&p.Label.StartsWith("纠正")&&p.Scoped);Assert.False(DocumentCorrectionService.Supports(kind,"cancelled"));}
 [Fact]public void Document_correction_is_separate_from_maintenance_and_shipment_reversal(){Assert.Equal(4,PermissionCatalog.All.Count(p=>p.Code.EndsWith(".recording.correct")));Assert.All(new[]{"order","contract","shipment","loan"},kind=>{Assert.DoesNotContain("纠正",PermissionCatalog.All.Single(p=>p.Code==kind+".write").Label);Assert.Equal(PermissionCatalog.AllowedScopes(kind+".write"),PermissionCatalog.AllowedScopes(DocumentCorrectionService.Permission(kind)));});Assert.Equal("批准发货冲正",PermissionCatalog.All.Single(p=>p.Code=="shipment.correct").Label);}
}
