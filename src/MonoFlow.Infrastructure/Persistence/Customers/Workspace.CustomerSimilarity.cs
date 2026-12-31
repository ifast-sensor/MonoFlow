using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public Task<IReadOnlyList<Customer>> SimilarCustomersAsync(Actor a,Guid except,string name,string taxNo)
 {
  return Query<Customer>($"SELECT c.id,c.code,c.name FROM customers c WHERE c.company_id=@CompanyId AND c.id<>@except AND {CustomerAccessSql(a,"c")} AND ((@name<>'' AND lower(trim(c.name))=lower(@name)) OR (@taxNo<>'' AND upper(replace(c.tax_no,' ',''))=upper(replace(@taxNo,' ','')))) ORDER BY c.code,c.id LIMIT 10",new{a.CompanyId,a.Id,except,name,taxNo});
 }
}
