using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 static DocumentCorrectionInput Correction(string kind,Guid id,long version,Guid line,(Product Product,ProductSpecification Sku) target)=>new(){Kind=kind,Id=id,Version=version,Reason="录入时选错型号",Basis="核对签署原件第 2 页与客户回单，实际交付未变",Lines=[new(){LineId=line,ProductId=target.Product.Id,SpecificationId=target.Sku.Id,SpecificationVersion=target.Sku.Version}]};
 static async Task MarkContractSigned(Fixture f,ContractService contracts,Guid contractId)
 {
  var signingFile=await contracts.UploadAsync(contractId,(await contracts.GetAsync(contractId)).Version,Guid.NewGuid(),"signed.pdf",new MemoryStream(System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 original signed document")));
  // State fixtures isolate correction persistence from signature workflow coverage.
  await f.Sql.ExecuteAsync("""
   UPDATE contract_versions SET status='signed',signed_date=current_date,signed_by=@User,signed_file_id=@signingFile WHERE contract_id=@contractId;
   UPDATE document_flow_instances SET stage='signed' WHERE kind='contract' AND document_id=@contractId;
   """,new{f.User,contractId,signingFile});
 }
 static async Task<(SalesDocument Order,Contract Contract,Shipment Shipment)> CorrectionFamily(Fixture f)
 {
  var setup=await CommercialUpdateSetup(f,"order");var user=new FixedUser(f.User);var sales=new SalesService(user,f.Db);await sales.ConfirmAsync(new(setup.Document.Id,setup.Document.Version,Guid.NewGuid()));var order=await sales.OrderAsync(setup.Document.Id);
  var contracts=new ContractService(user,f.Db);var draft=new ContractDraft{OrderId=order.Id,Title="已签原件",Terms="原约定",Payments=[new(){Label="全款",Amount=order.Gross!.Value}]};await contracts.SaveAsync(draft,Guid.NewGuid());
  await MarkContractSigned(f,contracts,draft.Id);
  var ships=new ShipmentService(user,f.Db);var ship=new ShipmentDraft{OrderId=order.Id,Recipient="张工",Phone="123",Address="现场",AddressReason="客户确认",Lines=[new(){OrderItemId=order.Lines[0].Id,Quantity=1,Serials=["KEEP-SERIAL"]}]};await ships.SaveAsync(ship,Guid.NewGuid());var shipment=await ships.GetAsync(ship.Id);
  await ships.ActAsync(new(shipment.Id,shipment.Version,Guid.NewGuid(),BusinessDate.Today),"post");shipment=await ships.GetAsync(ship.Id);
  await ships.ActAsync(new(shipment.Id,shipment.Version,Guid.NewGuid(),BusinessDate.Today,"原签收人"),"receive");
  return(await sales.OrderAsync(order.Id),await contracts.GetAsync(draft.Id),await ships.GetAsync(ship.Id));
 }
 static Task<string?> CorrectionRows(Fixture f,string table,string where,Guid id)=>f.Sql.ExecuteScalarAsync<string>($"SELECT coalesce(jsonb_agg(to_jsonb(i) ORDER BY i.id),'[]'::jsonb)::text FROM {table} i WHERE {where}=@id",new{id});
 [PostgreSqlFact]public Task Recording_correction_updates_received_order_family_preserves_originals_and_rolls_back_atomically()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var family=await CorrectionFamily(f);var target=await CorrectionTarget(f);var service=new DocumentCorrectionService(new FixedUser(f.User),f.Db);
  var input=Correction("shipment",family.Shipment.Id,family.Shipment.Version,family.Shipment.Lines[0].Id,target);var preview=await service.PreviewAsync(input);Assert.Equal(3,preview.Documents.Count);
  var signedBytes=await StoredFileTest.Read(f.Db,f.Sql,"document_attachments",family.Contract.SignedFileId!.Value);var contractOriginal=await CorrectionRows(f,"contract_versions","contract_id",family.Contract.Id);var ledger=await CorrectionRows(f,"fulfillment_records","order_id",family.Order.Id);var snapshot=(await new SalesService(new FixedUser(f.User),f.Db).SnapshotAsync(family.Order.Id))!.SnapshotJson;
  await f.Sql.ExecuteAsync("CREATE FUNCTION reject_record_correction() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'test rollback'; END $$; CREATE TRIGGER reject_record_correction BEFORE UPDATE ON shipment_items FOR EACH ROW EXECUTE FUNCTION reject_record_correction()");
  await Assert.ThrowsAnyAsync<Exception>(()=>service.SaveAsync(input,preview,Guid.NewGuid()));Assert.Equal(family.Order.Version,(await new SalesService(new FixedUser(f.User),f.Db).OrderAsync(family.Order.Id)).Version);
  Assert.Equal(family.Contract.Lines[0].ProductId,(await new ContractService(new FixedUser(f.User),f.Db).GetAsync(family.Contract.Id)).Lines[0].ProductId);
  await f.Sql.ExecuteAsync("DROP TRIGGER reject_record_correction ON shipment_items; DROP FUNCTION reject_record_correction()");
  var key=Guid.NewGuid();await service.SaveAsync(input,preview,key);await service.SaveAsync(input,preview,key);
  var order=await new SalesService(new FixedUser(f.User),f.Db).OrderAsync(family.Order.Id);var contract=await new ContractService(new FixedUser(f.User),f.Db).GetAsync(family.Contract.Id);var shipment=await new ShipmentService(new FixedUser(f.User),f.Db).GetAsync(family.Shipment.Id);
  Assert.Equal(target.Product.Id,order.Lines[0].ProductId);Assert.Equal(target.Product.Id,contract.Lines[0].ProductId);Assert.Equal(target.Product.Id,shipment.Lines[0].ProductId);Assert.Equal(target.Sku.Id,shipment.Lines[0].SpecificationId);
  Assert.Equal(family.Order.Lines.Select(l=>new{l.Id,l.Quantity,l.Gross,l.UnitPrice,l.TaxRate,l.FulfilledQuantity}),order.Lines.Select(l=>new{l.Id,l.Quantity,l.Gross,l.UnitPrice,l.TaxRate,l.FulfilledQuantity}));
  Assert.Equal(family.Contract.Lines.Select(l=>new{l.Id,l.Quantity,l.Gross}),contract.Lines.Select(l=>new{l.Id,l.Quantity,l.Gross}));Assert.Equal(family.Contract.VersionId,contract.VersionId);
  Assert.Equal("received",shipment.Status);Assert.Equal("原签收人",shipment.ReceivedBy);Assert.Equal(family.Shipment.Lines[0].Id,shipment.Lines[0].Id);Assert.Equal("KEEP-SERIAL",shipment.Lines[0].Serials[0].Serial);
  Assert.Equal(signedBytes,await StoredFileTest.Read(f.Db,f.Sql,"document_attachments",family.Contract.SignedFileId!.Value));Assert.Equal(contractOriginal,await CorrectionRows(f,"contract_versions","contract_id",family.Contract.Id));Assert.Equal(ledger,await CorrectionRows(f,"fulfillment_records","order_id",family.Order.Id));Assert.Equal(snapshot,(await new SalesService(new FixedUser(f.User),f.Db).SnapshotAsync(order.Id))!.SnapshotJson);
  Assert.Equal(3,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action LIKE '%.correction'"));var audit=await f.Sql.ExecuteScalarAsync<string>("SELECT details FROM audit_log WHERE action='contract.correction'");Assert.Contains(family.Contract.Lines[0].ProductId.ToString(),audit);Assert.Contains(target.Product.Id.ToString(),audit);Assert.Contains("unit_price",audit);
 });
 [PostgreSqlFact]public Task Recording_correction_rechecks_related_permissions_versions_new_links_and_catalog()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var family=await CorrectionFamily(f);var target=await CorrectionTarget(f);var user=new FixedUser(f.User);var service=new DocumentCorrectionService(user,f.Db);
  var input=Correction("contract",family.Contract.Id,family.Contract.Version,family.Contract.Lines[0].Id,target);var preview=await service.PreviewAsync(input);
  var denied=await GroupUser(f,"correction-observer",[new("contract.view",DataScope.All),new("contract.recording.correct",DataScope.All),new("order.view",DataScope.All),new("shipment.view",DataScope.All),new("product.view",DataScope.All)]);
  await Assert.ThrowsAsync<RuleViolation>(()=>new DocumentCorrectionService(new FixedUser(denied.Id),f.Db).SaveAsync(input,preview,Guid.NewGuid()));
  var ships=new ShipmentService(user,f.Db);await ships.SaveAsync(new(){OrderId=family.Order.Id,Recipient="张工",Address="现场",AddressReason="追加草稿",Lines=[new(){OrderItemId=family.Order.Lines[0].Id,Quantity=1}]},Guid.NewGuid());
  Assert.Equal("version_conflict",(await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(input,preview,Guid.NewGuid()))).Code);
  preview=await service.PreviewAsync(input);await f.Sql.ExecuteAsync("UPDATE shipments SET version=version+1 WHERE id=@Id",family.Shipment);await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(input,preview,Guid.NewGuid()));
  input.Basis="";await service.PreviewAsync(input);input.Reason="";await Assert.ThrowsAsync<RuleViolation>(()=>service.PreviewAsync(input));input.Reason="原件核对";
  input.Lines[0].SpecificationVersion++;await Assert.ThrowsAsync<RuleViolation>(()=>service.PreviewAsync(input));input.Lines[0].SpecificationVersion--;
  var differentUnit=await CorrectionTarget(f,"BAD-UNIT","台");if(differentUnit.Product.Unit==family.Order.Lines[0].Unit)differentUnit=await CorrectionTarget(f,"BAD-UNIT-2","件");input.Lines[0].ProductId=differentUnit.Product.Id;input.Lines[0].SpecificationId=differentUnit.Sku.Id;input.Lines[0].SpecificationVersion=differentUnit.Sku.Version;
  await Assert.ThrowsAsync<RuleViolation>(()=>service.PreviewAsync(input));Assert.Equal(family.Order.Version,(await new SalesService(user,f.Db).OrderAsync(family.Order.Id)).Version);
 });
 [PostgreSqlFact]public Task Recording_correction_existing_tools_keep_confirmation_and_batch_source_versions()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var family=await CorrectionFamily(f);var target=await CorrectionTarget(f);
  var brain=new OperationSequenceBrain(("search_shipments",new{search=family.Shipment.Number,page=1}),("get_shipment",new{id=family.Shipment.Id}),("search_sales_skus",new{search=target.Sku.Code,page=1,includePrices=false}),
   ("prepare_operations",new{tool="prepare_shipment_update",steps=new object[]{new{key="correct",arguments=new{shipmentId=family.Shipment.Id,correction=true,reason="录入选错SKU",basis="原件与实际交付一致",changes=new{lineChanges=new[]{new{lineId=family.Shipment.Lines[0].Id,productId=target.Product.Id,specificationId=target.Sku.Id}}}}}}}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SetConfirmationModeAsync(chat,"automatic");await agent.SendAsync(chat,Guid.NewGuid(),"纠正已签收发货单的产品录入错误");var detail=await agent.GetAsync(chat);
  Assert.True(detail.Proposals.Count==1,brain.Feedback+JsonSerializer.Serialize(detail));var proposal=Assert.Single(detail.Proposals);Assert.Equal("pending",proposal.State);Assert.True(AgentService.RequiresAdjustmentConfirmation(proposal));
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);Assert.Equal(target.Product.Id,(await new ShipmentService(new FixedUser(f.User),f.Db).GetAsync(family.Shipment.Id)).Lines[0].ProductId);
 });
 [PostgreSqlFact]public Task Recording_correction_loan_and_direct_shipments_keep_sources_and_can_still_post()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var target=await CorrectionTarget(f);var user=new FixedUser(f.User);var ships=new ShipmentService(user,f.Db);var service=new DocumentCorrectionService(user,f.Db);var sku=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));
  var loans=new LoanService(user,f.Db);var loanId=await loans.CreateAsync(new(){CustomerId=f.Customer,HandlerId=f.User,Borrower="借用人",Reason="测试",DueDate=BusinessDate.Today.AddDays(3),Lines=[new(){ProductId=f.Product,Quantity=2}]},Guid.NewGuid());var loan=await loans.GetAsync(loanId);
  foreach(var kind in new[]{"loan","direct"}){
   var d=new ShipmentDraft{SourceKind=kind,LoanId=kind=="loan"?loanId:null,CustomerId=f.Customer,Purpose=kind=="loan"?"loan":"gift",Recipient="收货人",Address="现场",Lines=[kind=="loan"?new(){LoanItemId=loan.Lines[0].Id,Quantity=1}:new(){ProductId=f.Product,SpecificationId=sku.Id,Quantity=1}]};await ships.SaveAsync(d,Guid.NewGuid());var before=await ships.GetAsync(d.Id);
   var input=Correction("shipment",before.Id,before.Version,before.Lines[0].Id,target);var preview=await service.PreviewAsync(input);await service.SaveAsync(input,preview,Guid.NewGuid());var corrected=await ships.GetAsync(d.Id);Assert.Equal(before.SourceKind,corrected.SourceKind);Assert.Equal(before.Lines[0].LoanItemId,corrected.Lines[0].LoanItemId);Assert.Equal(target.Sku.Id,corrected.Lines[0].SpecificationId);
   await ships.ActAsync(new(corrected.Id,corrected.Version,Guid.NewGuid(),BusinessDate.Today),"post");Assert.Equal("posted",(await ships.GetAsync(d.Id)).Status);
  }
  Assert.Equal(target.Product.Id,(await loans.GetAsync(loanId)).Lines[0].ProductId);
 });
 [PostgreSqlFact]public Task Recording_correction_order_and_contract_tools_separate_group_read_and_confirm_permissions()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var family=await CorrectionFamily(f);
  var viewer=await GroupUser(f,"recording-viewer",[new("order.view",DataScope.All),new("order.amount.read",DataScope.All),new("contract.view",DataScope.All),new("contract.amount.read",DataScope.All),new("shipment.view",DataScope.All),new("customer.view",DataScope.All),new("product.view",DataScope.All)]);
  await viewer.Agent.SetPreferenceAsync("direct");
  foreach(var kind in new[]{"order","contract"}){
   var target=await CorrectionTarget(f,"GROUP-"+kind);var id=kind=="order"?family.Order.Id:family.Contract.Id;var line=kind=="order"?family.Order.Lines[0].Id:family.Contract.Lines[0].Id;
   var args=new Dictionary<string,object>{{kind=="order"?"documentId":"contractId",id},{"correction",true},{"reason","纠正录入"},{"basis","原件核对实际商品未变"},{"changes",new{lineChanges=new[]{new{lineId=line,productId=target.Product.Id,specificationId=target.Sku.Id}}}}};
   var brain=new OperationSequenceBrain(("search_"+(kind=="order"?"orders":"contracts"),new{search=kind=="order"?family.Order.Number:family.Contract.Number,page=1}),("get_"+kind,new{id}),("search_sales_skus",new{search=target.Sku.Code,page=1,includePrices=false}),("prepare_operations",new{tool="prepare_"+kind+"_update",steps=new[]{new{key="correct",arguments=args}}}));
   var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateGroupAsync(new(Guid.NewGuid(),"核对录入纠正",[viewer.Id]));await agent.SendAsync(chat,Guid.NewGuid(),"核对原件纠正产品和 SKU");var detail=await agent.GetAsync(chat);Assert.True(detail.Proposals.Count==1,brain.Feedback+JsonSerializer.Serialize(detail));var proposal=Assert.Single(detail.Proposals);
   Assert.Single((await viewer.Agent.GetAsync(chat)).Proposals);await Assert.ThrowsAsync<RuleViolation>(()=>viewer.Agent.ConfirmAsync(chat,proposal.Id,proposal.Hash));await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
   Assert.Equal(target.Product.Id,(await new ContractService(new FixedUser(f.User),f.Db).GetAsync(family.Contract.Id)).Lines[0].ProductId);
  }
 });
 [PostgreSqlFact]public Task Recording_correction_preserves_historical_contract_revisions_and_refreshes_same_sku_code()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var family=await CorrectionFamily(f);var original=await CorrectionRows(f,"contract_version_items","version_id",family.Contract.VersionId);var next=Guid.NewGuid();
  await f.Sql.ExecuteAsync("""
   INSERT INTO contract_versions SELECT (jsonb_populate_record(NULL::contract_versions,to_jsonb(v)||jsonb_build_object('id',@next::uuid,'revision',2,'signed_file_id',NULL))).* FROM contract_versions v WHERE id=@VersionId;
   INSERT INTO contract_version_items SELECT (jsonb_populate_record(NULL::contract_version_items,to_jsonb(i)||jsonb_build_object('id',gen_random_uuid(),'version_id',@next::uuid))).* FROM contract_version_items i WHERE version_id=@VersionId;
   UPDATE contracts SET current_revision=2,version=version+1 WHERE id=@Id;
   """,new{next,family.Contract.VersionId,family.Contract.Id});
  var sku=LineSpecification.Read(family.Order.Lines[0].SpecificationJson);await f.Sql.ExecuteAsync("UPDATE product_specifications SET code='CORRECTED-CODE',version=version+1 WHERE id=@id",new{id=sku.SpecificationId});var selected=(await f.Workspace.SpecificationsAsync(family.Order.Lines[0].ProductId)).Single(s=>s.Id==sku.SpecificationId);var target=(await f.Workspace.ProductAsync(family.Order.Lines[0].ProductId),selected);
  var service=new DocumentCorrectionService(new FixedUser(f.User),f.Db);var input=Correction("order",family.Order.Id,family.Order.Version,family.Order.Lines[0].Id,target);var preview=await service.PreviewAsync(input);Assert.Equal(next,Assert.Single(preview.Documents,d=>d.Kind=="contract").VersionId);await service.SaveAsync(input,preview,Guid.NewGuid());
  Assert.Equal(original,await CorrectionRows(f,"contract_version_items","version_id",family.Contract.VersionId));var current=await new ContractService(new FixedUser(f.User),f.Db).GetAsync(family.Contract.Id);Assert.Equal("CORRECTED-CODE",LineSpecification.Read(current.Lines[0].SpecificationJson).Code);
 });

}
