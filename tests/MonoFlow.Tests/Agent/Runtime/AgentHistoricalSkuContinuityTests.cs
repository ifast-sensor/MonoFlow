using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Historical_sku_receipts_still_reject_changed_product_versions()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var sku=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));var customer=await f.Workspace.CustomerAsync(f.Customer);
  var reader=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(new OperationSequenceBrain(("get_product",new{id=f.Product,sections=new[]{"specifications"}}))));var chat=await reader.CreateAsync();await reader.SendAsync(chat,Guid.NewGuid(),"读取规格");
  var product=await f.Workspace.ProductAsync(f.Product);sku.Name="已经变更的规格";await f.Workspace.SaveSpecificationsAsync(product.Id,product.Version,[sku]);
  var brain=new OperationSequenceBrain(("search_customers",new{search=customer.Code}),("prepare_order",new{customerCode=customer.Code,date=BusinessDate.Today,terms="",discountReason="合同约定",negotiatedGross=(decimal?)null,lines=new[]{new{skuCode=sku.Code,quantity=1,unitPrice=(decimal?)null,grossUnitPrice=113m,discountPercent=0,taxRate=13}}}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));await agent.SendAsync(chat,Guid.NewGuid(),"按旧规格准备订单");Assert.Empty((await agent.GetAsync(chat)).Proposals);Assert.Contains("blocked",brain.Feedback);Assert.Contains("version_conflict",brain.Feedback);
 });
 [PostgreSqlFact]public Task Visible_sku_receipts_older_than_recent_work_slots_remain_usable_in_private_and_group_continuations()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var sku=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));var customer=await f.Workspace.CustomerAsync(f.Customer);
  foreach(var group in new[]{false,true}){
   var reader=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(new OperationSequenceBrain(("get_product",new{id=f.Product,sections=new[]{"specifications"}}))));
   var chat=group?await reader.CreateGroupAsync(new(Guid.NewGuid(),"旧查询接续",[])):await reader.CreateAsync();await reader.SendAsync(chat,Guid.NewGuid(),"读取产品规格备用");
   for(var i=0;i<4;i++)await new AgentService(new FixedUser(f.User),f.Db,new CallbackRepairBrain(_=>Task.FromResult(Final("已记录讨论。")))).SendAsync(chat,Guid.NewGuid(),"其他讨论 "+i);
   var brain=new OperationSequenceBrain(("search_customers",new{search=customer.Code}),("prepare_order",new{customerCode=customer.Code,date=BusinessDate.Today,terms="",discountReason="原件约定",negotiatedGross=(decimal?)null,lines=new[]{new{skuCode=sku.Code,quantity=1,unitPrice=(decimal?)null,grossUnitPrice=113m,discountPercent=0,taxRate=13}}}));
   var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var key=Guid.NewGuid();await agent.SendAsync(chat,key,"沿用已查询的规格准备订单");var view=await agent.GetAsync(chat);
   Assert.Equal("pending",Assert.Single(view.Proposals).State);Assert.DoesNotContain(view.Events,e=>e.TurnId==key&&e.Tool is "get_product" or "get_products" or "search_sales_skus");
   Assert.DoesNotContain(view.Events,e=>e.TurnId==key&&e.Status=="invalid_arguments");
  }
 });
}
