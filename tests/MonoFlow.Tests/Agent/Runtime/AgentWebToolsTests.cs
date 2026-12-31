using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Stopping_web_read_keeps_usage_and_does_not_enter_another_model_round()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);await f.Sql.ExecuteAsync("UPDATE model_endpoint_versions SET base_url='https://dashscope.aliyuncs.com',model='qwen3.8-flash',api_format='responses',web_enabled=true,web_tools_json=@tools",new{tools=ModelApi.BailianWebTools});
  using var cancel=new CancellationTokenSource();var brain=new WebReadBrain("cancelled"){Cancel=cancel.Cancel};var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();var turn=Guid.NewGuid();await agent.SendAsync(chat,turn,"读取公开网页",cancel.Token);
  Assert.Equal(1,brain.Calls);Assert.Equal("failed",(await agent.GetAsync(chat)).Turns.Single().State);Assert.Equal("cancelled",await f.Sql.ExecuteScalarAsync<string>("SELECT status FROM model_observations WHERE turn_id=@turn AND phase='web_read'",new{turn}));
 });
 [PostgreSqlFact]public Task Model_selected_web_read_records_usage_sources_and_safe_progress_without_business_writes()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  await f.Sql.ExecuteAsync("UPDATE model_endpoint_versions SET base_url='https://dashscope.aliyuncs.com',model='qwen3.8-flash',api_format='responses',web_enabled=true,web_tools_json=@tools",new{tools=ModelApi.BailianWebTools});
  foreach(var mode in new[]{"success","partial","not_read","failure","timeout","invalid"})
  {
   var brain=new WebReadBrain(mode);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();var turn=Guid.NewGuid();await agent.SendAsync(chat,turn,"读取公开网页");var view=await agent.GetAsync(chat);
   Assert.Equal("ready",view.Turns.Single().State);Assert.Equal(2,brain.Calls);Assert.Equal(mode=="invalid"?0:1,brain.ReadCalls);
   Assert.Contains(view.Events,e=>e.Kind=="tool_completed"&&e.Tool==AgentWebTools.ReadPage);Assert.DoesNotContain(view.Events,e=>e.Kind=="native_tool"&&e.Tool=="model_activity");
   Assert.DoesNotContain("PRIVATE_EVIDENCE",JsonSerializer.Serialize(view.Events));Assert.Empty(view.Proposals);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));
   if(mode is "success" or "partial" or "not_read"){
    if(mode!="not_read")Assert.Contains(view.Events,e=>e.Web.Any(s=>s.Url=="https://example.com/"));
    Assert.Contains(mode=="success"?"returned":mode=="partial"?"partial":"unavailable",brain.Feedback);Assert.Contains(mode=="not_read"?"not_read":"unknown",brain.Feedback);
   }
   else Assert.Contains(mode=="timeout"?"timeout":mode=="invalid"?"invalid_tool_arguments":"blocked",brain.Feedback);
   Assert.Equal(mode=="invalid"?0:1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM model_observations WHERE turn_id=@turn AND phase='web_read'",new{turn}));
  }
 });
 sealed class WebReadBrain(string mode):IAgentModel
 {
  public int Calls,ReadCalls;public string Feedback="";public Action? Cancel;
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)=>throw new NotSupportedException();
  public async Task<AgentModelReply> CompleteWithEventsAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,Func<string,Task> delta,Func<AgentNativeEvent,Task> events,CancellationToken token)
  {
   Calls++;if(Calls>1)Assert.Contains(tools,t=>t.Name==AgentWebTools.ReadPage);await events(new("model-"+Calls,"model_activity","thinking",[],"PRIVATE_EVIDENCE"));
   if(Calls==1)return new("",new("read-call",AgentWebTools.ReadPage,JsonSerializer.Serialize(new{urls=new[]{mode=="invalid"?"file:///private":"https://example.com"},purpose="Read heading"})));
   Feedback=JsonSerializer.Serialize(messages);return new("依据实际读取结果答复，未修改业务。");
  }
  public async Task<AgentWebReadResult> ReadWebAsync(ModelConnection c,IReadOnlyList<string> urls,string purpose,Func<AgentNativeEvent,Task> events,CancellationToken token)
  {
   ReadCalls++;Assert.Equal("Read heading",purpose);Assert.Single(urls);var observation=new ModelObservation(Guid.NewGuid(),c.Model,"web-response",100,10,20,5);
   if(mode=="cancelled"){Cancel!();var ex=new OperationCanceledException(token);ex.Data[nameof(ModelObservation)]=observation;throw ex;}
   if(mode is "failure" or "timeout"){var ex=new RuleViolation("网页服务暂时失败。",mode=="timeout"?"request_timeout":"provider");ex.Data[nameof(ModelObservation)]=observation;throw ex;}
   if(mode=="not_read")return new("No page read",[new("https://example.com/","not_attempted","not_read",[])],[],observation);
   var source=new AgentWebReference("https://example.com/","Example Domain","extracted",DateTime.UtcNow);var item=new AgentNativeEvent("read-1","web_read","completed",[source],"PRIVATE_EVIDENCE");await events(item);
   var pages=new List<AgentWebPageRead>{new("https://example.com/","completed","unknown",["read-1"])};
   if(mode=="partial")pages.Add(new("https://example.com/missing","failed","unavailable",[]));
   return new("Example Domain",pages,[new("read-1",["https://example.com/"],"Example Domain")],observation);
  }
 }
}
