using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Composite_new_customer_and_order_inherit_a_stable_primary_contact()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var steps=new object[]{
   new{key="customer",tool="prepare_customer",dependsOn=Array.Empty<string>(),arguments=(object)new{name="组合新客户",contactName="王工",phone="13800000000"}},
   new{key="order",tool="prepare_order",dependsOn=new[]{"customer"},arguments=(object)new{customerCode=new Dictionary<string,string>{{"$ref","customer.code"}},date=BusinessDate.Today,terms="",discountReason="",negotiatedGross=(decimal?)null,lines=new[]{new{skuCode="AGENT-P",quantity=1m,unitPrice=(decimal?)100,discountPercent=0m,taxRate=13m,deliveryDate=(DateOnly?)null}}}}
  };
  var brain=new OperationSequenceBrain(("search_sales_skus",new{search="AGENT-P",page=1}),("prepare_operations",new{steps}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"新建客户并下单");
  var view=await agent.GetAsync(chat);var turn=Assert.Single(view.Turns);Assert.True(turn.State=="ready",turn.Error);
  var p=Assert.Single(view.Proposals);await agent.ConfirmAsync(chat,p.Id,p.Hash);
  var customerId=await f.Sql.ExecuteScalarAsync<Guid>("SELECT id FROM customers WHERE name='组合新客户'");var customer=await f.Workspace.CustomerAsync(customerId);
  var orderId=await f.Sql.ExecuteScalarAsync<Guid>("SELECT id FROM orders WHERE customer_id=@id",new{id=customerId});var order=await new SalesService(new FixedUser(f.User),f.Db).OrderAsync(orderId);
  Assert.Equal(Assert.Single(customer.Contacts).Id,order.BusinessContact.Id);
 });
}