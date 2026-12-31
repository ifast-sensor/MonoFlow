using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public async Task RenameConversationFileAsync(Actor a,FileRenameDraft d)
 {
  Changed(await Execute("UPDATE conversation_files SET display_name=@Name,name_version=name_version+1 WHERE company_id=@CompanyId AND id=@Id AND name_version=@Version AND removed_at IS NULL",new{a.CompanyId,d.Id,d.Name,d.Version}));
  var file=(await ConversationFileMetadataAsync(a,d.Id))!;await ConversationEvent(a,file.ConversationId,"file_rename",null);
  await Audit(a,"conversation.file.rename",d.Id,JsonSerializer.Serialize(new{before=d.Before,after=d.Name}));
 }
 public async Task RenameKnowledgeFileAsync(Actor a,FileRenameDraft d)
 {
  Changed(await Execute("UPDATE knowledge_documents SET version=version+1,updated_at=now() WHERE company_id=@CompanyId AND id=@DocumentId AND version=@Version AND removed_at IS NULL",new{a.CompanyId,d.DocumentId,d.Version}));
  Changed(await Execute("UPDATE knowledge_versions SET display_name=@Name WHERE company_id=@CompanyId AND id=@Id AND document_id=@DocumentId",new{a.CompanyId,d.Id,d.DocumentId,d.Name}));
  await Audit(a,"knowledge.file.rename",d.DocumentId!.Value,JsonSerializer.Serialize(new{versionId=d.Id,before=d.Before,after=d.Name}));
 }
}
