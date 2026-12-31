using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed record KnowledgePublicationInput(Guid DocumentId,Guid ProductId,string Title,string Visibility,Guid? FileId,string? Content,Guid[] SourceFiles,Guid[] SourceChunks);
public sealed record KnowledgePublicationPreview(Guid Id,Guid ProductId,string ProductCode,string ProductName,long ProductVersion,string Title,string Visibility,string Filename,long Size,string Sha256,string? Content,KnowledgeOrigin Origin);

// Business validation and persistence are shared by individual and atomic model proposals.
internal static class ProductDocumentIntake
{
 internal static async Task<IReadOnlyList<KnowledgeOriginSource>> Sources(IWorkspace db,Actor a,Guid conversation,KnowledgePublicationInput input)
 {
  a.Require("knowledge.view");a.Require("product.view");
  var ids=input.SourceFiles.Concat(input.FileId is Guid id?[id]:[]).Distinct().ToArray();
  if(ids.Length>10||input.SourceChunks.Length>20)throw new RuleViolation("资料来源数量超出限制。");
  var sources=new List<KnowledgeOriginSource>();
  foreach(var fileId in ids){var file=await ConversationDocumentAccess.ReadAsync(db,a,conversation,fileId,[],data:false);sources.Add(new("file",file.Id,file.Name,"",file.Sha256));}
  foreach(var chunkId in input.SourceChunks.Distinct()){var chunk=await KnowledgeService.ReadChunk(db,a,chunkId);sources.Add(new("citation",chunk.Id,chunk.Title,chunk.Location,chunk.Sha256));}
  return sources;
 }
 internal static async Task<KnowledgePublicationPreview> Preview(IWorkspace db,Actor a,Guid conversation,KnowledgePublicationInput input)
 {
  a.Require("knowledge.write");var sources=await Sources(db,a,conversation,input);
  var product=await db.ProductAsync(a.CompanyId,input.ProductId,false)??throw new RuleViolation("型号不存在或不可访问。");
  if(!KnowledgeAccess.ValidVisibility(input.Visibility))throw new RuleViolation("资料可见范围无效。");
  var title=Rules.Required(input.Title,"资料标题",180);string filename,hash;long size;
  if(input.FileId is Guid fileId){if(!string.IsNullOrEmpty(input.Content))throw new RuleViolation("导入原件不能同时提供生成正文。");var file=(await db.ConversationFileMetadataAsync(a,fileId))!;filename=file.Name;size=file.Size;hash=file.Sha256;}
  else{Rules.Required(input.Content??"","资料正文",24000);filename="产品资料.md";var bytes=Encoding.UTF8.GetBytes(input.Content!);KnowledgeService.Validate(filename,bytes);size=bytes.Length;hash=Convert.ToHexString(SHA256.HashData(bytes));}
  return new(input.DocumentId,product.Id,product.Code,product.Name,product.Version,title,input.Visibility,filename,size,hash,input.Content,new(input.FileId.HasValue?"import":"compose",conversation,product.Id,product.Version,sources));
 }
 internal static async Task<Guid> Save(IWorkspace db,Actor a,Guid conversation,KnowledgePublicationInput input,KnowledgePublicationPreview preview,Guid key)
 {
  byte[] bytes;
  if(input.FileId is Guid fileId){var file=await ConversationDocumentAccess.ReadAsync(db,a,conversation,fileId,[]);bytes=file.Data;}
  else bytes=Encoding.UTF8.GetBytes(input.Content!);
  if(Convert.ToHexString(SHA256.HashData(bytes))!=preview.Sha256)throw new RuleViolation("原件完整性校验失败，不能关联。","document_integrity_failed");
  return await KnowledgeService.SaveUploadWithinAsync(db,a,new(input.DocumentId,0,key,input.Title){ProductId=input.ProductId,Visibility=input.Visibility},new(){Id=Guid.NewGuid(),Name=preview.Filename,Data=bytes,OriginJson=JsonSerializer.Serialize(preview.Origin)});
 }
}
