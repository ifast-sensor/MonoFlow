using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Sku_status_scope_pages_inactive_rows_and_always_excludes_removed_rows()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);var inactive=Cable(p.Id,"STATUS-OFF",10);inactive.Active=false;var removed=Cable(p.Id,"STATUS-REMOVED",20);
  await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[inactive,removed]);p=await f.Workspace.ProductAsync(p.Id);removed=(await f.Workspace.SpecificationsAsync(p.Id)).Single(s=>s.Id==removed.Id);await f.Workspace.DeleteSpecificationAsync(p.Id,p.Version,removed.Id,removed.Version);
  var parentOff=new Product{CategoryId=p.CategoryId,Code="STATUS-PARENT-OFF",Name="停用产品",Active=false};await f.Workspace.SaveProductAsync(parentOff);
  var active=await f.Workspace.SalesSkuPageAsync(new());Assert.Equal(1,active.Total);Assert.All(active.Items,s=>Assert.True(s.Active&&s.ProductActive));
  var all=await f.Workspace.SalesSkuPageAsync(new(){Status="all"});Assert.Equal(3,all.Total);Assert.DoesNotContain(all.Items,s=>s.Id==removed.Id);
  var disabled=await f.Workspace.SalesSkuPageAsync(new(){Status="inactive",PageSize=1});Assert.Equal(2,disabled.Total);var second=await f.Workspace.SalesSkuPageAsync(new(){Status="inactive",PageSize=1,Page=2});
  Assert.NotEqual(Assert.Single(disabled.Items).Id,Assert.Single(second.Items).Id);Assert.All(disabled.Items.Concat(second.Items),s=>Assert.False(s.Active&&s.ProductActive));
  Assert.True(all.Items.Single(s=>s.Id==inactive.Id).ProductActive);Assert.False(all.Items.Single(s=>s.Id==inactive.Id).Active);Assert.True(all.Items.Single(s=>s.ProductId==parentOff.Id).Active);Assert.False(all.Items.Single(s=>s.ProductId==parentOff.Id).ProductActive);
  Assert.Equal(inactive.Id,Assert.Single((await f.Workspace.SalesSkuPageAsync(new(){Status="inactive",Search=inactive.Code})).Items).Id);
  Assert.Equal(inactive.Id,Assert.Single((await f.Workspace.SalesSkuPageAsync(new(){Status="all",Code=inactive.Code,ProductCode=p.Code})).Items).Id);
  Assert.Empty((await f.Workspace.SalesSkuPageAsync(new(){Status="all",Code=removed.Code})).Items);Assert.Empty((await f.Workspace.SalesSkuPageAsync(new(){Status="active",Code=inactive.Code})).Items);
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.SalesSkuPageAsync(new(){Status="unknown"}));
  var reader=await GroupUser(f,"sku-status-reader",[new("product.view",DataScope.All)]);var limited=new WorkspaceService(new FixedUser(reader.Id),f.Db);
  Assert.All((await limited.SalesSkuPageAsync(new(){Status="all"})).Items,s=>{Assert.Null(s.Prices);Assert.Equal(0,s.PriceVersion);});
  await Assert.ThrowsAsync<RuleViolation>(()=>limited.SalesSkuPageAsync(new(){Status="inactive",PriceStatus="configured"}));
 });

 [PostgreSqlFact]public Task Agent_sku_status_receipts_allow_maintenance_but_not_inactive_sales_selection()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);var sku=Cable(p.Id,"STATUS-MAINTAIN",10);sku.Active=false;await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[sku]);
  foreach(var parentDisabled in new[]{false,true}){
   p=await f.Workspace.ProductAsync(p.Id);sku=(await f.Workspace.SpecificationsAsync(p.Id)).Single(s=>s.Id==sku.Id);
   if(parentDisabled){sku.Active=true;await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[sku]);p=await f.Workspace.ProductAsync(p.Id);p.Active=false;await f.Workspace.SaveProductAsync(p);}
   var brain=new HistoryProbe();brain.Plan(new HistoryRequest("search_sales_skus",new{search="",status="all",code=sku.Code,page=1,includePrices=false}));
   var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"核对停用规格");
   var result=Assert.Single(brain.Results);var scope=result.GetProperty("scope");Assert.Equal("all",scope.GetProperty("status").GetString());Assert.False(scope.GetProperty("activeOnly").GetBoolean());Assert.False(scope.GetProperty("includeRemoved").GetBoolean());Assert.Equal(JsonValueKind.Null,result.GetProperty("next").ValueKind);
   var row=Assert.Single(result.GetProperty("items").EnumerateArray());Assert.Equal(parentDisabled,row.GetProperty("active").GetBoolean());Assert.Equal(!parentDisabled,row.GetProperty("productActive").GetBoolean());Assert.False(row.TryGetProperty("prices",out _));
   // 跨轮次重放查询回执后，停用项仍不能成为新增销售行。
   brain.Plan(new("search_customers",new{search="AGENT-C"}),new("prepare_order",FluencyOrder(sku.Code)));await agent.SendAsync(chat,Guid.NewGuid(),"尝试选入订单");
   Assert.Empty((await agent.GetAsync(chat)).Proposals);Assert.Contains(brain.Results,r=>r.TryGetProperty("code",out var code)&&code.GetString()=="reference_not_in_results");
   var current=(await f.Workspace.SpecificationsAsync(p.Id)).Single(s=>s.Id==sku.Id);await Assert.ThrowsAsync<RuleViolation>(()=>new SalesService(new FixedUser(f.User),f.Db).NewSkuLineAsync(p.Id,sku.Id,current.Version));
   brain.Plan(new HistoryRequest("prepare_product_specifications",new{id=p.Id,specifications=new[]{new{id=sku.Id,name="简洁规格 "+parentDisabled}}}));await agent.SendAsync(chat,Guid.NewGuid(),"只简化名称");
   var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
   var saved=(await f.Workspace.SpecificationsAsync(p.Id)).Single(s=>s.Id==sku.Id);Assert.Equal("简洁规格 "+parentDisabled,saved.Name);Assert.Equal(current.Active,saved.Active);Assert.Equal(current.ValuesJson,saved.ValuesJson);Assert.Equal(current.PricesJson,saved.PricesJson);Assert.Equal(!parentDisabled,(await f.Workspace.ProductAsync(p.Id)).Active);
  }
 });
}
