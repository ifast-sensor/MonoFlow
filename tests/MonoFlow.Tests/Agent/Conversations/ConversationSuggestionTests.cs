using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [Fact]public void Suggestion_footer_is_hidden_at_every_stream_boundary_without_changing_normal_text()
 {
  const string body="已核对订单。\n";var reply=body+ConversationSuggestions.Marker+" [\"查看交付进度\",\"第二条\"] -->";
  for(var split=0;split<=reply.Length;split++){
   var filter=new AgentReplyText.StreamFilter();var text=filter.Append(reply[..split])+filter.Append(reply[split..])+filter.Complete();
   Assert.Equal(body,text);Assert.Equal(new[]{"查看交付进度"},filter.Suggestions);Assert.True(filter.HasSuggestionMetadata);
  }
  var characters=new AgentReplyText.StreamFilter();Assert.Equal(body,string.Concat(reply.Select(c=>characters.Append(c.ToString())))+characters.Complete());Assert.Single(characters.Suggestions);
  foreach(var ordinary in new[]{"普通回答", "JSON: [\"不是建议\"]", "注释 <!-- 普通说明 -->", "结果包含 <", "next-request 是元数据名称"}){
   var filter=new AgentReplyText.StreamFilter();Assert.Equal(ordinary,string.Concat(ordinary.Select(c=>filter.Append(c.ToString())))+filter.Complete());Assert.Empty(filter.Suggestions);
  }
 }
 [Theory][InlineData("bad json -->")][InlineData("[\"未结束\"]")][InlineData("[] -->")][InlineData("[\"两行\\n请求\"] -->")]
 public void Invalid_suggestion_footer_is_optional_and_never_leaks_to_the_answer(string suffix)
 {
  var filter=new AgentReplyText.StreamFilter();Assert.Equal("回答",filter.Append("回答"+ConversationSuggestions.Marker+suffix)+filter.Complete());Assert.Empty(filter.Suggestions);
  filter=new();Assert.Equal("回答",filter.Append("回答"+ConversationSuggestions.Marker+new string('x',5000)+" -->")+filter.Complete());Assert.Empty(filter.Suggestions);
 }
 [PostgreSqlFact]public Task Reply_suggestion_shares_the_final_model_request_and_survives_reload_without_business_writes()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  foreach(var group in new[]{false,true}){
   var brain=new ReplyCheckBrain([Final("已说明报价流程。\n"+ConversationSuggestions.Marker+" [\"帮我看看现有报价\"] -->"),Final("没有其他补充。")]);
   var agent=new AgentService(new FixedUser(f.User),f.Db,brain);var chat=group?await agent.CreateGroupAsync(new(Guid.NewGuid(),"后续建议",[])):await agent.CreateAsync();var turn=Guid.NewGuid();var progress=new List<AgentProgressEvent>();
   await agent.SendAsync(chat,turn,"介绍报价流程",progress:e=>{progress.Add(e);return Task.CompletedTask;});
   var view=await agent.GetAsync(chat);Assert.Single(brain.Requests);Assert.Contains("next-request",JsonSerializer.Serialize(brain.Requests[0]));
   Assert.Equal("已说明报价流程。",view.Turns.Last().Answer.TrimEnd());Assert.Equal("ready",view.Turns.Last().State);Assert.Empty(view.Proposals);
   Assert.Equal(new[]{"帮我看看现有报价"},Assert.Single(view.Events,e=>e.Kind=="suggestions").Suggestions);
   Assert.DoesNotContain(progress,e=>e.Text.Contains(ConversationSuggestions.Marker)||e.Text.Contains("帮我看看现有报价"));
   Assert.DoesNotContain(view.Events,e=>e.Kind is "tool_started" or "tool_completed");
   var next=Guid.NewGuid();await agent.SendAsync(chat,next,"只说明，不查询");view=await agent.GetAsync(chat);Assert.Equal(2,brain.Requests.Count);Assert.DoesNotContain(view.Events,e=>e.TurnId==next&&e.Kind=="suggestions");
  }
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 [PostgreSqlFact]public Task Intermediate_suggestions_are_discarded_and_only_the_final_reply_supplies_the_next_request()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new ReplyCheckBrain([
   new("先查帮助。"+ConversationSuggestions.Marker+" [\"旧建议\"] -->",new("help","usage_help","{\"topic\":\"overview\"}")),
   Final("已查到帮助。"+ConversationSuggestions.Marker+" [\"报价如何转订单\"] -->")]);
  var agent=new AgentService(new FixedUser(f.User),f.Db,brain);var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"介绍系统");var view=await agent.GetAsync(chat);
  Assert.Equal(2,brain.Requests.Count);Assert.Equal("已查到帮助。",view.Turns.Single().Answer);Assert.Equal(new[]{"报价如何转订单"},Assert.Single(view.Events,e=>e.Kind=="suggestions").Suggestions);
  Assert.DoesNotContain(view.Events,e=>e.Text.Contains("旧建议")||e.Text.Contains(ConversationSuggestions.Marker));
 });
 [Fact]
 public void Suggestions_accept_only_one_short_plain_string()
 {
  Assert.Equal(["查看明细"],ConversationSuggestions.Parse("[\"查看明细\",\"查看明细\",null,{},\"准备合同\",\"第三项\"]"));
  Assert.Empty(ConversationSuggestions.Parse("not json"));Assert.Empty(ConversationSuggestions.Parse("{\"suggestions\":[]}"));
  Assert.Empty(ConversationSuggestions.Parse(JsonSerializer.Serialize(new[]{new string('x',101),"two\nlines"," "})));
  Assert.Empty(ConversationSuggestions.Parse(new string('x',4097)));
 }
 [PostgreSqlFact]public Task Suggestions_are_submitted_with_final_reply_and_never_confirm_a_proposal()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(f.Model,suggestions:["查看报价明细"]));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备报价");var view=await agent.GetAsync(chat);
  Assert.Equal(["查看报价明细"],Assert.Single(view.Events,e=>e.Kind=="suggestions").Suggestions);Assert.Equal("pending",Assert.Single(view.Proposals).State);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 [PostgreSqlFact]public Task Invalid_optional_metadata_does_not_damage_the_final_answer()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new ReplyCheckBrain([new("",new("presentation","set_conversation_presentation",JsonSerializer.Serialize(new{title=new string('x',81),suggestions=new[]{new string('x',101)}}))),Final("已解释，没有业务修改。")]);var agent=new AgentService(new FixedUser(f.User),f.Db,brain);var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"只回答");var view=await agent.GetAsync(chat);
  Assert.Equal("ready",view.Turns.Single().State);Assert.Equal("已解释，没有业务修改。",view.Turns[0].Answer);Assert.Equal("fallback",view.Conversation.TitleSource);Assert.DoesNotContain(view.Events,e=>e.Kind=="suggestions");Assert.Equal(2,brain.Requests.Count);
 });
}
