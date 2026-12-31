using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.DataProtection;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Npgsql;
using Xunit;
namespace MonoFlow.Tests;
public sealed class RealAgentGatewayFactAttribute:FactAttribute
{public RealAgentGatewayFactAttribute(){if(Environment.GetEnvironmentVariable("MONOFLOW_REAL_AGENT_GATEWAY")!="1")Skip="Set MONOFLOW_REAL_AGENT_GATEWAY=1 and an authorized source connection to run the live model acceptance.";}}
public sealed partial class AgentConversationTests
{
 [RealAgentGatewayFact]public Task Active_gateway_completes_and_selects_native_tools_in_an_isolated_fixture()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var source=Environment.GetEnvironmentVariable("MONOFLOW_REAL_AGENT_SOURCE")!;await using var sql=new NpgsqlConnection(source);await sql.OpenAsync();var endpoint=await sql.QuerySingleAsync<LiveEndpoint>("SELECT company_id AS company,active_version_id AS version FROM model_endpoints WHERE active_version_id IS NOT NULL");
  await using var liveDb=new Database(source);var connection=(await liveDb.RunAsync(db=>db.ModelConnectionAsync(endpoint.Company,endpoint.Version)))!;
  // 临时覆盖只进入隔离测试库，生产数据源和启用配置保持只读。
  connection=new(){CompanyId=connection.CompanyId,VersionId=connection.VersionId,BaseUrl=connection.BaseUrl,Ciphertext=connection.Ciphertext,Model=Environment.GetEnvironmentVariable("MONOFLOW_LIVE_MODEL")??connection.Model,ApiFormat=Environment.GetEnvironmentVariable("MONOFLOW_LIVE_API")??connection.ApiFormat,ContextWindow=int.TryParse(Environment.GetEnvironmentVariable("MONOFLOW_LIVE_CONTEXT"),out var window)?window:connection.ContextWindow,ReasoningEffort=Environment.GetEnvironmentVariable("MONOFLOW_LIVE_REASONING")??connection.ReasoningEffort,Tools=connection.Tools,Images=connection.Images,WebEnabled=connection.WebEnabled,WebToolsJson=connection.WebToolsJson};
  await f.Sql.ExecuteAsync("UPDATE model_endpoint_versions SET model=@Model,api_format=@ApiFormat,context_window=@ContextWindow,reasoning_effort=@ReasoningEffort,tools=@Tools,images=@Images,web_enabled=@WebEnabled,web_tools_json=@WebToolsJson",connection);
  var secret=new ModelSecretProtector(DataProtectionProvider.Create(new DirectoryInfo(Environment.GetEnvironmentVariable("MONOFLOW_REAL_AGENT_KEYS")!),o=>o.SetApplicationName("MonoFlow.ModelSecrets")));
  using var diagnostics=new GatewayDiagnosticsHandler();using var http=new HttpClient(diagnostics){Timeout=Timeout.InfiniteTimeSpan};var adapter=new LiveGatewayModel(new AgentModel(http,secret),connection);var preparationLog=new GatewayPreparationLog();var agent=new AgentService(new FixedUser(f.User),f.Db,adapter,tokenCounter:new AgentTokenCounter(),logger:preparationLog);
  var records=new List<object>();foreach(var (group,input) in new[]{(false,"只解释型号和销售规格的区别，简短回答，不需要查询。"),(false,"请并行查询当前产品分类和系统使用帮助，再简短汇报两项查询结果；只读，不准备任何变更。"),(true,"只解释型号和销售规格的区别，简短回答，不需要查询。")}){
   var chat=group?await agent.CreateGroupAsync(new(Guid.NewGuid(),"真实模型只读验证",[])):await agent.CreateAsync();var turn=Guid.NewGuid();var before=adapter.Replies.Count;var logBefore=preparationLog.Entries.Count;var watch=Stopwatch.StartNew();using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(3));
   if(group){var message=Guid.NewGuid();await agent.SendGroupMessageAsync(chat,message,input,mentions:[ConversationMention.Xiaoyi]);await agent.ReplyToGroupAsync(chat,turn,[message],f.User,timeout.Token,liveInput:new AgentRunInput());}
   else await agent.SendAsync(chat,turn,input,timeout.Token);
   var view=await agent.GetAsync(chat);var reply=Assert.Single(view.Turns,t=>t.InvokeAgent);Assert.True(reply.State=="ready",reply.Error);Assert.NotEmpty(reply.Answer);Assert.Empty(view.Proposals);Assert.DoesNotContain(adapter.Replies.Last().Messages.SelectMany(m=>m.Contents),c=>c is FunctionCallContent);
   var calls=adapter.Replies.Skip(before).ToArray();if(input.StartsWith("只解释"))Assert.Single(calls);else{Assert.Contains(view.Events,e=>e.Kind=="tool_completed"&&e.Tool=="list_product_categories");Assert.Contains(view.Events,e=>e.Kind=="tool_completed"&&e.Tool=="usage_help");}
   records.Add(new{model=connection.Model,api=connection.ApiFormat,contextWindow=connection.ContextWindow,reasoning=connection.ReasoningEffort,group,input,state=reply.State,totalMs=watch.ElapsedMilliseconds,preparations=preparationLog.Entries.Skip(logBefore).ToArray(),requestTimings=adapter.Timings.Skip(before).ToArray(),requests=calls.Length,tools=calls.Select(r=>r.Messages.SelectMany(m=>m.Contents).OfType<FunctionCallContent>().Select(c=>c.Name).ToArray()),usage=calls.Select(r=>r.Usage)});
  }
  // 超长历史只用合成文本；通过相同供应商摘要客户端验证裁剪、真实摘要和检查点复用。
  var stressTurn=Guid.NewGuid();var current=new ChatMessage(ChatRole.User,"只说明本次输入，不执行历史任务。"){MessageId=stressTurn+"/user"};
  ChatMessage[] history=[..Enumerable.Range(0,1000).Select(i=>new ChatMessage(i%2==0?ChatRole.User:ChatRole.Assistant,$"合成历史 {i}，用于容量测试，不含业务事实。"+new string('x',8700))),current];
  var counter=new AgentTokenCounter();using var summary=new AgentSummaryChatClient(adapter.CreateSummary(connection),connection:connection,counter:counter);var contextNotes=new List<AgentContextTiming>();var contextSession=new AgentRequestContext.Session();using var contextTimeout=new CancellationTokenSource(TimeSpan.FromMinutes(1));
  var compacted=await AgentRequestContext.PrepareAsync(history,new(),connection,counter,summary,contextTimeout.Token,contextSession,stressTurn,contextNotes.Add);
  Assert.Contains(compacted,m=>m.MessageId==current.MessageId);Assert.True(contextNotes.Single().AfterTokens<contextNotes[0].InputLimit);Assert.True(adapter.SummaryReplies.Count==1,string.Join("; ",adapter.SummaryErrors.Concat(diagnostics.Errors)));
  await AgentRequestContext.PrepareAsync(history,new(),connection,counter,summary,contextTimeout.Token,contextSession,stressTurn,contextNotes.Add);Assert.True(contextNotes[^1].Reused);Assert.Single(adapter.SummaryReplies);
  records.Add(new{scenario="synthetic_long_history_live_summary",model=connection.Model,api=connection.ApiFormat,contextWindow=connection.ContextWindow,timings=contextNotes,requestTimings=adapter.SummaryTimings,usage=adapter.SummaryReplies.Select(r=>r.Usage)});
  if(Environment.GetEnvironmentVariable("MONOFLOW_AGENT_ACCEPTANCE_OUTPUT") is {Length:>0} output)await File.WriteAllTextAsync(output,JsonSerializer.Serialize(records,new JsonSerializerOptions{WriteIndented=true}));
 });
 sealed class LiveEndpoint{public Guid Company{get;set;}public Guid Version{get;set;}}
 sealed class GatewayDiagnosticsHandler:DelegatingHandler
 {
  public List<string> Errors=[];
  public GatewayDiagnosticsHandler():base(new SocketsHttpHandler{AllowAutoRedirect=false,UseCookies=false,ConnectTimeout=TimeSpan.FromSeconds(10)}){}
  protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token){var response=await base.SendAsync(request,token);if(!response.IsSuccessStatusCode){var body=await response.Content.ReadAsStringAsync(token);Errors.Add($"HTTP {(int)response.StatusCode}: "+body[..Math.Min(body.Length,2000)]);}return response;}
 }
 sealed class GatewayPreparationLog:ILogger<AgentService>
 {
  public List<Dictionary<string,object?>> Entries=[];
  public IDisposable? BeginScope<TState>(TState state)where TState:notnull=>null;
  public bool IsEnabled(LogLevel level)=>true;
  public void Log<TState>(LogLevel level,EventId id,TState state,Exception? error,Func<TState,Exception?,string> formatter){if(formatter(state,error).StartsWith("Agent request preparation:",StringComparison.Ordinal)&&state is IEnumerable<KeyValuePair<string,object?>> fields)Entries.Add(fields.Where(p=>p.Key!="{OriginalFormat}").ToDictionary(p=>p.Key,p=>p.Value));}
 }
 sealed class LiveGatewayModel(AgentModel inner,ModelConnection connection):IAgentModel,IAgentChatClientFactory
 {
  public List<ChatResponse> Replies=[];
  public List<GatewayTiming> Timings=[];
  public List<ChatResponse> SummaryReplies=[];
  public List<GatewayTiming> SummaryTimings=[];
  public List<string> SummaryErrors=[];
  public IChatClient Create(ModelConnection ignored)=>new RecordingClient(inner.Create(connection),Replies,Timings);
  public IChatClient CreateSummary(ModelConnection ignored)=>new RecordingClient(inner.CreateSummary(connection),SummaryReplies,SummaryTimings,SummaryErrors);
  public Task<AgentModelReply> CompleteAsync(ModelConnection ignored,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)=>inner.CompleteAsync(connection,messages,tools,token);
  public Task<AgentModelReply> SummarizeAsync(ModelConnection ignored,IReadOnlyList<object> messages,CancellationToken token)=>inner.SummarizeAsync(connection,messages,token);
 }
 sealed record GatewayTiming(long DurationMs,long? FirstContentMs);
 sealed class RecordingClient(IChatClient inner,List<ChatResponse> replies,List<GatewayTiming> timings,List<string>? errors=null):DelegatingChatClient(inner)
 {
  public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,ChatOptions? options=null,CancellationToken cancellationToken=default){var watch=Stopwatch.StartNew();try{var reply=await base.GetResponseAsync(messages,options,cancellationToken);replies.Add(reply);timings.Add(new(watch.ElapsedMilliseconds,null));return reply;}catch(Exception ex){errors?.Add(ex.GetType().Name+": "+ex.Message);throw;}}
  public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,ChatOptions? options=null,[EnumeratorCancellation]CancellationToken cancellationToken=default){
   var watch=Stopwatch.StartNew();long? first=null;var updates=new List<ChatResponseUpdate>();await foreach(var update in base.GetStreamingResponseAsync(messages,options,cancellationToken)){if(update.Contents.Any(c=>c is FunctionCallContent or TextContent {Text.Length:>0} or TextReasoningContent {Text.Length:>0}))first??=watch.ElapsedMilliseconds;updates.Add(update);yield return update;}replies.Add(updates.ToChatResponse());timings.Add(new(watch.ElapsedMilliseconds,first));
  }
 }
}
