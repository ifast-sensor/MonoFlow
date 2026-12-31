using System.Net;
using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Replayed_summary_failure_is_recorded_once_without_aborting_the_turn()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();var turn=Guid.NewGuid();
  await f.Db.RunBusinessAsync(async db=>{
   var actor=await db.ActorAsync(f.User);var version=(await db.ActiveModelVersionAsync(actor.CompanyId))!.Value;
   await db.StartAgentTurnAsync(actor,new(){Id=turn,ConversationId=chat,AuthorId=f.User,ExecutorUserId=f.User,Input="继续处理",PolicyJson="{}"},120);
   var summary=new ModelObservation(Guid.NewGuid(),"test","summary",100,30,100,20){Phase="history_compaction",Status="timeout"};
   await db.RecordModelObservationAsync(actor,turn,1,version,summary,"");
   await db.RecordModelObservationAsync(actor,turn,1,version,summary with{Phase="response",Status="failed"},"");
   await db.RecordModelObservationAsync(actor,turn,2,version,summary,"");
   var response=new ModelObservation(Guid.NewGuid(),"test","response",200,10,200,10);
   await db.RecordModelObservationAsync(actor,turn,1,version,response,"");
   await db.RecordModelObservationAsync(actor,turn,1,version,response with{Id=Guid.NewGuid()},"");
   await db.RecordModelObservationAsync(actor,turn,1,version,summary with{Id=Guid.NewGuid(),PromptTokens=5,CompletionTokens=0},"");
   await db.FinishAgentTurnAsync(actor,turn,"ready","已完成","");return true;
  });
  Assert.Equal(3,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM model_observations WHERE turn_id=@turn",new{turn}));
  Assert.Equal(335,await f.Sql.ExecuteScalarAsync<int>("SELECT sum(prompt_tokens+completion_tokens)::int FROM model_observations WHERE turn_id=@turn",new{turn}));
  Assert.Equal("ready",Assert.Single((await f.Agent.GetAsync(chat)).Turns).State);
 });
 [Fact]public async Task Protocol_observations_record_response_fields_without_rendering_reasoning_content()
 {
  using var http=new HttpClient(new ResponseObservationHandler("stop"));var model=new AgentModel(http,new Secrets());var connection=new ModelConnection{CompanyId=Guid.NewGuid(),VersionId=Guid.NewGuid(),Model="fixture",BaseUrl="https://model.example/v1",Ciphertext="test"};
  var reply=await model.CompleteStreamingAsync(connection,[new{role="user",content="核对"}],[],_=>Task.CompletedTask,default);Assert.Equal("可用于常规测量。",reply.Text);Assert.Equal("stop",reply.Observation!.FinishReason);Assert.Equal(0,reply.Observation.ToolCallCount);Assert.Equal("content,reasoning_content",reply.Observation.ResponseFields);Assert.DoesNotContain("PRIVATE_REASONING",JsonSerializer.Serialize(reply));
 }
 [Fact]public async Task Truncated_response_retains_protocol_metadata_and_never_returns_a_final_reply()
 {
  using var http=new HttpClient(new ResponseObservationHandler("length"));var model=new AgentModel(http,new Secrets());var connection=new ModelConnection{CompanyId=Guid.NewGuid(),VersionId=Guid.NewGuid(),Model="fixture",BaseUrl="https://model.example/v1",Ciphertext="test"};
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>model.CompleteAsync(connection,[new{role="user",content="核对"}],[],default));var observation=Assert.IsType<ModelObservation>(error.Data[nameof(ModelObservation)]);Assert.Equal("length",observation.FinishReason);Assert.Equal(17,observation.CompletionTokens);Assert.DoesNotContain("PRIVATE_REASONING",JsonSerializer.Serialize(observation));
 }
 [PostgreSqlFact]public Task Failed_model_response_observation_is_persisted_without_completion_or_suggestions()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);using var http=new HttpClient(new ResponseObservationHandler("length"));var model=new AgentModel(http,new Secrets());var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var chat=await agent.CreateAsync();var turn=Guid.NewGuid();await agent.SendAsync(chat,turn,"说明产品用途");var view=await agent.GetAsync(chat);Assert.Equal("failed",view.Turns.Single().State);Assert.Empty(view.Turns[0].Answer);Assert.DoesNotContain(view.Events,e=>e.Kind is "completed" or "suggestions");
  Assert.Equal("length",await f.Sql.ExecuteScalarAsync<string>("SELECT finish_reason FROM model_observations WHERE turn_id=@turn",new{turn}));Assert.Equal("content,reasoning_content",await f.Sql.ExecuteScalarAsync<string>("SELECT response_fields FROM model_observations WHERE turn_id=@turn",new{turn}));
 });
 [PostgreSqlFact]public Task Failed_tool_diagnostic_is_persisted_with_the_observation()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var agent=new AgentService(new FixedUser(f.User),f.Db,new BrokenToolResponseModel());var chat=await agent.CreateAsync();var turn=Guid.NewGuid();await agent.SendAsync(chat,turn,"测试协议失败");
  var view=await agent.GetAsync(chat);Assert.Equal("failed",Assert.Single(view.Turns).State);Assert.Empty(view.Proposals);
  var error=await f.Sql.ExecuteScalarAsync<string>("SELECT tool_error::text FROM model_observations WHERE turn_id=@turn",new{turn});var diagnostic=JsonSerializer.Deserialize<ModelToolError>(error!)!;Assert.Equal("unknown_tool",diagnostic.Code);Assert.Equal("invented_tool",diagnostic.Tool);Assert.Equal(2,diagnostic.CallIndex);
  Assert.Equal("invented_tool",await f.Sql.ExecuteScalarAsync<string>("SELECT tool_name FROM model_observations WHERE turn_id=@turn",new{turn}));
 });
 sealed class BrokenToolResponseModel:IAgentModel
 {
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token){var error=new RuleViolation("模型工具响应无效。","invalid_tool_response");error.Data[nameof(ModelObservation)]=new ModelObservation(Guid.NewGuid(),"fixture","response",100,1,10,1){ToolError=new("unknown_tool","invented_tool",2),ToolCallCount=2};throw error;}
 }
 sealed class ResponseObservationHandler(string finish):HttpMessageHandler
 {
  protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(new{model="fixture",id="fixture-response",usage=new{prompt_tokens=100,completion_tokens=17},choices=new[]{new{finish_reason=finish,message=new{role="assistant",content="可用于常规测量。",reasoning_content="PRIVATE_REASONING"}}}}))});
 }
}
