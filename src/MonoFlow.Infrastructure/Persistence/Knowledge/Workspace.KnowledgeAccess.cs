using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 const string KnowledgeVisibleSql="d.removed_at IS NULL AND (CASE WHEN @customer THEN d.visibility='customer' AND d.published_version_id IS NOT NULL ELSE d.owner_id=@viewer OR d.visibility IN ('shared','customer') END)";
 const string KnowledgeAudienceSql="d.removed_at IS NULL AND (CASE WHEN @customer THEN d.visibility='customer' AND d.published_version_id IS NOT NULL ELSE d.visibility IN ('shared','customer') OR cardinality(@audience)=1 AND d.owner_id=@viewer END)";
 const string KnowledgeSearchVersionSql="CASE WHEN @customer THEN d.published_version_id ELSE d.active_version_id END";
 static string KnowledgeSelectFor(bool customer)=>customer?KnowledgeSelect.Replace("d.*,","d.*,d.published_version_id latest_version_id,d.published_version_id active_version_id,").Replace("v.id=d.latest_version_id","v.id=d.published_version_id").Replace("av.id=d.active_version_id","av.id=d.published_version_id"):KnowledgeSelect;
 public async Task ChangeKnowledgeAccessAsync(Actor a,KnowledgeDocument d,string visibility,Guid? publishedVersion,string action)
 {
  Changed(await Execute("UPDATE knowledge_documents SET visibility=@visibility,published_version_id=@publishedVersion,version=version+1,updated_at=now() WHERE company_id=@CompanyId AND id=@Id AND version=@Version",new{visibility,publishedVersion,a.CompanyId,d.Id,d.Version}));
  await Audit(a,"knowledge."+action,d.Id,JsonSerializer.Serialize(new{visibility,publishedVersion}));
 }
}
