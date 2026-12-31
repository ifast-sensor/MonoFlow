using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public async Task<PageResult<KnowledgeDocument>> ProductKnowledgePageAsync(Actor a,Guid product,ListQuery q,string mode)
 {
  var scope=mode switch
  {
   "general"=>"d.scope_kind='general'",
   "available"=>"d.owner_id=@Id AND d.scope_kind<>'general' AND NOT EXISTS(SELECT 1 FROM knowledge_products p WHERE p.company_id=d.company_id AND p.document_id=d.id AND p.product_id=@product)",
   _=>"d.scope_kind='products' AND EXISTS(SELECT 1 FROM knowledge_products p WHERE p.company_id=d.company_id AND p.document_id=d.id AND p.product_id=@product)"
  };
  var where=" WHERE d.company_id=@CompanyId AND "+KnowledgeVisibleSql+" AND (d.title ILIKE @pattern ESCAPE '!' OR v.name ILIKE @pattern ESCAPE '!') AND ("+scope+")";
  var select=KnowledgeSelectFor(a.IsCustomer);var args=new{a.CompanyId,a.Id,viewer=a.Id,customer=a.IsCustomer,product,pattern=Pattern(q.Search),offset=(q.Page-1)*q.PageSize,q.PageSize};
  var total=await One<long>("SELECT count(*) FROM ("+select+where+") visible",args);
  return new(await Query<KnowledgeDocument>(select+where+" ORDER BY d.updated_at DESC,d.id LIMIT @PageSize OFFSET @offset",args),total,q.Page,q.PageSize);
 }
}
