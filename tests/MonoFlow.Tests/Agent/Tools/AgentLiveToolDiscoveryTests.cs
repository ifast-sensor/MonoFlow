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
 // Opt-in live acceptance: the source supplies configuration only; all business data is synthetic.
 [RealAgentGatewayFact] public Task Active_model_discovers_loads_and_executes_business_tools_with_timings()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);await QueryDocumentsFixture(f);
  await new LoanService(new FixedUser(f.User),f.Db).CreateAsync(new(){CustomerId=f.Customer,Reason="现场调试",Borrower="张工",Lines=[new(){ProductId=f.Product,Quantity=3}]},Guid.NewGuid());
  await using var source=new NpgsqlConnection(Environment.GetEnvironmentVariable("MONOFLOW_REAL_AGENT_SOURCE"));await source.OpenAsync();
  // Override only this test run; the source configuration remains read-only.
  var effortOverride=Environment.GetEnvironmentVariable("MONOFLOW_LIVE_REASONING");
  var connection=await source.QuerySingleAsync<ModelConnection>("""
   SELECT v.company_id AS CompanyId,v.id AS VersionId,v.base_url AS BaseUrl,v.model,v.ciphertext,
    v.context_window AS ContextWindow,COALESCE(@effortOverride,to_jsonb(v)->>'reasoning_effort','') AS ReasoningEffort,
    v.tools,v.images,v.api_format AS ApiFormat,v.web_enabled AS WebEnabled,v.web_tools_json AS WebToolsJson
   FROM model_endpoints e JOIN model_endpoint_versions v ON v.id=e.active_version_id
   """,new{effortOverride});
  Assert.Contains(connection.ReasoningEffort,ModelApi.ReasoningEfforts(connection.ApiFormat));
  var policy=await source.QuerySingleOrDefaultAsync<AgentRuntimePolicy>("""
   SELECT revision,maximum_rounds AS MaximumRounds,timeout_seconds AS TimeoutSeconds,instructions,
    COALESCE((to_jsonb(p)->>'enable_state_actions')::boolean,false) AS EnableStateActions,
    COALESCE((to_jsonb(p)->>'enable_artifacts')::boolean,false) AS EnableArtifacts
   FROM agent_runtime_policies p WHERE company_id=@CompanyId ORDER BY revision DESC LIMIT 1
   """,connection)??new();
  // Match the configured model's budgeting/capabilities without copying its credential into the fixture.
  await f.Sql.ExecuteAsync("""
   UPDATE model_endpoint_versions SET base_url=@BaseUrl,model=@Model,context_window=@ContextWindow,
    reasoning_effort=@ReasoningEffort,tools=@Tools,images=@Images,api_format=@ApiFormat,
    web_enabled=@WebEnabled,web_tools_json=@WebToolsJson
   """,connection);
  var current=new FixedUser(f.User);var settings=new ModelEndpointService(current,f.Db,new Secrets(),new Probe());
  policy.Revision=(await settings.PolicyAsync()).Revision;await settings.SavePolicyAsync(policy);
  var activity=new CustomerActivityService(current,f.Db);await activity.SaveAsync(new(){CustomerId=f.Customer,OccurredOn=BusinessDate.Today.AddDays(-8),Channel="phone",ContactName="张工",Title="首次交流",Body="客户希望先看仪器参数资料，尚未决定采购",NextStep="发资料后联系",FollowUpOn=BusinessDate.Today.AddDays(-1)},Guid.NewGuid());
  var secret=new ModelSecretProtector(DataProtectionProvider.Create(new DirectoryInfo(Environment.GetEnvironmentVariable("MONOFLOW_REAL_AGENT_KEYS")!),o=>o.SetApplicationName("MonoFlow.ModelSecrets")));
  using var http=new HttpClient(ModelHttpTransport.Create()){Timeout=Timeout.InfiniteTimeSpan};
  var model=new TimedLiveToolModel(new AgentModel(http,secret),connection);
  await using var embedding=new LocalKnowledgeEmbedding(Environment.GetEnvironmentVariable("MONOFLOW_TEST_BUSINESS_MODEL"));
  var catalog=new AgentToolCatalog(embedding);var warm=Stopwatch.StartNew();await catalog.WarmAsync();warm.Stop();
  var templates=new TemplateService(current,f.Db,new OfficeTemplateInspector(),new ChatTemplateAnalyzer());
  var agent=new AgentService(current,f.Db,model,embedding:embedding,templates:templates,operations:new(current,f.Db),toolCatalog:catalog);
  LiveToolCase[] cases=
  [
   // The model may answer from an existing receipt; do not require redundant queries.
   new("客户跟进","查一下 AGENT-C 客户已有的沟通记录和最近一次约定联系日期，看看系统记录是否到了该联系的时候。只读，简短回答。",["list_customer_activities"]),
   new("产品规格与价目","帮我查 AGENT-P 的型号规格、默认销售 SKU 和未税价目，同时列一下产品分类和厂商品牌。只读，简短汇报真实查询结果。",["get_product|get_products","list_product_categories","list_product_brands"]),
   new("订单与发货","查小易测试客户最近的订单明细、还剩多少未发，以及近期发货单的明细和当前状态。只读，不办理发货，简短回答。",["search_orders","get_order","search_shipments","get_shipment"]),
   new("报价与合同","查小易测试客户最近的报价明细和合同付款安排，分别核对当前状态。只读，简短回答。",["search_quotations","get_quotation","search_contracts","get_contract"]),
   new("租借资料与协作","只读检查目前有哪些未归还的借出记录、可见知识资料、我的商务待办和自动化任务；没有记录就如实说明，简短汇报。",["search_loans","list_knowledge_documents","list_work_items","list_automation_tasks"]),
   new("客户沟通提案","今天和 AGENT-C 的张工电话交流：客户想了解仪器参数，约好明天发技术资料。帮我新增一条客户沟通记录，先准备让我确认，不直接保存，也不创建待办或定时任务。",["prepare_customer_activity"],true),
   new("直接送样发货",$"给 AGENT-C 客户送样，直接新建发货草稿，不关联订单或租借记录。AGENT-P 默认实物 SKU 2 个，单据日期 {BusinessDate.Today:yyyy-MM-dd}，张工收，地址上海测试路，电话123，序列号留空；仅准备让我确认。",["search_customers","search_sales_skus","prepare_shipment"],true,"shipment","direct"),
   new("租借来源发货",$"给 AGENT-C 现有的现场调试租借记录准备发货草稿：其中 AGENT-P 2 个，单据日期 {BusinessDate.Today:yyyy-MM-dd}，张工收，地址上海测试路，电话123，序列号留空。只关联这张租借记录，不新建借用、订单或归还，准备让我确认。",["get_loan","prepare_shipment"],true,"shipment","loan"),
   new("订单来源发货",$"从 AGENT-C 已确认的现有订单准备另一张发货草稿：AGENT-P 2 个，单据日期 {BusinessDate.Today:yyyy-MM-dd}，收货资料沿用来源订单，序列号留空。仅准备草稿让我确认，不实际发货。",["get_order","prepare_shipment"],true,"shipment","order"),
   new("模板与系统状态","只读查看报价打印模板列表、最近备份情况和系统任务运行状态，简短汇报。不要创建备份或调整设置。",["list_print_templates","get_backup_status","get_system_status"])
  ];
  var selected=Environment.GetEnvironmentVariable("MONOFLOW_LIVE_TOOL_CASE");if(!string.IsNullOrEmpty(selected))cases=cases.Where(c=>selected.Split('|').Contains(c.Name)).ToArray();Assert.NotEmpty(cases);
  var records=new List<object>();var failures=new List<string>();
  var output=Environment.GetEnvironmentVariable("MONOFLOW_AGENT_ACCEPTANCE_OUTPUT")!;
  foreach(var scenario in cases)
  {
   var chat=await agent.CreateAsync();var turn=Guid.NewGuid();var start=model.Requests.Count;var watch=Stopwatch.StartNew();
   Console.WriteLine($"LIVE START {scenario.Name}: {connection.Model}; reasoning={connection.ReasoningEffort}; context={connection.ContextWindow}");
   using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(4));
   await agent.SendAsync(chat,turn,scenario.Input,timeout.Token);watch.Stop();var view=await agent.GetAsync(chat);
   var requests=model.Requests.Skip(start).ToArray();var events=view.Events.Where(e=>e.Kind=="tool_completed").ToArray();
   var receipts=(await f.Sql.QueryAsync<AgentToolResult>("SELECT turn_id,round,tool,arguments,result,outline_json FROM agent_tool_results WHERE turn_id=@turn ORDER BY round",new{turn})).ToArray();
   var searches=receipts.Where(r=>r.Tool=="search_tools").Select(r=>new{arguments=JsonSerializer.Deserialize<JsonElement>(r.Arguments),result=JsonSerializer.Deserialize<JsonElement>(r.Result)}).ToArray();
   var errors=new List<string>();var state=view.Turns.Single().State;
   if(state!="ready")errors.Add("turn="+state);
   if(events.Length==0||searches.Length==0)errors.Add("no discovery/tool execution");
   foreach(var expected in scenario.Expected)if(!events.Any(e=>expected.Split('|').Contains(e.Tool)))errors.Add("missing "+expected);
   foreach(var request in requests)foreach(var call in request.Calls)if(!request.Tools.Contains(call))errors.Add("called unloaded tool "+call);
   if(requests.Length>0&&requests[0].Tools.Any(t=>t!="search_tools"&&!AgentToolCatalog.AlwaysAvailable(t)))errors.Add("initial business schemas were not deferred");
   foreach(var e in events)if(e.Status is "failed" or "blocked" or "invalid_arguments" or "needs_input")errors.Add(e.Tool+": "+e.Status);
   if(scenario.Prepare){if(!view.Proposals.Any(p=>p.Kind==scenario.ProposalKind&&p.State=="pending"&&p.ApprovalReady))errors.Add("missing confirmable "+scenario.ProposalKind+" proposal");}
   else if(view.Proposals.Count>0)errors.Add("unexpected proposal");
   if(await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customer_activities")!=1)errors.Add("activity written without confirmation");
   if(scenario.SourceKind is not null&&errors.Count==0)
   {
    var proposal=view.Proposals.Single(p=>p.State=="pending"&&p.ApprovalReady);var id=await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
    var saved=await new ShipmentService(current,f.Db).GetAsync(id);Assert.Equal(scenario.SourceKind,saved.SourceKind);Assert.Equal("draft",saved.Status);Assert.Equal(2,Assert.Single(saved.Lines).Quantity);
   }
   records.Add(new{scenario=scenario.Name,input=scenario.Input,state,totalMs=watch.ElapsedMilliseconds,requests,searches,tools=events.Select(e=>new{e.Tool,e.Status,e.DurationMs}),reasoningUpdates=view.Events.Count(e=>e.Kind=="reasoning"&&e.Text.Length>0),receipts=receipts.Where(r=>r.Tool=="prepare_shipment").Select(r=>new{r.Tool,r.Arguments,r.Result}),proposals=view.Proposals.Select(p=>new{p.Kind,p.State,p.ApprovalReady}),answer=view.Turns[0].Answer,errors});
   await File.WriteAllTextAsync(output,JsonSerializer.Serialize(new{model=connection.Model,api=connection.ApiFormat,reasoning=connection.ReasoningEffort,contextWindow=connection.ContextWindow,catalogWarmMs=warm.ElapsedMilliseconds,records},new JsonSerializerOptions{WriteIndented=true}));
   Console.WriteLine($"LIVE END {scenario.Name}: {state}; {watch.ElapsedMilliseconds} ms; requests={requests.Length}; tools={string.Join(',',events.Select(e=>e.Tool))}; errors={string.Join(';',errors)}");
   if(errors.Count>0)failures.Add(scenario.Name+": "+string.Join(';',errors));
  }
  Assert.True(failures.Count==0,string.Join("\n",failures));
 });
 sealed record LiveToolCase(string Name,string Input,string[] Expected,bool Prepare=false,string ProposalKind="customer_activity",string? SourceKind=null);
 sealed class LiveToolRequest
 {
  public string[] Tools{get;set;}=[];public string[] Calls{get;set;}=[];
  public long DurationMs{get;set;}public long? FirstContentMs{get;set;}
  public ModelObservation? Observation{get;set;}public UsageDetails? Usage{get;set;}
 }
 sealed class TimedLiveToolModel(AgentModel inner,ModelConnection connection):IAgentModel,IAgentChatClientFactory
 {
  public List<LiveToolRequest> Requests=[];
  public IChatClient Create(ModelConnection ignored)=>new LiveToolTimingClient(inner.Create(connection),Requests);
  public IChatClient CreateSummary(ModelConnection ignored)=>inner.CreateSummary(connection);
  public Task<AgentModelReply> CompleteAsync(ModelConnection ignored,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)=>inner.CompleteAsync(connection,messages,tools,token);
  public Task<AgentModelReply> SummarizeAsync(ModelConnection ignored,IReadOnlyList<object> messages,CancellationToken token)=>inner.SummarizeAsync(connection,messages,token);
 }
 sealed class LiveToolTimingClient(IChatClient inner,List<LiveToolRequest> requests):DelegatingChatClient(inner)
 {
  public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,ChatOptions? options=null,[EnumeratorCancellation]CancellationToken cancellationToken=default)
  {
   var record=new LiveToolRequest{Tools=options?.Tools?.Select(t=>t.Name).ToArray()??[]};requests.Add(record);
   var watch=Stopwatch.StartNew();var updates=new List<ChatResponseUpdate>();var calls=new Dictionary<string,string>();
   try
   {
    await foreach(var update in base.GetStreamingResponseAsync(messages,options,cancellationToken))
    {
     updates.Add(update);
     // Snapshot before MAF consumes an approval call and replaces its content in the update.
     foreach(var call in update.Contents.OfType<FunctionCallContent>())calls[call.CallId]=call.Name;
     if(update.Contents.Any(c=>c is FunctionCallContent||c is TextContent {Text.Length:>0}||c is TextReasoningContent {Text.Length:>0}))record.FirstContentMs??=watch.ElapsedMilliseconds;
     if(update.AdditionalProperties?.TryGetValue("monoflow.observation",out var raw)==true&&raw is ModelObservation observation)record.Observation=observation;
     yield return update;
    }
   }
   finally
   {
    record.DurationMs=watch.ElapsedMilliseconds;var response=updates.ToChatResponse();record.Usage=response.Usage;
    record.Calls=calls.Values.ToArray();
    Console.WriteLine($"LIVE REQUEST {requests.Count}: {record.DurationMs} ms; first={record.Observation?.FirstOutputMs??record.FirstContentMs}; schemas={record.Tools.Length}; calls={string.Join(',',record.Calls)}");
   }
  }
 }
}
