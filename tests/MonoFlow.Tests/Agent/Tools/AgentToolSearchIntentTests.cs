using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed class AgentToolSearchIntentTests
{
 [Fact]public async Task Shipment_receipt_intent_finds_the_business_action_within_the_default_page()
 {
  var actor=new Actor(Guid.NewGuid(),Guid.NewGuid(),"test",true,PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToArray());
  var tools=AgentService.AvailableTools(actor,stateActions:true);var catalog=new AgentToolCatalog();
  foreach(var query in new[]{"发货签收 登记签收 receive shipment action","发货单状态动作 确认实际发货 登记签收","准备单据状态变更"})
  {
   var result=await catalog.SearchAsync(tools,query,limit:5);
   Assert.Contains(result.Tools,t=>t.Name=="prepare_business_action");
  }
  var search=await catalog.SearchAsync(tools,"查找发货单",limit:5);
  Assert.Contains(search.Tools,t=>t.Name=="search_shipments");
 }
}