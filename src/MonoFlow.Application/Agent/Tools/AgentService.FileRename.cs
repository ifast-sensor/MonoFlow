using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static void AddFileRenameTool(List<AgentTool> tools)=>tools.Add(new("prepare_file_rename","准备重命名会话附件或资料原件的确认卡，只改文件名，保留内容、引用和提取结果，不生成副本，不改资料标题。source=conversation 时 id 来自 list_conversation_files，仅上传者或会话所有者可改；source=knowledge 时 id 为 get_knowledge_document 返回的版本 id，仅资料所有者可改且需要 knowledge.write。name 必须保留原扩展名。相同文件名可能对应不同附件，先核对 id；多个文件可使用 prepare_operations。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"source":{"type":"string","enum":["conversation","knowledge"]},"id":{"type":"string","format":"uuid"},"name":{"type":"string","minLength":1,"maxLength":180}},"required":["source","id","name"]}""")));
 static async Task<(string Text,bool Prepared)> PrepareFileRename(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckObject(args,"source","id","name");var source=ReadText(args.GetProperty("source"),"$.source");var id=ReadReference(args.GetProperty("id"),"$.id");var name=ReadText(args.GetProperty("name"),"$.name");
  var input=await FileRenameService.Prepare(db,executor,conversation,source,id,name);
  if(source=="conversation"?!guard.Files.Contains(id):input.DocumentId is not Guid document||!guard.MasterEdits.ContainsKey("knowledge/"+document))throw new ToolArgumentsException("$.id",expected:"先查询当前会话附件清单或资料版本详情，再使用其中的真实文件标识",actual:"文件尚未查询");
  foreach(var viewer in audience)await FileRenameService.Prepare(db,viewer,conversation,source,id,name,false);
  if(input.Before==input.Name)throw new RuleViolation("文件名未变化，无需重命名。");
  await AddModuleProposal(db,requester,executor,conversation,running,"file","rename",input,RenamePreview(input));
  return("文件重命名已准备，尚未保存。",true);
 }
 static AgentMaintenancePreview RenamePreview(FileRenameDraft d)=>new("file","rename",d.Id,d.Version,d.Before,Snapshot(new{filename=d.Before}),Snapshot(new{filename=d.Name}));
 static async Task<object> FileRenamePreview(IWorkspace db,Actor a,AgentProposal p)=>RenamePreview(await FileRenameService.Recheck(db,a,p.ConversationId,JsonSerializer.Deserialize<FileRenameDraft>(p.PayloadJson)!));
 static async Task ReadFileRename(IWorkspace db,Actor a,AgentProposal p)
 {
  var d=JsonSerializer.Deserialize<FileRenameDraft>(p.PayloadJson)!;await FileRenameService.Prepare(db,a,p.ConversationId,d.Source,d.Id,d.Name,false);
 }
 static async Task<Guid> ConfirmFileRename(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var d=await FileRenameService.Recheck(db,a,p.ConversationId,JsonSerializer.Deserialize<FileRenameDraft>(p.PayloadJson)!);
  if(!await ModulePreviewMatches(db,a,p,RenamePreview(d),record))return Guid.Empty;
  if(d.Source=="conversation")await db.RenameConversationFileAsync(a,d);else await db.RenameKnowledgeFileAsync(a,d);
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",d.Id,d.Name);return d.Id;
 }
}
