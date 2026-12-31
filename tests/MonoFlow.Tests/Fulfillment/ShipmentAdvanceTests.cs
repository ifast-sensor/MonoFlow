using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Npgsql;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 static async Task<Shipment> AdvanceDraft(Fixture f,decimal quantity=1)
 {
  var service=new ShipmentService(new FixedUser(f.User),f.Db);var sku=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));
  var draft=new ShipmentDraft{SourceKind="direct",Purpose="sale",CustomerId=f.Customer,Recipient="现场收货人",Phone="123",Address="客户指定现场",Lines=[new(){ProductId=f.Product,SpecificationId=sku.Id,Quantity=quantity}]};
  await service.SaveAsync(draft,Guid.NewGuid());return await service.GetAsync(draft.Id);
 }
 static async Task<SalesDocument> AdvanceOrder(Fixture f,decimal quantity=5,Guid? customer=null)
 {
  var sales=new SalesService(new FixedUser(f.User),f.Db);var draft=new OrderDraft{CustomerId=customer??f.Customer,Lines=[new(){ProductId=f.Product,Quantity=quantity,UnitPrice=100}]};
  await sales.SaveDirectOrderAsync(draft,Guid.NewGuid());var order=await sales.OrderAsync(draft.Id);await sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));return await sales.OrderAsync(order.Id);
 }
 [PostgreSqlFact]public Task Advance_release_is_scoped_permission_checked_and_invalidated_by_draft_changes()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=new ShipmentService(new FixedUser(f.User),f.Db);await service.SavePolicyAsync(new(){Version=(await service.PolicyAsync()).Version,RequireSignedContract=true},Guid.NewGuid());var s=await AdvanceDraft(f);
  await Assert.ThrowsAsync<RuleViolation>(()=>service.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today),"post"));
  var peer=await GroupUser(f,"cannot-release",PermissionCatalog.All.Where(p=>p.Code!="shipment.release").Select(p=>new Grant(p.Code,DataScope.All)).ToList());
  await Assert.ThrowsAsync<RuleViolation>(()=>new ShipmentService(new FixedUser(peer.Id),f.Db).ReleaseBeforeOrderAsync(new(s.Id,s.Version,"待订单",Guid.NewGuid())));
  var cmd=new ShipmentAdvanceRelease(s.Id,s.Version,"客户要求先发，订单后补",Guid.NewGuid());await service.ReleaseBeforeOrderAsync(cmd);await service.ReleaseBeforeOrderAsync(cmd);s=await service.GetAsync(s.Id);Assert.True(s.AdvanceApproved);
  var draft=ShipmentService.Draft(s);draft.TrackingNo="SF1";await service.SaveAsync(draft,Guid.NewGuid());s=await service.GetAsync(s.Id);Assert.False(s.AdvanceApproved);
  await Assert.ThrowsAsync<RuleViolation>(()=>service.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today),"post"));
  await service.ReleaseBeforeOrderAsync(new(s.Id,s.Version,"修改物流后再次核对",Guid.NewGuid()));s=await service.GetAsync(s.Id);await service.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today),"post");Assert.Equal("sale",(await service.GetAsync(s.Id)).Purpose);
 });
 [PostgreSqlFact]public Task Concurrent_links_cannot_exceed_remaining_quantity()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=new ShipmentService(new FixedUser(f.User),f.Db);var batches=new List<Shipment>();
  for(var i=0;i<2;i++){var s=await AdvanceDraft(f,2);await service.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today),"post");batches.Add(await service.GetAsync(s.Id));}
  var order=await AdvanceOrder(f,3);
  async Task<bool> Link(Shipment s){try{await service.LinkOrderAsync(new(s.Id,s.Version,order.Id,order.Version,new(){{s.Lines[0].Id,order.Lines[0].Id}},"并发后补订单",Guid.NewGuid()));return true;}catch(RuleViolation){return false;}}
  Assert.Single(await Task.WhenAll(batches.Select(Link)),x=>x);Assert.Equal(2,(await service.ProgressAsync(order.Id)).Lines[0].ShippedQuantity);
 });
 [PostgreSqlFact]public Task Advance_schema_upgrade_preserves_legacy_sources_and_is_repeatable() =>DbUpMigrationTests.InEmptyDatabase(async cs=>{
  // 从仍带单订单外键的基线开始。合并发货迁移在先行发货之后才会移除该约束。
  await DbUpMigrationTests.InitializePreviousBaselineAsync(cs);
  await using var db=new Database(cs);await db.BootstrapAsync("admin","管理员","long-test-password");
  await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();
  var user=await sql.QuerySingleAsync<Guid>("SELECT id FROM users WHERE login='admin'");
  var id=Guid.NewGuid();
  await sql.ExecuteAsync("""
   ALTER TABLE shipments DROP COLUMN original_source_kind, DROP COLUMN advance_reason, DROP COLUMN advance_approved_by CASCADE,
    DROP COLUMN advance_approved_at, DROP COLUMN advance_approved_version;
   INSERT INTO customers(id,company_id,owner_id,code,name,created_by,updated_by)
    SELECT @customer,company_id,id,'LEGACY','老客户',id,id FROM users WHERE id=@user;
   INSERT INTO shipments(id,company_id,owner_id,customer_id,number,numbering_date,document_date,source_kind,purpose,
    recipient,phone,address,address_reason,carrier,tracking_no,created_by,updated_by,customer_name,order_number)
    SELECT @id,company_id,id,@customer,'DN-LEGACY',current_date,current_date,'direct','sale',
     '现场收货人','123','客户指定现场','','','',id,id,'老客户','' FROM users WHERE id=@user;
   """,new{id,user,customer=Guid.NewGuid()});
  await db.MigrateAsync();await db.MigrateAsync();
  var upgraded=await new ShipmentService(new FixedUser(user),db).GetAsync(id);
  Assert.Equal("direct",upgraded.OriginalSourceKind);Assert.Equal("DN-LEGACY",upgraded.Number);
  Assert.Equal("客户指定现场",upgraded.Address);Assert.False(upgraded.AdvanceApproved);
  Assert.False(await sql.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT FROM pg_constraint WHERE conrelid='shipment_items'::regclass AND conname='shipment_items_company_id_shipment_id_order_id_fkey')"));
 });
 [PostgreSqlFact]public Task Linking_existing_sales_shipment_preserves_snapshots_and_counts_once_with_corrections()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=new ShipmentService(new FixedUser(f.User),f.Db);var s=await AdvanceDraft(f,3);await service.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today),"post");s=await service.GetAsync(s.Id);
  await service.CorrectAsync(new(s.Id,s.Version,Guid.NewGuid(),"一件误确认未发出",true,new(){{s.Lines[0].Id,1}}));s=await service.GetAsync(s.Id);var order=await AdvanceOrder(f);var before=s;
  var cmd=new ShipmentOrderLink(s.Id,s.Version,order.Id,order.Version,new(){{s.Lines[0].Id,order.Lines[0].Id}},"后补正式订单",Guid.NewGuid());await service.LinkOrderAsync(cmd);await service.LinkOrderAsync(cmd);
  s=await service.GetAsync(s.Id);Assert.Equal("direct",s.OriginalSourceKind);Assert.Equal(order.Id,s.OrderId);Assert.Equal(before.Number,s.Number);Assert.Equal(before.ShippedDate,s.ShippedDate);Assert.Equal(before.Address,s.Address);Assert.Equal(before.Recipient,s.Recipient);Assert.Equal(1,s.Lines[0].Corrected);
  Assert.Equal(2,(await service.ProgressAsync(order.Id)).Lines[0].ShippedQuantity);Assert.Equal(3,(await service.ProgressAsync(order.Id)).Lines[0].RemainingQuantity);
  Assert.Single((await service.PageAsync(new(){OrderId=order.Id})).Items);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM fulfillment_records WHERE kind='shipment_link'"));
  await Assert.ThrowsAsync<RuleViolation>(()=>service.LinkOrderAsync(cmd with{Key=Guid.NewGuid(),Version=s.Version}));
 });
 [PostgreSqlFact]public Task Linking_rejects_wrong_customer_overquantity_and_unreadable_orders_without_partial_writes()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=new ShipmentService(new FixedUser(f.User),f.Db);var s=await AdvanceDraft(f,3);await service.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today),"post");s=await service.GetAsync(s.Id);var order=await AdvanceOrder(f,2);
  var cmd=new ShipmentOrderLink(s.Id,s.Version,order.Id,order.Version,new(){{s.Lines[0].Id,order.Lines[0].Id}},"后补订单",Guid.NewGuid());await Assert.ThrowsAsync<RuleViolation>(()=>service.LinkOrderAsync(cmd));
  var other=new Customer{Code="OTHER-ADVANCE",Name="其他客户"};await f.Workspace.SaveCustomerAsync(other);var wrongCustomer=await AdvanceOrder(f,5,other.Id);await Assert.ThrowsAsync<RuleViolation>(()=>service.LinkOrderAsync(cmd with{OrderId=wrongCustomer.Id,OrderVersion=wrongCustomer.Version,Lines=new(){{s.Lines[0].Id,wrongCustomer.Lines[0].Id}},Key=Guid.NewGuid()}));
  var peer=await GroupUser(f,"cannot-link-order",PermissionCatalog.All.Where(p=>p.Code!="order.view").Select(p=>new Grant(p.Code,DataScope.All)).ToList());await Assert.ThrowsAsync<RuleViolation>(()=>new ShipmentService(new FixedUser(peer.Id),f.Db).LinkOrderAsync(cmd));
  Assert.Null((await service.GetAsync(s.Id)).OrderId);Assert.Equal(0,(await service.ProgressAsync(order.Id)).Lines[0].ShippedQuantity);
 });
 [PostgreSqlFact]
 public Task Shipment_overage_proposal_requires_human_approval_including_inside_a_group()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  await SetRequestLimit(f,60);
  var order=await AdvanceOrder(f,5);
  var service=new ShipmentService(new FixedUser(f.User),f.Db);
  var draft=new ShipmentDraft{OrderId=order.Id,Recipient="现场收货人",Address="现场仓库",AddressReason="客户指定现场",
   OverageReason="客户要求增加备件",Lines=[new(){OrderItemId=order.Lines[0].Id,Quantity=7}]};
  await service.SaveAsync(draft,Guid.NewGuid());
  var release=await PrepareSequence(f,("get_shipment",new{id=draft.Id}),("prepare_shipment_follow_up",
   new{shipmentId=draft.Id,action="release_overage",reason=(string?)null,orderId=(Guid?)null,lines=Array.Empty<object>()}));
  var p=release.Proposal;
  Assert.Equal("overage_release",p.Operation);
  Assert.True(AgentService.RequiresAdjustmentConfirmation(p));
  var group=new AgentOperationsPlan([new("approve","prepare_shipment_follow_up",[],p,draft.Id,0)]);
  Assert.True(AgentService.RequiresAdjustmentConfirmation(new(){Kind="operations",PayloadJson=System.Text.Json.JsonSerializer.Serialize(group)}));
  var preview=System.Text.Json.JsonSerializer.Deserialize<AgentMaintenancePreview>(p.PreviewJson)!;
  Assert.Equal(draft.OverageReason,preview.After.GetProperty("overageReason").GetString());
  var line=Assert.Single(preview.After.GetProperty("lines").EnumerateArray());
  Assert.Equal(order.Number,line.GetProperty("orderNumber").GetString());
  Assert.Equal(2,line.GetProperty("excess").GetDecimal());
  Assert.Null((await service.GetAsync(draft.Id)).OverageApprovedVersion);
  await release.Agent.ConfirmAsync(release.Chat,p.Id,p.Hash);
  var saved=await service.GetAsync(draft.Id);
  Assert.Equal(saved.Version,saved.OverageApprovedVersion);
  Assert.Equal("draft",saved.Status);
 });
 [PostgreSqlFact]public Task Xiaoyi_advance_release_and_order_link_share_services_and_confirmation_checks()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await SetRequestLimit(f,60);var service=new ShipmentService(new FixedUser(f.User),f.Db);await service.SavePolicyAsync(new(){Version=(await service.PolicyAsync()).Version,RequireSignedContract=true},Guid.NewGuid());var s=await AdvanceDraft(f);
  var release=await PrepareSequence(f,("get_shipment",new{id=s.Id}),("prepare_shipment_follow_up",new{shipmentId=s.Id,action="release",reason="客户授权先发后补订单",orderId=(Guid?)null,lines=Array.Empty<object>()}));
  Assert.False((await service.GetAsync(s.Id)).AdvanceApproved);await release.Agent.ConfirmAsync(release.Chat,release.Proposal.Id,release.Proposal.Hash);s=await service.GetAsync(s.Id);Assert.True(s.AdvanceApproved);
  await service.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today),"post");s=await service.GetAsync(s.Id);var order=await AdvanceOrder(f);
  var link=await PrepareSequence(f,("get_shipment",new{id=s.Id}),("get_order",new{id=order.Id}),("prepare_shipment_follow_up",new{shipmentId=s.Id,action="link_order",reason="正式订单已到",orderId=(Guid?)order.Id,lines=new[]{new{shipmentLineId=s.Lines[0].Id,orderLineId=order.Lines[0].Id}}}));
  Assert.Null((await service.GetAsync(s.Id)).OrderId);await link.Agent.ConfirmAsync(link.Chat,link.Proposal.Id,link.Proposal.Hash);Assert.Equal(1,(await service.ProgressAsync(order.Id)).Lines[0].ShippedQuantity);
 });
}
