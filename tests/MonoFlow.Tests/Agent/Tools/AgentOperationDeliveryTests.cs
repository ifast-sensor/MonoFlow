using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact] public Task New_order_delivery_and_contract_share_a_visible_proposal_without_bypassing_read_permissions()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  object Ref(string path)=>new Dictionary<string,string>{{"$ref",path}};
  object[] steps=[
   new{key="order",tool="prepare_order",arguments=new{customerCode="AGENT-C",date=BusinessDate.Today,terms="原件约定",discountReason="",negotiatedGross=(decimal?)null,lines=new[]{new{productCode="AGENT-P",quantity=10,unitPrice=(decimal?)null,discountPercent=0,taxRate=0,deliveryDate=(DateOnly?)null}}}},
   new{key="delivery",tool="prepare_order_delivery",dependsOn=new[]{"order"},arguments=new{orderId=Ref("order.id"),recipient="张工",phone="123",shippingAddress="上海测试路"}},
   new{key="contract",tool="prepare_contract",dependsOn=new[]{"delivery"},arguments=new{orderId=Ref("order.id"),date=BusinessDate.Today,title="原件补录合同",externalNumber="",effectiveFrom=(DateOnly?)null,effectiveTo=(DateOnly?)null,terms="原件约定",payments=new[]{new{label="全款",trigger="签署后",dueDate=(DateOnly?)null,amount=1000}}}}
  ];
  var brain=new OperationSequenceBrain(("search_customers",new{search="AGENT-C"}),("search_products",new{search="AGENT-P"}),("prepare_operations",new{steps}));
  var log=new HistoryAccessLog();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),logger:log);var chat=await agent.CreateAsync();
  await agent.SendAsync(chat,Guid.NewGuid(),"按原件准备订单、补全交付资料并关联合同，保存前确认");
  var view=await agent.GetAsync(chat);Assert.True(view.Proposals.Count==1,string.Join("\n",log.Entries)+view.Turns.Last().Error);Assert.All(view.Turns,t=>Assert.False(t.ContentRestricted));
  var proposal=Assert.Single(view.Proposals);Assert.True(proposal.ApprovalReady);var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(proposal.PayloadJson)!;var order=plan.Steps[0].ResultId;
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
  var roles=await DocumentPrintTests.Strip(f.Workspace,"order.amount.read");
  var restricted=await agent.GetAsync(chat);Assert.Empty(restricted.Proposals);Assert.Contains(restricted.Turns,t=>t.ContentRestricted);
  await DocumentPrintTests.Restore(f.Workspace,roles,"order.amount.read");
  // Revoking permission invalidates the old approval; restoring access must not revive it.
  await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(chat,proposal.Id,proposal.Hash));
  brain=new OperationSequenceBrain(("search_customers",new{search="AGENT-C"}),("search_products",new{search="AGENT-P"}),("prepare_operations",new{steps}));
  agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));chat=await agent.CreateAsync();
  await agent.SendAsync(chat,Guid.NewGuid(),"重新准备订单、交付资料和合同，保存前确认");
  proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);order=JsonSerializer.Deserialize<AgentOperationsPlan>(proposal.PayloadJson)!.Steps[0].ResultId;
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  var saved=await new SalesService(new FixedUser(f.User),f.Db).OrderAsync(order);Assert.Equal("张工",saved.Recipient);Assert.Equal("上海测试路",saved.ShippingAddress);Assert.Equal("draft",saved.Status);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts WHERE order_id=@order",new{order}));Assert.All((await agent.GetAsync(chat)).Turns,t=>Assert.False(t.ContentRestricted));
  await DocumentPrintTests.Strip(f.Workspace,"order.view");Assert.Contains((await agent.GetAsync(chat)).Turns,t=>t.ContentRestricted);
 });
}
