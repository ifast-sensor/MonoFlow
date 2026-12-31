using MonoFlow.Application;
using MonoFlow.Domain;
using Dapper;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 static async Task<(AgentService Agent,Guid Chat,AgentProposal Proposal)> PrepareService(Fixture f,params (string Tool,object Args)[] calls){var brain=new OperationSequenceBrain(calls);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"按明确要求登记服务完成");var view=await agent.GetAsync(chat);Assert.True(view.Proposals.Count==1,brain.Feedback+" / "+view.Turns.Last().Error);return(agent,chat,view.Proposals.Single());}
 [PostgreSqlFact]public Task Service_completion_tools_preview_confirm_and_reverse_share_permissions()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);product.Kind=ProductKinds.Service;product.Unit="小时";await f.Workspace.SaveProductAsync(product);
  var sales=new SalesService(new FixedUser(f.User),f.Db);var draft=new OrderDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=2,UnitPrice=100,Description="标定 M12"}]};await sales.SaveDirectOrderAsync(draft,Guid.NewGuid());var order=await sales.OrderAsync(draft.Id);await sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));order=await sales.OrderAsync(order.Id);
  var prepared=await PrepareService(f,("get_order",new{id=order.Id}),("prepare_service_completion",new{orderId=order.Id,lineId=order.Lines[0].Id,quantity=.5m,date=BusinessDate.Today.ToString("yyyy-MM-dd"),note="完成半小时标定"}));
  Assert.Equal("service_complete",prepared.Proposal.Operation);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM service_completions"));await prepared.Agent.ConfirmAsync(prepared.Chat,prepared.Proposal.Id,prepared.Proposal.Hash);Assert.Equal(.5m,(await sales.OrderAsync(order.Id)).Lines[0].ServiceCompletedQuantity);
  var work=new ServiceCompletionService(new FixedUser(f.User),f.Db);var completion=(await work.HistoryAsync(order.Id)).Single();
  prepared=await PrepareService(f,("get_order",new{id=order.Id}),("get_service_completions",new{orderId=order.Id}),("prepare_service_reversal",new{orderId=order.Id,completionId=completion.Id,reason="登记有误"}));await prepared.Agent.ConfirmAsync(prepared.Chat,prepared.Proposal.Id,prepared.Proposal.Hash);Assert.Equal(0,(await sales.OrderAsync(order.Id)).Lines[0].ServiceCompletedQuantity);
  prepared=await PrepareService(f,("get_order",new{id=order.Id}),("prepare_service_completion",new{orderId=order.Id,lineId=order.Lines[0].Id,quantity=1m,date=BusinessDate.Today.ToString("yyyy-MM-dd"),note="完成一小时"}));
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='order.service.complete'");await Assert.ThrowsAsync<RuleViolation>(()=>prepared.Agent.ConfirmAsync(prepared.Chat,prepared.Proposal.Id,prepared.Proposal.Hash));Assert.Equal(0,(await sales.OrderAsync(order.Id)).Lines[0].ServiceCompletedQuantity);
 });
}
