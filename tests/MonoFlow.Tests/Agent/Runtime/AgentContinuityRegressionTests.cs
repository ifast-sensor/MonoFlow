using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Old_card_confirmation_restores_original_references_without_new_business_queries()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  foreach(var group in new[]{false,true}){
   f.Model.Mode="normal";var chat=group?await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"确认接续",[])):await f.Agent.CreateAsync();
   await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");var original=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);
   var args=JsonSerializer.Deserialize<JsonElement>((await f.Sql.ExecuteScalarAsync<string>("SELECT arguments FROM agent_tool_results WHERE turn_id=@TurnId AND tool='prepare_quotation'",original))!);
   f.Model.Mode="text";for(var i=0;i<5;i++)await f.Agent.SendAsync(chat,Guid.NewGuid(),"讨论说明 "+i);
   // 此处直接模拟确认后继续工作的模型；通用测试包装器会在保存成功后直接结束。
   var brain=new OperationSequenceBrain(("prepare_quotation",args));var agent=new AgentService(new FixedUser(f.User),f.Db,brain);
   await agent.ConfirmAsync(chat,original.Id,original.Hash);var view=await agent.GetAsync(chat);
   Assert.Equal("ready",view.Turns.Last().State);Assert.Equal("confirmed",view.Proposals.Single(p=>p.Id==original.Id).State);Assert.Single(view.Proposals,p=>p.State=="pending");
   var continuation=view.Turns.Last().Id;var tools=(await f.Sql.QueryAsync<string>("SELECT tool FROM agent_tool_results WHERE turn_id=@continuation",new{continuation})).ToArray();
   Assert.Contains("prepare_quotation",tools);Assert.DoesNotContain("search_customers",tools);Assert.DoesNotContain("search_products",tools);
   var receipt=JsonSerializer.Deserialize<JsonElement>((await f.Sql.ExecuteScalarAsync<string>("SELECT result FROM agent_tool_results WHERE turn_id=@continuation AND tool='commit_proposal'",new{continuation}))!);
   Assert.True(receipt.GetProperty("businessSaved").GetBoolean());Assert.True(receipt.GetProperty("results")[0].GetProperty("version").GetInt64()>0);
  }
 });

 [PostgreSqlFact]public Task Exact_history_receipts_restore_references_but_truncated_text_does_not()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  foreach(var complete in new[]{false,true}){
   f.Model.Mode="normal";var chat=await f.Agent.CreateAsync();var turn=Guid.NewGuid();await f.Agent.SendAsync(chat,turn,"准备报价");
   var args=JsonSerializer.Deserialize<JsonElement>((await f.Sql.ExecuteScalarAsync<string>("SELECT arguments FROM agent_tool_results WHERE turn_id=@turn AND tool='prepare_quotation'",new{turn}))!);
   var rounds=(await f.Sql.QueryAsync<(int Round,string Tool)>("SELECT round,tool FROM agent_tool_results WHERE turn_id=@turn AND tool IN ('search_customers','search_products') ORDER BY round",new{turn})).ToArray();
   f.Model.Mode="text";for(var i=0;i<5;i++)await f.Agent.SendAsync(chat,Guid.NewGuid(),"其他讨论 "+i);
   // 模拟缺少 MAF 消息的旧回合，只允许通过历史回读恢复依据。
   // 完整可见的原查询本来就可复用，不能把它误判为从截断回执恢复。
   await f.Sql.ExecuteAsync("UPDATE agent_turns SET maf_messages_json='' WHERE id=@turn",new{turn});
   await f.Sql.ExecuteAsync("UPDATE agent_conversations SET maf_state_json='',maf_state_scope='' WHERE id=@chat",new{chat});
   var calls=rounds.Select(r=>("read_conversation_message",(object)new{turnId=turn,part="progress",round=r.Round,offset=0,limit=complete?8000:1})).Append(("prepare_quotation",(object)args)).ToArray();
   var brain=new OperationSequenceBrain(calls);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));await agent.SendAsync(chat,Guid.NewGuid(),"沿用原依据准备另一份报价");
   var view=await agent.GetAsync(chat);Assert.Equal("ready",view.Turns.Last().State);Assert.Equal(complete?2:1,view.Proposals.Count);
   if(!complete)Assert.Contains("reference_not_in_results",brain.Feedback);
   Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_tool_results r JOIN agent_turns t ON t.id=r.turn_id WHERE t.conversation_id=@chat AND r.tool IN ('search_customers','search_products')",new{chat}));
  }
 });

 [PostgreSqlFact]public Task Reading_an_old_receipt_cannot_downgrade_a_newer_product_observation()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new HistoryProbe();brain.Plan(new HistoryRequest("get_product",new{id=f.Product}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();var old=Guid.NewGuid();await agent.SendAsync(chat,old,"读取产品");
  var round=await f.Sql.ExecuteScalarAsync<int>("SELECT round FROM agent_tool_results WHERE turn_id=@old AND tool='get_product'",new{old});var product=await f.Workspace.ProductAsync(f.Product);product.Description="人工已更新";await f.Workspace.SaveProductAsync(product);product=await f.Workspace.ProductAsync(f.Product);
  var next=new OperationSequenceBrain(("get_product",new{id=f.Product}),("read_conversation_message",new{turnId=old,part="progress",round,offset=0,limit=8000}),("prepare_product_update",new{id=f.Product,changes=new{description="依据新版本修改"}}));
  var continuation=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(next));await continuation.SendAsync(chat,Guid.NewGuid(),"读取最新后回看旧版并准备修改");var proposal=Assert.Single((await continuation.GetAsync(chat)).Proposals);
  Assert.Equal(product.Version,JsonSerializer.Deserialize<AgentMaintenanceInput>(proposal.PayloadJson)!.Version);
  Assert.Equal("人工已更新",(await f.Workspace.ProductAsync(f.Product)).Description);
 });
}
