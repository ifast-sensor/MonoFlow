using System.Security.Cryptography;
using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static void AddArtifactKnowledgeTool(Actor a,List<AgentTool> tools)
 {
  if(a.IsCustomer||!a.Has("knowledge.view")||!a.Has("knowledge.write"))return;
  tools.Add(new("prepare_artifact_knowledge","将当前会话已生成的 PDF、DOCX、XLSX 产物准备为资料库入库提案。artifactId 与 format 使用本会话真实产物回执；不支持 HTML。确认标题、可见范围及可选产品关联后保存独立副本，删除会话不影响入库资料。不会重新生成或改写原文件。入库后排队解析索引，不等于已可检索；customer 范围仍需另行发布。",ToolSchema("""
   {"type":"object","additionalProperties":false,"properties":{"artifactId":{"type":"string","format":"uuid"},"format":{"type":"string","enum":["pdf","docx","xlsx"]},"title":{"type":"string","minLength":1,"maxLength":180},"visibility":{"type":"string","enum":["private","shared","customer"]},"productId":{"type":["string","null"],"description":"可选关联产品 ID；不关联填 null"}},"required":["artifactId","format","title","visibility","productId"]}
   """)));
 }
 static async Task<(string Text,bool Prepared)> PrepareArtifactKnowledge(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckObject(args,"artifactId","format","title","visibility","productId");
  var id=ReadReference(args.GetProperty("artifactId"),"$.artifactId");var format=ReadText(args.GetProperty("format"),"$.format");
  var product=ReadOptionalId(args.GetProperty("productId"),"$.productId");
  if(!guard.Artifacts.Contains(id))throw new RuleViolation("请使用当前会话已确认并生成的产物。");
  if(product is Guid pid&&!guard.Products.Contains(pid))throw new RuleViolation("请先查询要关联的产品。");
  var file=await AgentArtifactService.KnowledgeImportSourceAsync(db,executor,conversation,id,format);
  var input=new ArtifactKnowledgeInput(Guid.NewGuid(),id,file.FileId,format,ReadText(args.GetProperty("title"),"$.title"),ReadText(args.GetProperty("visibility"),"$.visibility"),product,Convert.ToHexString(SHA256.HashData(file.Data)));
  foreach(var viewer in audience)await AgentArtifactService.PreviewKnowledgeImportAsync(db,viewer,conversation,input,false);
  var preview=await AgentArtifactService.PreviewKnowledgeImportAsync(db,executor,conversation,input);
  await AddModuleProposal(db,requester,executor,conversation,running,"knowledge","artifact_import",input,preview);
  return("产物入库提案已准备，等待核对确认；尚未保存资料。",true);
 }
 static async Task ReadArtifactKnowledge(IWorkspace db,Actor a,AgentProposal p)
 {
  if(p.State=="confirmed"&&p.ResultId is Guid id){await KnowledgeService.Readable(db,a,id);return;}
  await AgentArtifactService.PreviewKnowledgeImportAsync(db,a,p.ConversationId,JsonSerializer.Deserialize<ArtifactKnowledgeInput>(p.PayloadJson)!,false);
 }
 static async Task<Guid> ConfirmArtifactKnowledge(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=JsonSerializer.Deserialize<ArtifactKnowledgeInput>(p.PayloadJson)!;
  var preview=await AgentArtifactService.PreviewKnowledgeImportAsync(db,a,p.ConversationId,input);
  if(!await ModulePreviewMatches(db,a,p,preview,record))return Guid.Empty;
  var id=await AgentArtifactService.SaveToKnowledgeAsync(db,a,p.ConversationId,input,p.Id);
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,preview.Name);
  return id;
 }
}
