using System.Security.Cryptography;
using MonoFlow.Domain;
namespace MonoFlow.Application;

// Authorization is evaluated on each read, including every current audience member.
public static class ConversationDocumentAccess
{
 public static async Task<ConversationFile> ReadAsync(IWorkspace db,Actor actor,Guid conversation,Guid fileId,IReadOnlyList<Guid> audience,bool data=true,ConversationFile? expected=null)
 {
  if(!actor.Active)throw new RuleViolation("账号已停用，无法读取文档。","document_access_denied");
  var file=data?await db.ConversationFileAsync(actor,fileId):await db.ConversationFileMetadataAsync(actor,fileId);
  if(file is null||file.ConversationId!=conversation)throw new RuleViolation("文档不存在或不在当前会话授权范围。","document_access_denied");
  foreach(var viewer in audience){var member=await db.ActorAsync(viewer);if(!member.Active||await db.ConversationFileMetadataAsync(member,fileId) is null)throw new RuleViolation("文档并非当前所有成员共同可见。","document_access_denied");}
  if(data&&Convert.ToHexString(SHA256.HashData(file.Data))!=file.Sha256)throw new RuleViolation("原件完整性校验失败，无法读取。","document_integrity_failed");
  if(expected is not null&&(file.Sha256!=expected.Sha256||file.Name!=expected.Name||file.ContentType!=expected.ContentType||file.Size!=expected.Size))throw new RuleViolation("原件已变化，请重新读取。","document_integrity_failed");
  return file;
 }
}
