using System.Security.Cryptography;
using MonoFlow.Domain;
namespace MonoFlow.Application;

// 文件处理共用来源读取和完整性校验；读取不修改原件，处理结果另存为会话文件。
public static class FileEditService
{
 internal static string ContentType(string format)=>format switch{"pdf"=>"application/pdf","word"=>"application/vnd.openxmlformats-officedocument.wordprocessingml.document","excel"=>"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",_=>throw new RuleViolation("文件格式不受支持。")};
 internal static async Task<ConversationFile> ReadSourceAsync(IWorkspace db,Actor actor,Guid conversation,FileEditSource source,string format,bool contents=true)
 {
  if(!actor.Active||actor.IsCustomer)throw new RuleViolation("当前账号不能编辑文件。","document_access_denied");
  if(await db.AgentConversationAsync(actor,conversation) is not {Closed:false})throw new RuleViolation("会话不存在或不可访问。","document_access_denied");
  ConversationFile file;
  if(source.Kind=="conversation")file=await ConversationDocumentAccess.ReadAsync(db,actor,conversation,source.Id,[],contents);
  else if(source.Kind=="knowledge"){
   var version=await db.KnowledgeVersionAsync(actor.CompanyId,source.Id,contents)??throw new RuleViolation("资料版本不存在。","document_access_denied");
   var document=await KnowledgeService.Readable(db,actor,version.DocumentId);
   if(!KnowledgeAccess.CanReadVersion(actor,document,version.Id))throw new RuleViolation("资料版本不可访问。","document_access_denied");
   file=new(){Id=version.Id,FileId=version.FileId,Name=version.Name,ContentType=version.ContentType,Sha256=version.Sha256,Size=version.Size,Data=version.Data};
  }else if(source.Kind=="attachment"){
   var attachment=await AttachmentService.DownloadWithinAsync(db,actor,source.Id,contents);
   file=new(){Id=attachment.Id,FileId=attachment.FileId,Name=attachment.Name,ContentType=attachment.ContentType,Sha256=attachment.Sha256,Size=attachment.Size,Data=attachment.Data};
  }else throw new RuleViolation("文件来源须为会话附件、资料版本或单据附件。","file_parameters");
  if(format=="image"?!ImageContent.IsInline(file.ContentType):file.ContentType!=ContentType(format))throw new RuleViolation("所选文件格式与编辑工具不匹配。","file_parameters");
  if(contents&&Convert.ToHexString(SHA256.HashData(file.Data))!=file.Sha256)throw new RuleViolation("原件完整性校验失败。","document_integrity_failed");
  return file;
 }
}
