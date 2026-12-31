using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Document_correction_history_blocks_order_line_deletion_when_snapshot_source_order_is_null()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var user=new FixedUser(f.User);var sales=new SalesService(user,f.Db);var orderDraft=new OrderDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100,TaxRate=13},new(){ProductId=f.Product,Quantity=1,UnitPrice=100,TaxRate=13}]};await sales.SaveDirectOrderAsync(orderDraft,Guid.NewGuid());var order=await sales.OrderAsync(orderDraft.Id);var contracts=new ContractService(user,f.Db);var draft=new ContractDraft{OrderId=order.Id,Title="草稿来源合同",Payments=[new(){Label="全款",Percentage=100,Amount=order.Gross!.Value}]};await contracts.SaveAsync(draft,Guid.NewGuid());var contract=await contracts.GetAsync(draft.Id);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contract_version_items WHERE version_id=@id AND source_order_id IS NOT NULL",new{id=contract.VersionId}));
  // Preserve a signed historical snapshot and create a current revision, without involving signature-file workflow.
  var next=Guid.NewGuid();await f.Sql.ExecuteAsync("""
   UPDATE contract_versions SET status='signed',signed_date=current_date WHERE id=@old;
   INSERT INTO contract_versions SELECT (jsonb_populate_record(NULL::contract_versions,to_jsonb(v)||jsonb_build_object('id',@next::uuid,'revision',2,'status','draft','signed_date',NULL,'signed_file_id',NULL))).* FROM contract_versions v WHERE id=@old;
   INSERT INTO contract_version_items SELECT (jsonb_populate_record(NULL::contract_version_items,to_jsonb(i)||jsonb_build_object('id',gen_random_uuid(),'version_id',@next::uuid))).* FROM contract_version_items i WHERE version_id=@old;
   UPDATE contracts SET current_revision=2,version=version+1 WHERE id=@id;
   """,new{old=contract.VersionId,next,id=contract.Id});
  var snapshot=await CorrectionRows(f,"contract_version_items","version_id",contract.VersionId);var service=new DocumentCorrectionService(user,f.Db);var input=new DocumentCorrectionInput{Kind="order",Id=order.Id,Version=order.Version,Reason="核对多录行",Lines=[new(){LineId=order.Lines[0].Id,Remove=true}]};
  Assert.Contains("历史合同引用",(await Assert.ThrowsAsync<RuleViolation>(()=>service.PreviewAsync(input))).Message);
  Assert.Equal(snapshot,await CorrectionRows(f,"contract_version_items","version_id",contract.VersionId));Assert.Equal(2,(await service.GetAsync("order",input.Id)).Lines.Count);
 });
 [PostgreSqlFact]public Task Document_correction_inventory_additions_reject_zero_negative_and_invalid_precision_before_save()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var user=new FixedUser(f.User);var sku=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));var service=new DocumentCorrectionService(user,f.Db);
  var loan=await new LoanService(user,f.Db).CreateAsync(new(){CustomerId=f.Customer,LoanDate=BusinessDate.Today,DueDate=BusinessDate.Today.AddDays(7),Reason="借用",Lines=[new(){ProductId=f.Product,Quantity=1}]},Guid.NewGuid());
  var rental=new ContractDraft{IndependentRental=true,CustomerId=f.Customer,Title="租赁",Amount=100,Payments=[new(){Label="租金",Amount=100}],Lines=[new(){ProductId=f.Product,SpecificationId=sku.Id,SpecificationVersion=sku.Version,Quantity=1}]};await new ContractService(user,f.Db).SaveAsync(rental,Guid.NewGuid());
  foreach(var (kind,id) in new[]{("loan",loan),("contract",rental.Id)}){
   var original=await service.GetAsync(kind,id);var input=new DocumentCorrectionInput{Kind=kind,Id=id,Version=original.Version,Reason="补漏行",Lines=[new(){Add=true,LineId=Guid.NewGuid(),ProductId=f.Product,SpecificationId=sku.Id,SpecificationVersion=sku.Version}]};
   foreach(var quantity in new[]{0m,-1m,.001m}){input.Lines[0].Quantity=quantity;await Assert.ThrowsAsync<RuleViolation>(()=>service.PreviewAsync(input));Assert.Equal(original.Version,(await service.GetAsync(kind,id)).Version);}
   input.Lines[0].Quantity=1;var preview=await service.PreviewAsync(input);Assert.Equal(1,Assert.Single(Assert.Single(preview.Documents).Lines,l=>l.Added).CorrectedQuantity);await service.SaveAsync(input,preview,Guid.NewGuid());Assert.Equal(2,(await service.GetAsync(kind,id)).Lines.Count);
  }
 });
 [PostgreSqlFact]public Task Document_correction_date_range_is_shared_by_all_four_documents_without_renumbering()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var family=await CorrectionFamily(f);var user=new FixedUser(f.User);var service=new DocumentCorrectionService(user,f.Db);var loan=await new LoanService(user,f.Db).CreateAsync(new(){CustomerId=f.Customer,LoanDate=BusinessDate.Today,DueDate=BusinessDate.Today.AddDays(7),Reason="借用",Lines=[new(){ProductId=f.Product,Quantity=1}]},Guid.NewGuid());
  foreach(var (kind,id) in new[]{("order",family.Order.Id),("contract",family.Contract.Id),("shipment",family.Shipment.Id),("loan",loan)}){
   var original=await service.GetAsync(kind,id);var input=new DocumentCorrectionInput{Kind=kind,Id=id,Version=original.Version,Reason="纠正日期"};
   foreach(var date in new[]{DateOnly.MinValue,new DateOnly(1999,12,31),BusinessDate.Today.AddDays(1)}){input.Date=date;await Assert.ThrowsAsync<RuleViolation>(()=>service.PreviewAsync(input));}
   input.Date=new(2000,1,1);var preview=await service.PreviewAsync(input);Assert.Equal(input.Date,Assert.Single(preview.Documents).CorrectedDate);
   input.Date=original.Date.AddDays(-1);await service.SaveAsync(input,await service.PreviewAsync(input),Guid.NewGuid());Assert.Equal(original.Number,(await service.GetAsync(kind,id)).Number);
  }
 });
 [PostgreSqlFact]public Task Document_correction_dates_preserve_delivery_and_recorded_event_order()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var family=await CorrectionFamily(f);var service=new DocumentCorrectionService(new FixedUser(f.User),f.Db);var today=BusinessDate.Today;
  await f.Sql.ExecuteAsync("""
   UPDATE orders SET order_date=@start WHERE id=@order;
   UPDATE order_items SET delivery_date=@delivery WHERE order_id=@order;
   UPDATE contract_versions SET document_date=@start,signed_date=@event WHERE contract_id=@contract;
   UPDATE shipments SET document_date=@start,shipped_date=@event,received_date=@received WHERE id=@shipment;
   """,new{start=today.AddDays(-10),delivery=today.AddDays(-5),@event=today.AddDays(-3),received=today.AddDays(-2),order=family.Order.Id,contract=family.Contract.Id,shipment=family.Shipment.Id});
  foreach(var (kind,id) in new[]{("order",family.Order.Id),("contract",family.Contract.Id),("shipment",family.Shipment.Id)}){
   var original=await service.GetAsync(kind,id);var input=new DocumentCorrectionInput{Kind=kind,Id=id,Version=original.Version,Date=today.AddDays(-1),Reason="日期核对"};await Assert.ThrowsAsync<RuleViolation>(()=>service.PreviewAsync(input));
   input.Date=today.AddDays(-6);await service.SaveAsync(input,await service.PreviewAsync(input),Guid.NewGuid());Assert.Equal(input.Date,(await service.GetAsync(kind,id)).Date);
  }
  // Even with no promised delivery date, the recorded shipment remains a boundary.
  await f.Sql.ExecuteAsync("UPDATE order_items SET delivery_date=NULL WHERE order_id=@id",new{id=family.Order.Id});var orderNow=await service.GetAsync("order",family.Order.Id);
  await Assert.ThrowsAsync<RuleViolation>(()=>service.PreviewAsync(new(){Kind="order",Id=orderNow.Id,Version=orderNow.Version,Date=today,Reason="再次核对"}));
 });
 [PostgreSqlFact]public Task Document_correction_new_virtual_documents_remain_readable_until_confirmation()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var sku=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));var family=await CorrectionFamily(f);object Ref(string path)=>new Dictionary<string,string>{{"$ref",path}};
  foreach(var kind in new[]{"order","contract","shipment","loan"}){
   var sourceOrder=family.Order;object create=kind switch{
    "order"=>new{customerCode="AGENT-C",date=BusinessDate.Today,terms="",discountReason="",negotiatedGross=(decimal?)null,lines=new[]{new{productCode="AGENT-P",quantity=1,unitPrice=(decimal?)null,discountPercent=0,taxRate=0}}},
    "contract"=>new{},
    "shipment"=>new{sourceKind="direct",customerId=f.Customer,purpose="sample",date=BusinessDate.Today,recipient="张",phone="123",address="现场",lines=new[]{new{productId=f.Product,specificationId=sku.Id,quantity=1}}},
    _=>new{customerId=f.Customer,loanDate=BusinessDate.Today,dueDate=BusinessDate.Today.AddDays(7),reason="借用",lines=new[]{new{productId=f.Product,quantity=1}}}
   };
   // Use a fresh source draft for the contract; normal order creation is independently covered above.
   if(kind=="contract"){var sales=new SalesService(new FixedUser(f.User),f.Db);var draft=new OrderDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100,TaxRate=13}]};await sales.SaveDirectOrderAsync(draft,Guid.NewGuid());sourceOrder=await sales.OrderAsync(draft.Id);create=new{orderId=sourceOrder.Id,date=BusinessDate.Today,title="组合合同",externalNumber="",effectiveFrom=(DateOnly?)null,effectiveTo=(DateOnly?)null,terms="",payments=new[]{new{label="全款",trigger="签署后",dueDate=(DateOnly?)null,amount=sourceOrder.Gross!.Value}}};}
   var idField=kind switch{"order"=>"documentId","contract"=>"contractId","shipment"=>"shipmentId",_=>"loanId"};var correction=new Dictionary<string,object>{{idField,Ref("created.id")},{"correction",true},{"reason","核对原件日期"},{"changes",new{date=BusinessDate.Today.AddDays(-1).ToString("yyyy-MM-dd")}}};
   var brain=new OperationSequenceBrain(("search_customers",new{search="AGENT-C"}),("search_sales_skus",new{search=sku.Code,page=1}),("get_order",new{id=sourceOrder.Id}),("prepare_operations",new{steps=new object[]{new{key="created",tool="prepare_"+kind,arguments=create},new{key="corrected",tool="prepare_"+kind+"_update",arguments=correction}}}));
   var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"按原件建单并核对日期");var detail=await agent.GetAsync(chat);Assert.True(detail.Proposals.Count==1,brain.Feedback+JsonSerializer.Serialize(detail.Turns));var p=Assert.Single(detail.Proposals);Assert.True(p.ApprovalReady);Assert.False(detail.Turns.Last().ContentRestricted);
   var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(p.PayloadJson)!;var id=plan.Steps[0].ResultId;await agent.ConfirmAsync(chat,p.Id,p.Hash);Assert.Equal(BusinessDate.Today.AddDays(-1),(await new DocumentCorrectionService(new FixedUser(f.User),f.Db).GetAsync(kind,id)).Date);
  }
 });
}
