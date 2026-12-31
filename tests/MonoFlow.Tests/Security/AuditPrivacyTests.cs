using System.Text.Json;
using Dapper;
using Npgsql;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed class AuditPrivacyTests
{
 const string Secret="PRIVATE_PRICE_98765";
 [Theory]
 [InlineData("record","登记合同回款")]
 [InlineData("opening","确认合同历史已收金额")]
 [InlineData("reverse","冲销合同回款")]
 [InlineData("settle","复核合同结清")]
 public void Contract_receipt_audit_names_the_action_without_exposing_details(string operation,string label)
 {
  var action="contract.receipt."+operation;
  Assert.Equal(label,AuditSummaries.Label(action));
  var safe=AuditSummaries.Create(action,JsonSerializer.Serialize(new{Amount=12345,Note=Secret}));
  using var projection=JsonDocument.Parse(safe);
  Assert.Equal(label,projection.RootElement.GetProperty("summary").GetString());
  Assert.DoesNotContain(Secret,safe);Assert.DoesNotContain("12345",safe);
 }
 [Fact]public void Public_audit_projection_uses_typed_allowlists_and_fails_closed()
 {
  var owner=Guid.NewGuid();var member=Guid.NewGuid();var file=Guid.NewGuid();
  var input=JsonSerializer.Serialize(new{before=new{owner,collaborators=new[]{member.ToString(),Secret},reason=Secret},after=new{owner=Secret,members=new[]{member.ToString()},price=Secret},file=file.ToString(),Name=Secret,Description=Secret,Reason=Secret,version=Secret,unknown=Secret,summary=Secret});
  foreach(var action in new[]{"customer.collaboration","quotation.share","order.share","contract.share","order.delivery.assign","order.close","contract.cancel","workitem.create","workitem.complete","shipment.correct","shipment.overage.release","shipment.overage.post","contract.attachment.upload","shipment.attachment.remove","future.event"})
  {var projection=AuditSummaries.Create(action,input);Assert.DoesNotContain(Secret,projection);Assert.DoesNotContain("Description",projection);Assert.DoesNotContain("unknown",projection);Assert.Contains("summary",projection);}
  Assert.Equal("批准订单超发",JsonDocument.Parse(AuditSummaries.Create("shipment.overage.release",input)).RootElement.GetProperty("summary").GetString());
  Assert.Equal("确认超发出库",JsonDocument.Parse(AuditSummaries.Create("shipment.overage.post",input)).RootElement.GetProperty("summary").GetString());
  var relation=JsonDocument.Parse(AuditSummaries.Create("customer.collaboration",input)).RootElement;Assert.Equal(owner,relation.GetProperty("before").GetProperty("owner").GetGuid());Assert.Single(relation.GetProperty("before").GetProperty("collaborators").EnumerateArray());Assert.False(relation.GetProperty("after").TryGetProperty("owner",out _));
  foreach(var raw in new[]{Secret,"{broken "+Secret,"[\""+Secret+"\"]",new string('x',70000)+Secret,"{\"version\":999999999999999999999999999999999}"})Assert.DoesNotContain(Secret,AuditSummaries.Create("order.close",raw));
  Assert.Equal("操作已记录",JsonDocument.Parse(AuditSummaries.Create("future.event",input)).RootElement.GetProperty("summary").GetString());
 }
 [PostgreSqlFact]public async Task New_and_legacy_audit_feed_never_returns_business_text_and_preserves_original_evidence()
 {
  var name="monoflow_test_"+Guid.NewGuid().ToString("N");await using var root=new NpgsqlConnection(Environment.GetEnvironmentVariable("MONOFLOW_TEST_ADMIN"));await root.OpenAsync();await root.ExecuteAsync($"CREATE DATABASE {name}");var cs=new NpgsqlConnectionStringBuilder(root.ConnectionString){Database=name,Pooling=false}.ConnectionString;
  try{
   await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();var id=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users WHERE login='admin'");var ws=new WorkspaceService(new FixedUser(id),db);var a=await ws.MeAsync();
   // Writers without a safe projection must remain private across repeated startup.
   var legacyId=await sql.ExecuteScalarAsync<long>("INSERT INTO audit_log(company_id,actor_id,action,resource_id,details) VALUES(@CompanyId,@Id,'contract.attachment.upload',@Id,@raw) RETURNING id",new{a.CompanyId,a.Id,raw="{malformed legacy "+Secret});
   var original=await sql.ExecuteScalarAsync<string>("SELECT md5(string_agg(to_jsonb(x)::text,chr(10) ORDER BY id)) FROM audit_log x");
   await db.MigrateAsync();await db.MigrateAsync();
   var preserved=await sql.ExecuteScalarAsync<string>("SELECT md5(string_agg(to_jsonb(x)::text,chr(10) ORDER BY id)) FROM audit_log x");Assert.Equal(original,preserved);
   Assert.Equal("{malformed legacy "+Secret,await sql.ExecuteScalarAsync<string>("SELECT details FROM audit_log WHERE id=@legacyId",new{legacyId}));Assert.Equal(0,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE id=@legacyId AND safe_details IS NOT NULL",new{legacyId}));
   var role=new RoleInfo{Name="验收全权",Grants=PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToList()};await ws.SaveRoleAsync(role);var admin=(await ws.UsersAsync()).Single();await ws.SaveUserAsync(new(){Id=id,Login=admin.Login,Name=admin.Name,Version=admin.Version,Roles=admin.Roles.Append(role.Id).ToArray()});
   var auditRole=new RoleInfo{Name="只审计 "+Secret,Grants=[new("system.audit",DataScope.All)]};await ws.SaveRoleAsync(auditRole);var auditor=new UserEdit{Login="auditor",Name="审计员",Password="long-test-password",Roles=[auditRole.Id]};await ws.SaveUserAsync(auditor);var audit=new WorkspaceService(new FixedUser(auditor.Id),db);
   var category=new Category{Name="仪器"};await ws.SaveCategoryAsync(category);var product=new Product{Code="P1",Name="测试仪",CategoryId=category.Id};await ws.SaveProductAsync(product);await ws.SetDefaultSkuPricesAsync(product.Id,1,[new(){UnitPrice=100}]);var customer=new Customer{Code="C1",Name="客户",Addresses=[new(){Label="工厂",Recipient="王工",Line="上海路 1 号",DefaultShipping=true}]};await ws.SaveCustomerAsync(customer);
   var c=await ws.CustomerAsync(customer.Id);await ws.SaveCollaborationAsync(new(){CustomerId=c.Id,Version=c.Version,OwnerId=id,Collaborators=[auditor.Id],Reason=Secret});
   var sales=new SalesService(new FixedUser(id),db);var ship=new ShipmentService(new FixedUser(id),db);var contracts=new ContractService(new FixedUser(id),db);var attachments=new AttachmentService(new FixedUser(id),db);
   var draft=new OrderDraft{CustomerId=customer.Id,Lines=[new(){ProductId=product.Id,Quantity=2,UnitPrice=100,DeliveryDate=BusinessDate.Today}]};await sales.SaveDirectOrderAsync(draft,Guid.NewGuid());var o=await sales.OrderAsync(draft.Id);await sales.ConfirmAsync(new(o.Id,o.Version,Guid.NewGuid()));o=await sales.OrderAsync(o.Id);await ship.AssignAsync(new(o.Id,o.Version,Guid.NewGuid(),[id],Secret));
   var contractDraft=new ContractDraft{OrderId=o.Id,Title="采购合同",Terms=Secret,Payments=[new(){Label="全款",Amount=200}]};await contracts.SaveAsync(contractDraft,Guid.NewGuid());var contract=await contracts.GetAsync(contractDraft.Id);var target=new AttachmentTarget("contract",contract.Id);
   var uploaded=await attachments.UploadAsync(new(target,contract.Version,Guid.NewGuid(),"合同正文",Secret,true,true),Secret+".pdf",new MemoryStream("%PDF-1.7\n%%EOF"u8.ToArray()));contract=await contracts.GetAsync(contract.Id);
   await Assert.ThrowsAsync<RuleViolation>(()=>new AttachmentService(new FixedUser(auditor.Id),db).ListAsync(target));Assert.Equal(Secret,(await attachments.ListAsync(target)).Single().Description);
   await attachments.RemoveAsync(new(uploaded,contract.Version,Guid.NewGuid(),Secret));
   var sd=new ShipmentDraft{OrderId=o.Id,Recipient=o.Recipient,Address=o.ShippingAddress,Phone=o.Phone,Lines=[new(){OrderItemId=o.Lines[0].Id,Quantity=1}]};await ship.SaveAsync(sd,Guid.NewGuid());var shipment=await ship.GetAsync(sd.Id);
   var shipmentTarget=new AttachmentTarget("shipment",shipment.Id);await attachments.UploadAsync(new(shipmentTarget,shipment.Version,Guid.NewGuid(),"其他",Secret,true,true),Secret+".pdf",new MemoryStream("%PDF-1.7\n%%EOF"u8.ToArray()));shipment=await ship.GetAsync(shipment.Id);
   await ship.ActAsync(new(shipment.Id,shipment.Version,Guid.NewGuid(),BusinessDate.Today),"post");shipment=await ship.GetAsync(shipment.Id);await ship.CorrectAsync(new(shipment.Id,shipment.Version,Guid.NewGuid(),Secret,true,new(){{shipment.Lines[0].Id,1}}));
   var rows=await audit.AuditAsync();Assert.Contains(rows,r=>r.LegacyDetails&&r.Details==AuditSummaries.Legacy);Assert.Contains(rows,r=>r.Action=="order.delivery.assign"&&r.Details.Contains("before")&&r.Details.Contains("after"));Assert.Contains(rows,r=>r.Action=="shipment.correct");Assert.All(rows,r=>Assert.DoesNotContain(Secret,r.Details));Assert.All(await ws.AuditAsync(),r=>Assert.DoesNotContain(Secret,r.Details));
   Assert.True(await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE details LIKE @pattern",new{pattern="%"+Secret+"%"})>0);Assert.Equal(0,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE safe_details LIKE @pattern",new{pattern="%"+Secret+"%"}));
   Assert.Equal(0,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE id<>@legacyId AND action IN ('contract.attachment.upload','contract.attachment.remove','shipment.attachment.upload') AND details LIKE @pattern",new{legacyId,pattern="%"+Secret+"%"}));
   // A future writer that does not supply a public projection is also hidden, irrespective of its action name.
   await sql.ExecuteAsync("INSERT INTO audit_log(company_id,actor_id,action,resource_id,details) VALUES(@CompanyId,@Id,'future.event',@Id,@raw)",new{a.CompanyId,a.Id,raw=Secret});Assert.Equal(AuditSummaries.Legacy,(await audit.AuditAsync()).Single(r=>r.Action=="future.event").Details);
   var company=Guid.NewGuid();var foreign=Guid.NewGuid();await sql.ExecuteAsync("INSERT INTO companies VALUES(@company,'foreign'); INSERT INTO users(id,company_id,login,name,password_hash) VALUES(@foreign,@company,'other','外部','unused'); INSERT INTO audit_log(company_id,actor_id,action,details,safe_details) VALUES(@company,@foreign,'foreign.event',@raw,'foreign summary')",new{company,foreign,raw=Secret});Assert.DoesNotContain(await audit.AuditAsync(),r=>r.Action=="foreign.event");
   auditRole=(await ws.RolesAsync()).Single(r=>r.Id==auditRole.Id);auditRole.Grants=[];await ws.SaveRoleAsync(auditRole);await Assert.ThrowsAsync<RuleViolation>(()=>audit.AuditAsync());
   // A business amount grant never implies permission to read the audit feed.
   auditRole=(await ws.RolesAsync()).Single(r=>r.Id==auditRole.Id);auditRole.Grants=[new("order.amount.read",DataScope.All)];await ws.SaveRoleAsync(auditRole);await Assert.ThrowsAsync<RuleViolation>(()=>audit.AuditAsync());
  }finally{NpgsqlConnection.ClearAllPools();if(!TestDatabaseRetention.Enabled)await root.ExecuteAsync($"DROP DATABASE {name} WITH (FORCE)");}
 }
}
