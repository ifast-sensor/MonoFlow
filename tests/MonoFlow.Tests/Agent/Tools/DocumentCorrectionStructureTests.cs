using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Document_correction_adds_missing_order_line_and_current_contract_line_atomically()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var family=await CorrectionFamily(f);var target=await CorrectionTarget(f);var service=new DocumentCorrectionService(new FixedUser(f.User),f.Db);var lineId=Guid.NewGuid();
  var input=new DocumentCorrectionInput{Kind="order",Id=family.Order.Id,Version=family.Order.Version,Reason="原件第三行漏录",Lines=[new(){LineId=lineId,Add=true,ProductId=target.Product.Id,SpecificationId=target.Sku.Id,SpecificationVersion=target.Sku.Version,Quantity=1,UnitPrice=50,TaxRate=13,DiscountPercent=0}]};
  var preview=await service.PreviewAsync(input);Assert.Equal(2,preview.Documents.Count(d=>d.Lines.Any(l=>l.Added)));await service.SaveAsync(input,preview,Guid.NewGuid());
  var order=await new SalesService(new FixedUser(f.User),f.Db).OrderAsync(family.Order.Id);var contract=await new ContractService(new FixedUser(f.User),f.Db).GetAsync(family.Contract.Id);Assert.Equal(3,order.Lines.Count);Assert.Equal(3,contract.Lines.Count);Assert.Equal(lineId,contract.Lines.Single(l=>l.Id==lineId).SourceLineId);Assert.Equal(order.Gross,contract.Lines.Sum(l=>l.Gross));
  input.Version=order.Version;input.Lines=[new(){LineId=lineId,Remove=true}];preview=await service.PreviewAsync(input);await service.SaveAsync(input,preview,Guid.NewGuid());Assert.Equal(2,(await new SalesService(new FixedUser(f.User),f.Db).OrderAsync(order.Id)).Lines.Count);
 });
 [PostgreSqlFact]public Task Document_correction_cannot_remove_the_last_confirmed_order_line()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var user=new FixedUser(f.User);var order=(await ContractSetup(f)).Order;
  var corrections=new DocumentCorrectionService(user,f.Db);var input=new DocumentCorrectionInput{Kind="order",Id=order.Id,Version=order.Version,Reason="核对重复行",Lines=[new(){LineId=Assert.Single(order.Lines).Id,Remove=true}]};
  await Assert.ThrowsAsync<RuleViolation>(()=>corrections.PreviewAsync(input));
  var saved=await new SalesService(user,f.Db).OrderAsync(order.Id);Assert.Single(saved.Lines);Assert.Equal(order.Gross,saved.Gross);Assert.Equal(order.Version,saved.Version);
 });
 [PostgreSqlFact]public Task Document_correction_cannot_delete_fulfilled_or_historically_referenced_lines()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var family=await CorrectionFamily(f);var service=new DocumentCorrectionService(new FixedUser(f.User),f.Db);var input=new DocumentCorrectionInput{Kind="order",Id=family.Order.Id,Version=family.Order.Version,Reason="核对多录行",Lines=[new(){LineId=family.Order.Lines[0].Id,Remove=true}]};
  Assert.Contains("不能删除",(await Assert.ThrowsAsync<RuleViolation>(()=>service.PreviewAsync(input))).Message);Assert.Equal(2,(await service.GetAsync("order",family.Order.Id)).Lines.Count);
 });
 [PostgreSqlFact]public Task Document_correction_loan_dates_quantities_and_related_shipments_use_same_service()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var user=new FixedUser(f.User);var loans=new LoanService(user,f.Db);var id=await loans.CreateAsync(new(){CustomerId=f.Customer,LoanDate=BusinessDate.Today.AddDays(-3),DueDate=BusinessDate.Today.AddDays(10),Reason="借出设备",Lines=[new(){ProductId=f.Product,Quantity=3,Serials=["LOAN-ONE"]}]},Guid.NewGuid());
  var loan=await loans.GetAsync(id);var service=new DocumentCorrectionService(user,f.Db);var input=new DocumentCorrectionInput{Kind="loan",Id=id,Version=loan.Version,Date=loan.LoanDate.AddDays(-1),Reason="按交接单纠正",Lines=[new(){LineId=loan.Lines[0].Id,Quantity=4}]};
  var preview=await service.PreviewAsync(input);await service.SaveAsync(input,preview,Guid.NewGuid());loan=await loans.GetAsync(id);Assert.Equal(4,loan.Lines[0].Quantity);Assert.Equal(input.Date,loan.LoanDate);Assert.Equal("LOAN-ONE",Assert.Single(loan.Lines[0].Serials).Serial);
  await loans.ReturnAsync(new(id,loan.Version,Guid.NewGuid(),BusinessDate.Today,"实际归还",new(){[loan.Lines[0].Id]=2}));loan=await loans.GetAsync(id);input.Version=loan.Version;input.Date=null;input.Lines[0].Quantity=1;Assert.Contains("已归还",(await Assert.ThrowsAsync<RuleViolation>(()=>service.PreviewAsync(input))).Message);
  input.Lines[0].Quantity=2;preview=await service.PreviewAsync(input);Assert.Equal("returned",Assert.Single(preview.Documents,d=>d.Kind=="loan").CorrectedStatus);await service.SaveAsync(input,preview,Guid.NewGuid());loan=await loans.GetAsync(id);Assert.Equal("returned",loan.Status);input.Version=loan.Version;
  input.Lines.Clear();input.Date=loan.DueDate.AddDays(1);await Assert.ThrowsAsync<RuleViolation>(()=>service.PreviewAsync(input));
  var target=await CorrectionTarget(f);input=Correction("loan",id,loan.Version,loan.Lines[0].Id,target);preview=await service.PreviewAsync(input);await service.SaveAsync(input,preview,Guid.NewGuid());loan=await loans.GetAsync(id);Assert.Equal(target.Product.Id,loan.Lines[0].ProductId);Assert.Equal(2,Assert.Single(loan.Returns).Quantity);
 });
 [PostgreSqlFact]public Task Document_correction_loan_tool_has_manual_confirmation_and_existing_permission()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var user=new FixedUser(f.User);var loans=new LoanService(user,f.Db);var id=await loans.CreateAsync(new(){CustomerId=f.Customer,LoanDate=BusinessDate.Today,DueDate=BusinessDate.Today.AddDays(10),Reason="借用",Lines=[new(){ProductId=f.Product,Quantity=3}]},Guid.NewGuid());
  var brain=new OperationSequenceBrain(("get_loan",new{id}),("prepare_loan_update",new{loanId=id,correction=true,reason="登记日期录错",changes=new{date=BusinessDate.Today.AddDays(-1).ToString("yyyy-MM-dd")}}));
  var agent=new AgentService(user,f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"按原件纠正借出日期");var detail=await agent.GetAsync(chat);var proposal=Assert.Single(detail.Proposals);Assert.True(AgentService.RequiresAdjustmentConfirmation(proposal));await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);Assert.Equal(BusinessDate.Today.AddDays(-1),(await loans.GetAsync(id)).LoanDate);
 });
}
