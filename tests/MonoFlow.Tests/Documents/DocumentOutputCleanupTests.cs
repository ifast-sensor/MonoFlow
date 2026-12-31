using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed class DocumentOutputCleanupTests
{
 [PostgreSqlFact] public async Task Cleanup_allows_latest_outputs_but_rechecks_running_referenced_files_and_permissions()
 {foreach(var kind in new[]{"quotation","contract","shipment"})await Check(kind,kind=="shipment"?"xlsx":"docx");}
 static Task Check(string kind,string format)=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var f=await RemainingRolloutTests.Fixture.Create(cs);var actor=await f.Workspace.MeAsync();
  await new SigningPartyService(f.User,f.Db).SaveAsync(new(){Label="测试主体",Default=true,Profile=new(){Name="清理测试公司"}},Guid.NewGuid());
  var q=f.Quote();await f.Sales.SaveQuoteAsync(q,Guid.NewGuid());var quote=await f.Sales.QuoteAsync(q.Id);
  var order=new OrderDraft{CustomerId=f.Customer.Id,Lines=[new(){ProductId=f.Product.Id,Quantity=3,UnitPrice=100}]};await f.Sales.SaveDirectOrderAsync(order,Guid.NewGuid());var o=await f.Sales.OrderAsync(order.Id);await f.Sales.ConfirmAsync(new(o.Id,o.Version,Guid.NewGuid()));
  var contracts=new ContractService(f.User,f.Db);var draft=new ContractDraft{OrderId=o.Id,Title="清理合同",Terms="约定",Payments=[new(){Label="全款",Amount=300}]};await contracts.SaveAsync(draft,Guid.NewGuid());var contract=await contracts.GetAsync(draft.Id);
  var ships=new ShipmentService(f.User,f.Db);var shipment=new ShipmentDraft{OrderId=o.Id,Recipient="收货人",Phone="123",Address="地址",AddressReason="客户指定",Lines=[new(){OrderItemId=o.Lines[0].Id,Quantity=1}]};await ships.SaveAsync(shipment,Guid.NewGuid());var sh=await ships.GetAsync(shipment.Id);
  var target=kind switch{"quotation"=>new PrintTarget(kind,quote.Id,quote.Revision),"contract"=>new(kind,contract.Id,contract.Revision),_=>new(kind,sh.Id)};
  var renderer=new ControlledOfficeRenderer();var service=new DocumentPrintService(f.User,f.Db,renderer);var templates=new TemplateService(f.User,f.Db,new OfficeTemplateInspector(),new Analyzer());var trials=new TemplateTrialService(f.User,f.Db,renderer);var template=await DocumentPrintTests.Publish(templates,trials,kind,format);
  var version=(await service.GetAsync(target)).Version;var commands=Enumerable.Range(0,3).Select(_=>new GenerateDocumentOutput(target,version,template.PublishedId!.Value,Guid.NewGuid())).ToArray();var ids=new List<Guid>();foreach(var generate in commands)
  {
   if(ids.Count==2)renderer.During=async()=>
   {
    // A real in-flight generation blocks the whole selection, including removable older files.
    var running=Assert.Single((await service.PreviewCleanupAsync(target)).Items,x=>x.Output.State=="running");
    Assert.False(running.CanRemove);
    await Assert.ThrowsAsync<RuleViolation>(()=>service.CleanupAsync(new(target,version,[ids[1],running.Output.Id],Guid.NewGuid())));
    Assert.Equal(3,(await service.GetAsync(target)).Outputs.Count);
   };
   ids.Add(await service.GenerateAsync(generate));renderer.During=null;
   if(ids.Count==1){var only=Assert.Single((await service.PreviewCleanupAsync(target)).Items);Assert.True(only.CanRemove);Assert.True(only.IsLatest);}
  }
  var firstFile=await service.DownloadAsync(ids[0],false);var plan=await service.PreviewCleanupAsync(target);
  Assert.Equal(3,plan.Items.Count(x=>x.CanRemove));Assert.Equal(ids[2],Assert.Single(plan.Items,x=>x.IsLatest).Output.Id);
  if(kind=="contract")
  {
   await contracts.UseOutputAsync(new(contract.Id,contract.Version,ids[0],Guid.NewGuid()));
   await Assert.ThrowsAsync<RuleViolation>(()=>service.CleanupAsync(new(target,plan.Version,[ids[0]],Guid.NewGuid())));
   plan=await service.PreviewCleanupAsync(target);Assert.False(plan.Items.Single(x=>x.Output.Id==ids[0]).CanRemove);Assert.Contains("引用",plan.Items.Single(x=>x.Output.Id==ids[0]).RetainReason);
   await Assert.ThrowsAsync<RuleViolation>(()=>service.CleanupAsync(new(target,plan.Version,[ids[0],ids[2]],Guid.NewGuid())));
   Assert.Equal(3,(await service.GetAsync(target)).Outputs.Count);
  }
  var before=JsonSerializer.Serialize(new{quote=await f.Sales.QuoteAsync(q.Id),order=await f.Sales.OrderAsync(o.Id),contract=await contracts.GetAsync(contract.Id),shipment=await ships.GetAsync(sh.Id)});
  var selected=plan.Items.Where(x=>x.CanRemove).Select(x=>x.Output.Id).ToArray();var command=new CleanDocumentOutputs(plan.Target,plan.Version,selected,Guid.NewGuid());await service.CleanupAsync(command);await service.CleanupAsync(command);
  Assert.Contains("已清理",(await Assert.ThrowsAsync<RuleViolation>(()=>service.GenerateAsync(commands[1]))).Message);
  Assert.Equal(3-selected.Length,(await service.GetAsync(target)).Outputs.Count);if(kind=="contract")Assert.Equal(firstFile.Data,(await service.DownloadAsync(ids[0],false)).Data);
  foreach(var id in selected){await Assert.ThrowsAsync<RuleViolation>(()=>service.DownloadAsync(id,false));var tombstone=await f.Db.RunAsync(db=>db.DeletedDocumentSourceAsync(actor.CompanyId,"output",id));Assert.NotNull(tombstone);Assert.Equal(kind,tombstone.Kind);Assert.Equal(target.Id,tombstone.Id);}
  Assert.Equal(before,JsonSerializer.Serialize(new{quote=await f.Sales.QuoteAsync(q.Id),order=await f.Sales.OrderAsync(o.Id),contract=await contracts.GetAsync(contract.Id),shipment=await ships.GetAsync(sh.Id)}));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action=@action AND resource_id=@id",new{action=kind+".output.cleanup",id=target.Id}));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM stored_files WHERE id=@FileId",new{firstFile.FileId}));
  var role=new RoleInfo{Name="只能打印",Grants=[new("template.use",DataScope.All),new(kind+".view",DataScope.All),new(kind+".print",DataScope.All),new(kind+".amount.read",DataScope.All),new("order.view",DataScope.All)]};role.Grants.RemoveAll(g=>!PermissionCatalog.All.Any(p=>p.Code==g.Permission));await f.Workspace.SaveRoleAsync(role);var user=new UserEdit{Login="printer",Name="打印用户",Password="long-test-password",Roles=[role.Id]};await f.Workspace.SaveUserAsync(user);
  var denied=new DocumentPrintService(new FixedUser(user.Id),f.Db,renderer);await Assert.ThrowsAsync<RuleViolation>(()=>denied.PreviewCleanupAsync(target));await Assert.ThrowsAsync<RuleViolation>(()=>denied.CleanupAsync(command));
 });
 [PostgreSqlFact]public Task Printing_continues_after_one_hundred_outputs_and_older_files_remain_reachable()=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var f=await RemainingRolloutTests.Fixture.Create(cs);
  await new SigningPartyService(f.User,f.Db).SaveAsync(new(){Label="出具主体",Default=true,Profile=new(){Name="测试公司"}},Guid.NewGuid());
  var draft=f.Quote();await f.Sales.SaveQuoteAsync(draft,Guid.NewGuid());
  var quote=await f.Sales.QuoteAsync(draft.Id);var target=new PrintTarget("quotation",quote.Id,quote.Revision);
  var renderer=new ControlledOfficeRenderer();var service=new DocumentPrintService(f.User,f.Db,renderer);
  var templates=new TemplateService(f.User,f.Db,new OfficeTemplateInspector(),new Analyzer());
  var published=await DocumentPrintTests.Publish(templates,new TemplateTrialService(f.User,f.Db,renderer),"quotation","docx");
  var command=new GenerateDocumentOutput(target,quote.Version,published.PublishedId!.Value,Guid.NewGuid());
  var first=await service.GenerateAsync(command);
  for(var i=0;i<100;i++)await service.GenerateAsync(command with{Key=Guid.NewGuid()});
  var newest=await service.GetAsync(target,outputPage:1);Assert.Equal(2,newest.NextOutputPage);
  var oldest=await service.GetAsync(target,outputPage:5);Assert.Null(oldest.NextOutputPage);Assert.Equal(first,Assert.Single(oldest.Outputs).Id);
  Assert.Equal(101,(await service.PreviewCleanupAsync(target)).Items.Count);
 });
 sealed class Analyzer:ITemplateAnalyzer{public Task<TemplateAnalysisResult> AnalyzeAsync(TemplateAnalysisSnapshot snapshot,CancellationToken token)=>Task.FromResult(new TemplateAnalysisResult(null));}
}
