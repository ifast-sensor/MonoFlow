using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Document_correction_dates_preserve_numbers_fulfillment_files_and_require_only_scoped_correction_permission()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var family=await CorrectionFamily(f);var date=BusinessDate.Today.AddYears(-1);
  foreach(var kind in new[]{"order","contract","shipment"}){
   var id=kind=="order"?family.Order.Id:kind=="contract"?family.Contract.Id:family.Shipment.Id;
   var grants=new List<Grant>{new(kind+".view",DataScope.All),new(DocumentCorrectionService.Permission(kind),DataScope.All)};if(kind=="shipment")grants.Add(new("order.view",DataScope.All));
   var user=await GroupUser(f,"date-"+kind,grants);
   var service=new DocumentCorrectionService(new FixedUser(user.Id),f.Db);var doc=await service.GetAsync(kind,id);Assert.All(doc.Lines,l=>Assert.Null(l.BeforeCommercial));
   var input=new DocumentCorrectionInput{Kind=kind,Id=id,Version=doc.Version,Date=date,Reason="原单业务日期录错"};var preview=await service.PreviewAsync(input);Assert.Empty(Assert.Single(preview.Documents).Lines);
   var key=Guid.NewGuid();await service.SaveAsync(input,preview,key);await service.SaveAsync(input,preview,key);var saved=await service.GetAsync(kind,id);
   Assert.Equal(doc.Number,saved.Number);Assert.Equal(date,saved.Date);Assert.Equal(doc.Version+1,saved.Version);Assert.Equal(doc.Status,saved.Status);
  }
  var contract=await new ContractService(new FixedUser(f.User),f.Db).GetAsync(family.Contract.Id);Assert.Equal(family.Contract.SignedDate,contract.SignedDate);Assert.Equal(family.Contract.SignedFileId,contract.SignedFileId);
  var shipment=await new ShipmentService(new FixedUser(f.User),f.Db).GetAsync(family.Shipment.Id);Assert.Equal(family.Shipment.ShippedDate,shipment.ShippedDate);Assert.Equal(family.Shipment.ReceivedDate,shipment.ReceivedDate);
  Assert.Equal(family.Order.Lines[0].ShippedQuantity,(await new SalesService(new FixedUser(f.User),f.Db).OrderAsync(family.Order.Id)).Lines[0].ShippedQuantity);
 });
 [PostgreSqlFact]public Task Document_correction_commercial_values_recalculate_source_family_and_discount_allocation()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var family=await CorrectionFamily(f);var service=new DocumentCorrectionService(new FixedUser(f.User),f.Db);
  var input=new DocumentCorrectionInput{Kind="contract",Id=family.Contract.Id,Version=family.Contract.Version,Reason="按原件核对数量和含税价",Lines=[new(){LineId=family.Contract.Lines[0].Id,Quantity=4,GrossUnitPrice=150,TaxRate=6,Description="实际设备说明",GroupName="主机"}]};
  var preview=await service.PreviewAsync(input);Assert.Equal(500.01m,Assert.Single(preview.Documents,d=>d.Kind=="order").Totals!.Gross);
  Assert.Equal(2,Assert.Single(preview.Documents,d=>d.Kind=="order").Lines.Count(l=>l.Commercial is not null));
  await service.SaveAsync(input,preview,Guid.NewGuid());var order=await new SalesService(new FixedUser(f.User),f.Db).OrderAsync(family.Order.Id);var contract=await new ContractService(new FixedUser(f.User),f.Db).GetAsync(family.Contract.Id);var shipment=await new ShipmentService(new FixedUser(f.User),f.Db).GetAsync(family.Shipment.Id);
  Assert.Equal(4,order.Lines[0].Quantity);Assert.Equal(150,order.Lines[0].GrossUnitPrice);Assert.Equal(6,order.Lines[0].TaxRate);Assert.Equal("实际设备说明",order.Lines[0].Description);Assert.Equal("主机",contract.Lines[0].GroupName);Assert.Equal(500.01m,order.Lines.Sum(l=>l.Gross));
  Assert.Equal(order.Lines.Select(l=>new{l.Quantity,l.UnitPrice,l.Net,l.Tax,l.Gross}),contract.Lines.Select(l=>new{l.Quantity,l.UnitPrice,l.Net,l.Tax,l.Gross}));Assert.Equal(1,shipment.Lines[0].Quantity);Assert.Equal(family.Contract.VersionId,contract.VersionId);
 });
 [PostgreSqlFact]public Task Document_correction_price_requires_scoped_correction_and_amount_read_on_both_documents()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  var family=await CorrectionFamily(f);
  var grants=new List<Grant>{
   new("order.view",DataScope.All),new("order.recording.correct",DataScope.All),new("order.amount.read",DataScope.All),
   new("contract.view",DataScope.All),new("contract.recording.correct",DataScope.All),new("contract.amount.read",DataScope.All),
   new("contract.amount.override",DataScope.Owner)
  };
  var user=await GroupUser(f,"price-corrector",grants);
  var service=new DocumentCorrectionService(new FixedUser(user.Id),f.Db);
  var input=new DocumentCorrectionInput{Kind="order",Id=family.Order.Id,Version=family.Order.Version,Reason="按原件纠正含税单价",Lines=[new(){LineId=family.Order.Lines[0].Id,GrossUnitPrice=1300}]};
  var preview=await service.PreviewAsync(input);
  Assert.Equal(2,preview.Documents.Count);
  Assert.All(preview.Documents,d=>Assert.Equal(1300m,d.Lines.Single(l=>l.Position==family.Order.Lines[0].Position).Commercial!.GrossUnitPrice));

  var viewer=new Actor(Guid.NewGuid(),family.Order.CompanyId,"只读",true,[new("order.view",DataScope.All),new("contract.view",DataScope.All)]);
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Db.QueryAsync(async db=>{await DocumentCorrectionService.ReadPreviewAsync(db,viewer,preview);return true;}));

  foreach(var permission in new[]{"order.recording.correct","order.amount.read","contract.recording.correct","contract.amount.read"}){
   var role=(await f.Workspace.RolesAsync()).Single(r=>r.Name=="price-corrector");
   role.Grants=grants.Select(g=>g.Permission==permission?g with{Scope=DataScope.Owner}:g).ToList();
   await f.Workspace.SaveRoleAsync(role);
   Assert.Equal("access_denied",(await Assert.ThrowsAsync<RuleViolation>(()=>service.PreviewAsync(input))).Code);
   Assert.Equal("access_denied",(await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(input,preview,Guid.NewGuid()))).Code);
  }
  var restored=(await f.Workspace.RolesAsync()).Single(r=>r.Name=="price-corrector");
  restored.Grants=grants;
  await f.Workspace.SaveRoleAsync(restored);
  await service.SaveAsync(input,preview,Guid.NewGuid());
  var admin=new FixedUser(f.User);
  var order=await new SalesService(admin,f.Db).OrderAsync(family.Order.Id);
  var contract=await new ContractService(admin,f.Db).GetAsync(family.Contract.Id);
  Assert.Equal(1300m,order.Lines[0].GrossUnitPrice);
  Assert.Equal(1300m,contract.Lines[0].GrossUnitPrice);
  Assert.Equal(family.Order.NegotiatedGross,order.Gross);
  Assert.Equal(family.Contract.Amount,contract.Amount);
 });
 [PostgreSqlFact]public Task Document_correction_shipment_quantity_refreshes_delivery_progress_and_rejects_overdelivery()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var family=await CorrectionFamily(f);var service=new DocumentCorrectionService(new FixedUser(f.User),f.Db);
  var input=new DocumentCorrectionInput{Kind="shipment",Id=family.Shipment.Id,Version=family.Shipment.Version,Reason="实际发货两件，录入一件",Lines=[new(){LineId=family.Shipment.Lines[0].Id,Quantity=2}]};
  var preview=await service.PreviewAsync(input);await service.SaveAsync(input,preview,Guid.NewGuid());var order=await new SalesService(new FixedUser(f.User),f.Db).OrderAsync(family.Order.Id);Assert.Equal(2,order.Lines[0].ShippedQuantity);Assert.Equal(1,order.Lines[0].RemainingQuantity);Assert.Equal(3,order.Lines[0].Quantity);
  var shipment=await new ShipmentService(new FixedUser(f.User),f.Db).GetAsync(family.Shipment.Id);Assert.Equal("received",shipment.Status);Assert.Equal("KEEP-SERIAL",Assert.Single(shipment.Lines[0].Serials).Serial);input.Version=shipment.Version;input.Lines[0].Quantity=4;
  Assert.Contains("超过",(await Assert.ThrowsAsync<RuleViolation>(()=>service.PreviewAsync(input))).Message);
  input.Kind="order";input.Id=order.Id;input.Version=order.Version;input.Lines=[new(){LineId=order.Lines[0].Id,Quantity=1}];Assert.Contains("不能小于",(await Assert.ThrowsAsync<RuleViolation>(()=>service.PreviewAsync(input))).Message);
 });
 [PostgreSqlFact]public Task Shipment_quantity_changes_only_its_batch_and_product_sync_preserves_cancelled_history()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var family=await CorrectionFamily(f);var admin=new FixedUser(f.User);
  var ships=new ShipmentService(admin,f.Db);
  var sibling=await ships.SaveAsync(new(){OrderId=family.Order.Id,Recipient="现场",Address="工厂",AddressReason="第二批",Lines=[new(){OrderItemId=family.Order.Lines[0].Id,Quantity=1}]},Guid.NewGuid());
  var draft=await ships.GetAsync(sibling);
  await ships.ActAsync(new(sibling,draft.Version,Guid.NewGuid(),BusinessDate.Today,"取消本批"),"cancel");
  var cancelled=await ships.GetAsync(sibling);
  var order=await new SalesService(admin,f.Db).OrderAsync(family.Order.Id);
  var contract=await new ContractService(admin,f.Db).GetAsync(family.Contract.Id);
  var editor=await GroupUser(f,"shipment-quantity",[new("shipment.view",DataScope.All),new("shipment.recording.correct",DataScope.All),new("order.view",DataScope.All)]);
  var service=new DocumentCorrectionService(new FixedUser(editor.Id),f.Db);
  var input=new DocumentCorrectionInput{Kind="shipment",Id=family.Shipment.Id,Version=family.Shipment.Version,Reason="核对签收数量",Lines=[new(){LineId=family.Shipment.Lines[0].Id,Quantity=2}]};
  var preview=await service.PreviewAsync(input);
  Assert.Equal(family.Shipment.Id,Assert.Single(preview.Documents).Id);
  await service.SaveAsync(input,preview,Guid.NewGuid());
  Assert.Equal(order.Version,(await new SalesService(admin,f.Db).OrderAsync(order.Id)).Version);
  Assert.Equal(contract.Version,(await new ContractService(admin,f.Db).GetAsync(contract.Id)).Version);
  Assert.Equal(cancelled.Version,(await ships.GetAsync(sibling)).Version);
  var replacement=Correction("order",order.Id,order.Version,order.Lines[0].Id,await CorrectionTarget(f));
  var conflict=await Assert.ThrowsAsync<RuleViolation>(()=>new DocumentCorrectionService(admin,f.Db).PreviewAsync(replacement));
  Assert.Equal("state_conflict",conflict.Code);Assert.Contains(cancelled.Number,conflict.Message);
  Assert.Equal(cancelled.Lines[0].ProductId,(await ships.GetAsync(sibling)).Lines[0].ProductId);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action LIKE '%.correction'"));
 });
 [PostgreSqlFact]public Task Document_correction_no_changes_stale_date_and_readonly_user_are_rejected()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var family=await CorrectionFamily(f);var service=new DocumentCorrectionService(new FixedUser(f.User),f.Db);
  var input=new DocumentCorrectionInput{Kind="order",Id=family.Order.Id,Version=family.Order.Version,Reason="核对日期",Date=family.Order.Date};await Assert.ThrowsAsync<RuleViolation>(()=>service.PreviewAsync(input));input.Date=family.Order.Date.AddDays(-1);var preview=await service.PreviewAsync(input);
  var viewer=await GroupUser(f,"read-correction",[new("order.view",DataScope.All)]);Assert.Equal("access_denied",(await Assert.ThrowsAsync<RuleViolation>(()=>new DocumentCorrectionService(new FixedUser(viewer.Id),f.Db).SaveAsync(input,preview,Guid.NewGuid()))).Code);
  input.Date=input.Date.Value.AddDays(-1);await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(input,preview,Guid.NewGuid()));Assert.Equal(family.Order.Date,(await service.GetAsync("order",family.Order.Id)).Date);
 });
}
