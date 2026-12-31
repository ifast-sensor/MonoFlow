using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Confirmation_continuation_is_an_event_without_synthetic_user_input()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var model=new ContextProbeModel(f.Model);var service=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var chat=await service.CreateAsync();const string request="准备报价，核对后保存";
  await service.SendAsync(chat,Guid.NewGuid(),request);var proposal=Assert.Single((await service.GetAsync(chat)).Proposals);
  var result=await service.ConfirmAsync(chat,proposal.Id,proposal.Hash);model.AnswerOnly=true;model.Snapshots.Clear();
  await service.RespondToProposalAsync(chat,proposal.Id,proposal.Hash,true);await service.RespondToProposalAsync(chat,proposal.Id,proposal.Hash,true);Assert.Empty(model.Snapshots);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations WHERE id=@result",new{result}));
  var savedMessages=await f.Sql.ExecuteScalarAsync<string>("SELECT maf_messages_json FROM agent_turns WHERE continuation_proposal_id=@Id",proposal);
  var native=JsonSerializer.Deserialize<List<Microsoft.Extensions.AI.ChatMessage>>(savedMessages!)!;
  var approvalJson=await f.Sql.ExecuteScalarAsync<string>("SELECT maf_approval_json FROM agent_proposals WHERE id=@Id",proposal);
  var approval=Assert.IsType<Microsoft.Extensions.AI.ToolApprovalRequestContent>(JsonSerializer.Deserialize<Microsoft.Extensions.AI.AIContent>(approvalJson!));
  Assert.Contains(native.SelectMany(m=>m.Contents),c=>c is Microsoft.Extensions.AI.FunctionResultContent result&&result.CallId==approval.ToolCall.CallId);
  Assert.DoesNotContain(native,m=>m.Role==Microsoft.Extensions.AI.ChatRole.User&&m.Text.Length>0);
  var continuation=Assert.Single((await service.GetAsync(chat)).Turns,t=>t.ContinuationProposalId.HasValue);Assert.Equal("",continuation.Input);Assert.Equal("ready",continuation.State);Assert.NotEmpty(continuation.Answer);
  Assert.Equal(request,(await service.ListAsync()).Single(c=>c.Id==chat).Preview);
  await Assert.ThrowsAsync<RuleViolation>(()=>service.SendAsync(chat,Guid.NewGuid(),""));
  await Assert.ThrowsAsync<RuleViolation>(()=>service.SendAsync(chat,continuation.Id,"伪装为用户消息"));
  Assert.Equal(2,(await service.GetAsync(chat)).Turns.Count);
  if(TestDatabaseRetention.Enabled&&Environment.GetEnvironmentVariable("MONOFLOW_CONTINUATION_QA_DIRECTORY") is {Length:>0} path){Directory.CreateDirectory(path);await File.WriteAllTextAsync(Path.Combine(path,"fixture.json"),JsonSerializer.Serialize(new{database=new Npgsql.NpgsqlConnectionStringBuilder(cs).Database,conversation=chat}));}
 });

 [PostgreSqlFact]
 public Task Legacy_confirmation_placeholder_is_excluded_from_history_preview_and_preference_learning()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var model=new ContextProbeModel(f.Model);var service=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var chat=await service.CreateAsync();const string request="准备报价";
  await service.SendAsync(chat,Guid.NewGuid(),request);var proposal=Assert.Single((await service.GetAsync(chat)).Proposals);await service.ConfirmAsync(chat,proposal.Id,proposal.Hash);model.AnswerOnly=true;
  await service.RespondToProposalAsync(chat,proposal.Id,proposal.Hash,true);var continuation=(await service.GetAsync(chat)).Turns.Last();const string legacy="确认后的执行结果";
  await f.Sql.ExecuteAsync("UPDATE agent_turns SET input=@legacy WHERE id=@Id",new{legacy,continuation.Id});model.Snapshots.Clear();
  await service.RespondToProposalAsync(chat,proposal.Id,proposal.Hash,true);Assert.Empty(model.Snapshots);
  Assert.Equal(request,(await service.ListAsync()).Single(c=>c.Id==chat).Preview);
  await f.Db.RunAsync(async db=>{var a=await db.ActorAsync(f.User);Assert.Null(await db.CollaborationProfileTurnAsync(a,continuation.Id));return true;});
  await service.SendAsync(chat,Guid.NewGuid(),"查看刚才结果");var messages=InitialRequest(model);
  Assert.DoesNotContain(messages,m=>(m.GetProperty("content").GetString()??"").Contains(legacy));
  var historyMessages=messages;
  Assert.Single(historyMessages,m=>m.GetProperty("role").GetString()=="user"&&m.GetProperty("content").GetString()==request);
  Assert.Equal("user",messages[^1].GetProperty("role").GetString());Assert.Equal("查看刚才结果",messages[^1].GetProperty("content").GetString());
  Assert.Contains(historyMessages,m=>m.GetProperty("role").GetString()=="tool"&&Content(m).Contains("confirmed"));
  Assert.Contains(historyMessages,m=>m.GetProperty("role").GetString()=="assistant"&&m.GetProperty("content").GetString()==continuation.Answer);
  Assert.Single(RuntimeFacts(messages).GetProperty("priorProposals").EnumerateArray(),p=>p.GetProperty("businessSaved").GetBoolean());
 });
}
