using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class KnowledgeService
{
 public Task<Guid> SetScopeAsync(KnowledgeScope cmd)=>run.Write((db,a)=>SetScopeWithinAsync(db,a,cmd));
 // Shared transaction boundary for the page and confirmed agent proposals.
 internal static async Task<Guid> SetScopeWithinAsync(IWorkspace db,Actor a,KnowledgeScope cmd){var d=await Readable(db,a,cmd.Id,true);return await BusinessExecutor.Once(db,a,"knowledge.scope",cmd.Key,cmd,async()=>{BusinessExecutor.Version(d.Version,cmd.Version);if(cmd.Products.Length>20||cmd.Products.Distinct().Count()!=cmd.Products.Length||cmd.Kind is not("unassigned" or "general" or "products")||cmd.Kind=="products"&&cmd.Products.Length==0||cmd.Kind!="products"&&cmd.Products.Length!=0)throw new RuleViolation("请选择通用资料、待归类或 1～20 个关联型号。");if(cmd.Products.Length>0){a.Require("product.view");foreach(var id in cmd.Products)if(await db.ProductAsync(a.CompanyId,id,false)is null)throw new RuleViolation("关联型号不存在。");}await db.SetKnowledgeScopeAsync(a,d,cmd);return d.Id;});}
 internal static async Task<string[]> ValidateSearch(IWorkspace db,Actor a,IReadOnlyList<Actor> audience,string query,Guid? product)
 {
  if(audience.Count==0||!audience.Any(v=>v.Id==a.Id))throw new RuleViolation("资料不可访问。");
  audience.RequireAll("knowledge.view");foreach(var viewer in audience)if(viewer.CompanyId!=a.CompanyId)throw new RuleViolation("资料不可访问。");if(product.HasValue)audience.RequireAll("product.view");
  query=Rules.Required(query,"检索关键词",100);var terms=query.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();if(query.Length<2||terms.Length>8)throw new RuleViolation("请输入至少两个字符、最多八个关键词。");if(product.HasValue&&await db.ProductAsync(a.CompanyId,product.Value,false)is null)throw new RuleViolation("型号不存在。");
  return terms;
 }
 internal static async Task<KnowledgeSearchResult> SearchResultWithin(IWorkspace db,Actor a,IReadOnlyList<Actor> audience,string query,Guid? product,EmbeddingQuery? vector)
 {
  var terms=await ValidateSearch(db,a,audience,query,product);var ids=audience.Select(v=>v.Id).Distinct().ToArray();var customers=audience.Any(v=>v.IsCustomer);
  return vector is null?new(await db.SearchKnowledgeAsync(a,ids,terms,product,customers),"keyword_only"):await db.HybridKnowledgeAsync(a,ids,terms,product,vector,customers);
 }
 internal static Task<KnowledgeSearchScope> SearchScopeWithin(IWorkspace db,Actor a,IReadOnlyList<Actor> audience,Guid? product)
 {
  var ids=audience.Select(v=>v.Id).Distinct().ToArray();
  return db.KnowledgeSearchScopeAsync(a,ids,product,audience.Any(v=>v.IsCustomer));
 }
 internal static async Task<IReadOnlyList<KnowledgeChunk>> SearchWithin(IWorkspace db,Actor a,IReadOnlyList<Actor> audience,string query,Guid? product)=>(await SearchResultWithin(db,a,audience,query,product,null)).Items;
 public async Task<KnowledgeSearchResult> SearchResultAsync(string query,Guid? product=null,CancellationToken token=default)
 {
  var actor=await run.Read(async(db,a)=>{await ValidateSearch(db,a,[a],query,product);return a;});
  using var user=DocumentWorkContext.Use(actor.CompanyId,actor.Id);
  var vector=await KnowledgeVectors.TryQueryAsync(embedding,query,token);
  return await run.Read((db,a)=>SearchResultWithin(db,a,[a],query,product,vector));
 }
 public async Task<IReadOnlyList<KnowledgeChunk>> SearchAsync(string query,Guid? product=null)=>(await SearchResultAsync(query,product)).Items;
 public Task<KnowledgePageCacheStatus> PageCacheStatusAsync()=>run.Read((db,a)=>{a.Require("system.model");if(a.IsCustomer)throw new RuleViolation("仅内部账号可使用系统运维。");return db.KnowledgePageCacheStatusAsync(a);});
 public async Task<(EmbeddingRuntimeState Runtime,KnowledgeEmbeddingStatus Coverage)> EmbeddingStatusAsync()
 {
  var coverage=await run.Read((db,a)=>{a.Require("system.model");if(a.IsCustomer)throw new RuleViolation("仅内部账号可使用系统运维。");return db.KnowledgeEmbeddingStatusAsync(a,embedding?.Profile.Id??"");});
  return(embedding?.State??new("not_configured","",0,""),coverage);
 }
 public Task RetryEmbeddingAsync()=>run.Write(async(db,a)=>{a.Require("system.model");if(a.IsCustomer)throw new RuleViolation("仅内部账号可使用系统运维。");if(embedding is null)throw new RuleViolation("本地向量模型未配置。");await db.RetryKnowledgeEmbeddingsAsync(a,embedding.Profile.Id);return true;});
 internal static async Task<KnowledgeChunk> ReadChunk(IWorkspace db,Actor a,Guid id)
 {a.Require("knowledge.view");return await db.KnowledgeChunkAsync(a,id)??throw new RuleViolation("引用资料不存在或已不可访问。");}
 public Task<KnowledgeChunk> CitationAsync(Guid id)=>run.Read((db,a)=>ReadChunk(db,a,id));
}
