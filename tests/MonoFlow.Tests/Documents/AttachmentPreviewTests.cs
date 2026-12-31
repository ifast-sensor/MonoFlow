using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Npgsql;
using Xunit;
namespace MonoFlow.Tests;

public sealed class AttachmentPreviewTests
{
 [PostgreSqlFact]
 public Task Attachment_reads_recheck_access_and_keep_originals_and_business_states()=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var f=await RemainingRolloutTests.Fixture.Create(cs);
  await new SigningPartyService(f.User,f.Db).SaveAsync(new(){Label="预览主体",Default=true,Profile=new(){Name="附件预览测试公司"}},Guid.NewGuid());
  var quote=f.Quote();await f.Sales.SaveQuoteAsync(quote,Guid.NewGuid());
  var order=new OrderDraft{CustomerId=f.Customer.Id,Lines=[new(){ProductId=f.Product.Id,Quantity=1,UnitPrice=100}]};await f.Sales.SaveDirectOrderAsync(order,Guid.NewGuid());
  var o=await f.Sales.OrderAsync(order.Id);await f.Sales.ConfirmAsync(new(o.Id,o.Version,Guid.NewGuid()));o=await f.Sales.OrderAsync(o.Id);
  var contracts=new ContractService(f.User,f.Db);var contract=new ContractDraft{OrderId=o.Id,Title="附件预览合同",Payments=[new(){Label="合同款",Amount=o.Gross!.Value}]};await contracts.SaveAsync(contract,Guid.NewGuid());
  var ships=new ShipmentService(f.User,f.Db);var shipment=new ShipmentDraft{OrderId=o.Id,Recipient="测试收货人",Phone="123456",Address="测试地址",AddressReason="客户指定",Lines=[new(){OrderItemId=o.Lines[0].Id,Quantity=1}]};await ships.SaveAsync(shipment,Guid.NewGuid());
  var files=new AttachmentService(f.User,f.Db);var entries=new List<object>();
  async Task<(AttachmentTarget Target,long Version)> Current(string kind)=>kind switch
  {
   "quotation"=>Quotation(await f.Sales.QuoteAsync(quote.Id)),
   "order"=>Order(await f.Sales.OrderAsync(o.Id)),
   "contract"=>Contract(await contracts.GetAsync(contract.Id)),
   _=>Shipment(await ships.GetAsync(shipment.Id))
  };
  static (AttachmentTarget,long) Quotation(SalesDocument d)=>(new("quotation",d.Id,d.VersionId),d.Version);
  static (AttachmentTarget,long) Order(SalesDocument d)=>(new("order",d.Id),d.Version);
  static (AttachmentTarget,long) Contract(Contract d)=>(new("contract",d.Id,d.VersionId),d.Version);
  static (AttachmentTarget,long) Shipment(Shipment d)=>(new("shipment",d.Id),d.Version);
  async Task<string> Snapshot()=>JsonSerializer.Serialize(new{quote=await f.Sales.QuoteAsync(quote.Id),order=await f.Sales.OrderAsync(o.Id),contract=await contracts.GetAsync(contract.Id),shipment=await ships.GetAsync(shipment.Id)});
  Guid orderFile=default;
  foreach(var kind in new[]{"quotation","order","contract","shipment"})foreach(var format in new[]{"docx","xlsx","pdf","png"})
  {
   var bytes=format switch{"pdf"=>LongPdf(),"png"=>File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"Fixtures/product.png")),_=>TemplateIntakeTests.Sample("quotation",format)};var (target,version)=await Current(kind);
   var id=await files.UploadAsync(new(target,version,Guid.NewGuid(),"其他","预览原件",true,true),$"{kind}-preview.{format}",new MemoryStream(bytes));
   var before=await Snapshot();var metadata=await files.DownloadAsync(id,false);
   Assert.Empty(metadata.Data);Assert.Equal(format=="png"?"image":format,metadata.PreviewFormat);
   Assert.Equal(bytes,(await files.DownloadAsync(id)).Data);Assert.Equal(before,await Snapshot());
   entries.Add(new{id,kind,format,document=target.Id});if(kind=="order")orderFile=id;
  }
  var role=new RoleInfo{Name="附件预览无金额权限",Grants=[new("order.view",DataScope.All),new("order.attachment.read",DataScope.All)]};await f.Workspace.SaveRoleAsync(role);
  var reader=new UserEdit{Login="attachment-preview-reader",Name="预览受限",Password="long-test-password",Roles=[role.Id]};await f.Workspace.SaveUserAsync(reader);
  var restricted=new AttachmentService(new FixedUser(reader.Id),f.Db);
  await Assert.ThrowsAsync<RuleViolation>(()=>restricted.DownloadAsync(orderFile,false));await Assert.ThrowsAsync<RuleViolation>(()=>restricted.DownloadAsync(orderFile));
  role=(await f.Workspace.RolesAsync()).Single(r=>r.Id==role.Id);role.Grants.Add(new("order.amount.read",DataScope.All));await f.Workspace.SaveRoleAsync(role);
  Assert.Equal(orderFile,(await restricted.DownloadAsync(orderFile,false)).Id);
  role=(await f.Workspace.RolesAsync()).Single(r=>r.Id==role.Id);role.Grants.RemoveAll(g=>g.Permission=="order.amount.read");await f.Workspace.SaveRoleAsync(role);
  await Assert.ThrowsAsync<RuleViolation>(()=>restricted.DownloadAsync(orderFile,false));
  var current=await Current("order");var removed=await files.UploadAsync(new(current.Target,current.Version,Guid.NewGuid(),"其他","移除测试",true,true),"removed.docx",new MemoryStream(TemplateIntakeTests.Sample("quotation","docx")));
  current=await Current("order");await files.RemoveAsync(new(removed,current.Version,Guid.NewGuid(),"保留历史，禁止预览"));await Assert.ThrowsAsync<RuleViolation>(()=>files.DownloadAsync(removed,false));
  if(Environment.GetEnvironmentVariable("MONOFLOW_ATTACHMENT_PREVIEW_OUTPUT") is {} directory)
  {
   var knowledge=new KnowledgeService(f.User,f.Db);var sources=new List<object>();
   foreach(var format in new[]{"pdf","docx","xlsx","txt","md"}){
    var data=format=="pdf"?LongPdf():format is "txt" or "md"?System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(1,2000).Select(n=>$"第 {n} 行：资料预览内容。\n"))):TemplateIntakeTests.Sample("quotation",format);
    var doc=await knowledge.UploadAsync(new(Guid.NewGuid(),0,Guid.NewGuid(),"分页预览资料"),"knowledge."+format,new MemoryStream(data));var row=await knowledge.GetAsync(doc);
    await knowledge.ActAsync(new(doc,row.Version,Guid.NewGuid()),"cancel");sources.Add(new{id=doc,version=row.LatestVersionId,format});
   }
   Directory.CreateDirectory(directory);await File.WriteAllTextAsync(Path.Combine(directory,"seed.json"),JsonSerializer.Serialize(new{database=new NpgsqlConnectionStringBuilder(cs).Database,storage=((LocalFileStorage)f.Db.Files).Root,attachments=entries,removed,knowledge=sources}));
  }
 });
 static byte[] LongPdf(){using var output=new MemoryStream();using var doc=SkiaSharp.SKDocument.CreatePdf(output);using var face=SkiaSharp.SKTypeface.FromFile(PdfFontSet.PathOf("NotoSansSC-Regular"));using var font=new SkiaSharp.SKFont(face,16);using var paint=new SkiaSharp.SKPaint{Color=SkiaSharp.SKColors.Black};for(var p=1;p<=48;p++){var canvas=doc.BeginPage(595,842);canvas.DrawText("第 "+p+" 页：合同附件按页预览",40,80,SkiaSharp.SKTextAlign.Left,font,paint);doc.EndPage();}doc.Close();return output.ToArray();}
}
