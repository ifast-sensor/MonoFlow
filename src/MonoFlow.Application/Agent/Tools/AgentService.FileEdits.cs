using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class AgentService
{
 const string FileEditSourceSchema="""{"type":"object","additionalProperties":false,"properties":{"kind":{"type":"string","enum":["conversation","knowledge","attachment"],"description":"conversation=当前会话文件；knowledge=资料原件版本；attachment=单据附件。沿用原件读取权限。"},"id":{"type":"string","format":"uuid","description":"可直接使用读取回执 fileSource。conversation：list_conversation_files 的 id；knowledge：get_knowledge_document.versions[].id；attachment：单据详情 files[].id。不是底层 fileId、资料ID或片段ID。"}},"required":["kind","id"]}""";
 // 耗时文件处理在事务外执行，保存前再次检查参与者权限和原件版本。
 Task<ConversationFile> ReadFileEditSourceAsync(Guid conversation,Guid turn,string tool,FileEditSource source,string format)=>run.Read(async(db,a)=>{
  var context=await FileEditContext(db,a,conversation,turn,tool);
  var guard=JsonSerializer.Deserialize<AgentGuard>(context.Conversation.GuardJson)!;
  if(source.Kind=="attachment"&&!guard.Attachments.ContainsKey(source.Id)&&!guard.AttachmentReads.Contains(source.Id))
   throw new ToolArgumentsException("$.source.id",expected:"已查询单据详情 files[].id，不是 OCR 文本、会话文件 id 或底层存储 id");
  foreach(var viewer in context.Audience)await FileEditService.ReadSourceAsync(db,viewer,conversation,source,format,false);
  return await FileEditService.ReadSourceAsync(db,a,conversation,source,format);
 });
 // 文件编辑是直接执行：只生成会话文件，不创建提案/确认卡；结果文件由本轮产出展示。
 Task<(string Text,bool Prepared)> SaveFileEditResultAsync(Guid conversation,Guid turn,string tool,string format,FileEditSource source,ConversationFile original,Guid resultId,string name,byte[] bytes,string hash,CancellationToken token)=>run.Write(async(db,a)=>{
  var context=await FileEditContext(db,a,conversation,turn,tool);
  if(!(await db.AgentPolicyAsync(a.CompanyId)).EnableArtifacts)throw new RuleViolation("文件生成功能已关闭。");
  await RecheckFileEditSource(db,context.Audience,conversation,source,original,format);
  var file=await SaveFileEditFileAsync(db,a,conversation,format,source,original.Name,original.Sha256,resultId,name,bytes,hash);
  await RememberFileEditSource(db,a,context.Conversation,source,file.Id);token.ThrowIfCancellationRequested();
  return(FileEditReceipt(file),false);
 });
 static async Task<ConversationFile> SaveFileEditFileAsync(IWorkspace db,Actor a,Guid conversation,string format,FileEditSource source,string sourceName,string sourceHash,Guid resultId,string name,byte[] bytes,string hash)
 {
  var file=new ConversationFile{Id=resultId,ConversationId=conversation,Sequence=await db.NextConversationSequenceAsync(a,conversation),Name=name,ContentType=format=="image"?ImageContent.Validate(bytes,FileUploadLimits.MaximumBytes):FileEditService.ContentType(format),Size=bytes.LongLength,Sha256=hash,Data=bytes};
  file.OriginJson=JsonSerializer.Serialize(new KnowledgeOrigin(format,conversation,Guid.Empty,0,[new(source.Kind switch{"conversation"=>"file","attachment"=>"attachment",_=>"knowledge_version"},source.Id,sourceName,"",sourceHash)]));
  await db.AddConversationFileAsync(a,file);
  return file;
 }
 static string FileEditReceipt(ConversationFile file)=>JsonSerializer.Serialize(new{status="completed",resultId=file.Id,file=new{file.Id,file.Name,file.Size,file.Sha256},businessSaved=false,requiresUserConfirmation=false,guidance="文件修改已直接生成并保存为会话文件；原件未变，可用 resultId 继续入库、关联附件或下载。"},ContextJson);
 static string FileEditName(string value,string extension)
 {
  var name=Rules.Required(value,"文件名",180);
  if(name!=Path.GetFileName(name.Replace('\\','/'))||name.Any(char.IsControl)||!name.EndsWith(extension,StringComparison.OrdinalIgnoreCase))throw new RuleViolation("结果文件名须以 "+extension+" 结尾，不能含路径。","file_parameters");return name;
 }
 static async Task<(AgentConversation Conversation,AgentTurn Turn,IReadOnlyList<Actor> Audience,Actor Executor)> FileEditContext(IWorkspace db,Actor a,Guid conversation,Guid turn,string tool)
 {
  var running=await Running(db,a,conversation,turn);var c=await Access(db,a,conversation);var audience=await Audience(db,a,c);var executor=c.Kind=="group"?audience.Single(v=>v.Id==running.ExecutorUserId):a;var policy=await db.AgentPolicyAsync(a.CompanyId);
  var tools=c.Kind=="group"?GroupTools(a,executor,audience,policy.EnableStateActions,policy.EnableArtifacts):CachedTools(a,stateActions:policy.EnableStateActions,artifacts:policy.EnableArtifacts,templateOnly:c.TemplateId is not null);
  if(!tools.Any(t=>t.Name==tool))throw new RuleViolation("当前会话未开放文件编辑工具。","document_access_denied");return(c,running,audience,executor);
 }
 static async Task RecheckFileEditSource(IWorkspace db,IReadOnlyList<Actor> audience,Guid conversation,FileEditSource source,ConversationFile expected,string format)
 {foreach(var actor in audience){var file=await FileEditService.ReadSourceAsync(db,actor,conversation,source,format,false);if(file.Sha256!=expected.Sha256||file.Name!=expected.Name)throw new RuleViolation("文件原件已变化。","document_integrity_failed");}}
 static async Task RememberFileEditSource(IWorkspace db,Actor a,AgentConversation c,FileEditSource source,Guid? resultId=null)
 {
  var guard=JsonSerializer.Deserialize<AgentGuard>(c.GuardJson)!;
  if(resultId is Guid result)guard.Files.Add(result);
  if(source.Kind=="conversation")guard.Files.Add(source.Id);else if(source.Kind=="attachment")guard.AttachmentReads.Add(source.Id);else guard.KnowledgeDocuments.Add((await db.KnowledgeVersionAsync(a.CompanyId,source.Id))!.DocumentId);
  await db.UpdateAgentGuardAsync(a,c.Id,guard);
 }
}
