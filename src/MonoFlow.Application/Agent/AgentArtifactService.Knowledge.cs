using System.Security.Cryptography;
using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed record ArtifactKnowledgeInput(Guid DocumentId,Guid ArtifactId,Guid FileId,string Format,string Title,string Visibility,Guid? ProductId,string Sha256);
public sealed partial class AgentArtifactService
{
 internal static async Task<AgentArtifactFile> KnowledgeImportSourceAsync(IWorkspace db,Actor a,Guid conversation,Guid artifactId,string format,bool contents=true)
 {
  a.Require("knowledge.view");
  if(a.IsCustomer)throw new RuleViolation("仅内部账号可将产物存入资料库。");
  if(format is not("pdf" or "docx" or "xlsx"))throw new RuleViolation("资料库支持导入 PDF、Word、Excel 产物；HTML 请先生成其他格式。");
  await Read(db,a,conversation);
  var artifact=await db.ArtifactAsync(a.CompanyId,artifactId)??throw new RuleViolation("产物不存在或不可访问。");
  if(artifact.ConversationId!=conversation)throw new RuleViolation("产物不属于当前会话。");
  await ReadableWithinAsync(db,a,artifactId,format);
  return await db.ArtifactFileAsync(a.CompanyId,artifactId,format,contents)??throw new RuleViolation("请先生成所选格式的产物文件。");
 }
 internal static async Task<AgentMaintenancePreview> PreviewKnowledgeImportAsync(IWorkspace db,Actor a,Guid conversation,ArtifactKnowledgeInput input,bool write=true)
 {
  if(write)a.Require("knowledge.write");
  var file=await KnowledgeImportSourceAsync(db,a,conversation,input.ArtifactId,input.Format,contents:write);
  // Files are immutable per id. History checks identity; prepare/confirm also verify the actual bytes.
  if(file.FileId!=input.FileId||write&&Convert.ToHexString(SHA256.HashData(file.Data))!=input.Sha256)throw new RuleViolation("产物文件已变化，请重新准备入库提案。");
  var title=Rules.Required(input.Title,"资料标题",180);
  if(input.DocumentId==Guid.Empty||!KnowledgeAccess.ValidVisibility(input.Visibility))throw new RuleViolation("资料标识或可见范围无效。");
  string? product=null;
  if(input.ProductId is Guid productId){a.Require("product.view");var p=await db.ProductAsync(a.CompanyId,productId,false)??throw new RuleViolation("型号不存在或不可访问。");product=p.Code+" · "+p.Name;}
  return new("knowledge","artifact_import",input.DocumentId,0,title,JsonSerializer.SerializeToElement(new{}),JsonSerializer.SerializeToElement(new{
   title,filename=ArtifactFormats.FileName(file.Title,input.Format),format=input.Format,size=file.Size,sha256=input.Sha256,
   visibility=input.Visibility,product,sourceArtifactId=input.ArtifactId,
   note="保存独立资料副本并排队解析索引；删除原会话不影响资料。客户可用资料仍须另行发布。"
  }));
 }
 internal static async Task<Guid> SaveToKnowledgeAsync(IWorkspace db,Actor a,Guid conversation,ArtifactKnowledgeInput input,Guid key)
 {
  await db.LockOpenArtifactConversationAsync(a,conversation);
  await PreviewKnowledgeImportAsync(db,a,conversation,input);
  var file=await KnowledgeImportSourceAsync(db,a,conversation,input.ArtifactId,input.Format);
  // Snapshot provenance does not require the source conversation or artifact to survive.
  var origin=new KnowledgeOrigin("artifact",conversation,input.ProductId??Guid.Empty,0,[new("artifact",input.ArtifactId,file.Title,input.Format,input.Sha256)]);
  return await KnowledgeService.SaveUploadWithinAsync(db,a,new(input.DocumentId,0,key,input.Title){Visibility=input.Visibility,ProductId=input.ProductId},
   new(){Id=Guid.NewGuid(),Name=ArtifactFormats.FileName(file.Title,input.Format),Data=file.Data,OriginJson=JsonSerializer.Serialize(origin)});
 }
}
