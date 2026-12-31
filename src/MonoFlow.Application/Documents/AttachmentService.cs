using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AttachmentService(ICurrentUser current,IUnitOfWork database,IImageOptimizer? images=null)
{
 public const int MaximumBytes=FileUploadLimits.MaximumBytes;
 private readonly BusinessExecutor run=new(current,database);
 private sealed record Context(AttachmentTarget Target,ResourceAuthorization Authorization,long Version,Guid? OrderId,string Status,bool Current,bool Amounts);
 private static async Task<Context> Resolve(IWorkspace db,Actor a,AttachmentTarget target,string permission)
 {
  _=AttachmentKinds.For(target.Kind);
  if(target.Kind=="contract")
  {
   var c=await ContractService.Load(db,a,target.Id,includeAmounts:false);var authorization=ResourceAuthorization.For(c);authorization.Require(a,"contract.amount.read","contract.attachment."+permission);
   var selected=target.VersionId??c.VersionId;if(selected!=c.VersionId&&!(await db.ContractRevisionsAsync(a.CompanyId,c.Id)).Any(v=>v.Id==selected))throw new RuleViolation("合同版本不存在。");
   return new(new("contract",c.Id,selected),authorization,c.Version,c.OrderId,c.Status,selected==c.VersionId,true);
  }
  if(target.Kind is "quotation" or "order")
  {
   var d=await SalesService.Load(db,a,target.Id,target.Kind=="order",includeAmounts:false);
   var authorization=ResourceAuthorization.For(target.Kind,d.Access);authorization.Require(a,target.Kind+".amount.read",target.Kind+".attachment."+permission);
   if(target.Kind=="order")
   {
    if(target.VersionId is not null)throw new RuleViolation("订单附件不接受版本参数。");
    return new(target,authorization,d.Version,d.Id,d.Status,true,true);
   }
   var selected=target.VersionId??d.VersionId;var status=d.Status;
   if(selected!=d.VersionId)status=(await db.QuoteRevisionsAsync(a.CompanyId,d.Id)).SingleOrDefault(v=>v.Id==selected)?.Status??throw new RuleViolation("报价版本不存在。");
   return new(new("quotation",d.Id,selected),authorization,d.Version,null,status,selected==d.VersionId,true);
  }
  if(target.VersionId is not null)throw new RuleViolation("发货附件不接受版本参数。");
  var s=await ShipmentService.Load(db,a,target.Id);var shipmentAuthorization=ResourceAuthorization.For(s);shipmentAuthorization.Require(a,"shipment.attachment."+permission);
  return new(target,shipmentAuthorization,s.Version,s.OrderId,s.Status,true,s.OrderId is not null&&shipmentAuthorization.Can(a,"order.amount.read"));
 }
 private static async Task<Context> LockContext(IWorkspace db,Actor a,Context c,string permission)
 {
  if(c.Target.Kind=="shipment"){var s=await ShipmentService.Load(db,a,c.Target.Id);await ShipmentService.LockShipmentSourcesAsync(db,a.CompanyId,s);}
  else if(c.OrderId is Guid id)await db.LockOrderAsync(a.CompanyId,id);
  else if(c.Target.Kind=="contract")await db.LockSalesAsync(a.CompanyId);
  return await Resolve(db,a,c.Target,permission);
 }
 private static void Mutable(Context c,bool removing=false)
 {
  if(!c.Current)throw new RuleViolation("历史版本附件只读。");
  switch(c.Target.Kind)
  {
   case "contract":BusinessExecutor.State(c.Status,removing?["draft","approved","signed"]:["draft","approved","signed","archived"]);break;
   case "quotation":BusinessExecutor.State(c.Status,removing?["draft","issued"]:["draft","issued","accepted"]);break;
   case "order":BusinessExecutor.State(c.Status,"draft","confirmed");break;
   default:BusinessExecutor.State(c.Status,"draft","posted","received");break;
  }
 }
 private static void Readable(DocumentAttachment f,Context c){if(f.RemovedAt is not null||f.ContainsPrices&&!c.Amounts)throw new RuleViolation("附件不存在或不可访问。");}
 private static Task BodyEditable(IWorkspace db,Actor a,Context c,string category)=>c.Target.Kind=="contract"&&c.Status=="draft"&&category is "合同正文" or "签署件"?DocumentFlowService.EnsureEditableWithinAsync(db,a,new("contract",c.Target.Id,c.Target.VersionId)):Task.CompletedTask;
 public Task<IReadOnlyList<DocumentAttachment>> ListAsync(AttachmentTarget target)=>run.Query((db,a)=>ListWithinAsync(db,a,target));
 internal static async Task<IReadOnlyList<DocumentAttachment>> ListWithinAsync(IWorkspace db,Actor a,AttachmentTarget target){var c=await Resolve(db,a,target,"read");return await db.AttachmentsAsync(a.CompanyId,c.Target,c.Amounts);}
 public Task<DocumentAttachment> DownloadAsync(Guid id,bool contents=true)=>run.Read((db,a)=>DownloadWithinAsync(db,a,id,contents));
 internal static async Task<DocumentAttachment> DownloadWithinAsync(IWorkspace db,Actor a,Guid id,bool contents=false)
 {
  var f=await db.AttachmentAsync(a.CompanyId,id)??throw new RuleViolation("附件不存在或不可访问。");var c=await Resolve(db,a,f.Target,"read");Readable(f,c);return contents?(await db.AttachmentAsync(a.CompanyId,id,true))!:f;
 }
 internal static async Task<bool> HistoryAvailableWithinAsync(IWorkspace db,Actor a,Guid id)
 {
  var f=await db.AttachmentAsync(a.CompanyId,id);
  if(f is null){var source=await db.DeletedDocumentSourceAsync(a.CompanyId,"attachment",id)??throw new RuleViolation("附件访问范围无法核验。");source.RequireRead(a,source.Kind+".attachment.read");return false;}
  var c=await Resolve(db,a,f.Target,"read");if(f.ContainsPrices&&!c.Amounts)throw new RuleViolation("附件不存在或不可访问。");
  return f.RemovedAt is null;
 }
 public async Task<Guid> UploadAsync(AttachmentUpload command,string name,Stream input)
 {
  await run.Read(async(db,a)=>{var c=await Resolve(db,a,command.Target,"upload");Mutable(c);CheckMetadata(command,c);await BodyEditable(db,a,c,command.Category);return true;});
  var file=await ReadUploadAsync(name,input,images);
  return await run.Write((db,a)=>SaveUploadWithinAsync(db,a,command,file));
 }
 internal static async Task<Guid> SaveUploadWithinAsync(IWorkspace db,Actor a,AttachmentUpload command,DocumentAttachment file,(string Operation,object Identity)? receipt=null)
 {
  var c=await Resolve(db,a,command.Target,"upload");
  c=await LockContext(db,a,c,"upload");
  CheckMetadata(command,c);
  await BodyEditable(db,a,c,command.Category);
  file.Category=command.Category;
  file.Description=command.Description.Trim();
  file.ContainsPrices=command.Target.Kind!="shipment"||command.ContainsPrices;
  var operation=receipt?.Operation??"attachment.upload";
  var identity=receipt?.Identity??new{command.Target,command.Version,command.Category,command.Description,command.ContainsPrices,command.ContentChecked,name=file.Name,file.Sha256};
  return await BusinessExecutor.Once(db,a,operation,command.Key,identity,async()=>{
   Mutable(c);
   BusinessExecutor.Version(c.Version,command.Version);
   if(receipt.HasValue||file.FileId!=Guid.Empty)
    CheckDuplicate(await db.AttachmentsAsync(a.CompanyId,c.Target,true),file.Sha256,file.Category);
   return await db.AddAttachmentAsync(a,c.Target,c.Version,file,file.FileId==Guid.Empty?null:file.FileId);
  });
 }
 static void CheckDuplicate(IEnumerable<DocumentAttachment> existing,string hash,string category)
 {
  if(existing.Any(f=>f.RemovedAt is null&&f.Sha256==hash&&f.Category==category))
   throw new RuleViolation("该单据当前版本已有关联的相同原件。","duplicate_attachment");
 }
 public static async Task<DocumentAttachment> ReadUploadAsync(string name,Stream stream,IImageOptimizer? images,CancellationToken token=default)
 {
  name=Path.GetFileName(name.Replace('\\','/')).Trim();Rules.Required(name,"文件名",180);if(name.Any(char.IsControl))throw new RuleViolation("文件名包含无效字符。");
  using var data=new MemoryStream();var buffer=new byte[81920];int count;
  while((count=await stream.ReadAsync(buffer,token))>0){if(data.Length+count>AttachmentService.MaximumBytes)throw new RuleViolation("单个附件不能超过 50 MB。");await data.WriteAsync(buffer.AsMemory(0,count));}
  var bytes=await ImageUploads.PrepareAsync(name,data.ToArray(),images);
  return new DocumentAttachment{Id=Guid.NewGuid(),Name=name,Data=bytes,Size=bytes.Length,ContentType=AttachmentService.ValidateContent(name,bytes),Sha256=Convert.ToHexString(SHA256.HashData(bytes))};
 }
 private static void CheckMetadata(AttachmentUpload cmd,Context c)
 {
  if(!AttachmentKinds.Uploadable(c.Target.Kind,c.Status).Contains(cmd.Category))
  {
   if(c.Target.Kind=="contract"&&c.Status=="archived")throw new RuleViolation("归档合同只允许补充协议或其他解除依据，原正文和签署件保持原样。");
   throw new RuleViolation("附件类型无效。");
  }
  Rules.Length(cmd.Description,500);
  if(cmd.Target.Kind=="shipment"&&!cmd.ContainsPrices&&!cmd.ContentChecked)throw new RuleViolation("请确认已核对文件，附件不含价格及其他商业条款。");
  if(cmd.ContainsPrices&&!c.Amounts)throw new RuleViolation("上传含价格附件需要订单金额读取权限。");
 }
 public Task<Guid> RemoveAsync(AttachmentRemoval cmd)=>run.Write((db,a)=>RemoveWithinAsync(db,a,cmd));
 // Shared transaction boundary for the page and confirmed agent proposals.
 internal static async Task<Guid> RemoveWithinAsync(IWorkspace db,Actor a,AttachmentRemoval cmd)
 {
  var f=await db.AttachmentAsync(a.CompanyId,cmd.Id);
  if(f is null){
   var source=await db.DeletedDocumentSourceAsync(a.CompanyId,"attachment",cmd.Id)??throw new RuleViolation("附件不存在或不可访问。");
   var access=await Resolve(db,a,new(source.Kind,source.Id),"remove");access.Authorization.Require(a,source.Kind+".attachment.read");
   if(source.ContainsPrices&&!access.Amounts)throw new RuleViolation("附件不存在或不可访问。");
   return await BusinessExecutor.Once(db,a,"attachment.remove",cmd.Key,cmd,()=>throw new RuleViolation("附件不存在或不可访问。"));
  }
  var c=await Resolve(db,a,f.Target,"remove");c.Authorization.Require(a,f.Target.Kind+".attachment.read");if(f.ContainsPrices&&!c.Amounts)throw new RuleViolation("附件不存在或不可访问。");c=await LockContext(db,a,c,"remove");
  return await BusinessExecutor.Once(db,a,"attachment.remove",cmd.Key,cmd,async()=>{Mutable(c,true);await BodyEditable(db,a,c,f.Category);Readable(f,c);BusinessExecutor.Version(c.Version,cmd.Version);if(f.Evidence)throw new RuleViolation("已作为合同批准、签署或签收凭证的附件必须保留原件，不能移除。");Rules.Required(cmd.Reason,"移除原因",500);await db.RemoveAttachmentAsync(a,f,c.Version,cmd.Reason.Trim());return f.Id;});
 }
 internal static async Task<DocumentAttachment> ReceiptFile(IWorkspace db,Actor a,Shipment s,Guid id)
 {
  ResourceAuthorization.For(s).Require(a,"shipment.attachment.read");var f=await db.AttachmentAsync(a.CompanyId,id)??throw new RuleViolation("签收附件不存在。");if(f.ShipmentId!=s.Id||f.Category!="签字回单"||f.RemovedAt is not null||f.ReplacedById is not null)throw new RuleViolation("请选择本发货单未移除的签字回单。");if(f.ContainsPrices){if(s.OrderId is null)throw new RuleViolation("独立发货仅支持不含价格的附件。");ResourceAuthorization.For("order",s.Access).Require(a,"order.amount.read");}return f;
 }
 public Task<Guid> LinkReceiptAsync(ReceiptAttachment cmd)=>run.Write((db,a)=>LinkReceiptWithinAsync(db,a,cmd));
 internal static async Task<Guid> LinkReceiptWithinAsync(IWorkspace db,Actor a,ReceiptAttachment cmd)
 {
  var c=await Resolve(db,a,new("shipment",cmd.ShipmentId),"read");c.Authorization.Require(a,"shipment.receive");c=await LockContext(db,a,c,"read");
  return await BusinessExecutor.Once(db,a,"shipment.receipt.attach",cmd.Key,cmd,async()=>{BusinessExecutor.Version(c.Version,cmd.Version);BusinessExecutor.State(c.Status,"received");var s=(await db.ShipmentAsync(a.CompanyId,cmd.ShipmentId))!;var f=await ReceiptFile(db,a,s,cmd.FileId);if(!f.Evidence){await db.BumpAttachmentOwnerAsync(a,c.Target,c.Version);await db.LinkReceiptAsync(a,s.Id,f.Id);}return f.Id;});
 }
 public static string ValidateContent(string name,byte[] bytes,int maximumBytes=MaximumBytes)
 {
  if(bytes.Length==0||bytes.Length>maximumBytes)throw new RuleViolation($"附件不能为空且不能超过 {maximumBytes/1024/1024} MB。");var ext=Path.GetExtension(name).ToLowerInvariant();
  if(ext==".pdf"&&bytes.AsSpan().StartsWith("%PDF-"u8))return "application/pdf";
  if(ext is ".png" or ".jpg" or ".jpeg"){var mime=ImageContent.Validate(bytes,maximumBytes);if(mime!=(ext==".png"?"image/png":"image/jpeg"))throw new RuleViolation("图片内容与扩展名不一致。");return mime;}
  if(ext is ".docx" or ".xlsx")
  {
   try
   {
    var expandedLimit=Math.Max(31457280,maximumBytes);using var zip=new ZipArchive(new MemoryStream(bytes),ZipArchiveMode.Read);if(zip.Entries.Count>1000||zip.Entries.Any(e=>e.Length>expandedLimit)||zip.Entries.Sum(e=>e.Length)>expandedLimit||zip.Entries.Select(e=>e.FullName).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=zip.Entries.Count||zip.Entries.Any(e=>e.FullName.Contains("vbaProject",StringComparison.OrdinalIgnoreCase)))throw new RuleViolation("Office 文件结构过大或包含不支持的宏。");
    var types=zip.GetEntry("[Content_Types].xml")??throw new RuleViolation("不是有效的 Office 文件。");if(types.Length>1048576)throw new RuleViolation("Office 内容类型表过大。");
    using var stream=types.Open();using var reader=XmlReader.Create(stream,new(){DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=1048576});var xml=XDocument.Load(reader);
    var part=ext==".docx"?"word/document.xml":"xl/workbook.xml";var type=ext==".docx"?"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml":"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml";
    if(zip.GetEntry(part) is null||!xml.Descendants().Any(e=>e.Name.LocalName=="Override"&&(string?)e.Attribute("PartName")=="/"+part&&(string?)e.Attribute("ContentType")==type)||xml.Descendants().Attributes("ContentType").Any(v=>v.Value.Contains("macroEnabled",StringComparison.OrdinalIgnoreCase)))throw new RuleViolation("Office 格式不匹配或包含不支持的宏。");
   }catch(Exception ex)when(ex is InvalidDataException or XmlException){throw new RuleViolation("不是有效的 DOCX / XLSX 文件，或文件已损坏 / 加密。");}
   return ext==".docx"?"application/vnd.openxmlformats-officedocument.wordprocessingml.document":"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
  }
  throw new RuleViolation("支持 PDF、DOCX、XLSX、PNG 和 JPEG，请将旧版 Office 或 HEIC 照片另存为支持的格式。");
 }
}
