using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public async Task LockOpenArtifactConversationAsync(Actor a,Guid id)
 {
  if(!await One<bool>("SELECT true FROM agent_conversations WHERE company_id=@CompanyId AND id=@id AND NOT closed FOR UPDATE",new{a.CompanyId,id}))throw new RuleViolation("会话已删除或不可访问。");
 }
 const string ArtifactSelect="id,conversation_id,turn_id,title,content AS content_json,content_hash,layout,source_json,created_by,created_at";
 public async Task SaveArtifactAsync(Actor a,AgentArtifact artifact,IReadOnlyList<ArtifactSource> sources)
 {
  await Execute("""
   INSERT INTO agent_artifacts(id,company_id,conversation_id,turn_id,title,content,content_hash,layout,source_json,created_by)
   VALUES(@Id,@CompanyId,@ConversationId,@TurnId,@Title,@ContentJson,@ContentHash,@Layout,@sources,@by)
   ON CONFLICT(company_id,id) DO NOTHING
   """,new{artifact.Id,a.CompanyId,artifact.ConversationId,artifact.TurnId,artifact.Title,artifact.ContentJson,artifact.ContentHash,artifact.Layout,sources=JsonSerializer.Serialize(sources),by=a.Id});
  await Audit(a,"agent.artifact.save",artifact.Id,"保存小易产物草稿 · "+artifact.Title);
 }
 public Task<AgentArtifact?> ArtifactAsync(Guid company,Guid id)=>One<AgentArtifact>($"SELECT {ArtifactSelect} FROM agent_artifacts WHERE company_id=@company AND id=@id",new{company,id});
 public Task<IReadOnlyList<AgentArtifact>> ArtifactsAsync(Guid company,Guid conversation)=>Query<AgentArtifact>($"SELECT {ArtifactSelect} FROM agent_artifacts WHERE company_id=@company AND conversation_id=@conversation ORDER BY created_at DESC,id DESC",new{company,conversation});
 public async Task SaveArtifactFileAsync(Actor a,AgentArtifact artifact,string format,byte[] data,string sha256,string snapshotHash)
 {
  var fileId=await fileService.UploadAsync(a,ArtifactFormats.FileName(artifact.Title,format),ArtifactFormats.ContentType(format),data,sha256);
  await Execute("""
   INSERT INTO agent_artifact_files(id,company_id,artifact_id,conversation_id,format,file_id,content_hash,size,created_by)
   VALUES(@Id,@CompanyId,@ArtifactId,@ConversationId,@format,@fileId,@snapshotHash,@size,@by)
   ON CONFLICT(company_id,artifact_id,format) DO UPDATE SET file_id=excluded.file_id,content_hash=excluded.content_hash,size=excluded.size,created_by=excluded.created_by,created_at=now()
   """,new{Id=Guid.NewGuid(),a.CompanyId,ArtifactId=artifact.Id,artifact.ConversationId,format,fileId,snapshotHash,size=data.LongLength,by=a.Id});
  await Audit(a,"agent.artifact.render",artifact.Id,"生成小易产物文件 · "+format);
 }
 // content_hash here is the snapshot the file was rendered from, not the draft hash; staleness is
 // decided in the service after re-reading the source documents.
 public Task<AgentArtifactFile?> ArtifactFileAsync(Guid company,Guid artifactId,string format,bool contents=true)=>ReadFile(One<AgentArtifactFile>("""
  SELECT f.id,f.artifact_id,f.format,f.content_hash,f.size,f.file_id,a.title,a.layout FROM agent_artifact_files f
  JOIN agent_artifacts a ON a.company_id=f.company_id AND a.id=f.artifact_id
  WHERE f.company_id=@company AND f.artifact_id=@artifactId AND f.format=@format
  """,new{company,artifactId,format}),contents);
}
