using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact] public Task Sku_filters_browse_missing_prices_and_never_replace_an_exact_code_with_candidates()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);
  var missing=new ProductSpecification{ProductId=p.Id,Code="FILTER-EMPTY",Name="未配价"};
  var priced=new ProductSpecification{ProductId=p.Id,Code="FILTER-PRICED",Name="已配价",Prices=[new(){UnitPrice=20}]};
  await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[missing,priced]);
  var all=await f.Workspace.SpecificationsAsync(p.Id);
  var found=await f.Workspace.SalesSkuPageAsync(new(){ProductCode=p.Code,PriceStatus="unconfigured",PageSize=1});
  Assert.Equal(all.Count(s=>s.Prices is not {Count:>0}),found.Total);Assert.All(found.Items,s=>Assert.Empty(s.Prices!));
  found=await f.Workspace.SalesSkuPageAsync(new(){Code="filter-empty"});Assert.Equal(missing.Id,Assert.Single(found.Items).Id);Assert.Equal("exact",found.SearchMode);
  found=await f.Workspace.SalesSkuPageAsync(new(){Code="FILTER",Search="未配价"});Assert.Empty(found.Items);Assert.Equal(0,found.Total);
  found=await f.Workspace.SalesSkuPageAsync(new(){Code=priced.Code,PriceStatus="unconfigured"});Assert.Empty(found.Items);
  found=await f.Workspace.SalesSkuPageAsync(new(){Code=priced.Code,ProductCode="NOT-A-PRODUCT"});Assert.Empty(found.Items);
  found=await f.Workspace.SalesSkuPageAsync(new(){Code=priced.Code,PriceStatus="configured"});Assert.Equal(priced.Id,Assert.Single(found.Items).Id);
  var reader=await GroupUser(f,"price-filter-reader",[new("product.view",DataScope.All)]);var limited=new WorkspaceService(new FixedUser(reader.Id),f.Db);
  await Assert.ThrowsAsync<RuleViolation>(()=>limited.SalesSkuPageAsync(new(){PriceStatus="unconfigured"}));
  found=await limited.SalesSkuPageAsync(new(){Code=priced.Code});Assert.Null(Assert.Single(found.Items).Prices);
 });

 [PostgreSqlFact] public Task Agent_sku_tool_exposes_filter_scope_and_returns_empty_for_unknown_exact_codes()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new HistoryProbe();brain.Plan(new("search_sales_skus",new{search="",page=1,code="NONEXISTENT-SKU",priceStatus="all"}),new("search_sales_skus",new{search="",page=1,priceStatus="unconfigured"}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var conversation=await agent.CreateAsync();await agent.SendAsync(conversation,Guid.NewGuid(),"核对编码和未配价规格");
  Assert.Equal(2,brain.Results.Count);var exact=brain.Results[0];Assert.True(exact.TryGetProperty("total",out var total),exact.GetRawText());Assert.Equal(0,total.GetInt32());Assert.Empty(exact.GetProperty("items").EnumerateArray());Assert.Equal("NONEXISTENT-SKU",exact.GetProperty("scope").GetProperty("code").GetString());
  var browse=brain.Results[1];Assert.Equal("unconfigured",browse.GetProperty("scope").GetProperty("priceStatus").GetString());Assert.All(browse.GetProperty("items").EnumerateArray(),row=>Assert.Equal("unconfigured",row.GetProperty("priceStatus").GetString()));Assert.Empty((await agent.GetAsync(conversation)).Proposals);
 });

 [PostgreSqlFact] public Task Sku_row_keywords_exclude_sibling_connectors_and_semantic_noise_but_keep_use_case_search()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var embedding=new BusinessEmbedding();var ws=new WorkspaceService(new FixedUser(f.User),f.Db,embedding);
  var probe=await ws.ProductAsync(f.Product);probe.Code="IF-IPC-T";probe.Name="集成探头 · 测温型";probe.Description="连续监测，支持 Q6 和 Q9 接头";await ws.SaveProductAsync(probe);
  probe=await ws.ProductAsync(probe.Id);
  var q6=new ProductSpecification{ProductId=probe.Id,Code="IF-IPC-T-D21-Q6",Name="D21 · Q6母头",Prices=[new(){UnitPrice=88.5m}],Values=[new(){Name="接头",Text="Q6"}]};
  var q9=new ProductSpecification{ProductId=probe.Id,Code="IF-IPC-T-D21-Q9",Name="D21 · Q9母头",Prices=[new(){UnitPrice=88.5m}],Values=[new(){Name="接头",Text="Q9"}]};
  await ws.SaveSpecificationsAsync(probe.Id,probe.Version,[q6,q9]);
  var cable=new Product{CategoryId=probe.CategoryId,Code="IF-CBL-S",Name="信号线缆",Description="连续监测线缆"};await ws.SaveProductAsync(cable);cable=await ws.ProductAsync(cable.Id);
  var tc=new ProductSpecification{ProductId=cable.Id,Code="IF-CBL-S-TCQ6-6M",Name="TypeC公头 ↔ Q6母座 · 6m",Prices=[new(){UnitPrice=176.99m}],Values=[new(){Name="接头",Text="TypeC公头 ↔ Q6母座"}]};await ws.SaveSpecificationsAsync(cable.Id,cable.Version,[tc]);
  await DrainBusinessSearch(f,embedding);
  var found=await ws.SalesSkuPageAsync(new(){Search="IF-IPC-T Q6"});Assert.Equal(q6.Id,Assert.Single(found.Items).Id);Assert.Equal(1,found.Total);Assert.Equal("keyword_only",found.SearchMode);
  found=await ws.SalesSkuPageAsync(new(){Search="Type-C Q6"});Assert.Equal(tc.Id,Assert.Single(found.Items).Id);Assert.Equal(1,found.Total);
  found=await ws.SalesSkuPageAsync(new(){Search="if-ipc-t-d21-q6"});Assert.Equal(q6.Id,Assert.Single(found.Items).Id);Assert.Equal(1,found.Total);
  found=await ws.SalesSkuPageAsync(new(){Search="IF-IPC-T Q6",Page=2,PageSize=1});Assert.Equal(q6.Id,Assert.Single(found.Items).Id);Assert.Equal(1,found.Total);Assert.Equal(1,found.Page);
  found=await ws.SalesSkuPageAsync(new(){Search="LONG-TERM"});Assert.Equal("hybrid",found.SearchMode);Assert.Contains(found.Items,s=>s.Id==q6.Id);Assert.Contains(found.Items,s=>s.Id==q9.Id);
  var reader=await GroupUser(f,"business-sku-reader",[new("product.view",DataScope.All)]);var limited=new WorkspaceService(new FixedUser(reader.Id),f.Db,embedding);found=await limited.SalesSkuPageAsync(new(){Search=q6.Code});Assert.Null(Assert.Single(found.Items).Prices);Assert.Equal(0,found.Items[0].PriceVersion);
  probe=await ws.ProductAsync(probe.Id);q6=(await ws.SpecificationsAsync(probe.Id)).Single(s=>s.Id==q6.Id);q6.Active=false;await ws.SaveSpecificationsAsync(probe.Id,probe.Version,[q6]);found=await ws.SalesSkuPageAsync(new(){Search=q6.Code});Assert.DoesNotContain(found.Items,s=>s.Id==q6.Id);
  await DrainBusinessSearch(f,embedding);found=await ws.SalesSkuPageAsync(new(){Search="LONG-TERM",Status="inactive"});Assert.Equal(q6.Id,Assert.Single(found.Items).Id);Assert.Equal("hybrid",found.SearchMode);
 });
 [PostgreSqlFact] public Task Exact_sku_code_does_not_return_longer_codes_or_semantic_siblings()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var embedding=new BusinessEmbedding();var ws=new WorkspaceService(new FixedUser(f.User),f.Db,embedding);var p=await ws.ProductAsync(f.Product);
  var first=new ProductSpecification{ProductId=p.Id,Code="TEST-Q6",Name="测试接头",Prices=[new(){UnitPrice=10}]};var longer=new ProductSpecification{ProductId=p.Id,Code="TEST-Q6-EXT",Name="加长接头",Prices=[new(){UnitPrice=20}]};await ws.SaveSpecificationsAsync(p.Id,p.Version,[first,longer]);await DrainBusinessSearch(f,embedding);
  var found=await ws.SalesSkuPageAsync(new(){Search="TEST-Q6"});Assert.Equal(first.Id,Assert.Single(found.Items).Id);Assert.Equal(1,found.Total);
 });
}
