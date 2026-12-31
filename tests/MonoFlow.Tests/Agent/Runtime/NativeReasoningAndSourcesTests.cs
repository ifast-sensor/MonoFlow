using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class NativeModelTests
{
 [Fact]public async Task Responses_reasoning_stream_has_public_text_once_and_preserves_opaque_continuation()
 {
  var thought=new{type="reasoning",id="r1",summary=new[]{new{type="summary_text",text="核对资料，再给结论。"}},encrypted_content="SECRET_SIGNATURE"};
  var sse=Event(new{type="response.reasoning_summary_text.delta",item_id="r1",delta="核对资料，"})+Event(new{type="response.reasoning_summary_text.delta",item_id="r1",delta="再给结论。"})+Event(new{type="response.output_item.done",item=thought})+Event(new{type="response.output_text.delta",delta="完成"})+Event(new{type="response.completed",response=Response(thought,Text("完成"))});
  var events=new List<AgentNativeEvent>();var reply=await Model(new QueueHandler(new Sse(sse))).CompleteWithEventsAsync(Connection(ModelApi.Responses),[],[Business],_=>Task.CompletedTask,e=>{events.Add(e);return Task.CompletedTask;},default);
  var items=events.Where(e=>e.Tool=="model_reasoning").ToArray();Assert.Equal(2,items.Length);Assert.Equal("核对资料，再给结论。",items[^1].Text);Assert.DoesNotContain("SECRET_SIGNATURE",JsonSerializer.Serialize(events));Assert.Contains("SECRET_SIGNATURE",reply.ProviderMessage!.Output.GetRawText());Assert.Equal("完成",reply.Text);
 }
 [Fact]public async Task Nonstream_thinking_exposes_only_plaintext_and_caps_display()
 {
  var events=new List<AgentNativeEvent>();var thought=new string('想',40000);
  var reply=await Model(new QueueHandler(Message("end_turn",new{type="thinking",thinking=thought,signature="SECRET_SIGNATURE"},new{type="text",text="answer"}))).CompleteWithEventsAsync(Connection(ModelApi.Messages),[],[Business],_=>Task.CompletedTask,e=>{events.Add(e);return Task.CompletedTask;},default);
  Assert.Equal(32000,Assert.Single(events,e=>e.Tool=="model_reasoning").Text.Length);Assert.DoesNotContain("SECRET_SIGNATURE",JsonSerializer.Serialize(events));Assert.Contains("SECRET_SIGNATURE",reply.ProviderMessage!.Output.GetRawText());
 }
 [Fact]public async Task Search_snippets_and_single_page_excerpts_stay_bound_to_their_source()
 {
  var search=new{type="web_search_call",id="s",status="completed",action=new{type="search",sources=new object[]{new{url="https://example.com/one",title="One",snippet="First\n page   description"},new{url="https://example.com/two",title="Two",description="Second description"},new{url="javascript:bad",title="Unsafe",description="not a source"}}}};
  var read=new{type="web_extractor_call",id="r",status="completed",urls=new[]{"https://example.com/three"},output=new string('文',700)};
  var batch=new{type="web_extractor_call",id="batch",status="completed",urls=new[]{"https://example.com/four","https://example.com/five"},output="Mixed results cannot be assigned to either page."};
  var reply=await Model(new QueueHandler(Response(search,read,batch,Text("answer")))).CompleteWithEventsAsync(Connection(ModelApi.Responses),[],[Business],_=>Task.CompletedTask,_=>Task.CompletedTask,default);
  var sources=reply.NativeEvents.SelectMany(e=>e.Sources).ToArray();Assert.Equal(5,sources.Length);Assert.Equal("First page description",sources.Single(s=>s.Title=="One").Description);Assert.Equal("Second description",sources.Single(s=>s.Title=="Two").Description);Assert.Equal(601,sources.Single(s=>s.Url.EndsWith("/three")).Description.Length);Assert.All(sources.Where(s=>s.Url.EndsWith("/four")||s.Url.EndsWith("/five")),s=>Assert.Empty(s.Description));
 }
}
