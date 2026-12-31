using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static void AddKnowledgePublicationTools(Actor a,List<AgentTool> tools)
 {
  if(!a.Has("knowledge.view")||!a.Has("knowledge.write")||!a.Has("product.view"))return;
  tools.Add(new("prepare_product_document","准备产品资料入库提案：导入当前会话原件，或生成 Markdown 产品文档，并关联已查询产品。导入时 fileId 填会话文件 ID、content=null；生成时 fileId=null、content 填完整正文。sourceFiles/sourceChunks 列出实际采用的会话文件和检索片段 ID；无来源填空数组，不虚构参数。visibility 按用户意图选择，仅自己用 private，内部共享用 shared，客户可用用 customer（入库后仍须另行发布版本）。提交后保存并排队解析索引，入库不等于已可检索；为已有资料加新版本使用 prepare_knowledge_version；可与产品创建、参数更新一起放入 prepare_operations。",ToolSchema("""
  {"type":"object","additionalProperties":false,"properties":{"productId":PRODUCT,"title":{"type":"string","minLength":1,"maxLength":180,"description":"资料标题，字段名是 title"},"visibility":{"type":"string","enum":["private","shared","customer"],"description":"private 仅本人，shared 内部共享，customer 客户可用；不使用 company"},"fileId":{"type":["string","null"],"format":"uuid","description":"必须提交此键。导入时用 list_conversation_files 的会话文件 id；生成正文时填 null。不是资料 documentId、版本 id 或底层 fileId，不能填空字符串。"},"content":{"type":["string","null"],"maxLength":24000,"description":"导入原件时填 null；生成文档时填写完整 Markdown 正文，并将 fileId 填 null"},"sourceFiles":{"type":"array","maxItems":10,"items":{"type":"string","format":"uuid"},"description":"实际采用的已查询会话文件 id；无来源填 []，资料库来源使用 sourceChunks"},"sourceChunks":{"type":"array","maxItems":20,"items":{"type":"string","format":"uuid"},"description":"search_knowledge 的 items.id（检索片段 id）；不是 documentId 或 versionId。无来源填 []。"}},"required":["productId","title","visibility","fileId","content","sourceFiles","sourceChunks"]}
  """.Replace("PRODUCT",JsonSerializer.Serialize(ProductIdField())))));
 }
 static async Task<(string Text,bool Prepared)> PrepareKnowledgePublication(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckObject(args,"productId","title","visibility","fileId","content","sourceFiles","sourceChunks");
  var productId=ReadReference(args.GetProperty("productId"),"$.productId");
  var title=ReadText(args.GetProperty("title"),"$.title");
  var visibility=ReadText(args.GetProperty("visibility"),"$.visibility");
  var fileId=ReadOptionalId(args.GetProperty("fileId"),"$.fileId");
  // 导入原件时正文为 null；生成模式下必须提供正文。
  var contentNode=args.GetProperty("content");var content=contentNode.ValueKind==JsonValueKind.Null?(string?)null:ReadText(contentNode,"$.content");
  var fileNodes=args.GetProperty("sourceFiles");if(fileNodes.ValueKind!=JsonValueKind.Array)throw ArgumentError("$.sourceFiles","会话文件 id 组成的 JSON 数组；无来源填 []",fileNodes);
  var chunkNodes=args.GetProperty("sourceChunks");if(chunkNodes.ValueKind!=JsonValueKind.Array)throw ArgumentError("$.sourceChunks","检索片段 id 组成的 JSON 数组；无来源填 []",chunkNodes);
  var sourceFiles=new List<Guid>();var fileIndex=0;foreach(var value in fileNodes.EnumerateArray())sourceFiles.Add(ReadReference(value,$"$.sourceFiles[{fileIndex++}]"));
  var sourceChunks=new List<Guid>();var chunkIndex=0;foreach(var value in chunkNodes.EnumerateArray())sourceChunks.Add(ReadReference(value,$"$.sourceChunks[{chunkIndex++}]"));
  var input=new KnowledgePublicationInput(Guid.NewGuid(),productId,title,visibility,fileId,content,[..sourceFiles],[..sourceChunks]);
  if(fileId.HasValue&&!string.IsNullOrEmpty(content))throw ArgumentError("$.content","导入会话原件时填 null；生成正文时将 fileId 填 null",contentNode);
  if(!fileId.HasValue&&string.IsNullOrWhiteSpace(content))throw ArgumentError("$.content","fileId=null 时填写完整 Markdown 正文；导入原件则填写会话文件 id",contentNode);
  if(!guard.Products.Contains(input.ProductId))throw ReferenceError("$.productId",productId,guard.Products.Take(10).Select(id=>new{id}));
  // 来源标识分属不同目录，精确指出错误项，保留所有权限和来源完整性检查。
  if(fileId is Guid imported&&!guard.Files.Contains(imported))throw ReferenceError("$.fileId",imported,guard.Files.Take(10).Select(id=>new{id}));
  for(var i=0;i<sourceFiles.Count;i++)if(!guard.Files.Contains(sourceFiles[i]))throw ReferenceError($"$.sourceFiles[{i}]",sourceFiles[i],guard.Files.Take(10).Select(id=>new{id}));
  for(var i=0;i<sourceChunks.Count;i++)if(!guard.Knowledge.Any(k=>k.ChunkId==sourceChunks[i]))throw ReferenceError($"$.sourceChunks[{i}]",sourceChunks[i],guard.Knowledge.Take(10).Select(k=>new{id=k.ChunkId}));
  foreach(var viewer in audience)await ProductDocumentIntake.Sources(db,viewer,conversation,input);
  var preview=await ProductDocumentIntake.Preview(db,executor,conversation,input);
  await AddModuleProposal(db,requester,executor,conversation,running,"knowledge",input.FileId.HasValue?"import":"compose",input,preview);
  return("产品资料已准备，等待核对正文、来源、产品和可见范围；尚未入库。",true);
 }
 static async Task ReadKnowledgePublication(IWorkspace db,Actor a,AgentProposal p)
 {
  await ProductDocumentIntake.Sources(db,a,p.ConversationId,JsonSerializer.Deserialize<KnowledgePublicationInput>(p.PayloadJson)!);
  if(p.State=="confirmed"&&p.ResultId is Guid id)await KnowledgeService.Readable(db,a,id);
 }
 static async Task<Guid> ConfirmKnowledgePublication(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=JsonSerializer.Deserialize<KnowledgePublicationInput>(p.PayloadJson)!;var preview=await ProductDocumentIntake.Preview(db,a,p.ConversationId,input);
  if(!await ModulePreviewMatches(db,a,p,preview,record))return Guid.Empty;
  var id=await ProductDocumentIntake.Save(db,a,p.ConversationId,input,preview,p.Id);
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,preview.Title);return id;
 }
}
