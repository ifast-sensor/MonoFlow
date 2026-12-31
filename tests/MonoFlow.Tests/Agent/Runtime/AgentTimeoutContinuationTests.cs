using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Model_switch_persists_waiting_stage_before_a_slow_first_response()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var brain=new TimeoutBrain(async(call,_,_,ct)=>{if(call>1){entered.TrySetResult();await release.Task.WaitAsync(ct);}return new AgentModelReply("已收到。");});
  var agent=new AgentService(new FixedUser(f.User),f.Db,brain);var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"旧模型消息");
  var endpoints=new ModelEndpointService(new FixedUser(f.User),f.Db,new Secrets(),new Probe());var previous=(await endpoints.ListAsync()).Single(e=>e.ActiveVersionId.HasValue);
  var input=new ModelEndpointEdit{Name="本地 DeepSeek 验证",BaseUrl="https://model.example/v1",Model="deepseek-v4.1-flash-1017",ApiKey="private",Tools=true,ApiFormat=ModelApi.Responses,ContextWindow=400000};
  await endpoints.SaveAsync(input);var endpoint=await endpoints.GetAsync(input.Id);await endpoints.TestAsync(endpoint.Id,endpoint.Version);await endpoints.ActivateAsync(endpoint.Id,endpoint.Version,previous.ActiveVersionId);
  var turn=Guid.NewGuid();var pending=agent.SendAsync(chat,turn,"切换后的消息");
  try{
   await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));var view=await agent.GetAsync(chat);
   Assert.Equal(endpoint.VersionId,view.Turns.Single(t=>t.Id==turn).ModelVersionId);
   Assert.Contains(view.Events,e=>e.TurnId==turn&&e.Kind=="model"&&e.Text=="等待模型响应");
   Assert.False(pending.IsCompleted);
  }finally{release.TrySetResult();await pending.WaitAsync(TimeSpan.FromSeconds(15));}
  Assert.Equal("ready",(await agent.GetAsync(chat)).Turns.Single(t=>t.Id==turn).State);
 });
 [Theory]
 [InlineData(ModelApi.Chat,408)][InlineData(ModelApi.Chat,504)]
 [InlineData(ModelApi.Responses,408)][InlineData(ModelApi.Responses,504)]
 [InlineData(ModelApi.Messages,408)][InlineData(ModelApi.Messages,504)]
 [InlineData(ModelApi.Chat,0)][InlineData(ModelApi.Responses,0)][InlineData(ModelApi.Messages,0)]
 public async Task Adapter_preserves_explicit_transport_timeouts_for_model_continuation(string api,int status)
 {
  using var http=new System.Net.Http.HttpClient(new TimeoutHttpHandler(status));var model=new AgentModel(http,new Secrets());
  var connection=new ModelConnection{CompanyId=Guid.NewGuid(),VersionId=Guid.NewGuid(),BaseUrl="https://model.example/v1",Model="test",Ciphertext="private",ApiFormat=api};
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>model.CompleteAsync(connection,[new{role="user",content="核对"}],[],default));Assert.Equal("request_timeout",error.Code);Assert.IsType<ModelObservation>(error.Data[nameof(ModelObservation)]);
 }
 static AgentModelReply TimeoutCall(int call,string tool,object args)=>new("",new("timeout-call-"+call,tool,JsonSerializer.Serialize(args)));
 static JsonElement LastToolResult(IReadOnlyList<object> messages)
  =>JsonDocument.Parse(JsonSerializer.SerializeToElement(messages).EnumerateArray().Last(m=>m.TryGetProperty("tool_call_id",out _)).GetProperty("content").GetString()!).RootElement.Clone();

 [PostgreSqlFact]public Task Tool_timeout_returns_paired_result_and_model_can_stop_without_retrying()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await SetRequestLimit(f,10);var embedding=new TimeoutEmbedding();
  var brain=new TimeoutBrain((call,messages,tools,token)=>{
   if(call==1)return Task.FromResult(TimeoutCall(call,"search_products",new{search="AGENT-P"}));
   var result=LastToolResult(messages);Assert.Equal("timeout",result.GetProperty("status").GetString());Assert.False(result.GetProperty("businessSaved").GetBoolean());Assert.False(result.GetProperty("activeProposal").GetBoolean());
   var exchange=JsonSerializer.SerializeToElement(messages).EnumerateArray().Where(m=>m.TryGetProperty("tool_calls",out _)||m.TryGetProperty("tool_call_id",out _)).ToArray();Assert.Equal(exchange[0].GetProperty("tool_calls")[0].GetProperty("id").GetString(),exchange[1].GetProperty("tool_call_id").GetString());
   return Task.FromResult(new AgentModelReply("查询超时，尚未取得型号信息，请稍后继续。"));
  });
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),embedding);var chat=await agent.CreateAsync();var turn=Guid.NewGuid();await agent.SendAsync(chat,turn,"查询型号");var view=await agent.GetAsync(chat);
  Assert.Equal("ready",view.Turns.Single().State);Assert.Equal(2,brain.Calls);Assert.Equal(1,embedding.Calls);Assert.Empty(view.Proposals);Assert.Equal("timeout",view.Events.Single(e=>e.Kind=="tool_completed"&&e.Tool=="search_products").Status);Assert.Equal("timeout",JsonDocument.Parse((await f.Sql.ExecuteScalarAsync<string>("SELECT result FROM agent_tool_results WHERE turn_id=@turn AND tool='search_products'",new{turn}))!).RootElement.GetProperty("status").GetString());
 });

 [PostgreSqlFact]public Task Timed_out_proposal_transaction_rolls_back_before_model_continues()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await SetRequestLimit(f,10);
  await f.Sql.ExecuteAsync("CREATE FUNCTION delay_proposal() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN PERFORM pg_sleep(11); RETURN NEW; END $$; CREATE TRIGGER delay_proposal AFTER INSERT ON agent_proposals FOR EACH ROW EXECUTE FUNCTION delay_proposal()");
  var brain=new TimeoutBrain(async(call,messages,tools,token)=>{
   if(call<=3)return await f.Model.CompleteAsync(new(){CompanyId=Guid.Empty,VersionId=Guid.NewGuid(),BaseUrl="https://model.example/v1",Model="test",Ciphertext=""},messages,tools,token);
   Assert.Equal("timeout",LastToolResult(messages).GetProperty("status").GetString());Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_proposals"));
   return new("准备提案超时，没有保存业务，请稍后继续。");
  });
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备报价");var view=await agent.GetAsync(chat);
  Assert.Equal("ready",view.Turns.Single().State);Assert.Equal(4,brain.Calls);Assert.Empty(view.Proposals);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });

 [PostgreSqlFact]public Task Tool_timeout_with_an_existing_proposal_invalidates_it_before_continuation()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await SetRequestLimit(f,10);var embedding=new TimeoutEmbedding{StallOnCall=3};Guid chat=Guid.Empty;
  var brain=new TimeoutBrain(async(call,messages,tools,token)=>{
   if(call<=3)return await f.Model.CompleteAsync(new(){CompanyId=Guid.Empty,VersionId=Guid.NewGuid(),BaseUrl="https://model.example/v1",Model="test",Ciphertext=""},messages,tools,token);
   if(call==4){Assert.Equal("pending",(await f.Agent.GetAsync(chat)).Proposals.Single().State);return TimeoutCall(call,"search_products",new{search="再次核对"});}
   Assert.Equal("superseded",(await f.Agent.GetAsync(chat)).Proposals.Single().State);Assert.False(LastToolResult(messages).GetProperty("activeProposal").GetBoolean());return new("核对超时，提案已撤回，尚未保存业务。");
  });
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),embedding);chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备并核对报价");var view=await agent.GetAsync(chat);var proposal=view.Proposals.Single();Assert.Equal("ready",view.Turns.Single().State);Assert.Equal("superseded",proposal.State);await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(chat,proposal.Id,proposal.Hash));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });

 [PostgreSqlFact]public Task User_stop_during_request_or_tool_never_enters_timeout_continuation()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await SetRequestLimit(f,10);
  foreach(var inTool in new[]{false,true}){
   using var cancel=new CancellationTokenSource();var embedding=new TimeoutEmbedding{BeforeStall=()=>cancel.Cancel()};var brain=new TimeoutBrain(async(call,messages,tools,token)=>{
    if(inTool)return TimeoutCall(call,"search_products",new{search="AGENT-P"});cancel.Cancel();await Task.Delay(Timeout.InfiniteTimeSpan,token);throw new InvalidOperationException();
   });
   var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),embedding);var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"查询",cancel.Token);var view=await agent.GetAsync(chat);
   Assert.Equal(1,brain.Calls);Assert.Equal("failed",view.Turns.Single().State);Assert.Equal("这轮已取消，之前的记录还在。",view.Turns.Single().Error);Assert.DoesNotContain(view.Events,e=>e.Status=="timeout");
  }
 });

 [PostgreSqlFact]public Task Timed_out_file_generation_reports_the_persisted_output_state_without_replaying_it()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await SetRequestLimit(f,10);var current=new FixedUser(f.User);var renderer=new TimeoutOutputRenderer();var printing=new DocumentPrintService(current,f.Db,renderer);await new SigningPartyService(current,f.Db).SaveAsync(new(){Label="测试主体",Default=true,Profile=new(){Name="测试出具公司"}},Guid.NewGuid());
  var template=await DocumentPrintTests.Publish(new(current,f.Db,new OfficeTemplateInspector(),new AgentOutputAnalyzer()),new(current,f.Db,renderer),"quotation","docx");
  var sales=new SalesService(current,f.Db);var draft=new QuoteDraft{CustomerId=f.Customer,ValidUntil=BusinessDate.Today.AddDays(10),Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100}]};await sales.SaveQuoteAsync(draft,Guid.NewGuid());var q=await sales.QuoteAsync(draft.Id);var target=new{kind="quotation",id=q.Id,revision=(int?)q.Revision};renderer.Stall=true;
  var brain=new TimeoutBrain((call,messages,tools,token)=>{
   if(call==1)return Task.FromResult(TimeoutCall(call,"search_quotations",new{search=q.Number,page=1}));
   if(call==2)return Task.FromResult(TimeoutCall(call,"get_document_output_options",new{target,language="zh-CN"}));
   if(call==3)return Task.FromResult(TimeoutCall(call,"generate_document_output",new{target,publicationId=template.PublishedId!.Value,pdf=false}));
   var result=LastToolResult(messages);Assert.Equal("timeout",result.GetProperty("status").GetString());Assert.Equal("failed",result.GetProperty("observedResult").GetProperty("output").GetProperty("state").GetString());return Task.FromResult(new AgentModelReply("文件生成超时，产出未成功；报价仍为原状态。"));
  });
  var agent=new AgentService(current,f.Db,new ProposalRequestModel(brain),printing:printing);var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"生成报价文件");var view=await agent.GetAsync(chat);
  Assert.Equal("ready",view.Turns.Single().State);Assert.Equal(4,brain.Calls);Assert.Equal("failed",Assert.Single(view.Events.SelectMany(e=>e.Outputs)).State);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_outputs"));Assert.Equal(q.Version,(await sales.QuoteAsync(q.Id)).Version);
 });

 sealed class TimeoutBrain(Func<int,IReadOnlyList<object>,IReadOnlyList<AgentTool>,CancellationToken,Task<AgentModelReply>> reply):IAgentModel
 {
  public int Calls;
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)=>reply(++Calls,messages,tools,token);
  public async Task<AgentModelReply> CompleteWithEventsAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,Func<string,Task>? delta,Func<AgentNativeEvent,Task>? native,CancellationToken token)
  {var call=++Calls;return await reply(call,messages,tools,token);}
 }
 sealed class TimeoutEmbedding:IKnowledgeEmbedding
 {
  public int Calls,StallOnCall=1;public Action? BeforeStall;
  public EmbeddingProfile Profile{get;}=new("timeout-test","model","tokenizer","test");public EmbeddingRuntimeState State=>new("ready",Profile.Id,512,"");
  public async Task<float[]> EncodeAsync(string text,bool query,CancellationToken token=default){if(++Calls>=StallOnCall){BeforeStall?.Invoke();await Task.Delay(Timeout.InfiniteTimeSpan,token);}var vector=new float[512];vector[0]=1;return vector;}
 }
 sealed class TimeoutOutputRenderer:IOfficeTemplateRenderer
 {
  public bool Stall;public string Engine=>new OfficeTemplateRenderer().Engine;
  public byte[] Render(string format,string kind,byte[] bytes,TemplateMapping mapping,OfficeRenderData data){if(Stall)Thread.Sleep(TimeSpan.FromSeconds(11));return new OfficeTemplateRenderer().Render(format,kind,bytes,mapping,data);}
 }
 sealed class TimeoutHttpHandler(int status):System.Net.Http.HttpMessageHandler
 {
  protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request,CancellationToken token)
  {if(status==0)throw new System.Net.Http.HttpRequestException("transport",new TimeoutException());return Task.FromResult(new System.Net.Http.HttpResponseMessage((System.Net.HttpStatusCode)status));}
 }
}
