using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Npgsql;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact] public Task Direct_shipment_parameter_units_survive_preview_and_save()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);
  var definition=new ParameterDefinition{CategoryId=product.CategoryId,Key="CHANNELS",Label="超声通道",Kind="Number",Unit="路",Required=true};
  await f.Workspace.SaveParameterDefinitionAsync(definition);product=await f.Workspace.ProductAsync(f.Product);
  await f.Workspace.SaveParameterValuesAsync(product.Id,product.Version,[new(){DefinitionId=definition.Id,NumberValue=20}]);
  var sku=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));
  var draft=new ShipmentDraft{SourceKind="direct",Purpose="gift",CustomerId=f.Customer,Recipient="张工",Address="现场",Lines=[new(){ProductId=f.Product,SpecificationId=sku.Id,Quantity=1}]};
  var preview=await f.Db.RunAsync(async db=>await ShipmentService.PrepareAgentDraftAsync(db,await db.ActorAsync(f.User),draft));
  var service=new ShipmentService(new FixedUser(f.User),f.Db);await service.SaveAsync(draft,Guid.NewGuid());
  var saved=await service.GetAsync(draft.Id);
  foreach(var snapshot in new[]{Assert.Single(preview.Lines).ParameterSnapshot,Assert.Single(saved.Lines).ParameterSnapshot})
  {
   using var json=JsonDocument.Parse(snapshot);var parameter=Assert.Single(json.RootElement.EnumerateArray());
   Assert.Equal("路",parameter.GetProperty("Unit").GetString());Assert.Equal(20,parameter.GetProperty("Value").GetProperty("NumberValue").GetDecimal());
  }
  var prepared=await PrepareSequence(f,("search_customers",new{search="AGENT-C"}),("search_sales_skus",new{search="AGENT-P",page=1,kind="goods",includePrices=false}),("prepare_shipment",new{sourceKind="direct",customerId=f.Customer,purpose="gift",date=BusinessDate.Today,recipient="张工",address="现场",lines=new[]{new{productId=f.Product,specificationId=sku.Id,quantity=1}}}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new SemanticConfirmationModel(prepared.Proposal));
  await agent.SendAsync(prepared.Chat,Guid.NewGuid(),"我核对过这份赠送发货草稿了，请照此保存。");
  var confirmed=Assert.Single((await agent.GetAsync(prepared.Chat)).Proposals);Assert.Equal("confirmed",confirmed.State);Assert.Equal(prepared.Proposal.Id,confirmed.Id);
  using var savedParameters=JsonDocument.Parse(Assert.Single((await service.GetAsync(confirmed.ResultId!.Value)).Lines).ParameterSnapshot);
  Assert.Equal("路",Assert.Single(savedParameters.RootElement.EnumerateArray()).GetProperty("Unit").GetString());
 });
 [PostgreSqlFact] public Task Direct_shipment_without_order_permissions_prints_receives_and_returns()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  var grants=PermissionCatalog.All.Where(x=>x.Code.StartsWith("shipment.")).Select(x=>new Grant(x.Code,DataScope.Owner)).Concat([new("customer.view",DataScope.All),new("product.view",DataScope.All),new("template.use",DataScope.All)]).ToArray();
  var peer=await GroupUser(f,"standalone-shipper",grants.ToList());var user=new FixedUser(peer.Id);var service=new ShipmentService(user,f.Db);
  var sku=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));
  var draft=new ShipmentDraft{SourceKind="direct",Purpose="sample",CustomerId=f.Customer,Recipient="张工",Address="现场地址",Lines=[new(){ProductId=f.Product,SpecificationId=sku.Id,Quantity=3,Serials=["S-1","S-2"]}]};
  var key=Guid.NewGuid();await service.SaveAsync(draft,key);Assert.Equal(draft.Id,await service.SaveAsync(draft,key));
  var s=await service.GetAsync(draft.Id);Assert.Null(s.OrderId);Assert.Equal(peer.Id,s.OwnerId);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
  Assert.Single((await service.PageAsync(new(){SourceKind="direct",CustomerId=f.Customer})).Items);
  await new SigningPartyService(new FixedUser(f.User),f.Db).SaveAsync(new(){Label="主体",Default=true,Profile=new(){Name="测试公司"}},Guid.NewGuid());
  var renderer=new ControlledOfficeRenderer();var templates=new TemplateService(new FixedUser(f.User),f.Db,new OfficeTemplateInspector(),new ShipmentTemplateAnalyzer());var trial=new TemplateTrialService(new FixedUser(f.User),f.Db,renderer);
  var template=await DocumentPrintTests.Publish(templates,trial,"shipment","xlsx");
  var print=new DocumentPrintService(user,f.Db,renderer);var output=await print.GenerateAsync(new(new("shipment",s.Id),s.Version,template.PublishedId!.Value,Guid.NewGuid()));
  Assert.NotEmpty((await print.DownloadAsync(output,false)).Data);
  var snapshot=JsonDocument.Parse((await f.Sql.ExecuteScalarAsync<string>("SELECT snapshot_json FROM document_outputs WHERE id=@output",new{output}))!);
  Assert.Equal("",snapshot.RootElement.GetProperty("Fields").GetProperty("shipment.order_number").GetString());
  Assert.Equal("",snapshot.RootElement.GetProperty("Fields").GetProperty("shipment.order_title").GetString());
  Assert.Equal(SalesTitles.Create(s.CustomerName,s.Lines.Select(l=>new SalesLine{ProductName=l.ProductName,Position=l.Position}))+" · 送样",snapshot.RootElement.GetProperty("Fields").GetProperty("shipment.title").GetString());
  Assert.Equal("直接发货",snapshot.RootElement.GetProperty("Fields").GetProperty("shipment.source_type").GetString());
  Assert.Equal("送样",snapshot.RootElement.GetProperty("Fields").GetProperty("shipment.purpose").GetString());
  Assert.DoesNotContain("unit_price",snapshot.RootElement.ToString());
  await service.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today),"post");s=await service.GetAsync(s.Id);
  var files=new AttachmentService(user,f.Db);var file=await files.UploadAsync(new(new("shipment",s.Id),s.Version,Guid.NewGuid(),"签字回单","",false,true),"signed.pdf",new MemoryStream("%PDF-1.7 shipment receipt"u8.ToArray()));s=await service.GetAsync(s.Id);
  await service.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today,"张工",file),"receive");s=await service.GetAsync(s.Id);
  await new FulfillmentExceptionService(user,f.Db).ReturnAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today,"现场退回",new(){{s.Lines[0].Id,1}}));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM fulfillment_records WHERE kind='actual_return' AND order_id IS NULL"));
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM business_outbox WHERE event_type='order.reconcile'"));
  var all=await f.Db.RunAsync(db=>db.ActorAsync(f.User));var scoped=await f.Db.RunAsync(db=>db.ActorAsync(peer.Id));
  var outsider=await GroupUser(f,"standalone-outsider",[new("shipment.view",DataScope.Owner)]);var hidden=await f.Db.RunAsync(db=>db.ActorAsync(outsider.Id));
  var visible=await f.Db.RunAsync(db=>db.ShipmentPageAsync([all,scoped],new(){PageSize=1}));Assert.Equal(1,visible.Total);
  var invisible=await f.Db.RunAsync(db=>db.ShipmentPageAsync([all,hidden],new(){PageSize=1}));Assert.Equal(0,invisible.Total);Assert.Empty(invisible.Items);
  await Assert.ThrowsAsync<RuleViolation>(()=>new ShipmentService(new FixedUser(outsider.Id),f.Db).GetAsync(s.Id));
  await f.Db.RunAsync(async db=>{for(var i=0;i<20;i++){var e=await db.NextBusinessEventAsync();if(e is null)break;await db.ProcessBusinessEventAsync(e);}return true;});
  Assert.True(await f.Sql.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM business_notifications WHERE kind='shipment' AND user_id=@Id)",new{Id=peer.Id}));
  await f.Db.RunAsync(db=>db.InboxPageAsync(scoped,new(),false,false));
 });
 [PostgreSqlFact] public Task Standalone_sales_obey_contract_policy_and_source_cannot_be_relinked()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var service=new ShipmentService(new FixedUser(f.User),f.Db);var sku=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));
  var policy=await service.PolicyAsync();policy.RequireSignedContract=true;await service.SavePolicyAsync(policy,Guid.NewGuid());
  var d=new ShipmentDraft{SourceKind="direct",Purpose="sale",CustomerId=f.Customer,Recipient="张工",Address="现场",Lines=[new(){ProductId=f.Product,SpecificationId=sku.Id,Quantity=1}]};await service.SaveAsync(d,Guid.NewGuid());var s=await service.GetAsync(d.Id);
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>service.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today),"post"));Assert.Contains("合同签署",error.Message);
  var change=ShipmentService.Draft(s);change.SourceKind="loan";change.LoanId=Guid.NewGuid();await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(change,Guid.NewGuid()));
  change=ShipmentService.Draft(s);change.Purpose="loan";await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(change,Guid.NewGuid()));
  change=ShipmentService.Draft(s);change.Purpose="gift";await service.SaveAsync(change,Guid.NewGuid());s=await service.GetAsync(s.Id);await service.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today),"post");
  // 公司和来源约束在数据库也成立，不能靠空来源列绕过复合外键。
  await Assert.ThrowsAsync<PostgresException>(()=>f.Sql.ExecuteAsync("UPDATE shipment_items SET source_kind='order',order_id=NULL WHERE shipment_id=@Id",s));
  await Assert.ThrowsAsync<PostgresException>(()=>f.Sql.ExecuteAsync("UPDATE shipments SET source_kind='loan' WHERE id=@Id",s));
 });
 [PostgreSqlFact] public Task Loan_shipment_keeps_one_borrow_return_ledger_and_serial_source()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var user=new FixedUser(f.User);var loans=new LoanService(user,f.Db);var service=new ShipmentService(user,f.Db);
  var id=await loans.CreateAsync(new(){CustomerId=f.Customer,Reason="调试借用",Lines=[new(){ProductId=f.Product,Quantity=3,Serials=["L-1","L-2","L-3"]}]},Guid.NewGuid());var loan=await loans.GetAsync(id);
  ShipmentDraft Draft(decimal quantity)=>new(){SourceKind="loan",LoanId=id,Recipient="张工",Address="现场",Lines=[new(){LoanItemId=loan.Lines[0].Id,Quantity=quantity,Serials=["L-1"]}]};
  var bad=Draft(1);bad.Lines[0].Serials=["OTHER"];await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(bad,Guid.NewGuid()));
  var d=Draft(2);await service.SaveAsync(d,Guid.NewGuid());var s=await service.GetAsync(d.Id);Assert.Equal("{}",s.Lines[0].SpecificationJson);Assert.Null(s.Lines[0].SpecificationId);
  var edit=new LoanDraft{Id=id,Version=loan.Version,CustomerId=f.Customer,HandlerId=f.User,LoanDate=loan.LoanDate,DueDate=loan.DueDate.AddDays(3),Reason=loan.Reason,Lines=loan.Lines.Select(x=>new LoanLineDraft{Id=x.Id,ProductId=x.ProductId,Quantity=x.Quantity,Serials=x.Serials.Select(y=>y.Serial).ToList()}).ToList()};
  await loans.UpdateAsync(edit,Guid.NewGuid());loan=await loans.GetAsync(id);edit.Version=loan.Version;edit.Lines[0].Quantity=4;await Assert.ThrowsAsync<RuleViolation>(()=>loans.UpdateAsync(edit,Guid.NewGuid()));
  await service.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today),"post");s=await service.GetAsync(s.Id);
  Assert.Equal(3,(await loans.GetAsync(id)).Lines[0].Outstanding);
  await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(Draft(2),Guid.NewGuid()));
  await loans.ReturnAsync(new(id,loan.Version,Guid.NewGuid(),BusinessDate.Today,"还一台",new(){{loan.Lines[0].Id,1}}));loan=await loans.GetAsync(id);
  Assert.Equal(2,loan.Lines[0].Outstanding);Assert.Equal(2,(await service.LoanProgressAsync(id))[loan.Lines[0].Id]);
  await Assert.ThrowsAsync<RuleViolation>(()=>new FulfillmentExceptionService(user,f.Db).ReturnAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today,"不能双记",new(){{s.Lines[0].Id,1}})));
  var actions=await f.Db.RunAsync(async db=>await DocumentFlowService.GetAvailableActionsWithinAsync(db,await db.ActorAsync(f.User),new("shipment",s.Id)));Assert.DoesNotContain(actions,x=>x.Code=="return");
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM shipment_returns"));
  var actor=await f.Db.RunAsync(db=>db.ActorAsync(f.User));var deletion=await f.Db.RunAsync(db=>db.PreviewDeleteAsync(actor,"loan",[new(id,loan.Version)]));Assert.Contains("发货",Assert.Single(deletion).Reason);
 });
 [PostgreSqlFact] public Task Independent_shipment_tools_prepare_update_and_invalidate_legacy_payloads()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var sku=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));
  var direct=await PrepareSequence(f,("search_customers",new{search="AGENT-C"}),("search_sales_skus",new{search="AGENT-P",page=1,kind="goods",includePrices=false}),("prepare_shipment",new{sourceKind="direct",customerId=f.Customer,purpose="sample",date=BusinessDate.Today,recipient="张工",address="现场",lines=new[]{new{productId=f.Product,specificationId=sku.Id,quantity=2}}}));
  var id=await direct.Agent.ConfirmAsync(direct.Chat,direct.Proposal.Id,direct.Proposal.Hash);var ships=new ShipmentService(new FixedUser(f.User),f.Db);Assert.Null((await ships.GetAsync(id)).OrderId);
  var update=await PrepareSequence(f,("get_shipment",new{id}),("prepare_shipment_update",new{shipmentId=id,changes=new{carrier="顺丰",trackingNo="SF-TEST"}}));await update.Agent.ConfirmAsync(update.Chat,update.Proposal.Id,update.Proposal.Hash);Assert.Equal("SF-TEST",(await ships.GetAsync(id)).TrackingNo);
  var loanId=await new LoanService(new FixedUser(f.User),f.Db).CreateAsync(new(){CustomerId=f.Customer,Reason="客户借用",Lines=[new(){ProductId=f.Product,Quantity=2}]},Guid.NewGuid());var loan=await new LoanService(new FixedUser(f.User),f.Db).GetAsync(loanId);
  var linked=await PrepareSequence(f,("get_loan",new{id=loanId}),("prepare_shipment",new{sourceKind="loan",loanId,date=BusinessDate.Today,recipient="张工",address="现场",lines=new[]{new{loanItemId=loan.Lines[0].Id,quantity=1}}}));var linkedId=await linked.Agent.ConfirmAsync(linked.Chat,linked.Proposal.Id,linked.Proposal.Hash);Assert.Equal(loanId,(await ships.GetAsync(linkedId)).LoanId);
  var old=await PrepareSequence(f,("search_customers",new{search="AGENT-C"}),("search_sales_skus",new{search="AGENT-P",page=1}),("prepare_shipment",new{sourceKind="direct",customerId=f.Customer,purpose="gift",date=BusinessDate.Today,recipient="张工",address="现场",lines=new[]{new{productId=f.Product,specificationId=sku.Id,quantity=1}}}));
  await f.Sql.ExecuteAsync("UPDATE agent_proposals SET payload_json=(payload_json::jsonb-'Lines')::text WHERE id=@Id",new{old.Proposal.Id});
  await Assert.ThrowsAsync<RuleViolation>(()=>old.Agent.ConfirmAsync(old.Chat,old.Proposal.Id,old.Proposal.Hash));Assert.Equal("superseded",(await old.Agent.GetAsync(old.Chat)).Proposals.Single().State);
 });
 // 同一提案先登记借用，再以真实结果 ID 建发货；预览不能写入两套台账。
 [PostgreSqlFact] public Task Loan_and_shipment_operations_share_source_ids_and_confirm_atomically()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  object Ref(string key)=>new Dictionary<string,string>{{"$ref",key}};
  var input=new{steps=new object[]{
   new{key="loan",tool="prepare_loan",arguments=new{customerId=f.Customer,loanDate=BusinessDate.Today,dueDate=BusinessDate.Today.AddDays(7),reason="现场调试借用",borrower="张工",lines=new[]{new{productId=f.Product,quantity=2,serials=new[]{"COMBO-1"}}}}},
   new{key="shipment",tool="prepare_shipment",arguments=new{sourceKind="loan",loanId=Ref("loan.id"),date=BusinessDate.Today,recipient="张工",address="现场地址",lines=new[]{new{loanItemId=Ref("loan.lines.0.id"),quantity=2,serials=new[]{"COMBO-1"}}}}}
  }};
  var flow=await PrepareSequence(f,("search_customers",new{search="AGENT-C"}),("search_products",new{search="AGENT-P"}),("prepare_operations",input));
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM loans"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM shipments"));
  var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(flow.Proposal.PayloadJson)!;Assert.Equal(new[]{"loan"},plan.Steps[1].DependsOn);
  await flow.Agent.ConfirmAsync(flow.Chat,flow.Proposal.Id,flow.Proposal.Hash);
  var loans=new LoanService(new FixedUser(f.User),f.Db);var shipments=new ShipmentService(new FixedUser(f.User),f.Db);
  var s=Assert.Single((await shipments.PageAsync(new())).Items);s=await shipments.GetAsync(s.Id);var loan=await loans.GetAsync(s.LoanId!.Value);
  Assert.Equal(loan.Lines[0].Id,s.Lines[0].LoanItemId);Assert.Equal("COMBO-1",Assert.Single(s.Lines[0].Serials).Serial);
  Assert.Equal(2,loan.Lines[0].Outstanding);Assert.Equal("draft",s.Status);Assert.Null(s.OrderId);
 });
 [PostgreSqlFact] public Task Loan_shipment_confirmation_serializes_quantity_checks_and_cleanup_tracks_direct_sources()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var user=new FixedUser(f.User);var loans=new LoanService(user,f.Db);var service=new ShipmentService(user,f.Db);
  var id=await loans.CreateAsync(new(){CustomerId=f.Customer,Reason="并发发货",Lines=[new(){ProductId=f.Product,Quantity=2}]},Guid.NewGuid());var loan=await loans.GetAsync(id);
  async Task<Shipment> Save(){var d=new ShipmentDraft{SourceKind="loan",LoanId=id,Recipient="张工",Address="现场",Lines=[new(){LoanItemId=loan.Lines[0].Id,Quantity=2}]};await service.SaveAsync(d,Guid.NewGuid());return await service.GetAsync(d.Id);}
  var one=await Save();var two=await Save();
  async Task<bool> Post(Shipment s){try{await service.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today),"post");return true;}catch(RuleViolation){return false;}}
  var results=await Task.WhenAll(Post(one),Post(two));Assert.Single(results,x=>x);Assert.Equal(2,(await service.LoanProgressAsync(id))[loan.Lines[0].Id]);
  // 直接发货也须阻止删除其客户、产品；草稿本身可以清理。
  var sku=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));var direct=new ShipmentDraft{SourceKind="direct",CustomerId=f.Customer,Purpose="sample",Recipient="张工",Address="现场",Lines=[new(){ProductId=f.Product,SpecificationId=sku.Id,Quantity=1}]};await service.SaveAsync(direct,Guid.NewGuid());
  await f.Db.RunAsync(async db=>{var a=await db.ActorAsync(f.User);var draft=await db.ShipmentAsync(a.CompanyId,direct.Id);var customer=await db.CustomerAsync(a.CompanyId,f.Customer);var product=await db.ProductAsync(a.CompanyId,f.Product,false);
   Assert.Equal("deactivate",Assert.Single(await db.PreviewDeleteAsync(a,"customer",[new(f.Customer,customer!.Version)])).Action);
   Assert.Equal("deactivate",Assert.Single(await db.PreviewDeleteAsync(a,"product",[new(f.Product,product!.Version)])).Action);
   Assert.True(Assert.Single(await db.PreviewDeleteAsync(a,"shipment",[new(direct.Id,draft!.Version)])).Allowed);return true;});
 });
 [PostgreSqlFact] public Task Shipment_source_upgrade_preserves_existing_order_snapshot_and_quantity()=>DbUpMigrationTests.InPreviousDatabase(async cs=>
 {
  await using var f=await Setup(cs);var user=new FixedUser(f.User);var sales=new SalesService(user,f.Db);var ships=new ShipmentService(user,f.Db);
  var order=new OrderDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=5,UnitPrice=100}]};await sales.SaveDirectOrderAsync(order,Guid.NewGuid());var o=await sales.OrderAsync(order.Id);await sales.ConfirmAsync(new(o.Id,o.Version,Guid.NewGuid()));
  var draft=new ShipmentDraft{OrderId=o.Id,Recipient="张工",Address="升级地址",AddressReason="测试",Lines=[new(){OrderItemId=o.Lines[0].Id,Quantity=2,Serials=["UPGRADE-SN"]}]};await ships.SaveAsync(draft,Guid.NewGuid());var before=await ships.GetAsync(draft.Id);await ships.ActAsync(new(before.Id,before.Version,Guid.NewGuid(),BusinessDate.Today),"post");before=await ships.GetAsync(before.Id);
  // 回退这次新增结构，保留原有业务数据和 DbUp 基线记录，模拟覆盖升级。
  await f.Sql.ExecuteAsync("""
   ALTER TABLE shipment_items DROP COLUMN source_kind CASCADE,DROP COLUMN loan_id CASCADE,DROP COLUMN loan_item_id CASCADE,DROP COLUMN product_id CASCADE,DROP COLUMN specification_id CASCADE;
   ALTER TABLE shipments DROP CONSTRAINT shipments_customer_fk;
   ALTER TABLE shipments DROP COLUMN source_kind CASCADE,DROP COLUMN loan_id CASCADE,DROP COLUMN loan_number CASCADE,DROP COLUMN purpose CASCADE,DROP COLUMN owner_id CASCADE;
   ALTER TABLE loans DROP CONSTRAINT loans_company_customer_key;
   ALTER TABLE loan_items DROP CONSTRAINT loan_items_product_key;
   ALTER TABLE order_items DROP CONSTRAINT order_items_product_key;
   ALTER TABLE product_specifications DROP CONSTRAINT product_specifications_product_key;
   ALTER TABLE shipment_items ALTER COLUMN order_id SET NOT NULL,ALTER COLUMN order_item_id SET NOT NULL;
   ALTER TABLE shipments ALTER COLUMN order_id SET NOT NULL;
   ALTER TABLE fulfillment_records ALTER COLUMN order_id SET NOT NULL;
   DELETE FROM schemaversions WHERE scriptname LIKE '%20261024_001_shipment_sources.sql';
   """);
  await f.Db.MigrateAsync();await f.Db.MigrateAsync();var after=await ships.GetAsync(before.Id);
  Assert.Equal("order",after.SourceKind);Assert.Equal(before.OwnerId,after.OwnerId);Assert.Equal(before.Number,after.Number);Assert.Equal(before.Version,after.Version);Assert.Equal(before.Lines[0].Id,after.Lines[0].Id);Assert.Equal(before.Lines[0].SpecificationJson,after.Lines[0].SpecificationJson);Assert.Equal(before.Lines[0].ProductId,after.Lines[0].ProductId);Assert.Equal("UPGRADE-SN",after.Lines[0].Serials[0].Serial);Assert.Equal(2,(await sales.OrderAsync(o.Id)).Lines[0].ShippedQuantity);
 });
 sealed class ShipmentTemplateAnalyzer:ITemplateAnalyzer{public Task<TemplateAnalysisResult> AnalyzeAsync(TemplateAnalysisSnapshot snapshot,CancellationToken token)=>Task.FromResult(new TemplateAnalysisResult(null));}
}
