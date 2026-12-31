using System.Reflection;
using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{

 static async Task<(Product Product,ProductSpecification Sku)> CorrectionTarget(Fixture f,string code="CORRECT-SKU",string? unit=null,string kind=ProductKinds.Goods)
 {
  var workspace=new WorkspaceService(new FixedUser(f.User),f.Db);var original=await workspace.ProductAsync(f.Product);
  var product=new Product{Code=code,Name="纠正后型号",CategoryId=original.CategoryId,Unit=unit??original.Unit,Kind=kind};await workspace.SaveProductAsync(product);
  return(await workspace.ProductAsync(product.Id),Assert.Single(await workspace.SpecificationsAsync(product.Id)));
 }
 [PostgreSqlFact]public Task Confirmed_sku_correction_syncs_drafts_atomically_without_repricing_or_rewriting_history()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var setup=await CommercialUpdateSetup(f,"order");var sales=new SalesService(new FixedUser(f.User),f.Db);
  await sales.ConfirmAsync(new(setup.Document.Id,setup.Document.Version,Guid.NewGuid()));var before=await sales.OrderAsync(setup.Document.Id);var snapshot=(await sales.SnapshotAsync(before.Id))!.SnapshotJson;
  var target=await CorrectionTarget(f);var ships=new ShipmentService(new FixedUser(f.User),f.Db);
  async Task<Guid> Ship(Guid line)=>await ships.SaveAsync(new(){OrderId=before.Id,Recipient="收货人",Phone="123",Address="地址",AddressReason="确认地址",Lines=[new(){OrderItemId=line,Quantity=1,Serials=["SKU-SN"]}]},Guid.NewGuid());
  var first=await Ship(before.Lines[0].Id);var second=await Ship(before.Lines[0].Id);var other=await Ship(before.Lines[1].Id);var unrelated=JsonSerializer.Serialize(await ships.GetAsync(other));
  var input=SalesService.AdjustmentDraft(before);input.AdjustmentReason="纠正选错的规格";var line=input.Lines[0];line.ProductId=target.Product.Id;line.SpecificationId=target.Sku.Id;line.SpecificationVersion=target.Sku.Version;
  await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveOrderDraftAsync(input,Guid.NewGuid()));
  var preview=await sales.PreviewOrderAdjustmentAsync(input);Assert.Equal(2,preview.RelatedShipments!.Count);Assert.True(SalesService.HasSkuCorrections(preview));Assert.Equal(before.Gross,preview.After.Totals.Gross);
  await f.Sql.ExecuteAsync("CREATE FUNCTION reject_sku_sync() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'test'; END $$; CREATE TRIGGER reject_sku_sync BEFORE UPDATE ON shipment_items FOR EACH ROW EXECUTE FUNCTION reject_sku_sync()");
  await Assert.ThrowsAnyAsync<Exception>(()=>sales.SaveOrderDraftAsync(input,Guid.NewGuid()));Assert.Equal(before.Version,(await sales.OrderAsync(before.Id)).Version);Assert.Equal(before.Lines[0].ProductId,(await ships.GetAsync(first)).Lines[0].ProductId);
  await f.Sql.ExecuteAsync("DROP TRIGGER reject_sku_sync ON shipment_items; DROP FUNCTION reject_sku_sync()");
  var key=Guid.NewGuid();await sales.SaveOrderDraftAsync(input,key);await sales.SaveOrderDraftAsync(input,key);var after=await sales.OrderAsync(before.Id);
  Assert.Equal(target.Product.Id,after.Lines[0].ProductId);Assert.Equal(target.Sku.Id,LineSpecification.Read(after.Lines[0].SpecificationJson).SpecificationId);Assert.Equal(before.Version+1,after.Version);
  static string Money(SalesLine l)=>JsonSerializer.Serialize(new{l.Quantity,l.UnitPrice,l.GrossUnitPrice,l.DiscountPercent,l.TaxRate,l.OriginalNet,l.OriginalTax,l.OriginalGross,l.AllocatedDiscount,l.Net,l.Tax,l.Gross,l.PriceRevision,l.TierMinimum,l.PriceSource});
  Assert.Equal(before.Lines.Select(Money),after.Lines.Select(Money));Assert.Equal(before.Gross,after.Gross);Assert.Equal(before.ReviewedBy,after.ReviewedBy);Assert.Equal(snapshot,(await sales.SnapshotAsync(before.Id))!.SnapshotJson);
  foreach(var id in new[]{first,second}){var shipment=await ships.GetAsync(id);Assert.Equal(target.Product.Id,shipment.Lines[0].ProductId);Assert.Equal(target.Sku.Id,shipment.Lines[0].SpecificationId);Assert.Equal(after.Lines[0].SpecificationJson,shipment.Lines[0].SpecificationJson);Assert.Equal("SKU-SN",Assert.Single(shipment.Lines[0].Serials).Serial);}
  Assert.Equal(unrelated,JsonSerializer.Serialize(await ships.GetAsync(other)));
  await Assert.ThrowsAsync<Npgsql.PostgresException>(()=>f.Sql.ExecuteAsync("UPDATE shipment_items SET product_id=@Product WHERE shipment_id=@first",new{f.Product,first}));
  var audit=await f.Sql.ExecuteScalarAsync<string>("SELECT details FROM audit_log WHERE action='order.adjust' AND resource_id=@Id",before);Assert.Contains(target.Product.Id.ToString(),audit);Assert.Contains(f.Product.ToString(),audit);
 });
 [PostgreSqlFact]public Task Confirmed_sku_correction_uses_existing_batch_tool_and_always_requires_native_confirmation()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var setup=await CommercialUpdateSetup(f,"order");var sales=new SalesService(new FixedUser(f.User),f.Db);await sales.ConfirmAsync(new(setup.Document.Id,setup.Document.Version,Guid.NewGuid()));var before=await sales.OrderAsync(setup.Document.Id);var target=await CorrectionTarget(f);
  var brain=new OperationSequenceBrain(("search_orders",new{search=before.Number,page=1}),("get_order",new{id=before.Id}),("search_sales_skus",new{search=target.Sku.Code,page=1,includePrices=false}),
   ("prepare_operations",new{tool="prepare_order_update",steps=new object[]{new{key="correct",arguments=new{documentId=before.Id,correction=true,reason="纠正规格",basis="已核对原约定，实际商品未变",changes=new{lineChanges=new[]{new{lineId=before.Lines[0].Id,productId=target.Product.Id,specificationId=target.Sku.Id}}}}},new{key="note",arguments=new{documentId=new Dictionary<string,string>{{"$ref","correct.id"}},reason="确认更正",changes=new{lineChanges=new[]{new{lineId=before.Lines[0].Id,description="沿用原成交价"}}}}}}}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SetConfirmationModeAsync(chat,"automatic");await agent.SendAsync(chat,Guid.NewGuid(),"纠正 SKU 并补充说明");
  var detail=await agent.GetAsync(chat);Assert.True(detail.Proposals.Count==1,brain.Feedback+JsonSerializer.Serialize(detail));var proposal=Assert.Single(detail.Proposals);Assert.Equal("pending",proposal.State);Assert.True(proposal.ApprovalReady);Assert.True(AgentService.RequiresAdjustmentConfirmation(proposal));Assert.Equal(before.Version,(await sales.OrderAsync(before.Id)).Version);
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);var after=await sales.OrderAsync(before.Id);Assert.Equal(target.Product.Id,after.Lines[0].ProductId);Assert.Equal("沿用原成交价",after.Lines[0].Description);Assert.Equal(before.Gross,after.Gross);
 });
 [PostgreSqlFact]public Task Confirmed_sku_correction_rechecks_contract_basis_catalog_and_related_permissions()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var setup=await CommercialUpdateSetup(f,"order");var sales=new SalesService(new FixedUser(f.User),f.Db);await sales.ConfirmAsync(new(setup.Document.Id,setup.Document.Version,Guid.NewGuid()));var before=await sales.OrderAsync(setup.Document.Id);var target=await CorrectionTarget(f);
  OrderDraft Input(){var d=SalesService.AdjustmentDraft(before);d.AdjustmentReason="纠正 SKU";d.Lines[0].ProductId=target.Product.Id;d.Lines[0].SpecificationId=target.Sku.Id;d.Lines[0].SpecificationVersion=target.Sku.Version;return d;}
  var contractService=new ContractService(new FixedUser(f.User),f.Db);var contractDraft=new ContractDraft{OrderId=before.Id,Title="合同",Payments=[new(){Label="全款",Amount=before.Gross!.Value}]};await contractService.SaveAsync(contractDraft,Guid.NewGuid());var contract=JsonSerializer.Serialize(await contractService.GetAsync(contractDraft.Id));
  var input=Input();Assert.Contains("依据",(await Assert.ThrowsAsync<RuleViolation>(()=>sales.PreviewOrderAdjustmentAsync(input))).Message);input.AdjustmentBasis="客户确认原约定型号录入错误";await sales.PreviewOrderAdjustmentAsync(input);
  await f.Sql.ExecuteAsync("UPDATE products SET name='预览后变更名称',version=version+1 WHERE id=@Id",target.Product);
  Assert.Equal("order_adjustment_context_changed",(await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveOrderDraftAsync(input,Guid.NewGuid()))).Code);
  await sales.PreviewOrderAdjustmentAsync(input);await f.Sql.ExecuteAsync("UPDATE product_specifications SET active=false WHERE id=@Id",target.Sku);await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveOrderDraftAsync(input,Guid.NewGuid()));
  await f.Sql.ExecuteAsync("UPDATE product_specifications SET active=true WHERE id=@Id",target.Sku);await sales.PreviewOrderAdjustmentAsync(input);
  var ships=new ShipmentService(new FixedUser(f.User),f.Db);var shipId=await ships.SaveAsync(new(){OrderId=before.Id,Recipient="收货人",Phone="123",Address="地址",AddressReason="确认地址",Lines=[new(){OrderItemId=before.Lines[0].Id,Quantity=1}]},Guid.NewGuid());
  await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveOrderDraftAsync(input,Guid.NewGuid()));await sales.PreviewOrderAdjustmentAsync(input);
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='shipment.write'");await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveOrderDraftAsync(input,Guid.NewGuid()));
  Assert.Equal(before.Version,(await sales.OrderAsync(before.Id)).Version);Assert.Equal(contract,JsonSerializer.Serialize(await contractService.GetAsync(contractDraft.Id)));
 });
 [PostgreSqlFact]public Task Confirmed_sku_correction_rejects_incompatible_targets_and_fulfillment_but_accepts_same_product_sku()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var setup=await CommercialUpdateSetup(f,"order");var sales=new SalesService(new FixedUser(f.User),f.Db);await sales.ConfirmAsync(new(setup.Document.Id,setup.Document.Version,Guid.NewGuid()));var before=await sales.OrderAsync(setup.Document.Id);var target=await CorrectionTarget(f);
  var input=SalesService.AdjustmentDraft(before);input.AdjustmentReason="纠正规格";input.Lines[0].ProductId=target.Product.Id;input.Lines[0].SpecificationId=target.Sku.Id;input.Lines[0].SpecificationVersion=target.Sku.Version;
  await f.Sql.ExecuteAsync("UPDATE products SET unit='根' WHERE id=@Id",target.Product);await Assert.ThrowsAsync<RuleViolation>(()=>sales.PreviewOrderAdjustmentAsync(input));
  await f.Sql.ExecuteAsync("UPDATE products SET unit=@Unit,kind='service' WHERE id=@Id",target.Product);await Assert.ThrowsAsync<RuleViolation>(()=>sales.PreviewOrderAdjustmentAsync(input));
  await f.Sql.ExecuteAsync("UPDATE products SET kind='goods' WHERE id=@Id",target.Product);input.Lines[0].SpecificationVersion=999;await Assert.ThrowsAsync<RuleViolation>(()=>sales.PreviewOrderAdjustmentAsync(input));input.Lines[0].SpecificationVersion=target.Sku.Version;
  var ships=new ShipmentService(new FixedUser(f.User),f.Db);var shipId=await ships.SaveAsync(new(){OrderId=before.Id,Recipient="收货人",Phone="123",Address="地址",AddressReason="确认地址",Lines=[new(){OrderItemId=before.Lines[0].Id,Quantity=1}]},Guid.NewGuid());
  await sales.PreviewOrderAdjustmentAsync(input);var shipment=await ships.GetAsync(shipId);await ships.ActAsync(new(shipId,shipment.Version,Guid.NewGuid(),BusinessDate.Today,"取消"),"cancel");
  Assert.Contains("非草稿",(await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveOrderDraftAsync(input,Guid.NewGuid()))).Message);
  shipment=await ships.GetAsync(shipId);var workspace=new WorkspaceService(new FixedUser(f.User),f.Db);await workspace.DeleteAsync("shipment",[new(shipId,shipment.Version)]);
  var original=await workspace.ProductAsync(f.Product);var sku=new ProductSpecification{ProductId=f.Product,Code="SAME-PRODUCT-CORRECTION",Name="纠正后规格",Values=[new(){Name="长度",Number=10,Unit="m"}]};await workspace.SaveSpecificationsAsync(f.Product,original.Version,[sku]);
  sku=(await workspace.SpecificationsAsync(f.Product)).Single(x=>x.Id==sku.Id);input=SalesService.AdjustmentDraft(before);input.AdjustmentReason="同型号纠正规格";input.Lines[0].SpecificationId=sku.Id;input.Lines[0].SpecificationVersion=sku.Version;
  await sales.PreviewOrderAdjustmentAsync(input);await sales.SaveOrderDraftAsync(input,Guid.NewGuid());var after=await sales.OrderAsync(before.Id);Assert.Equal(f.Product,after.Lines[0].ProductId);Assert.Equal(sku.Id,LineSpecification.Read(after.Lines[0].SpecificationJson).SpecificationId);Assert.Equal(before.Gross,after.Gross);
  var postedId=await ships.SaveAsync(new(){OrderId=after.Id,Recipient="收货人",Phone="123",Address="地址",AddressReason="确认地址",Lines=[new(){OrderItemId=after.Lines[0].Id,Quantity=1}]},Guid.NewGuid());var posted=await ships.GetAsync(postedId);await ships.ActAsync(new(postedId,posted.Version,Guid.NewGuid(),BusinessDate.Today),"post");
  after=await sales.OrderAsync(before.Id);input=SalesService.AdjustmentDraft(after);input.AdjustmentReason="不可覆盖已发货规格";input.Lines[0].ProductId=target.Product.Id;input.Lines[0].SpecificationId=target.Sku.Id;input.Lines[0].SpecificationVersion=target.Sku.Version;
  await Assert.ThrowsAsync<RuleViolation>(()=>sales.PreviewOrderAdjustmentAsync(input));
 });

 [PostgreSqlFact]public Task Customization_sync_preserves_catalog_and_unrelated_drafts_and_prints_length_with_atomic_conflict_checks()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var setup=await CommercialUpdateSetup(f,"order");var sales=new SalesService(new FixedUser(f.User),f.Db);
  await sales.ConfirmAsync(new(setup.Document.Id,setup.Document.Version,Guid.NewGuid()));var before=await sales.OrderAsync(setup.Document.Id);
  var skuCount=await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM product_specifications");
  var shipping=new ShipmentService(new FixedUser(f.User),f.Db);
  async Task<Guid> Ship(Guid line)=>await shipping.SaveAsync(new(){OrderId=before.Id,Recipient="收货人",Phone="123456",Address="地址",AddressReason="本批地址",Lines=[new(){OrderItemId=line,Quantity=1,Serials=["LENGTH-SN"]}]},Guid.NewGuid());
  var first=await Ship(before.Lines[0].Id);var unrelated=await Ship(before.Lines[1].Id);var untouched=JsonSerializer.Serialize(await shipping.GetAsync(unrelated));
  var input=SalesService.AdjustmentDraft(before);input.AdjustmentReason="客户确认单根长度";input.Lines[0].CustomSpecifications=[new(){Name="长度",Number=10,Unit="m"}];
  var preview=await sales.PreviewOrderAdjustmentAsync(input);Assert.Equal(first,Assert.Single(preview.RelatedShipments!).Id);Assert.Equal(before.Version,(await sales.OrderAsync(before.Id)).Version);
  var shipment=await shipping.GetAsync(first);var draft=ShipmentService.Draft(shipment);draft.Carrier="已核对物流";await shipping.SaveAsync(draft,Guid.NewGuid());
  var conflict=await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveOrderDraftAsync(input,Guid.NewGuid()));Assert.Equal("order_adjustment_context_changed",conflict.Code);Assert.Equal(before.Version,(await sales.OrderAsync(before.Id)).Version);
  await sales.PreviewOrderAdjustmentAsync(input);var key=Guid.NewGuid();await sales.SaveOrderDraftAsync(input,key);await sales.SaveOrderDraftAsync(input,key);
  var after=await sales.OrderAsync(before.Id);var updated=await shipping.GetAsync(first);Assert.Equal(before.Version+1,after.Version);Assert.Equal(before.Gross,after.Gross);Assert.Equal(before.ReviewedBy,after.ReviewedBy);
  Assert.Equal(shipment.Lines[0].SpecificationId,updated.Lines[0].SpecificationId);Assert.Equal(shipment.Lines[0].Id,updated.Lines[0].Id);Assert.Equal("已核对物流",updated.Carrier);Assert.Equal("LENGTH-SN",Assert.Single(updated.Lines[0].Serials).Serial);
  Assert.Equal(untouched,JsonSerializer.Serialize(await shipping.GetAsync(unrelated)));Assert.Equal(skuCount,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM product_specifications"));
  var print=await f.Db.RunAsync(async db=>await DocumentPrintService.Source(db,await db.ActorAsync(f.User),new("shipment",first)));Assert.Contains("10",print.Data.Items[0]["item.specification"]);Assert.Contains("m",print.Data.Items[0]["item.specification"]);
  // A persistence failure after the order update must roll the order back too.
  input=SalesService.AdjustmentDraft(after);input.AdjustmentReason="调整到12米";input.Lines[0].CustomSpecifications=[new(){Name="长度",Number=12,Unit="m"}];await sales.PreviewOrderAdjustmentAsync(input);
  await f.Sql.ExecuteAsync("CREATE FUNCTION reject_sync() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'test sync failure'; END $$; CREATE TRIGGER reject_sync BEFORE UPDATE ON shipment_items FOR EACH ROW EXECUTE FUNCTION reject_sync()");
  await Assert.ThrowsAnyAsync<Exception>(()=>sales.SaveOrderDraftAsync(input,Guid.NewGuid()));Assert.Equal(after.Version,(await sales.OrderAsync(after.Id)).Version);Assert.Equal(updated.Version,(await shipping.GetAsync(first)).Version);
  await f.Sql.ExecuteAsync("DROP TRIGGER reject_sync ON shipment_items; DROP FUNCTION reject_sync(); DELETE FROM role_grants WHERE permission='shipment.write'");
  await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveOrderDraftAsync(input,Guid.NewGuid()));Assert.Equal(after.Version,(await sales.OrderAsync(after.Id)).Version);
  var capabilities=await f.Db.RunAsync(async db=>{var actor=await db.ActorAsync(f.User);return JsonSerializer.SerializeToElement(await SalesService.OrderAdjustmentCapabilities(db,actor,[actor],after),new JsonSerializerOptions(JsonSerializerDefaults.Web));});
  Assert.All(capabilities.EnumerateArray(),item=>Assert.Equal("related_access_required",item.GetProperty("customization").GetString()));
  Assert.All(capabilities.EnumerateArray(),item=>Assert.Equal(0,item.GetProperty("syncDraftShipments").GetArrayLength()));
 });

 [PostgreSqlFact]public Task Shipment_posted_after_adjustment_preview_is_never_rewritten_and_other_lines_remain_adjustable()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var setup=await CommercialUpdateSetup(f,"order");var sales=new SalesService(new FixedUser(f.User),f.Db);await sales.ConfirmAsync(new(setup.Document.Id,setup.Document.Version,Guid.NewGuid()));var before=await sales.OrderAsync(setup.Document.Id);
  var shipping=new ShipmentService(new FixedUser(f.User),f.Db);var id=await shipping.SaveAsync(new(){OrderId=before.Id,Recipient="收货人",Phone="123456",Address="地址",AddressReason="本批地址",Lines=[new(){OrderItemId=before.Lines[0].Id,Quantity=1}]},Guid.NewGuid());
  var input=SalesService.AdjustmentDraft(before);input.AdjustmentReason="补充长度";input.Lines[0].CustomSpecifications=[new(){Name="长度",Number=10,Unit="m"}];await sales.PreviewOrderAdjustmentAsync(input);
  var draft=await shipping.GetAsync(id);await shipping.ActAsync(new(id,draft.Version,Guid.NewGuid(),BusinessDate.Today),"post");var posted=JsonSerializer.Serialize(await shipping.GetAsync(id));
  await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveOrderDraftAsync(input,Guid.NewGuid()));Assert.Equal(posted,JsonSerializer.Serialize(await shipping.GetAsync(id)));
  var current=await sales.OrderAsync(before.Id);var other=SalesService.AdjustmentDraft(current);other.AdjustmentReason="其他行补充定制";other.Lines[1].CustomSpecifications=[new(){Name="标签",Text="蓝色"}];await sales.PreviewOrderAdjustmentAsync(other);await sales.SaveOrderDraftAsync(other,Guid.NewGuid());Assert.Equal(posted,JsonSerializer.Serialize(await shipping.GetAsync(id)));
 });

 [PostgreSqlFact]public Task Contract_customization_supplement_requires_basis_and_native_manual_approval_without_rewriting_contract()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var setup=await CommercialUpdateSetup(f,"order");var sales=new SalesService(new FixedUser(f.User),f.Db);
  await sales.ConfirmAsync(new(setup.Document.Id,setup.Document.Version,Guid.NewGuid()));var before=await sales.OrderAsync(setup.Document.Id);
  var contracts=new ContractService(new FixedUser(f.User),f.Db);var contractDraft=new ContractDraft{OrderId=before.Id,Title="定制采购合同",Terms="线缆长度按原件约定",Payments=[new(){Label="全款",Amount=before.Gross!.Value}]};await contracts.SaveAsync(contractDraft,Guid.NewGuid());var contractBefore=JsonSerializer.Serialize(await contracts.GetAsync(contractDraft.Id));
  var input=SalesService.AdjustmentDraft(before);input.AdjustmentReason="补录原约定长度";input.Lines[0].CustomSpecifications=[new(){Name="长度",Number=10,Unit="m"}];
  var missing=await Assert.ThrowsAsync<RuleViolation>(()=>sales.PreviewOrderAdjustmentAsync(input));Assert.Equal("order_customization_blocked",missing.Code);
  var brain=new CommercialUpdateBrain(before,"order"){Reason=input.AdjustmentReason,Basis="客户确认原合同约定单根10m，仅补录遗漏属性",Changes=new{lineChanges=new[]{new{lineId=before.Lines[0].Id,customSpecifications=new[]{new{name="长度",number=10,text="",unit="m"}}}}}};
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SetConfirmationModeAsync(chat,"automatic");await agent.SendAsync(chat,Guid.NewGuid(),"按原约定补录长度10m");
  var detail=await agent.GetAsync(chat);Assert.True(detail.Proposals.Count==1,JsonSerializer.Serialize(detail));var proposal=Assert.Single(detail.Proposals);Assert.Equal("pending",proposal.State);Assert.True(proposal.ApprovalReady);Assert.True(AgentService.RequiresAdjustmentConfirmation(proposal));
  Assert.Equal(before.Version,(await sales.OrderAsync(before.Id)).Version);await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);var after=await sales.OrderAsync(before.Id);
  Assert.Equal(10,LineSpecification.Read(after.Lines[0].SpecificationJson).CustomSpecifications!.Single().Number);Assert.Equal(contractBefore,JsonSerializer.Serialize(await contracts.GetAsync(contractDraft.Id)));
  input=SalesService.AdjustmentDraft(after);input.AdjustmentReason="不能冒充补录";input.AdjustmentBasis="声称原约定";input.Lines[0].CustomSpecifications=[new(){Name="长度",Number=5,Unit="m"}];
  var conflict=await Assert.ThrowsAsync<RuleViolation>(()=>sales.PreviewOrderAdjustmentAsync(input));Assert.Equal("order_customization_blocked",conflict.Code);Assert.Contains("不一致",conflict.Message);
  var target=await CorrectionTarget(f);input=SalesService.AdjustmentDraft(after);input.AdjustmentReason="纠正基础 SKU";input.AdjustmentBasis="客户核对原合同选型编码录入错误，长度仍为10m";input.Lines[0].ProductId=target.Product.Id;input.Lines[0].SpecificationId=target.Sku.Id;input.Lines[0].SpecificationVersion=target.Sku.Version;input.Lines[0].CustomSpecifications=null;
  await Assert.ThrowsAsync<RuleViolation>(()=>sales.PreviewOrderAdjustmentAsync(input));
  input.Lines[0].CustomSpecifications=[new(){Name="长度",Number=10,Unit="m"}];await sales.PreviewOrderAdjustmentAsync(input);await sales.SaveOrderDraftAsync(input,Guid.NewGuid());
  Assert.Equal(target.Product.Id,(await sales.OrderAsync(after.Id)).Lines[0].ProductId);Assert.Equal(contractBefore,JsonSerializer.Serialize(await contracts.GetAsync(contractDraft.Id)));
 });

 [PostgreSqlFact]public Task Confirmed_order_group_adjustment_hint_follows_executor_permissions_not_observers()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var setup=await CommercialUpdateSetup(f,"order");var sales=new SalesService(new FixedUser(f.User),f.Db);
  await sales.ConfirmAsync(new(setup.Document.Id,setup.Document.Version,Guid.NewGuid()));var order=await sales.OrderAsync(setup.Document.Id);
  var observer=await GroupUser(f,"adjustment-observer",[new("order.view",DataScope.All),new("order.amount.read",DataScope.All),new("customer.view",DataScope.All),new("product.view",DataScope.All)]);
  var brain=new OperationSequenceBrain(("search_orders",new{search=order.Number,page=1}),("get_order",new{id=order.Id}));
  var reader=new AgentService(new FixedUser(observer.Id),f.Db,new ProposalRequestModel(brain));await setup.Agent.SetPreferenceAsync("direct");
  var group=await reader.CreateGroupAsync(new(Guid.NewGuid(),"共同调整订单资料",[setup.User]));
  await reader.SendAsync(group,Guid.NewGuid(),"核对订单可调整范围",executorUserId:setup.User);
  using(var receipt=JsonDocument.Parse(JsonDocument.Parse(brain.Feedback).RootElement.GetProperty("content").GetString()!))Assert.True(receipt.RootElement.GetProperty("detail").GetProperty("adjustment").GetProperty("allowed").GetBoolean());
  var editBrain=new CommercialUpdateBrain(order,"order"){Reason="客户确认标签说明",Changes=new{lineChanges=new[]{new{lineId=order.Lines[0].Id,description="保留箱内标签"}}}};
  reader=new AgentService(new FixedUser(observer.Id),f.Db,new ProposalRequestModel(editBrain));await reader.SendAsync(group,Guid.NewGuid(),"请销售更新标签说明",executorUserId:setup.User);
  var proposal=Assert.Single((await reader.GetAsync(group)).Proposals);await Assert.ThrowsAsync<RuleViolation>(()=>reader.ConfirmAsync(group,proposal.Id,proposal.Hash));await setup.Agent.ConfirmAsync(group,proposal.Id,proposal.Hash);
  Assert.Equal("保留箱内标签",(await sales.OrderAsync(order.Id)).Lines[0].Description);
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='order.write'");
  brain=new OperationSequenceBrain(("search_orders",new{search=order.Number,page=1}),("get_order",new{id=order.Id}));reader=new AgentService(new FixedUser(observer.Id),f.Db,new ProposalRequestModel(brain));
  await reader.SendAsync(group,Guid.NewGuid(),"再次核对可调整范围",executorUserId:setup.User);
  using(var receipt=JsonDocument.Parse(JsonDocument.Parse(brain.Feedback).RootElement.GetProperty("content").GetString()!))Assert.False(receipt.RootElement.GetProperty("detail").GetProperty("adjustment").GetProperty("allowed").GetBoolean());
 });

 [PostgreSqlFact]
 public async Task Confirmed_order_adjustments_reuse_batch_preview_references_and_native_approval()
 {
 foreach(var automatic in new[]{false,true})await DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var setup=await CommercialUpdateSetup(f,"order");var sales=new SalesService(new FixedUser(f.User),f.Db);
  await sales.ConfirmAsync(new(setup.Document.Id,setup.Document.Version,Guid.NewGuid()));var before=await sales.OrderAsync(setup.Document.Id);
  var snapshot=(await sales.SnapshotAsync(before.Id))!.SnapshotJson;
  var shipping=new ShipmentService(new FixedUser(f.User),f.Db);var shipmentId=await shipping.SaveAsync(new(){OrderId=before.Id,Recipient="收货人",Phone="123456",Address="地址",AddressReason="本批收货地址",Lines=[new(){OrderItemId=before.Lines[0].Id,Quantity=1,Serials=["SYNC-SN"]}]},Guid.NewGuid());var shipmentBefore=await shipping.GetAsync(shipmentId);
  var brain=new OperationSequenceBrain(("search_orders",new{search=before.Number,page=1}),("get_order",new{id=before.Id}),
   ("prepare_operations",new{tool="prepare_order_update",steps=new object[]{
    new{key="customize",arguments=new{documentId=before.Id,reason="客户确认本单定制",changes=new{title="组合微调",lineChanges=new[]{new{lineId=before.Lines[0].Id,customSpecifications=new[]{new{name="标签颜色",text="蓝色",number=(decimal?)null,unit=""}}}}}}},
    new{key="describe",arguments=new{documentId=new Dictionary<string,string>{{"$ref","customize.id"}},reason="补充交付说明",changes=new{lineChanges=new[]{new{lineId=before.Lines[0].Id,description="蓝色标签朝外"}},lineOrder=before.Lines.Select(l=>l.Id).Reverse().ToArray()}}},
    new{key="logistics",tool="prepare_shipment_update",arguments=new{shipmentId=new Dictionary<string,string>{{"$ref","customize.relatedTargets.0.id"}},changes=new{carrier="同步后追加物流"}}}
   }}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();
  await agent.SetConfirmationModeAsync(chat,automatic?"automatic":"manual");await agent.SendAsync(chat,Guid.NewGuid(),"按要求调整本单定制和说明");
  var detail=await agent.GetAsync(chat);Assert.True(detail.Proposals.Count==1,brain.Feedback+JsonSerializer.Serialize(detail));var proposal=Assert.Single(detail.Proposals);
  Assert.Equal("operations",proposal.Kind);Assert.Equal(automatic?"confirmed":"pending",proposal.State);
  var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(proposal.PayloadJson)!;Assert.Equal(3,plan.Steps.Count);
  Assert.All(plan.Steps.Take(2),s=>Assert.NotNull(JsonSerializer.Deserialize<CommercialUpdatePreview>(s.Proposal.PreviewJson)!.AdjustmentReason));
  if(!automatic){Assert.Equal(before.Version,(await sales.OrderAsync(before.Id)).Version);await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);}
  var after=await sales.OrderAsync(before.Id);Assert.Equal(before.Version+2,after.Version);Assert.Equal("confirmed",after.Status);
  Assert.Equal("组合微调",after.Title);Assert.Equal("蓝色标签朝外",after.Lines.Single(l=>l.Id==before.Lines[0].Id).Description);
  Assert.Equal("蓝色",LineSpecification.Read(after.Lines.Single(l=>l.Id==before.Lines[0].Id).SpecificationJson).CustomSpecifications!.Single().Text);
  Assert.Equal(before.Lines.Select(l=>l.Id).Reverse(),after.Lines.Select(l=>l.Id));Assert.Equal(before.Gross,after.Gross);Assert.Equal(before.ReviewedBy,after.ReviewedBy);
  Assert.Equal(snapshot,(await sales.SnapshotAsync(before.Id))!.SnapshotJson);
  var shipped=await shipping.GetAsync(shipmentId);Assert.Equal(shipmentBefore.Version+2,shipped.Version);Assert.Equal("同步后追加物流",shipped.Carrier);Assert.Equal(shipmentBefore.Lines[0].Id,shipped.Lines[0].Id);Assert.Equal("SYNC-SN",Assert.Single(shipped.Lines[0].Serials).Serial);Assert.Equal("蓝色",LineSpecification.Read(shipped.Lines[0].SpecificationJson).CustomSpecifications!.Single().Text);
  Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE resource_id=@Id AND action='order.adjust'",before));
 });
 }

 // 商业字段被拒绝时，恢复提示仍须告知模型可以纠正符合条件的 SKU，避免误导后续操作。
 [PostgreSqlFact]public Task Confirmed_order_restriction_feedback_preserves_sku_correction_capability()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var setup=await CommercialUpdateSetup(f,"order");var sales=new SalesService(new FixedUser(f.User),f.Db);
  await sales.ConfirmAsync(new(setup.Document.Id,setup.Document.Version,Guid.NewGuid()));var before=await sales.OrderAsync(setup.Document.Id);
  var input=SalesService.AdjustmentDraft(before);input.AdjustmentReason="调整成交条款";input.Terms="改变已确认的成交条款";
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveOrderDraftAsync(input,Guid.NewGuid()));
  Assert.Equal("order_adjustment_restricted",error.Code);
  var recovery=typeof(AgentService).GetMethod("Recovery",BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,[error.Code]);
  var feedback=JsonSerializer.SerializeToElement(recovery);
  Assert.Equal("review_order_changes",feedback.GetProperty("Action").GetString());
  var condition=feedback.GetProperty("Condition").GetString()!;
  Assert.Contains(error.Message,condition);Assert.Contains("纠正未履约明细的 SKU",condition);Assert.Contains("不自动取消或替代订单",condition);
  var after=await sales.OrderAsync(before.Id);Assert.Equal(before.Version,after.Version);Assert.Equal(before.Terms,after.Terms);
 });

 [PostgreSqlFact]public Task Confirmed_order_adjustments_share_page_and_agent_rules_and_preserve_frozen_commercial_values()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var setup=await CommercialUpdateSetup(f,"order");var sales=new SalesService(new FixedUser(f.User),f.Db);
  await sales.ConfirmAsync(new(setup.Document.Id,setup.Document.Version,Guid.NewGuid()));var before=await sales.OrderAsync(setup.Document.Id);
  var originalSnapshot=(await sales.SnapshotAsync(before.Id))!.SnapshotJson;
  var input=SalesService.AdjustmentDraft(before);input.AdjustmentReason="客户确认包装备注";input.Title="定制项目";input.Lines.Reverse();input.Lines[0].Description="随箱放置标签";input.Lines[0].GroupName="附件";
  input.Lines[0].CustomSpecifications=[new(){Name="标签颜色",Text="蓝色"}];
  var preview=await sales.PreviewOrderAdjustmentAsync(input);Assert.Equal(before.Gross,preview.After.Totals.Gross);Assert.True(preview.After.Reviewed);Assert.Equal("客户确认包装备注",preview.AdjustmentReason);
  Assert.Equal(before.Title,(await sales.OrderAsync(before.Id)).Title);
  var key=Guid.NewGuid();await sales.SaveOrderDraftAsync(input,key);await sales.SaveOrderDraftAsync(input,key);
  var saved=await sales.OrderAsync(before.Id);Assert.Equal(before.Version+1,saved.Version);Assert.Equal("confirmed",saved.Status);Assert.Equal(before.Number,saved.Number);Assert.Equal(before.Gross,saved.Gross);Assert.Equal(before.ReviewedBy,saved.ReviewedBy);Assert.Equal(before.ReviewNote,saved.ReviewNote);
  Assert.Equal(before.Lines.Select(l=>l.Id).Reverse(),saved.Lines.Select(l=>l.Id));Assert.Equal("蓝色",LineSpecification.Read(saved.Lines[0].SpecificationJson).CustomSpecifications!.Single().Text);
  Assert.Equal(before.Lines[1].ParameterSnapshot,saved.Lines[0].ParameterSnapshot);Assert.Equal(before.Lines[1].PriceRevision,saved.Lines[0].PriceRevision);
  Assert.Equal(originalSnapshot,(await sales.SnapshotAsync(before.Id))!.SnapshotJson);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE resource_id=@Id AND action='order.adjust'",before));
  await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveOrderDraftAsync(input,Guid.NewGuid()));
  var brain=new CommercialUpdateBrain(saved,"order"){Reason="仅更新一个定制项",Changes=new{lineChanges=new[]{new{lineId=saved.Lines[1].Id,description="核对接头方向",customSpecifications=new[]{new{name="接头方向",text="向右",number=(decimal?)null,unit=""}}}}}};
  var agent=new AgentService(new FixedUser(setup.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"调整订单说明与定制");
  var detail=await agent.GetAsync(chat);Assert.True(detail.Proposals.Count>0,JsonSerializer.Serialize(detail));var proposal=Assert.Single(detail.Proposals);var card=JsonSerializer.Deserialize<CommercialUpdatePreview>(proposal.PreviewJson)!;Assert.Equal(brain.Reason,card.AdjustmentReason);Assert.Equal(saved.Lines[0].Description,card.After.Lines[0].Description);
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  saved=await sales.OrderAsync(before.Id);Assert.Equal("核对接头方向",saved.Lines[1].Description);Assert.Equal("蓝色",LineSpecification.Read(saved.Lines[0].SpecificationJson).CustomSpecifications!.Single().Text);Assert.Equal(before.Gross,saved.Gross);Assert.Equal(before.ReviewedBy,saved.ReviewedBy);
  foreach(var mutate in new Action<OrderDraft>[]{d=>d.Lines[0].Quantity++,d=>d.Lines[0].UnitPrice++,d=>d.Lines[0].SpecificationId=Guid.NewGuid(),d=>d.Terms="新条款",d=>d.Lines.RemoveAt(0),d=>d.AdjustmentReason=null})
  {var bad=SalesService.AdjustmentDraft(saved);bad.AdjustmentReason="不允许";mutate(bad);await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveOrderDraftAsync(bad,Guid.NewGuid()));}
  Assert.Equal(saved.Version,(await sales.OrderAsync(saved.Id)).Version);
  var pending=SalesService.AdjustmentDraft(saved);pending.AdjustmentReason="准备后出现发货草稿";pending.Lines[0].CustomSpecifications=[new(){Name="标签颜色",Text="绿色"}];await sales.PreviewOrderAdjustmentAsync(pending);
  var ships=new ShipmentService(new FixedUser(f.User),f.Db);var shipmentId=await ships.SaveAsync(new(){OrderId=saved.Id,Recipient="收货人",Phone="123456",Address="测试地址",AddressReason="客户指定本批收货地址",Lines=[new(){OrderItemId=saved.Lines[0].Id,Quantity=1}]},Guid.NewGuid());
  var shipmentBefore=JsonSerializer.Serialize(await ships.GetAsync(shipmentId));
  await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveOrderDraftAsync(pending,Guid.NewGuid()));
  var note=SalesService.AdjustmentDraft(saved);note.AdjustmentReason="补充备注不改变发货内容";note.Lines[0].Description="后续联系说明";await sales.SaveOrderDraftAsync(note,Guid.NewGuid());saved=await sales.OrderAsync(saved.Id);
  Assert.Equal(shipmentBefore,JsonSerializer.Serialize(await ships.GetAsync(shipmentId)));Assert.Equal("蓝色",LineSpecification.Read(saved.Lines[0].SpecificationJson).CustomSpecifications!.Single().Text);
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='order.write'");var denied=SalesService.AdjustmentDraft(saved);denied.AdjustmentReason="没有权限";denied.Title="不可保存";await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveOrderDraftAsync(denied,Guid.NewGuid()));
 });

 [Theory][InlineData("shipped")][InlineData("service")][InlineData("terminated")]
 public async Task Confirmed_customization_preserves_linked_facts_but_description_only_remains_allowed(string blocker)
 {
  var line=new SalesLine{Id=Guid.NewGuid(),ProductId=Guid.NewGuid(),Position=1,Quantity=2,UnitPrice=100,TaxRate=13,SpecificationJson=JsonSerializer.Serialize(new LineSpecification{Kind="custom",Values=[new(){Name="颜色",Text="红色"}]})};
  if(blocker=="shipped")line.ShippedQuantity=1;if(blocker=="service"){line.Kind=ProductKinds.Service;line.ServiceCompletedQuantity=1;}if(blocker=="terminated")line.TerminatedQuantity=1;
  var doc=new SalesDocument{Id=Guid.NewGuid(),Status="confirmed",Version=1,Lines=[line],Gross=226,Net=200,Tax=26,OriginalGross=226};
  var checks=new OrderEndChecks{ActiveContracts=blocker=="contract"?1:0,HasSignedContract=blocker=="signed",DraftShipments=blocker=="shipment"?1:0};
  var db=DispatchProxy.Create<IWorkspace,AgentOptionalReadToolTests.ReadWorkspace>();((AgentOptionalReadToolTests.ReadWorkspace)db).Read=(name,_)=>name=="OrderEndChecksAsync"?Task.FromResult(checks):name=="OrderAdjustmentProtectedLineIdsAsync"?Task.FromResult<IReadOnlyList<Guid>>([]):throw new InvalidOperationException(name);
  var actor=new Actor(Guid.NewGuid(),Guid.NewGuid(),"test",true,[]);var input=SalesService.AdjustmentDraft(doc);input.AdjustmentReason="客户变更";input.Lines[0].CustomSpecifications=[new(){Name="颜色",Text="蓝色"}];
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>SalesService.ValidateOrderAdjustment(db,actor,doc,input));Assert.Equal("order_customization_blocked",error.Code);
  var correction=SalesService.AdjustmentDraft(doc);correction.AdjustmentReason="纠正规格";correction.Lines[0].SpecificationId=Guid.NewGuid();correction.Lines[0].SpecificationVersion=1;await Assert.ThrowsAsync<RuleViolation>(()=>SalesService.ValidateOrderAdjustment(db,actor,doc,correction));
  input=SalesService.AdjustmentDraft(doc);input.AdjustmentReason="补充说明";input.Lines[0].Description="仅补充备注";Assert.Equal(line.SpecificationJson,Assert.Single(await SalesService.ValidateOrderAdjustment(db,actor,doc,input)).SpecificationJson);
  doc.Status="closed";await Assert.ThrowsAsync<RuleViolation>(()=>SalesService.ValidateOrderAdjustment(db,actor,doc,input));
 }
}
