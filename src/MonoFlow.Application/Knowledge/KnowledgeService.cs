using System.Security.Cryptography;
using System.Text;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class KnowledgeService(ICurrentUser current,IUnitOfWork database,IKnowledgeEmbedding? embedding=null,IImageOptimizer? images=null)
{
 public const int MaximumBytes=FileUploadLimits.MaximumBytes;
 readonly BusinessExecutor run=new(current,database);
 internal static async Task<KnowledgeDocument> Readable(IWorkspace db,Actor a,Guid id,bool write=false)
 {
  a.Require("knowledge.view");var d=await db.KnowledgeAsync(a.CompanyId,id);if(d is null||!KnowledgeAccess.CanReadDocument(a,d))throw new RuleViolation("资料不存在或不可访问。");
  if(write)KnowledgeAccess.RequireMaintain(a,d);return d;
 }
 public Task<PageResult<KnowledgeDocument>> PageAsync(ListQuery query)=>run.Read((db,a)=>{a.Require("knowledge.view");query.Validate();return db.KnowledgePageAsync(a,query);});
 internal static async Task<KnowledgeDocument> VisibleDocumentWithinAsync(IWorkspace db,Actor a,Guid id)
 {var d=await Readable(db,a,id);if(a.IsCustomer){var v=(await db.KnowledgeVersionAsync(a.CompanyId,d.PublishedVersionId!.Value))!;d.LatestVersionId=v.Id;d.ActiveVersionId=v.Id;d.ActiveRevision=v.Revision;d.Revision=v.Revision;d.Filename=v.Name;d.Size=v.Size;d.Status=v.Status;d.IndexStatus=v.IndexStatus;d.ErrorCode="";d.ProgressPage=0;d.ProgressTotal=0;}if(!a.Has("product.view"))d.Products=[];return d;}
 public Task<KnowledgeDocument> GetAsync(Guid id)=>run.Read((db,a)=>VisibleDocumentWithinAsync(db,a,id));
 public Task<IReadOnlyList<KnowledgeVersion>> VersionsAsync(Guid id)=>run.Read<IReadOnlyList<KnowledgeVersion>>(async(db,a)=>{var d=await Readable(db,a,id);var versions=await db.KnowledgeVersionsAsync(a.CompanyId,id);var visible=versions.Where(v=>v.CleanedAt is null&&KnowledgeAccess.CanReadVersion(a,d,v.Id)).ToArray();if(a.IsCustomer)foreach(var v in visible)v.OriginJson="{}";return visible;});
 public Task<KnowledgeVersion> VersionAsync(Guid id,bool download=false)=>run.Read(async(db,a)=>{var v=await db.KnowledgeVersionAsync(a.CompanyId,id)??throw new RuleViolation("资料不存在或不可访问。");var d=await Readable(db,a,v.DocumentId);if(v.CleanedAt is not null||!KnowledgeAccess.CanReadVersion(a,d,v.Id))throw new RuleViolation("资料不存在或不可访问。");if(download)v=(await db.KnowledgeVersionAsync(a.CompanyId,id,true))!;if(a.IsCustomer)v.OriginJson="{}";return v;});
 public async Task<Guid> UploadAsync(KnowledgeUpload cmd,string name,Stream input)
 {
  await run.Read(async(db,a)=>{a.Require("knowledge.view");a.Require("knowledge.write");if(cmd.ProductId is Guid product)await ProductReadable(db,a,product);if(cmd.Version!=0){var d=await Readable(db,a,cmd.DocumentId,true);CheckUploadProduct(d,cmd.ProductId);}return true;});
  if(!KnowledgeAccess.ValidVisibility(cmd.Visibility))throw new RuleViolation("资料可见范围无效。");
  if(cmd.DocumentId==Guid.Empty||cmd.Version<0)throw new RuleViolation("资料标识或版本无效。");var title=Rules.Required(cmd.Title,"资料标题",180);name=Path.GetFileName(name.Replace('\\','/')).Trim();Rules.Required(name,"文件名",180);if(name.Any(char.IsControl))throw new RuleViolation("文件名包含无效字符。");
  using var output=new MemoryStream();var buffer=new byte[81920];int count;while((count=await input.ReadAsync(buffer))>0){if(output.Length+count>MaximumBytes)throw new RuleViolation("知识原件不能超过 50 MB。");await output.WriteAsync(buffer.AsMemory(0,count));}var bytes=await ImageUploads.PrepareAsync(name,output.ToArray(),images);
  return await run.Write((db,a)=>SaveUploadWithinAsync(db,a,cmd with{Title=title},new(){Id=Guid.NewGuid(),Name=name,Data=bytes}));
 }
 // Shared transaction boundary for UI uploads and confirmed conversation imports/documents.
 internal static async Task<Guid> SaveUploadWithinAsync(IWorkspace db,Actor a,KnowledgeUpload cmd,KnowledgeVersion file)
 {
  a.Require("knowledge.view");a.Require("knowledge.write");
  if(cmd.DocumentId==Guid.Empty||cmd.Version<0||!KnowledgeAccess.ValidVisibility(cmd.Visibility))throw new RuleViolation("资料标识、版本或可见范围无效。");
  var title=Rules.Required(cmd.Title,"资料标题",180);var name=Rules.Required(file.Name,"文件名",180);
  if(name!=Path.GetFileName(name.Replace('\\','/'))||name.Any(char.IsControl))throw new RuleViolation("文件名包含无效字符。");
  file.ContentType=Validate(name,file.Data);file.Size=file.Data.Length;file.Sha256=Convert.ToHexString(SHA256.HashData(file.Data));
  if(cmd.ProductId is Guid product)await ProductReadable(db,a,product);
  KnowledgeDocument? old=null;if(cmd.Version!=0){old=await Readable(db,a,cmd.DocumentId,true);CheckUploadProduct(old,cmd.ProductId);}
  object identity=cmd.ProductId is null&&cmd.Visibility=="private"?new{cmd.DocumentId,cmd.Version,title,name,hash=file.Sha256}:new{cmd.DocumentId,cmd.Version,title,name,hash=file.Sha256,cmd.ProductId,cmd.Visibility};
  return await BusinessExecutor.Once(db,a,"knowledge.upload",cmd.Key,identity,async()=>
  {
   if(old is not null)BusinessExecutor.Version(old.Version,cmd.Version);else if(await db.KnowledgeAsync(a.CompanyId,cmd.DocumentId)is not null)throw new RuleViolation("资料标识已存在。");
   var id=await db.AddKnowledgeAsync(a,cmd with{Title=title},file);
   if(old is null){if(cmd.ProductId is Guid target){var d=(await db.KnowledgeAsync(a.CompanyId,id))!;await db.SetKnowledgeScopeAsync(a,d,new(id,d.Version,cmd.Key,"products",[target]));}if(cmd.Visibility!="private"){var d=(await db.KnowledgeAsync(a.CompanyId,id))!;await db.ChangeKnowledgeAccessAsync(a,d,cmd.Visibility,null,"visibility");}}
   return id;
  });
 }

 public Task<Guid> ActAsync(KnowledgeAction cmd,string action)=>action=="visibility"?SetVisibilityAsync(new(cmd.Id,cmd.Version,cmd.Key,"visibility",cmd.Value)):run.Write((db,a)=>ActWithinAsync(db,a,cmd,action));
 // Shared transaction boundary for the page and confirmed agent proposals.
 internal static async Task<Guid> ActWithinAsync(IWorkspace db,Actor a,KnowledgeAction cmd,string action){var d=await Readable(db,a,cmd.Id,true);if(action=="remove")a.Require("knowledge.remove");return await BusinessExecutor.Once(db,a,"knowledge."+action,cmd.Key,cmd,async()=>{BusinessExecutor.Version(d.Version,cmd.Version);if(action is not("retry" or "index-retry" or "cancel" or "remove"))throw new RuleViolation("资料操作无效。");if(action=="remove")Rules.Required(cmd.Value,"移除原因",500);if(action=="retry")BusinessExecutor.State(d.Status,"failed","cancelled");if(action=="index-retry"){BusinessExecutor.State(d.Status,"extracted");BusinessExecutor.State(d.IndexStatus,"failed","cancelled");}if(action=="cancel"&&d.Status=="extracted")BusinessExecutor.State(d.IndexStatus,"queued","indexing");else if(action=="cancel")BusinessExecutor.State(d.Status,"queued","extracting");await db.ChangeKnowledgeAsync(a,d,action,cmd.Value);return d.Id;});}
 // Agent-facing detail: metadata plus the versions this actor may read.
 internal static async Task<(KnowledgeDocument Document,IReadOnlyList<KnowledgeVersion> Versions)> DetailWithinAsync(IWorkspace db,Actor a,Guid id)
 {
  var d=await Readable(db,a,id);var versions=await db.KnowledgeVersionsAsync(a.CompanyId,id);
  return(d,versions.Where(v=>v.CleanedAt is null&&KnowledgeAccess.CanReadVersion(a,d,v.Id)).ToArray());
 }
 public static string Validate(string name,byte[] bytes)
 {
  if(bytes.Length==0||bytes.Length>MaximumBytes)throw new RuleViolation("请选择非空且不超过 50 MB 的知识文件。");var ext=Path.GetExtension(name).ToLowerInvariant();if(ext is ".pdf" or ".png" or ".jpg" or ".jpeg" or ".docx" or ".xlsx")return AttachmentService.ValidateContent(name,bytes,MaximumBytes);
  if(ext is not(".txt" or ".md"))throw new RuleViolation("当前支持 PDF、PNG、JPG、UTF-8 TXT、MD、DOCX 和 XLSX。");
  try{var text=new UTF8Encoding(false,true).GetString(bytes);if(text.Any(c=>char.IsControl(c)&&c is not('\r' or '\n' or '\t')))throw new RuleViolation("文本包含不支持的控制字符。");if(string.IsNullOrWhiteSpace(text.TrimStart('\uFEFF')))throw new RuleViolation("文件没有可提取正文。");}catch(DecoderFallbackException){throw new RuleViolation("文本文件须使用 UTF-8 编码。");}return "text/plain; charset=utf-8";
 }
}
