using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Rejected_tool_formats_can_be_repaired_without_coercion_or_business_writes()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);foreach(var format in new[]{"number","null-number","null-date","json","missing","extra"}){var before=await f.Sql.ExecuteScalarAsync<int>("select count(*) from quotations");var model=new FormatRepairModel(f.Model,format,1);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var c=await agent.CreateAsync();await agent.SendAsync(c,Guid.NewGuid(),"准备报价草稿，最终优惠总价900.01");
  var view=await agent.GetAsync(c);Assert.Equal("ready",view.Turns.Single().State);Assert.Equal(2,model.Attempts);Assert.True(model.SawFeedback);var proposal=Assert.Single(view.Proposals);var preview=JsonSerializer.Deserialize<AgentQuotePreview>(proposal.PreviewJson)!;Assert.Equal(900.01m,preview.Totals.Gross);Assert.Null(preview.Lines.Single().DeliveryDate);Assert.Equal(before,await f.Sql.ExecuteScalarAsync<int>("select count(*) from quotations"));
  await agent.ConfirmAsync(c,proposal.Id,proposal.Hash);Assert.Equal(before+1,await f.Sql.ExecuteScalarAsync<int>("select count(*) from quotations"));}
 });
 [PostgreSqlFact]
 public Task Quoted_decimal_values_preserve_the_exact_amount_without_implicit_confirmation()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var model=new FormatRepairModel(f.Model,"numeric-string",int.MaxValue);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var c=await agent.CreateAsync();await agent.SendAsync(c,Guid.NewGuid(),"准备最终含税总价900.01的报价");var view=await agent.GetAsync(c);Assert.Equal("ready",view.Turns.Single().State);Assert.Equal(1,model.Attempts);Assert.False(model.SawFeedback);var proposal=Assert.Single(view.Proposals);Assert.Equal(900.01m,JsonSerializer.Deserialize<AgentQuotePreview>(proposal.PreviewJson)!.Totals.Gross);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("select count(*) from quotations"));
 });
 [PostgreSqlFact]
 public Task Format_repairs_and_recoverable_business_feedback_are_bounded()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);await SetRoundLimit(f,8);foreach(var format in new[]{"number","business","missing","extra","duplicate"})
  {
   var model=new FormatRepairModel(f.Model,format,int.MaxValue);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var c=await agent.CreateAsync();await agent.SendAsync(c,Guid.NewGuid(),"准备报价");var view=await agent.GetAsync(c);Assert.Equal("ready",view.Turns.Single().State);Assert.Contains("到了处理上限",view.Turns.Single().Answer);Assert.Empty(view.Proposals);Assert.InRange(model.Attempts,1,8);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("select count(*) from quotations"));
  }
 });
 sealed class FormatRepairModel(IAgentModel inner,string format,int invalidAttempts):IAgentModel
 {
  public int Attempts;public bool SawFeedback;
  public async Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   var feedback=JsonSerializer.Serialize(messages);SawFeedback|=feedback.Contains("invalid_tool_arguments")||feedback.Contains("invalid_tool_json");var reply=await inner.CompleteAsync(c,messages,tools,token);if(reply.Call?.Name!="prepare_quotation")return reply;if(++Attempts>invalidAttempts)return reply;
   var args=JsonNode.Parse(reply.Call.Arguments)!;if(format is "number" or "numeric-string")args["negotiatedGross"]=format=="numeric-string"?"900.01":"¥900.01";if(format=="null-number")args["negotiatedGross"]="";if(format=="null-date")args["lines"]![0]!["deliveryDate"]="None";if(format=="business")args["lines"]![0]!["quantity"]=-1;if(format=="missing")args.AsObject().Remove("discountReason");if(format=="extra")args["executeImmediately"]=true;
   return new(reply.Text,reply.Call with{Arguments=format=="json"?"{invalid":format=="duplicate"?args.ToJsonString().Insert(1,"\"customerCode\":\""+args["customerCode"]+"\","):args.ToJsonString()});
  }
 }
}
