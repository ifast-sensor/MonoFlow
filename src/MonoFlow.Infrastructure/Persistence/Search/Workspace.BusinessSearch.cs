using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 // Apply current business access and filters before scoring. Never return indexed snapshots as business facts.
 async Task<PageResult<T>> BusinessPageAsync<T>(string select,string from,string where,string order,object arguments,ListQuery query,string kind,string alias,string lexical,string exact,string commercial="false",bool matchEvidence=false,string? accessAlias=null,bool exactOnly=false)
 {
  var args=new DynamicParameters(arguments);var context=query.BusinessSearch;var audience=context?.Audience??[];
  foreach(var viewer in audience)
  {
   if(!viewer.Active)throw new RuleViolation("会话成员权限已变化。");
   var userKey="searchUser"+args.ParameterNames.Count();args.Add(userKey,viewer.Id);args.Add(userKey+"Company",viewer.CompanyId);where+=$" AND {alias}.company_id=@{userKey}Company";
   if(kind=="product"){viewer.Require("product.view");continue;}
   if(kind=="customer_activity"){if(viewer.IsCustomer)throw new RuleViolation("客户沟通记录仅供内部人员使用。","access_denied");viewer.Require("customer.view");}
   var access=kind=="customer"?CustomerSearchAccess(viewer,alias):kind=="customer_activity"?CustomerSearchAccess(viewer,accessAlias??alias):AccessSql(viewer,kind+".view",alias,kind=="order");
   where+=" AND "+access.Replace("@Id","@"+userKey);
   if(kind is "quotation" or "order")commercial+=" AND "+AccessSql(viewer,kind+".amount.read",alias,kind=="order").Replace("@Id","@"+userKey);
  }
  if(string.IsNullOrWhiteSpace(query.Search))return await PageAsync<T>(select+(matchEvidence?",'' AS match_kind":""),from,where,order,args,query);
  var vector=context?.Vector;
  args.Add("searchTokens",SearchTokens(query.Search));
  args.Add("searchTerms",query.Search.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).Select(Pattern).ToArray());
  args.Add("searchExact",query.Search);args.Add("searchProfile",vector?.Profile.Id??"");args.Add("searchVector",vector is null?null:VectorLiteral(vector.Vector));
  // 精确核对沿用同一受众和权限过滤，不经过向量召回。
  if(exactOnly){var exactPage=await PageAsync<T>(select+(matchEvidence?",'exact_match' AS match_kind":""),from,where+" AND ("+exact+")",order,args,query);return exactPage with{SearchMode="exact"};}
  var index=$"s.company_id={alias}.company_id AND s.kind='{kind}' AND s.entity_id={alias}.id AND s.revision=j.revision AND (NOT s.commercial OR ({commercial}))";
  var textMatch="NOT EXISTS(SELECT 1 FROM unnest(@searchTerms) term WHERE s.body NOT ILIKE term ESCAPE '!')";
  var score=vector is null?"NULL::double precision":"max(1-(s.embedding <=> CAST(@searchVector AS vector))) FILTER(WHERE s.profile_id=@searchProfile AND s.embedding IS NOT NULL)";
  from+=$" LEFT JOIN LATERAL (SELECT coalesce(bool_or({textMatch}),false) text_match,{score} similarity FROM business_search_chunks s JOIN business_search_jobs j USING(company_id,kind,entity_id) WHERE {index}) bs ON true";
  var matching=$"(({exact}) OR ({lexical}) OR bs.text_match OR bs.similarity>=0.55)";
  // Exact identifiers first, then combined lexical / semantic score, deterministic ties.
  order=$"CASE WHEN ({exact}) THEN 0 ELSE 1 END, (CASE WHEN ({lexical}) THEN 2.0 WHEN bs.text_match THEN 1.0 ELSE 0.0 END+coalesce(bs.similarity,0)) DESC,"+order;
  var result=await PageAsync<T>(select+(matchEvidence?","+SearchMatchKind(exact,lexical)+" AS match_kind":""),from,where+" AND "+matching,order,args,query);
  var indexed=vector is not null&&await connection.ExecuteScalarAsync<bool>($"SELECT EXISTS(SELECT 1 {from} WHERE {where} AND bs.similarity IS NOT NULL)",args,transaction);
  return result with{SearchMode=indexed?"hybrid":"keyword_only"};
 }
 static string[] SearchTokens(string search)=>search.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries).Select(t=>t.ToLowerInvariant()).Distinct().ToArray();
 static string SearchMatchKind(string exact,string lexical,string exactKind="exact_match",string keywordKind="keywords")
  =>$"CASE WHEN ({exact}) THEN '{exactKind}' WHEN ({lexical}) THEN '{keywordKind}' WHEN bs.text_match THEN 'product_context' ELSE 'semantic_candidate' END";
 static string CustomerSearchAccess(Actor a,string alias)=>CustomerAccessSql(a,alias);
}
