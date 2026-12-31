using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Npgsql;
using Xunit;
namespace MonoFlow.Tests;

public sealed class DocumentOutputPreviewTests
{
 [PostgreSqlFact]public Task Office_previews_reuse_immutable_outputs_and_preserve_document_states()=>DbUpMigrationTests.InDatabase(async cs=>{
  await using var f=await RemainingRolloutTests.Fixture.Create(cs);
  await new SigningPartyService(f.User,f.Db).SaveAsync(new(){Label="预览主体",Default=true,Profile=new(){Name="预览打印测试公司"}},Guid.NewGuid());
  var quote=f.Quote();await f.Sales.SaveQuoteAsync(quote,Guid.NewGuid());var quotation=await f.Sales.QuoteAsync(quote.Id);
  var order=new OrderDraft{CustomerId=f.Customer.Id,Title="模板打印项目",Lines=[new(){ProductId=f.Product.Id,Quantity=3,UnitPrice=100}]};await f.Sales.SaveDirectOrderAsync(order,Guid.NewGuid());var o=await f.Sales.OrderAsync(order.Id);await f.Sales.ConfirmAsync(new(o.Id,o.Version,Guid.NewGuid()));
  var contracts=new ContractService(f.User,f.Db);var contract=new ContractDraft{OrderId=order.Id,Title="模板预览合同",Terms="按合同约定交付。",Payments=[new(){Label="合同款",Amount=300}]};await contracts.SaveAsync(contract,Guid.NewGuid());var c=await contracts.GetAsync(contract.Id);
  var ships=new ShipmentService(f.User,f.Db);var shipment=new ShipmentDraft{OrderId=order.Id,Recipient="预览收货人",Phone="123456",Address="预览收货地址",AddressReason="客户指定",Lines=[new(){OrderItemId=o.Lines[0].Id,Quantity=1}]};await ships.SaveAsync(shipment,Guid.NewGuid());var sh=await ships.GetAsync(shipment.Id);
  var before=JsonSerializer.Serialize(new{quotation,order=await f.Sales.OrderAsync(order.Id),contract=c,shipment=sh});
  var renderer=new OfficeTemplateRenderer();var prints=new DocumentPrintService(f.User,f.Db,renderer);var templates=new TemplateService(f.User,f.Db,new OfficeTemplateInspector(),new Analyzer());var trials=new TemplateTrialService(f.User,f.Db,renderer);
  var targets=new[]{(Target:new PrintTarget("quotation",quotation.Id,quotation.Revision),quotation.Version),(Target:new PrintTarget("contract",c.Id,c.Revision),c.Version),(Target:new PrintTarget("shipment",sh.Id),sh.Version)};
  var outputs=new List<object>();
  foreach(var (target,version) in targets)foreach(var format in new[]{"docx","xlsx"})
  {
   var template=await DocumentPrintTests.Publish(templates,trials,target.Kind,format);
   var id=await prints.GenerateAsync(new(target,version,template.PublishedId!.Value,Guid.NewGuid()));
   var originalFile=await prints.DownloadAsync(id,false);var original=originalFile.Data;
   for(var i=0;i<2;i++){var output=await prints.GetOutputAsync(id);Assert.Equal(id,output.Id);Assert.True(output.HasOffice);Assert.False(output.HasPdf);Assert.Equal(original,(await prints.DownloadAsync(id,false,preview:true)).Data);}
   await prints.RecordPrintAsync(id);outputs.Add(new{id,kind=target.Kind,format,document=target.Id});
   await f.Sql.ExecuteAsync("UPDATE document_outputs SET state='failed',office_file_id=NULL WHERE id=@id",new{id});await Assert.ThrowsAsync<RuleViolation>(()=>prints.GetOutputAsync(id));await f.Sql.ExecuteAsync("UPDATE document_outputs SET state='ready',office_file_id=@FileId WHERE id=@id",new{id,originalFile.FileId});
  }
  Assert.Equal(6,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_outputs"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_outputs WHERE pdf_file_id IS NOT NULL"));
  Assert.Equal(before,JsonSerializer.Serialize(new{quotation=await f.Sales.QuoteAsync(quotation.Id),order=await f.Sales.OrderAsync(order.Id),contract=await contracts.GetAsync(c.Id),shipment=await ships.GetAsync(sh.Id)}));
  var role=new RoleInfo{Name="无金额的预览用户",Grants=[new("template.use",DataScope.All),new("quotation.view",DataScope.All),new("quotation.print",DataScope.All)]};await f.Workspace.SaveRoleAsync(role);var reader=new UserEdit{Login="preview-reader",Name="预览受限",Password="long-test-password",Roles=[role.Id]};await f.Workspace.SaveUserAsync(reader);
  var denied=new DocumentPrintService(new FixedUser(reader.Id),f.Db,renderer);var outputId=JsonSerializer.SerializeToElement(outputs[0]).GetProperty("id").GetGuid();await Assert.ThrowsAsync<RuleViolation>(()=>denied.GetOutputAsync(outputId));
  if(Environment.GetEnvironmentVariable("MONOFLOW_PREVIEW_OUTPUT") is {} directory){Directory.CreateDirectory(directory);await File.WriteAllTextAsync(Path.Combine(directory,"seed.json"),JsonSerializer.Serialize(new{database=new NpgsqlConnectionStringBuilder(cs).Database,storage=((LocalFileStorage)f.Db.Files).Root,outputs}));}
 });
 sealed class Analyzer:ITemplateAnalyzer{public Task<TemplateAnalysisResult> AnalyzeAsync(TemplateAnalysisSnapshot snapshot,CancellationToken token)=>Task.FromResult(new TemplateAnalysisResult(null));}
}
