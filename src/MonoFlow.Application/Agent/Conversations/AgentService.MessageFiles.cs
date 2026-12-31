using MonoFlow.Domain;
namespace MonoFlow.Application;

// The caller retains ownership of staged files until the message transaction commits.
public sealed record ConversationUpload(Guid Id,string Name,long Size,string Sha256,Func<Stream> OpenRead);
public sealed partial class AgentService
{
 static string MessageInput(string input,IReadOnlyList<ConversationUpload> uploads)
 {
  Rules.Length(input,4000);
  if(string.IsNullOrWhiteSpace(input)&&uploads.Count==0)throw new RuleViolation("请输入消息或添加附件。");
  if(uploads.Count>FileUploadLimits.MessageFiles)throw new RuleViolation($"每条消息最多添加 {FileUploadLimits.MessageFiles} 个附件。");
  if(uploads.Any(f=>f.Id==Guid.Empty)||uploads.Select(f=>f.Id).Distinct().Count()!=uploads.Count)throw new RuleViolation("附件标识无效或重复，请重新选择附件。");
  return input;
 }
 static async Task CheckMessageFiles(IWorkspace db,Actor a,Guid conversation,Guid turn,IReadOnlyList<ConversationUpload> uploads)
 {
  var existing=(await db.ConversationTurnFilesAsync(a,conversation,[turn])).ToArray();
  if(existing.Length!=uploads.Count||existing.Where((f,i)=>f.Id!=uploads[i].Id||f.Size!=uploads[i].Size||f.Sha256!=uploads[i].Sha256).Any())throw new RuleViolation("同一消息标识不能替换内容。");
  foreach(var upload in uploads)if((await db.ConversationFileMetadataAsync(a,upload.Id))?.OriginalName!=upload.Name)throw new RuleViolation("同一消息标识不能替换内容。");
 }
 static async Task<IReadOnlyList<Guid>> CommitMessageAttachmentsAsync(IWorkspace db,Actor a,Guid conversation,IReadOnlyList<ConversationUpload> uploads,CancellationToken token)
 {
  var ids=new List<Guid>();
  foreach(var upload in uploads){token.ThrowIfCancellationRequested();await using var input=upload.OpenRead();var file=await ConversationAttachmentService.PrepareUploadAsync(upload.Name,input,token);
   if(file.Name!=upload.Name||file.Size!=upload.Size||file.Sha256!=upload.Sha256)throw new RuleViolation("文件内容已变化，请重新选择。");
   file.Id=upload.Id;file.ConversationId=conversation;file.Sequence=await db.NextConversationSequenceAsync(a,conversation);await db.AddConversationFileAsync(a,file);ids.Add(file.Id);
  }
  return ids;
 }
}
