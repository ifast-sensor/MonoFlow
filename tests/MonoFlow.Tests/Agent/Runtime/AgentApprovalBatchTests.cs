using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Confirmation_batch_accepts_sibling_calls_without_turning_them_into_approvals()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new BatchCommitBrain();
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain,continueAfterCommit:true));
  var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备分类并查询");
  var view=await agent.GetAsync(chat);var proposal=Assert.Single(view.Proposals);
  Assert.Equal("ready",view.Turns.Single().State);
  Assert.True(proposal.ApprovalReady);
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM product_categories WHERE name='批次探针分类'"));
  Assert.True(brain.Continued);
 });
 [PostgreSqlFact]public Task Legacy_confirmation_continuation_accepts_sibling_calls()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new BatchCommitBrain();
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain,continueAfterCommit:true));
  var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备分类并查询");
  var view=await agent.GetAsync(chat);var proposal=Assert.Single(view.Proposals);
  await f.Sql.ExecuteAsync("UPDATE agent_turns SET policy_json=(policy_json::jsonb-'approvalProtocol')::text WHERE id=@Id",new{Id=Assert.Single(view.Turns).Id});
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM product_categories WHERE name='批次探针分类'"));
  Assert.True(brain.Continued);
 });
 sealed class BatchCommitBrain:IAgentModel
 {
  bool batched;public bool Continued;string id="",hash="";
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   var all=JsonSerializer.SerializeToElement(messages).EnumerateArray().ToArray();
   var start=Array.FindLastIndex(all,m=>m.GetProperty("role").GetString()=="user");
   var outputs=all.Skip(start+1).Where(m=>m.GetProperty("role").GetString()=="tool").ToArray();
   if(outputs.Length==0)return Task.FromResult(new AgentModelReply("",new("b1","prepare_product_category",JsonSerializer.Serialize(new{name="批次探针分类",parentId=(Guid?)null}))));
   var prepared=outputs.Select(m=>JsonDocument.Parse(m.GetProperty("content").GetString()!).RootElement).LastOrDefault(r=>r.TryGetProperty("status",out var s)&&s.GetString()=="prepared");
   if(!batched&&prepared.ValueKind==JsonValueKind.Object)
   {
    batched=true;id=prepared.GetProperty("outcome").GetProperty("proposalId").GetString()!;hash=prepared.GetProperty("proposalHash").GetString()!;
    return Task.FromResult(new AgentModelReply(""){Calls=[new AgentCall("b2","commit_proposal",JsonSerializer.Serialize(new{proposalId=id,expectedHash=hash,requireConfirmation=true,confirmationReason="请确认"})),new AgentCall("b3","search_products",JsonSerializer.Serialize(new{search="探针"}))]});
   }
   var confirmed=outputs.Any(m=>m.GetProperty("content").GetString()?.Contains("\"status\":\"confirmed\"")==true);
   if(batched&&!Continued&&confirmed){Continued=true;return Task.FromResult(new AgentModelReply(""){Calls=[new AgentCall("b4","commit_proposal",JsonSerializer.Serialize(new{proposalId=id,expectedHash=hash,requireConfirmation=true,confirmationReason="请确认"})),new AgentCall("b5","search_products",JsonSerializer.Serialize(new{search="探针"}))]});}
   return Task.FromResult(new AgentModelReply("已完成。"));
  }
 }
}