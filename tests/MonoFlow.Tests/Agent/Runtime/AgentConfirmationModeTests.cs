using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Automatic_confirmation_uses_native_approval_and_saves_in_the_same_turn()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();
  Assert.Equal("manual",(await f.Agent.GetAsync(chat)).Conversation.ConfirmationMode);
  await f.Agent.SetConfirmationModeAsync(chat,"automatic");var key=Guid.NewGuid();await f.Agent.SendAsync(chat,key,"准备并保存报价");
  var view=await f.Agent.GetAsync(chat);var turn=Assert.Single(view.Turns);var proposal=Assert.Single(view.Proposals);
  Assert.Equal("ready",turn.State);Assert.Null(turn.ContinuationProposalId);Assert.True(AgentService.AutomaticConfirmation(turn));
  Assert.Equal("confirmed",proposal.State);Assert.Equal("automatic",proposal.ConfirmationSource);Assert.False(proposal.ApprovalReady);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  await f.Agent.SendAsync(chat,key,"准备并保存报价");await f.Agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  Assert.Contains(view.Events,e=>e.Kind=="tool_completed"&&e.Tool=="commit_proposal");
 });
 // 网页里每次执行都带 liveInput，自动确认必须在这条路径上同样成立。
 [PostgreSqlFact]
 public Task Automatic_confirmation_still_saves_through_the_live_run_input_path()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();await f.Agent.SetConfirmationModeAsync(chat,"automatic");
  await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备并保存报价",liveInput:new AgentRunInput());
  var view=await f.Agent.GetAsync(chat);var proposal=Assert.Single(view.Proposals);
  Assert.Equal("ready",Assert.Single(view.Turns).State);Assert.Equal("confirmed",proposal.State);Assert.Equal("automatic",proposal.ConfirmationSource);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 [PostgreSqlFact]
 public Task Mode_change_preserves_pending_manual_approval_without_executing_it()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");var p=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);
  await f.Agent.SetConfirmationModeAsync(chat,"automatic");Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  Assert.True(Assert.Single((await f.Agent.GetAsync(chat)).Proposals).ApprovalReady);
  await f.Agent.ConfirmAsync(chat,p.Id,p.Hash);var saved=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);Assert.Equal("manual",saved.ConfirmationSource);
  await f.Agent.SetConfirmationModeAsync(chat,"manual");await f.Agent.SendAsync(chat,Guid.NewGuid(),"再准备一张报价");
  Assert.Equal("pending",(await f.Agent.GetAsync(chat)).Proposals.Last().State);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 [PostgreSqlFact]
 public Task Mode_change_rejects_running_archived_and_other_owners()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.SetConfirmationModeAsync(chat,"invalid"));
  var other=new UserEdit{Login="confirmation-other",Name="其他",Password="long-test-password",Roles=[]};await f.Workspace.SaveUserAsync(other);
  var otherAgent=new AgentService(new FixedUser(other.Id),f.Db,f.Model);await Assert.ThrowsAsync<RuleViolation>(()=>otherAgent.SetConfirmationModeAsync(chat,"automatic"));
  var rejected=0;f.Model.During=async()=>{await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.SetConfirmationModeAsync(chat,"automatic"));rejected++;};
  await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");Assert.True(rejected>0);Assert.Equal("manual",(await f.Agent.GetAsync(chat)).Conversation.ConfirmationMode);
  await f.Agent.ArchiveAsync(chat);await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.SetConfirmationModeAsync(chat,"automatic"));
 });
 [PostgreSqlFact]
 public Task Automatic_confirmation_keeps_multiple_commits_and_failed_followup_results()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new MultipleCategoryModel();var service=new AgentService(new FixedUser(f.User),f.Db,brain);var chat=await service.CreateAsync();await service.SetConfirmationModeAsync(chat,"automatic");
  await service.SendAsync(chat,Guid.NewGuid(),"创建两个分类");var view=await service.GetAsync(chat);var firstTurn=Assert.Single(view.Turns);Assert.True(firstTurn.State=="ready",firstTurn.Error);
  Assert.Equal(2,view.Proposals.Count);Assert.All(view.Proposals,p=>{Assert.Equal("confirmed",p.State);Assert.Equal("automatic",p.ConfirmationSource);});
  var ids=view.Proposals.Select(p=>p.ResultId).ToArray();Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM product_categories WHERE id=ANY(@ids)",new{ids}));
  brain.FailAfterSave=true;chat=await service.CreateAsync();await service.SetConfirmationModeAsync(chat,"automatic");await service.SendAsync(chat,Guid.NewGuid(),"创建分类后模拟请求失败");view=await service.GetAsync(chat);
  Assert.Equal("failed",Assert.Single(view.Turns).State);Assert.Equal("confirmed",Assert.Single(view.Proposals).State);
 });
 [PostgreSqlFact]
 public Task Automatic_batch_can_execute_deletion_without_a_type_based_confirmation()=>VerifyAutomaticBatch(false);
 [PostgreSqlFact]
 public Task Automatic_batch_can_request_confirmation_and_save_atomically()=>VerifyAutomaticBatch(true);
 static Task VerifyAutomaticBatch(bool ask)=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);var sku=Cable(product.Id);await f.Workspace.SaveSpecificationsAsync(product.Id,product.Version,[sku]);
  var steps=new object[]{new{key="category",tool="prepare_product_category",dependsOn=Array.Empty<string>(),arguments=(object)new{name="需确认的组合分类",parentId=(Guid?)null}},new{key="deletion",tool="prepare_sku_delete",dependsOn=Array.Empty<string>(),arguments=(object)new{id=product.Id,specificationId=sku.Id}}};
  var brain=new OperationSequenceBrain(("search_products",new{search="AGENT-P"}),("get_product",new{id=product.Id,sections=new[]{"specifications"}}),("prepare_operations",new{steps}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain,requireConfirmation:ask,confirmationReason:ask?"请确认本次组合变更范围。":""));var chat=await agent.CreateAsync();await agent.SetConfirmationModeAsync(chat,"automatic");await agent.SendAsync(chat,Guid.NewGuid(),"创建分类并删除规格");
  var view=await agent.GetAsync(chat);var proposal=Assert.Single(view.Proposals);
  Assert.Equal(ask?"pending":"confirmed",proposal.State);Assert.Equal(ask,proposal.ApprovalReady);
  if(ask){
   Assert.Equal("请确认本次组合变更范围。",proposal.ConfirmationReason);
   Assert.Equal(proposal.ConfirmationReason,Assert.Single((await new AgentService(new FixedUser(f.User),f.Db,brain).GetAsync(chat)).Proposals).ConfirmationReason);
   Assert.Contains(await f.Workspace.SpecificationsAsync(product.Id),s=>s.Id==sku.Id);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM product_categories WHERE name='需确认的组合分类'"));
   await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  }
  Assert.DoesNotContain(await f.Workspace.SpecificationsAsync(product.Id),s=>s.Id==sku.Id);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM product_categories WHERE name='需确认的组合分类'"));Assert.Equal(ask?"manual":"automatic",Assert.Single((await agent.GetAsync(chat)).Proposals).ConfirmationSource);
 });
 [PostgreSqlFact]
 public Task Stale_automatic_proposals_cannot_be_approved()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var chat=await f.Agent.CreateAsync();await f.Agent.SendAsync(chat,Guid.NewGuid(),"先准备报价");var old=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);
  await f.Agent.SetConfirmationModeAsync(chat,"automatic");var stale=new OperationSequenceBrain(("commit_proposal",new{proposalId=old.Id,expectedHash=old.Hash}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,stale);await agent.SendAsync(chat,Guid.NewGuid(),"旧标识不能被自动执行");Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));Assert.Equal("pending",Assert.Single((await agent.GetAsync(chat)).Proposals).State);
 });
 [PostgreSqlFact]
 public Task Automatic_commit_revalidates_permissions_versions_and_hashes()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  foreach(var scenario in new[]{"hash","version","permission"}){
   var model=new BeforeCommitModel(new ProposalRequestModel(f.Model),async call=>{
    if(scenario=="hash"){var args=JsonSerializer.Deserialize<System.Text.Json.Nodes.JsonObject>(call.Arguments)!;args["expectedHash"]="forged";return call with{Arguments=args.ToJsonString()};}
    if(scenario=="version"){var product=await f.Workspace.ProductAsync(f.Product);await f.Workspace.SetDefaultSkuPricesAsync(product.Id,product.Version,[new(){UnitPrice=102}]);}
    else await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='quotation.write'");
    return call;
   });
   var agent=new AgentService(new FixedUser(f.User),f.Db,model);var chat=await agent.CreateAsync();await agent.SetConfirmationModeAsync(chat,"automatic");await agent.SendAsync(chat,Guid.NewGuid(),"准备并保存报价");
   Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));Assert.DoesNotContain((await agent.GetAsync(chat)).Proposals,p=>p.State=="confirmed");
  }
 });
 [PostgreSqlFact]
 public Task Legacy_native_manual_approval_remains_resumable()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");var view=await f.Agent.GetAsync(chat);var proposal=Assert.Single(view.Proposals);
  await f.Sql.ExecuteAsync("UPDATE agent_turns SET policy_json=(policy_json::jsonb-'approvalProtocol')::text WHERE id=@Id",new{Id=Assert.Single(view.Turns).Id});
  await f.Agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);Assert.Equal("manual",Assert.Single((await f.Agent.GetAsync(chat)).Proposals).ConfirmationSource);
 });
 [PostgreSqlFact]
 public Task Automatic_confirmation_honors_model_request_and_user_rejection()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var model=new ProposalRequestModel(f.Model,requireConfirmation:true,confirmationReason:"请确认本次报价的优惠范围。");
  var agent=new AgentService(new FixedUser(f.User),f.Db,model);var chat=await agent.CreateAsync();await agent.SetConfirmationModeAsync(chat,"automatic");await agent.SendAsync(chat,Guid.NewGuid(),"准备报价");
  var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);Assert.True(proposal.ApprovalReady);Assert.Equal("请确认本次报价的优惠范围。",proposal.ConfirmationReason);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  await agent.CancelProposalAsync(chat,proposal.Id);Assert.Equal("cancelled",Assert.Single((await agent.GetAsync(chat)).Proposals).State);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 [PostgreSqlFact]
 public Task Automatic_confirmation_without_model_decision_remains_manual_and_resumable()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var model=new BeforeCommitModel(new ProposalRequestModel(f.Model),call=>{
   var args=JsonSerializer.Deserialize<System.Text.Json.Nodes.JsonObject>(call.Arguments)!;args.Remove("requireConfirmation");args.Remove("confirmationReason");return Task.FromResult(call with{Arguments=args.ToJsonString()});
  });
  var agent=new AgentService(new FixedUser(f.User),f.Db,model);var chat=await agent.CreateAsync();await agent.SetConfirmationModeAsync(chat,"automatic");await agent.SendAsync(chat,Guid.NewGuid(),"准备报价");
  var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);Assert.True(proposal.ApprovalReady);Assert.Empty(proposal.ConfirmationReason);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);Assert.Equal("manual",Assert.Single((await agent.GetAsync(chat)).Proposals).ConfirmationSource);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 sealed class BeforeCommitModel(IAgentModel inner,Func<AgentCall,Task<AgentCall>> change):IAgentModel
 {
  bool changed;
  public async Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token){
   if(changed)return new("操作未保存，请核对反馈。");
   var reply=await inner.CompleteAsync(connection,messages,tools,token);
   if(reply.Call is {Name:"commit_proposal"} call){changed=true;return reply with{Call=await change(call)};}return reply;
  }
 }
 sealed class MultipleCategoryModel:IAgentModel
 {
  public bool FailAfterSave;int sequence;
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   var items=messages.Select(m=>JsonSerializer.SerializeToElement(m)).ToArray();var start=Array.FindLastIndex(items,m=>m.GetProperty("role").GetString()=="user");
   var receipts=items.Skip(start+1).Where(m=>m.GetProperty("role").GetString()=="tool").Select(m=>m.GetProperty("content").GetString()??"").Where(s=>s.StartsWith("{")).Select(s=>JsonSerializer.Deserialize<JsonElement>(s)).ToArray();
   var saved=receipts.Count(r=>r.TryGetProperty("status",out var status)&&status.GetString()=="confirmed");
   if(saved>0&&FailAfterSave)throw new RuleViolation("模拟保存后请求中断");
   AgentModelReply Call(string name,object args)=>new("",new("confirmation-"+(++sequence),name,JsonSerializer.Serialize(args)));
   var last=receipts.LastOrDefault();if(last.ValueKind==JsonValueKind.Object&&last.TryGetProperty("status",out var state)&&state.GetString()=="prepared")return Task.FromResult(Call("commit_proposal",new{proposalId=last.GetProperty("outcome").GetProperty("proposalId"),expectedHash=last.GetProperty("proposalHash"),requireConfirmation=false,confirmationReason=""}));
   return Task.FromResult(saved>=2?new AgentModelReply("已保存两个分类。"):!tools.Any(t=>t.Name=="prepare_product_category")?Call("search_tools",new{query="prepare_product_category"}):Call("prepare_product_category",new{name="自动分类"+Guid.NewGuid().ToString("N")[..8],parentId=(Guid?)null}));
  }
 }
}
public sealed class AgentConfirmationPolicyTests
{
 [Theory]
 [InlineData("{}",true)]
 [InlineData("null",true)]
 [InlineData("{\"requireConfirmation\":true}",true)]
 [InlineData("{\"requireConfirmation\":false}",false)]
 [InlineData("{\"requireConfirmation\":\"false\"}",true)]
 public void Only_explicit_false_requests_direct_execution(string json,bool expected)=>Assert.Equal(expected,AgentService.RequestsConfirmation(JsonSerializer.Deserialize<JsonElement>(json)));
}
