using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public Task<IReadOnlyList<Guid>> ReferencedKnowledgeVersionsAsync(Guid company,Guid document)=>Query<Guid>("SELECT source_version_id FROM knowledge_corrections WHERE company_id=@company AND document_id=@document UNION SELECT submitted_version_id FROM knowledge_corrections WHERE company_id=@company AND document_id=@document AND submitted_version_id IS NOT NULL",new{company,document});
 public async Task CleanKnowledgeVersionsAsync(Actor a,KnowledgeDocument d,Guid[] versions)
 {
  // Optimistic document update serializes uploads/publication with cleanup; a race rolls back all work.
  Changed(await Execute("UPDATE knowledge_documents SET version=version+1,updated_at=now() WHERE company_id=@CompanyId AND id=@Id AND version=@Version AND latest_version_id<>ALL(@ids) AND (active_version_id IS NULL OR active_version_id<>ALL(@ids)) AND (published_version_id IS NULL OR published_version_id<>ALL(@ids))",new{a.CompanyId,d.Id,d.Version,ids=versions}));
  var args=new{a.CompanyId,ids=versions};
  await Execute("""
   DELETE FROM knowledge_embedding_jobs WHERE company_id=@CompanyId AND chunk_id IN (SELECT id FROM knowledge_chunks WHERE company_id=@CompanyId AND version_id=ANY(@ids));
   DELETE FROM knowledge_embeddings WHERE chunk_id IN (SELECT id FROM knowledge_chunks WHERE company_id=@CompanyId AND version_id=ANY(@ids));
   DELETE FROM knowledge_chunks WHERE company_id=@CompanyId AND version_id=ANY(@ids);
   DELETE FROM knowledge_page_images WHERE company_id=@CompanyId AND version_id=ANY(@ids);
   DELETE FROM knowledge_extraction_pages WHERE job_id IN (SELECT id FROM knowledge_jobs WHERE company_id=@CompanyId AND version_id=ANY(@ids));
   UPDATE knowledge_jobs SET status='cancelled',lease=NULL,lease_until=NULL WHERE company_id=@CompanyId AND version_id=ANY(@ids);
   UPDATE knowledge_index_jobs SET status='cancelled',lease=NULL,lease_until=NULL WHERE company_id=@CompanyId AND version_id=ANY(@ids);
   UPDATE knowledge_versions v SET file_id=NULL,cleaned_at=now(),cleaned_metadata=jsonb_build_object('name',r.name,'contentType',r.content_type,'size',r.size,'sha256',r.sha256),sections_json='[]',status='cancelled'
    FROM knowledge_versions_read r WHERE v.company_id=@CompanyId AND v.id=ANY(@ids) AND r.id=v.id AND r.company_id=v.company_id AND v.cleaned_at IS NULL;
   """,args);
  await Audit(a,"knowledge.versions.cleanup",d.Id,JsonSerializer.Serialize(new{versions}));
 }
}
