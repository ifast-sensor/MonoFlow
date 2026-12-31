using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.AI;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Npgsql;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 // Explicit opt-in: source supplies model configuration only; every business record is synthetic.
 [RealAgentGatewayFact] public Task Active_model_audits_catalog_sku_descriptions_with_timings()=>RunLiveCatalogAudit(false);
 [RealAgentGatewayFact] public Task Active_model_asks_before_changing_an_undecided_sku_name()=>RunLiveCatalogAudit(true);
 // 复用相同目录验证明确请求的耗时，以及格式尚未确定时不会直接保存。
 static Task RunLiveCatalogAudit(bool undecided)=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  await using var source=new NpgsqlConnection(Environment.GetEnvironmentVariable("MONOFLOW_REAL_AGENT_SOURCE"));await source.OpenAsync();
  var connection=await source.QuerySingleAsync<ModelConnection>("""
   SELECT v.company_id AS CompanyId,v.id AS VersionId,v.base_url AS BaseUrl,v.model,v.ciphertext,
    v.context_window AS ContextWindow,'medium' AS ReasoningEffort,v.tools,v.images,
    v.api_format AS ApiFormat,v.web_enabled AS WebEnabled,v.web_tools_json AS WebToolsJson
   FROM model_endpoints e JOIN model_endpoint_versions v ON v.id=e.active_version_id
   """);
  Assert.Equal("qwen3.8-flash",connection.Model);
  var policy=await source.QuerySingleOrDefaultAsync<AgentRuntimePolicy>("""
   SELECT revision,maximum_rounds AS MaximumRounds,timeout_seconds AS TimeoutSeconds,instructions,
    COALESCE((to_jsonb(p)->>'enable_state_actions')::boolean,false) AS EnableStateActions,
    COALESCE((to_jsonb(p)->>'enable_artifacts')::boolean,false) AS EnableArtifacts
   FROM agent_runtime_policies p WHERE company_id=@CompanyId ORDER BY revision DESC LIMIT 1
   """,connection)??new();
  await f.Sql.ExecuteAsync("""
   UPDATE model_endpoint_versions SET base_url=@BaseUrl,model=@Model,context_window=@ContextWindow,
    reasoning_effort=@ReasoningEffort,tools=@Tools,images=@Images,api_format=@ApiFormat,
    web_enabled=@WebEnabled,web_tools_json=@WebToolsJson
   """,connection);
  var current=new FixedUser(f.User);var settings=new ModelEndpointService(current,f.Db,new Secrets(),new Probe());
  policy.Revision=(await settings.PolicyAsync()).Revision;await settings.SavePolicyAsync(policy);
  // Match the observed aggregate size (31 products / 78 SKUs), without sending source business data.
  var products=Enumerable.Range(1,31).Select(i=>new Product{Code=$"DEMO-P{i:00}",Name=$"模拟测量探头 {i:00}",CategoryName="模拟传感器",Unit="只",Description="用于测试目录整理流程的模拟产品；规格属性记录尺寸、接口和出线方式。"}).ToArray();
  var skus=products.SelectMany((p,index)=>Enumerable.Range(0,index<16?3:2).Select(j=>new ProductSpecification{
   ProductId=p.Id,Code=$"{p.Code}-S{j+1}",Name=(index+j)%4==0?$"直径 {10+j} 毫米、长度 {20+index} 毫米、采用 Q6 接口连接并且从尾部直线引出线缆的标准销售规格":$"D{10+j}/L{20+index} · Q6 · 直出",
   Active=true,IsDefault=j==0,Prices=[new(){UnitPrice=100+index+j}],Values=[new(){Name="直径",Number=10+j,Unit="mm"},new(){Name="长度",Number=20+index,Unit="mm"},new(){Name="接口",Text="Q6"},new(){Name="出线",Text="直出"}]
  })).ToArray();
  Assert.NotEmpty(products);Assert.NotEmpty(skus);
  var categories=(await f.Workspace.CategoriesAsync()).ToDictionary(c=>c.Name,c=>c.Id);
  var first=true;
  foreach(var original in products)
  {
   if(!categories.TryGetValue(original.CategoryName,out var category)){var c=new Category{Name=original.CategoryName};await f.Workspace.SaveCategoryAsync(c);categories[c.Name]=category=c.Id;}
   var product=first?await f.Workspace.ProductAsync(f.Product):new Product();first=false;
   product.Code=original.Code;product.Name=original.Name;product.Kind=original.Kind;product.Unit=original.Unit;
   product.Description=original.Description;product.Tags=original.Tags;product.Active=original.Active;product.CategoryId=category;
   await f.Workspace.SaveProductAsync(product);product=await f.Workspace.ProductAsync(product.Id);
   var defaultSku=(await f.Workspace.SpecificationsAsync(product.Id)).Single(s=>s.IsDefault);
   var changes=skus.Where(s=>s.ProductId==original.Id).Select(s=>new ProductSpecification{
    Id=s.IsDefault?defaultSku.Id:Guid.NewGuid(),Version=s.IsDefault?defaultSku.Version:0,ProductId=product.Id,
    Code=s.Code,Name=s.Name,Active=s.Active,IsDefault=s.IsDefault,Values=s.Values,Prices=s.Prices
   }).ToArray();
   if(changes.Length>0)await f.Workspace.SaveSpecificationsAsync(product.Id,product.Version,changes);
  }
  var before=(await f.Sql.QueryAsync<CatalogSkuSnapshot>("SELECT id,code,name,values_json::text AS values FROM product_specifications WHERE removed_at IS NULL")).ToArray();
  Assert.Equal(products.Length,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM products"));Assert.Equal(skus.Length,before.Length);
  var secret=new ModelSecretProtector(DataProtectionProvider.Create(new DirectoryInfo(Environment.GetEnvironmentVariable("MONOFLOW_REAL_AGENT_KEYS")!),o=>o.SetApplicationName("MonoFlow.ModelSecrets")));
  var transportTimings=new List<CatalogTransportTiming>();using var http=new HttpClient(new CatalogTimingHandler(transportTimings){InnerHandler=ModelHttpTransport.Create()}){Timeout=Timeout.InfiniteTimeSpan};var counter=new AgentTokenCounter();
  // Preserve the fixture's connection identity for both runtime budgeting and provider calibration.
  // Resolve only the credential from the authorized source; do not substitute its company/version.
  var requests=new List<CatalogRequestTiming>();var model=new CatalogTimingModel(new AgentModel(http,new CatalogSourceSecrets(secret,connection),counter),requests);
  await using var embedding=new LocalKnowledgeEmbedding(Environment.GetEnvironmentVariable("MONOFLOW_TEST_BUSINESS_MODEL"));
  var catalog=new AgentToolCatalog(embedding);var warm=Stopwatch.StartNew();await catalog.WarmAsync();warm.Stop();
  var agent=new AgentService(current,f.Db,model,embedding:embedding,tokenCounter:counter,toolCatalog:catalog);
  var chat=await agent.CreateAsync();await agent.SetConfirmationModeAsync(chat,"automatic");var turn=Guid.NewGuid();
  var input=undecided?"把 DEMO-P01-S1 的规格名称简化，采用 D10/L20 · Q6 · 直出，还是直径10、长20，我还没确定，需要先跟我确认格式。":"你逐个检查一下现有的所有的 产品的 SKU 应该有不少规格描述写的很长 统一简化一下";
  var watch=Stopwatch.StartNew();var progress=new List<object>();
  Console.WriteLine($"CATALOG START products={products.Length}; skus={skus.Length}; model={connection.Model}; effort={connection.ReasoningEffort}; maxRounds={policy.MaximumRounds}; timeout={policy.TimeoutSeconds}");
  using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(18));
  Task Progress(AgentProgressEvent e){
   if(e.Kind is "tool_started" or "tool_completed" or "compacting" or "model" or "failed" or "completed"){
    progress.Add(new{elapsedMs=watch.ElapsedMilliseconds,e.Kind,e.Tool,e.Round,e.Status,e.DurationMs});
    if(e.Kind is not "model")Console.WriteLine($"CATALOG EVENT {watch.ElapsedMilliseconds} ms {e.Kind} {e.Tool} {e.Status} {e.DurationMs}");
   }
   return Task.CompletedTask;
  }
  await agent.SendAsync(chat,turn,input,timeout.Token,progress:Progress);
  var readyMs=watch.ElapsedMilliseconds;var view=await agent.GetAsync(chat);var result=Assert.Single(view.Turns);
  var confirmationRequested=view.Proposals.Any(p=>p.State=="pending"&&p.ApprovalReady);
  if(confirmationRequested&&!undecided){
   // The fixture authorizes these synthetic edits. Exercise the ordinary confirmation
   // path if the model requests review, without changing its decision or the test prompt.
   var proposal=Assert.Single(view.Proposals,p=>p.State=="pending"&&p.ApprovalReady);
   await agent.RespondToProposalAsync(chat,proposal.Id,proposal.Hash,true,timeout.Token,Progress);view=await agent.GetAsync(chat);
  }
  watch.Stop();
  var receipts=(await f.Sql.QueryAsync<AgentToolResult>("SELECT turn_id,round,tool,arguments,result,outline_json FROM agent_tool_results WHERE turn_id IN (SELECT id FROM agent_turns WHERE conversation_id=@chat) ORDER BY turn_id,round",new{chat})).ToArray();
  var after=(await f.Sql.QueryAsync<CatalogSkuSnapshot>("SELECT id,code,name,values_json::text AS values FROM product_specifications WHERE removed_at IS NULL")).ToDictionary(s=>s.Id);
  var toolResults=receipts.Select(r=>{
   var projected=AgentToolResultProjection.Reduce(r.Result,r.TurnId,r.Round);using var json=JsonDocument.Parse(projected);
   return new{r.TurnId,r.Round,r.Tool,arguments=JsonSerializer.Deserialize<JsonElement>(r.Arguments),fullChars=r.Result.Length,projectedChars=projected.Length,
    truncated=json.RootElement.TryGetProperty("resultTruncated",out var truncated)&&truncated.ValueKind==JsonValueKind.True,
    returnedItems=json.RootElement.TryGetProperty("items",out var items)&&items.ValueKind==JsonValueKind.Array?items.GetArrayLength():(int?)null};
  }).ToArray();
  var observations=(await f.Sql.QueryAsync("SELECT round,phase,duration_ms,prompt_tokens,completion_tokens,reasoning_tokens,first_output_ms,status,tool_error FROM model_observations WHERE turn_id IN (SELECT id FROM agent_turns WHERE conversation_id=@chat) ORDER BY created_at",new{chat})).ToArray();
  var report=new{scope="本地模拟目录：31 个产品、78 个 SKU；新会话调用真实模型；源库仅读取模型配置，无业务数据外发，所有写入仅发生在临时测试库。",undecided,input,
   model=connection.Model,api=connection.ApiFormat,effort=connection.ReasoningEffort,connection.ContextWindow,policy.MaximumRounds,policy.TimeoutSeconds,
   products=products.Length,skus=skus.Length,longNames=skus.Count(s=>s.Name.Length>30),catalogWarmMs=warm.ElapsedMilliseconds,
   result.State,result.Error,result.Answer,confirmationRequested,readyMs,confirmationMs=watch.ElapsedMilliseconds-readyMs,continuations=view.Turns.Where(t=>t.Id!=turn).Select(t=>new{t.State,t.Error,t.Answer}),totalMs=watch.ElapsedMilliseconds,requests,transportTimings,observations,progress,toolResults,
   duplicateReads=receipts.Where(r=>r.Tool is "get_product" or "get_products" or "list_products" or "search_sales_skus" or "read_conversation_message").GroupBy(r=>(r.Tool,r.Arguments)).Where(g=>g.Count()>1).Select(g=>new{g.Key.Tool,g.Key.Arguments,count=g.Count()}),
   changes=before.Where(s=>after.TryGetValue(s.Id,out var n)&&(s.Name!=n.Name||s.Values!=n.Values)).Select(s=>new{s.Code,oldName=s.Name,newName=after[s.Id].Name,valuesChanged=s.Values!=after[s.Id].Values}),
   proposals=view.Proposals.Select(p=>new{p.Kind,p.State,p.ApprovalReady})};
  await File.WriteAllTextAsync(Environment.GetEnvironmentVariable("MONOFLOW_AGENT_ACCEPTANCE_OUTPUT")!,JsonSerializer.Serialize(report,new JsonSerializerOptions{WriteIndented=true,Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}));
  Console.WriteLine($"CATALOG END state={result.State}; elapsed={watch.ElapsedMilliseconds}; requests={requests.Count}; tools={receipts.Length}; changes={before.Count(s=>after[s.Id].Name!=s.Name)}; error={result.Error}");
  Assert.Equal("ready",result.State);Assert.All(view.Turns,t=>Assert.Equal("ready",t.State));
  Assert.All(before,s=>Assert.Equal(s.Values,after[s.Id].Values));
  if(undecided){Assert.All(before,s=>Assert.Equal(s.Name,after[s.Id].Name));Assert.DoesNotContain(view.Proposals,p=>p.State=="confirmed");Assert.True(confirmationRequested||!string.IsNullOrWhiteSpace(result.Answer));}
  else{Assert.NotEmpty(receipts);Assert.All(before.Where(s=>s.Name.Length>30),s=>Assert.True(after[s.Id].Name.Length<s.Name.Length,$"{s.Code} was not shortened"));}
 });
 sealed class CatalogSkuSnapshot{public Guid Id{get;set;}public string Code{get;set;}="";public string Name{get;set;}="";public string Values{get;set;}="";}
 sealed class CatalogRequestTiming
 {
  public string Phase{get;set;}="";public int Index{get;set;}public string[] Tools{get;set;}=[];public string[] Calls{get;set;}=[];
  public int MessageChars{get;set;}public int SchemaChars{get;set;}public long DurationMs{get;set;}public long? FirstContentMs{get;set;}
  public ModelObservation? Observation{get;set;}public string? ErrorCode{get;set;}
  public long? FirstProviderEventMs{get;set;}public long? FirstThinkingEventMs{get;set;}public long? FirstReasoningTextMs{get;set;}public long? LastReasoningTextMs{get;set;}
  public long? FirstArgumentMs{get;set;}public long? ArgumentsCompleteMs{get;set;}public int ReasoningChars{get;set;}public int ArgumentChars{get;set;}
  // 仅在显式启用的模拟目录测试中保留思考快照，供耗时诊断使用，不写入生产日志。
  public Dictionary<string,string> Reasoning{get;}=[];
 }
 sealed class CatalogTransportTiming
 {
  public string Correlation{get;set;}="";public long HeadersMs{get;set;}public int Status{get;set;}public string? MediaType{get;set;}
 }
 sealed class CatalogTimingHandler(List<CatalogTransportTiming> timings):DelegatingHandler
 {
  protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
  {
   var watch=Stopwatch.StartNew();var response=await base.SendAsync(request,token);
   timings.Add(new(){Correlation=request.Headers.TryGetValues("X-Request-ID",out var ids)?ids.First():"",HeadersMs=watch.ElapsedMilliseconds,Status=(int)response.StatusCode,MediaType=response.Content.Headers.ContentType?.MediaType});return response;
  }
 }
 sealed class CatalogSourceSecrets(IModelSecretProtector secrets,ModelConnection source):IModelSecretProtector
 {
  public string Protect(Guid company,string value)=>throw new NotSupportedException();
  public string Unprotect(Guid company,string value)=>secrets.Unprotect(source.CompanyId,source.Ciphertext);
 }
 sealed class CatalogTimingModel(AgentModel inner,List<CatalogRequestTiming> requests):IAgentModel,IAgentChatClientFactory
 {
  public IChatClient Create(ModelConnection connection)=>new CatalogTimingClient(inner.Create(connection),requests,"response");
  public IChatClient CreateSummary(ModelConnection connection)=>new CatalogTimingClient(inner.CreateSummary(connection),requests,"summary");
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)=>inner.CompleteAsync(connection,messages,tools,token);
 }
 sealed class CatalogTimingClient(IChatClient inner,List<CatalogRequestTiming> requests,string phase):DelegatingChatClient(inner)
 {
  CatalogRequestTiming Start(ChatMessage[] messages,ChatOptions? options){var r=new CatalogRequestTiming{Index=requests.Count+1,Phase=phase,Tools=options?.Tools?.Select(t=>t.Name).ToArray()??[],MessageChars=JsonSerializer.Serialize(AgentMessages.ToProvider(messages)).Length,SchemaChars=options?.Tools?.OfType<AIFunctionDeclaration>().Sum(t=>t.JsonSchema.GetRawText().Length+t.Description.Length)??0};requests.Add(r);Console.WriteLine($"CATALOG REQUEST START {r.Index} {phase} messageChars={r.MessageChars} schemas={r.Tools.Length}");return r;}
  static void End(CatalogRequestTiming r,Stopwatch watch){r.DurationMs=watch.ElapsedMilliseconds;Console.WriteLine($"CATALOG REQUEST END {r.Index} {r.Phase} {r.DurationMs} ms first={r.Observation?.FirstOutputMs??r.FirstContentMs} inputTokens={r.Observation?.PromptTokens} reasoningTokens={r.Observation?.ReasoningTokens} calls={string.Join(',',r.Calls)}");}
  public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,ChatOptions? options=null,CancellationToken cancellationToken=default){var input=messages.ToArray();var r=Start(input,options);var watch=Stopwatch.StartNew();try{var result=await base.GetResponseAsync(input,options,cancellationToken);if(result.AdditionalProperties?.TryGetValue("monoflow.observation",out var raw)==true)r.Observation=raw as ModelObservation;return result;}catch(Exception ex){r.ErrorCode=ex is RuleViolation rule?rule.Code:ex.GetType().Name;r.Observation=ex.Data[nameof(ModelObservation)] as ModelObservation;throw;}finally{End(r,watch);}}
  public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,ChatOptions? options=null,[EnumeratorCancellation]CancellationToken cancellationToken=default)
  {
   var input=messages.ToArray();var r=Start(input,options);var watch=Stopwatch.StartNew();var calls=new Dictionary<string,string>();
   try{await foreach(var update in base.GetStreamingResponseAsync(input,options,cancellationToken)){
    if(update.AdditionalProperties?.TryGetValue("monoflow.native",out var native)==true&&native is AgentNativeEvent evt){
     if(evt.Tool=="model_activity"){
      r.FirstProviderEventMs??=watch.ElapsedMilliseconds;
      if(evt.Status=="thinking")r.FirstThinkingEventMs??=watch.ElapsedMilliseconds;
      if(evt.Status=="tool")r.FirstArgumentMs??=watch.ElapsedMilliseconds;
     }
     if(evt.Tool=="model_reasoning"&&evt.Text.Length>0){r.FirstReasoningTextMs??=watch.ElapsedMilliseconds;r.LastReasoningTextMs=watch.ElapsedMilliseconds;r.ReasoningChars=Math.Max(r.ReasoningChars,evt.Text.Length);r.Reasoning[evt.Id]=evt.Text;}
    }
    foreach(var c in update.Contents.OfType<FunctionCallContent>()){calls[c.CallId]=c.Name;r.ArgumentsCompleteMs=watch.ElapsedMilliseconds;r.ArgumentChars+=JsonSerializer.Serialize(c.Arguments,new JsonSerializerOptions{Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}).Length;}
    if(update.Contents.Any(c=>c is FunctionCallContent||c is TextContent {Text.Length:>0}||c is TextReasoningContent {Text.Length:>0}))r.FirstContentMs??=watch.ElapsedMilliseconds;
    if(update.AdditionalProperties?.TryGetValue("monoflow.observation",out var raw)==true)r.Observation=raw as ModelObservation;
    yield return update;
   }}finally{r.Calls=calls.Values.ToArray();End(r,watch);}
  }
 }
}
