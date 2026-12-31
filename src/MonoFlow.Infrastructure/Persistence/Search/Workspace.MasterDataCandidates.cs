using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public Task<IReadOnlyList<MasterDataCandidate>> MasterDataCandidatesAsync(Actor a,string kind,string code,string name)
 {
  if(kind=="customer"){
   var grants=a.Grants.Where(g=>g.Permission=="customer.view").ToArray();
   const string access="(@all OR (@own AND c.owner_id=@viewer) OR (@business AND EXISTS(SELECT 1 FROM customer_collaborators b WHERE b.company_id=c.company_id AND b.customer_id=c.id AND b.user_id=@viewer)))";
   return Query<MasterDataCandidate>("SELECT c.id,c.code,c.name,c.active FROM customers c WHERE c.company_id=@CompanyId AND "+access+" AND (c.code=@code OR (@name<>'' AND lower(trim(c.name))=lower(trim(@name)))) ORDER BY c.code LIMIT 20",new{a.CompanyId,viewer=a.Id,code,name,all=grants.Any(g=>g.Scope==DataScope.All),own=grants.Any(g=>g.Scope is DataScope.Owner or DataScope.Business),business=grants.Any(g=>g.Scope==DataScope.Business)});
  }
  if(kind!="product")throw new RuleViolation("基础资料类型无效。");a.Require("product.view");
  return Query<MasterDataCandidate>("SELECT id,code,name,active FROM products WHERE company_id=@CompanyId AND (code=@code OR (@name<>'' AND lower(trim(name))=lower(trim(@name)))) ORDER BY code LIMIT 20",new{a.CompanyId,code,name});
 }
}
