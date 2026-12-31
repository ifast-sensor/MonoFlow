using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.DataProtection;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [Fact]
 public async Task Streaming_adapter_emits_text_before_finish_and_assembles_tool_fragments()
 {
  var handler=new StreamingHandler();var model=new AgentModel(new HttpClient(handler),new Secrets());
  var connection=new ModelConnection{CompanyId=Guid.NewGuid(),VersionId=Guid.NewGuid(),BaseUrl="https://model.example/v1",Model="test",Ciphertext="private"};
  var tools=new[]{new AgentTool("usage_help","help",JsonSerializer.SerializeToElement(new{}))};var deltas=new List<string>();
  var reply=await model.CompleteStreamingAsync(connection,[new{role="user",content="核对"}],tools,text=>{Assert.False(handler.Stream!.Finished);deltas.Add(text);handler.Stream.Release.TrySetResult();return Task.CompletedTask;},default);
  Assert.Single(deltas);Assert.Equal(new string('字',260),reply.Text);Assert.Equal("usage_help",reply.Call!.Name);Assert.Equal("{}",reply.Call.Arguments);Assert.Equal(12,reply.Observation!.PromptTokens);Assert.Equal("tool_calls",reply.Observation.FinishReason);Assert.Equal(1,reply.Observation.ToolCallCount);Assert.Equal("content,tool_calls",reply.Observation.ResponseFields);Assert.Contains("\"stream\":true",handler.Body);Assert.Contains("\"tool_choice\":\"auto\"",handler.Body);
  handler.Truncated=true;await Assert.ThrowsAsync<RuleViolation>(()=>model.CompleteStreamingAsync(connection,[new{role="user",content="核对"}],tools,_=>{handler.Stream!.Release.TrySetResult();return Task.CompletedTask;},default));
 }
 [PostgreSqlFact]
 public Task Directory_details_stream_and_sources_are_durable_without_creating_business_documents()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);product.Description="用于金属壁厚测量。";await f.Workspace.SaveProductAsync(product);
  for(var i=0;i<22;i++)await f.Workspace.SaveProductAsync(new(){CategoryId=product.CategoryId,Code=$"CAT-{i:00}",Name=$"目录型号{i}",Active=i!=0});
  var definition=new ParameterDefinition{CategoryId=product.CategoryId,Key="FALSE",Label="支持高温",Kind="Boolean"};await f.Workspace.SaveParameterDefinitionAsync(definition);
  product=await f.Workspace.ProductAsync(f.Product);await f.Workspace.SaveParameterValuesAsync(product.Id,product.Version,[new(){DefinitionId=definition.Id,BoolValue=false}]);
  var model=new DirectoryModel(f.Product);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var c=await agent.CreateAsync();var key=Guid.NewGuid();var pushed=new List<AgentProgressEvent>();
  await agent.SendAsync(c,key,"现在系统有几个型号的产品 适用于哪些场景",progress:async item=>{pushed.Add(item);if(item.Kind=="tool_completed")Assert.Equal("running",(await agent.GetAsync(c)).Turns.Single().State);if(item.Kind=="completed")Assert.Equal("ready",(await agent.GetAsync(c)).Turns.Single().State);});
  Assert.Equal(23,model.Total);Assert.Equal(20,model.PageCount);Assert.True(model.HasMore);Assert.Contains("金属壁厚",model.Detail);Assert.Contains("\"boolean\":false",model.Detail);Assert.Contains("unitPrice",model.Detail);
  var view=await agent.GetAsync(c);var summary=Assert.Single(view.Events,e=>e.Kind=="tool_completed"&&e.Tool=="list_products").Summary;Assert.NotNull(summary);Assert.Equal("23",summary.Values[0]);Assert.Equal("20",summary.Values[1]);Assert.Contains(pushed,e=>e.Summary?.Values.SequenceEqual(summary.Values)==true);Assert.Equal("共23个型号，已核对测厚场景。",view.Turns.Single().Answer);var commentary=Assert.Single(view.Events,e=>e.Kind=="commentary"&&e.Text=="先核对目录。");Assert.True(commentary.Sequence<view.Events.Single(e=>e.Kind=="tool_started"&&e.Tool=="list_products").Sequence);Assert.Contains(pushed,e=>e.Kind=="text_delta");Assert.Contains(view.Events.SelectMany(e=>e.Products),p=>p.Id==f.Product);Assert.DoesNotContain(view.Events,e=>e.Kind=="text_delta");Assert.Empty(view.Proposals);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  var detailTitle=Assert.Single(view.Events,e=>e.Kind=="tool_completed"&&e.Tool=="get_product").TitleDetail;Assert.NotNull(detailTitle);Assert.Equal(new[]{product.Code},detailTitle.Values);Assert.Contains(pushed,e=>e.Tool=="get_product"&&e.TitleDetail?.Values.SequenceEqual(detailTitle.Values)==true);
  await agent.SendAsync(c,Guid.NewGuid(),"只说你好");var refreshed=await agent.GetAsync(c);Assert.DoesNotContain(refreshed.Events.Where(e=>e.TurnId!=key),e=>e.Products.Count>0);Assert.Equal(view.Events.Count,refreshed.Events.Count(e=>e.TurnId==key));Assert.Equal(detailTitle.Values,Assert.Single(refreshed.Events,e=>e.TurnId==key&&e.Kind=="tool_completed"&&e.Tool=="get_product").TitleDetail!.Values);
  var denied=await GroupUser(f,"catalog-denied",[]);Assert.DoesNotContain(AgentService.AvailableTools(await f.Db.RunAsync(db=>db.ActorAsync(denied.Id))),t=>t.Name is "list_products" or "get_product");
  // Optional isolated browser fixture. Uses only generated test credentials and test keys.
  if(Environment.GetEnvironmentVariable("MONOFLOW_AGENT_QA_DIR") is {Length:>0} qa)
  {
   Assert.True(TestDatabaseRetention.Enabled);Directory.CreateDirectory(qa);
   var quote=await f.Agent.CreateAsync();await f.Agent.SendAsync(quote,Guid.NewGuid(),"准备报价");
   var protector=new ModelSecretProtector(DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(qa,"keys")),o=>o.SetApplicationName("MonoFlow.ModelSecrets")));
   var endpoints=new ModelEndpointService(new FixedUser(f.User),f.Db,protector,new Probe());var endpoint=new ModelEndpointEdit{Name="浏览器受控流式模型",BaseUrl="http://127.0.0.1:5399/v1",Model="fixture",ApiKey="test-only",Tools=true};await endpoints.SaveAsync(endpoint);var saved=await endpoints.GetAsync(endpoint.Id);await endpoints.TestAsync(saved.Id,saved.Version);var actor=await f.Workspace.MeAsync();var active=await f.Db.RunAsync(db=>db.ActiveModelVersionAsync(actor.CompanyId));await endpoints.ActivateAsync(saved.Id,saved.Version,active);
   await File.WriteAllTextAsync(Path.Combine(qa,"fixture.json"),JsonSerializer.Serialize(new{ConnectionString=cs,Conversation=c,QuoteConversation=quote,Product=f.Product}));
  }
 });
 // 交代和工具调用落在同一条响应里时，进度里也必须先看到那句话，而不是排在工具行之后。
 [PostgreSqlFact]
 public Task A_word_said_with_a_tool_call_is_recorded_before_that_step()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  var brain=new ReplyCheckBrain([new AgentModelReply("先查使用说明。",new("help","usage_help","{}")),Final("已查阅。")]);
  var service=new AgentService(new FixedUser(f.User),f.Db,brain);var chat=await service.CreateAsync();await service.SendAsync(chat,Guid.NewGuid(),"怎么用");
  var view=await service.GetAsync(chat);Assert.Equal("ready",view.Turns.Single().State);
  var events=view.Events;Assert.True(events.Single(e=>e.Kind=="commentary").Sequence<events.Single(e=>e.Kind=="tool_started"&&e.Tool=="usage_help").Sequence,string.Join(" | ",events.OrderBy(e=>e.Sequence).Select(e=>e.Sequence+":"+e.Kind+":"+e.Tool)));
 });
 [PostgreSqlFact]
 public Task Reasoning_snapshots_keep_one_event_per_round_and_progress_updates_the_latest_text()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(new SnapshotReasoningBrain()));
  var chat=await agent.CreateAsync();var pushed=new List<AgentProgressEvent>();
  await agent.SendAsync(chat,Guid.NewGuid(),"想想",progress:item=>{if(item.Kind=="reasoning")pushed.Add(item);return Task.CompletedTask;});
  var view=await agent.GetAsync(chat);var reasoning=Assert.Single(view.Events,e=>e.Kind=="reasoning");
  Assert.Contains("第二步",reasoning.Text);Assert.Equal("完成。",view.Turns.Single().Answer);
  Assert.True(pushed.Count>=2);Assert.Single(pushed.Select(e=>e.Sequence).Distinct());
 });
 [PostgreSqlFact]
 public Task Proposal_is_visible_during_run_but_confirmation_stays_blocked_until_completion()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var c=await f.Agent.CreateAsync();var seen=false;
  await f.Agent.SendAsync(c,Guid.NewGuid(),"准备报价",progress:async item=>{if(item.Kind!="proposal"||item.Status!="pending")return;seen=true;var p=Assert.Single((await f.Agent.GetAsync(c)).Proposals);await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.ConfirmAsync(c,p.Id,p.Hash));});
  Assert.True(seen);var view=await f.Agent.GetAsync(c);var proposal=Assert.Single(view.Proposals);await f.Agent.ConfirmAsync(c,proposal.Id,proposal.Hash);Assert.Equal("confirmed",Assert.Single((await f.Agent.GetAsync(c)).Proposals).State);
 });
 [PostgreSqlFact]
 public Task Interrupted_turn_cannot_leave_a_confirmable_early_proposal()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var c=await f.Agent.CreateAsync();await f.Agent.SendAsync(c,Guid.NewGuid(),"准备报价");var p=Assert.Single((await f.Agent.GetAsync(c)).Proposals);
  await f.Sql.ExecuteAsync("UPDATE agent_turns SET state='running',deadline=now()-interval '1 second' WHERE id=@TurnId",p);
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.ConfirmAsync(c,p.Id,p.Hash));var view=await f.Agent.GetAsync(c);Assert.Equal("failed",view.Turns.Single().State);Assert.Equal("superseded",view.Proposals.Single().State);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 sealed class DirectoryModel(Guid product):IAgentModel
 {
  int calls;public long Total;public int PageCount;public bool HasMore;public string Detail="";
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   var result=JsonSerializer.SerializeToElement(messages).EnumerateArray().LastOrDefault(m=>m.GetProperty("role").GetString()=="tool");
   var current=JsonSerializer.SerializeToElement(messages.Last());if(current.GetProperty("role").GetString()=="system"&&(current.GetProperty("content").GetString()??"").StartsWith("核对上条候选答复"))return Task.FromResult(new AgentModelReply(JsonSerializer.SerializeToElement(messages[^2]).GetProperty("content").GetString()!));
   switch(++calls)
   {
    case 1:return Task.FromResult(new AgentModelReply("先核对目录。",new("catalog","list_products","{\"search\":\"\",\"status\":\"all\",\"page\":1}")));
    case 2:using(var json=JsonDocument.Parse(result.GetProperty("content").GetString()!)){Total=json.RootElement.GetProperty("total").GetInt64();PageCount=json.RootElement.GetProperty("items").GetArrayLength();HasMore=json.RootElement.GetProperty("hasMore").GetBoolean();}return Task.FromResult(new AgentModelReply("",new("detail","get_product",JsonSerializer.Serialize(new{id=product,sections=new[]{"parameters"}}))));
    case 3:Detail=result.GetProperty("content").GetString()!;return Task.FromResult(new AgentModelReply("共23个型号，已核对测厚场景。"));
    default:return Task.FromResult(new AgentModelReply("你好。"));
   }
  }
 }
 sealed class SnapshotReasoningBrain:IAgentModel
 {
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)=>CompleteWithEventsAsync(c,messages,tools,_=>Task.CompletedTask,_=>Task.CompletedTask,token);
  public async Task<AgentModelReply> CompleteWithEventsAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,Func<string,Task> text,Func<AgentNativeEvent,Task> native,CancellationToken token)
  {
   await native(new("r","model_reasoning","running",[]){Text="第一步"});
   await Task.Delay(650,token);
   await native(new("r","model_reasoning","running",[]){Text="第一步第二步"});
   return new("完成。");
  }
 }
 sealed class StreamingHandler:HttpMessageHandler
 {
  public string Body="";public bool Truncated;public GateStream? Stream;
  protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
  {
   Body=await request.Content!.ReadAsStringAsync(token);
   string Event(object delta,string? finish=null)=>"data: "+JsonSerializer.Serialize(new{model="test",id="response",choices=new[]{new{index=0,delta,finish_reason=finish}}})+"\n\n";
   var first=Event(new{content=new string('字',260)});
   var last=Event(new{tool_calls=new[]{new{index=0,id="call",type="function",function=new{name="usage_help",arguments="{"}}}})+Event(new{tool_calls=new[]{new{index=0,function=new{arguments="}"}}}})+(Truncated?"":Event(new{},"tool_calls")+"data: {\"choices\":[],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":7}}\n\ndata: [DONE]\n\n");
   Stream=new(first,last);var response=new HttpResponseMessage(HttpStatusCode.OK){Content=new StreamContent(Stream)};response.Content.Headers.ContentType=new("text/event-stream");return response;
  }
 }
 sealed class GateStream(string first,string last):Stream
 {
  readonly byte[] prefix=Encoding.UTF8.GetBytes(first),suffix=Encoding.UTF8.GetBytes(last);int stage,offset;public bool Finished;public TaskCompletionSource Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
  public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token=default)
  {
   if(stage==1)await Release.Task.WaitAsync(token);if(stage>=2){Finished=true;return 0;}var source=stage==0?prefix:suffix;var count=Math.Min(buffer.Length,source.Length-offset);source.AsMemory(offset,count).CopyTo(buffer);offset+=count;if(offset==source.Length){stage++;offset=0;}return count;
  }
  public override Task<int> ReadAsync(byte[] buffer,int offset,int count,CancellationToken token)=>ReadAsync(buffer.AsMemory(offset,count),token).AsTask();
  public override bool CanRead=>true;public override bool CanSeek=>false;public override bool CanWrite=>false;public override long Length=>throw new NotSupportedException();public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
  public override int Read(byte[] b,int o,int c)=>throw new NotSupportedException();public override void Flush(){}public override long Seek(long o,SeekOrigin s)=>throw new NotSupportedException();public override void SetLength(long v)=>throw new NotSupportedException();public override void Write(byte[] b,int o,int c)=>throw new NotSupportedException();
 }
}
