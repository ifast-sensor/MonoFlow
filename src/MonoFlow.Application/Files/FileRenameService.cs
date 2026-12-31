using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed record FileRenameDraft(string Source,Guid Id,Guid? DocumentId,long Version,string Before,string Name,string Sha256);
public partial interface IWorkspace
{
 Task RenameConversationFileAsync(Actor a,FileRenameDraft draft);
 Task RenameKnowledgeFileAsync(Actor a,FileRenameDraft draft);
}
// Names belong to the logical attachment/version, never to a shared stored blob.
internal static class FileRenameService
{
 internal static async Task<FileRenameDraft> Prepare(IWorkspace db,Actor a,Guid conversation,string source,Guid id,string name,bool write=true)
 {
  if(a.IsCustomer)throw new RuleViolation("文件重命名仅限内部人员。");
  string before,sha;long version;Guid? document=null;
  if(source=="conversation"){
   var file=await db.ConversationFileMetadataAsync(a,id);
   if(file is null||file.ConversationId!=conversation)throw new RuleViolation("附件不在当前会话授权范围。","document_access_denied");
   var chat=await db.AgentConversationAsync(a,conversation)??throw new RuleViolation("会话不存在。");
   if(write&&file.CreatedBy!=a.Id&&chat.OwnerId!=a.Id)throw new RuleViolation("只有上传者或会话所有者可以重命名附件。");
   before=file.Name;sha=file.Sha256;version=file.NameVersion;
  }else if(source=="knowledge"){
   return await PrepareKnowledge(db,a,id,name,write);
  }else throw new RuleViolation("请选择会话附件或资料原件。");
  name=ValidateName(name,before);
  return new(source,id,document,version,before,name,sha);
 }
 internal static async Task<FileRenameDraft> PrepareKnowledge(IWorkspace db,Actor a,Guid id,string name,bool write=true)
 {
  if(a.IsCustomer)throw new RuleViolation("文件重命名仅限内部人员。");
  var file=await db.KnowledgeVersionAsync(a.CompanyId,id)??throw new RuleViolation("资料原件不存在。");
  var document=await KnowledgeService.Readable(db,a,file.DocumentId,write);
  if(file.CleanedAt is not null)throw new RuleViolation("该历史原件已清理，不能重命名。");
  return new("knowledge",id,document.Id,document.Version,file.Name,ValidateName(name,file.Name),file.Sha256);
 }
 internal static string ValidateName(string name,string before)
 {
  name=Rules.Required(name,"文件名",180);
  if(name.Any(c=>char.IsControl(c)||"/\\:*?\"<>|".Contains(c))||name.EndsWith('.')||string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(name)))throw new RuleViolation("文件名不能包含路径、控制字符或无效字符。");
  if(!string.Equals(Path.GetExtension(name),Path.GetExtension(before),StringComparison.OrdinalIgnoreCase))throw new RuleViolation("重命名须保留原文件扩展名；转换格式请使用文件编辑功能。");
  return name;
 }
 internal static async Task<FileRenameDraft> Recheck(IWorkspace db,Actor a,Guid conversation,FileRenameDraft draft)
 {
  var current=await Prepare(db,a,conversation,draft.Source,draft.Id,draft.Name);
  if(current!=draft)throw new RuleViolation("文件名称、版本或来源已变化，请重新准备重命名。","version_conflict");
  return current;
 }
}
