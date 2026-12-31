using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public Task<IReadOnlyList<DocumentComment>> DocumentCommentsAsync(Guid company,BusinessTarget t)=>Query<DocumentComment>("SELECT c.*,u.name author FROM document_comments c JOIN users u ON u.company_id=c.company_id AND u.id=c.author_id WHERE c.company_id=@company AND c.kind=@Kind AND c.resource_id=@Id ORDER BY c.created_at DESC,c.id LIMIT 100",new{company,t.Kind,t.Id});
 public async Task SaveDocumentCommentAsync(Actor a,CommentInput c)
 {
  if(c.Version==0)await Execute($"INSERT INTO document_comments(id,company_id,{c.Target.Kind}_id,author_id,body) VALUES(@id,@CompanyId,@target,@author,@Body)",new{id=c.Id,a.CompanyId,target=c.Target.Id,author=a.Id,c.Body});
  else Changed(await Execute("UPDATE document_comments SET body=@Body,version=version+1,updated_at=now() WHERE company_id=@CompanyId AND id=@id AND author_id=@author AND version=@Version",new{a.CompanyId,id=c.Id,author=a.Id,c.Body,c.Version}));
  await Execute("INSERT INTO document_comment_revisions(company_id,comment_id,version,body) VALUES(@CompanyId,@id,@version,@Body)",new{a.CompanyId,id=c.Id,version=c.Version+1,c.Body});
  await Audit(a,"document.comment",c.Target.Id,"评论及修订已记录");
 }
}
