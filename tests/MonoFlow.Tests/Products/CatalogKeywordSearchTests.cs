using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact] public Task Catalog_keywords_match_current_Chinese_attributes_without_index_and_exclude_other_models()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var ws=f.Workspace;var p=await ws.ProductAsync(f.Product);p.Name="传感器粘接胶";p.Code="EX-ADH-LOC";await ws.SaveProductAsync(p);p=await ws.ProductAsync(p.Id);
  var target=new ProductSpecification{ProductId=p.Id,Code="EX-ADH-LOC680-50ML",Name="50ml 装",Values=[new(){Name="型号",Text="乐泰 680"},new(){Name="包装规格",Text="50 ml"}]};
  var sibling=new ProductSpecification{ProductId=p.Id,Code="EX-ADH-LOC638-50ML",Name="50ml 装",Values=[new(){Name="型号",Text="乐泰 638"}]};
  await ws.SaveSpecificationsAsync(p.Id,p.Version,[target,sibling]);
  var noise=new Product{CategoryId=p.CategoryId,Code="OTHER-GLUE",Name="其他粘接胶"};await ws.SaveProductAsync(noise);noise=await ws.ProductAsync(noise.Id);
  await ws.SaveSpecificationsAsync(noise.Id,noise.Version,[new(){ProductId=noise.Id,Code="OTHER-6800",Name="50ml 装",Values=[new(){Name="型号",Text="乐泰 6800"}]}]);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM business_search_chunks"));
  foreach(var query in new[]{"乐泰 680","乐泰680","乐泰-680","乐泰－680"}){
   var sku=Assert.Single((await ws.SalesSkuPageAsync(new(){Search=query})).Items);Assert.Equal(target.Id,sku.Id);Assert.Equal("sku_keywords",sku.MatchKind);
   var product=Assert.Single((await ws.ProductPageAsync(new(){Search=query})).Items);Assert.Equal(p.Id,product.Id);Assert.Equal(target.Id,Assert.Single(product.MatchedSkus).Id);
  }
  // Indexed semantic noise must not displace direct evidence.
  var embedding=new BusinessEmbedding();await DrainBusinessSearch(f,embedding);var hybrid=new WorkspaceService(new FixedUser(f.User),f.Db,embedding);
  Assert.Equal(p.Id,Assert.Single((await hybrid.ProductPageAsync(new(){Search="乐泰680"})).Items).Id);
  Assert.Equal(target.Id,Assert.Single((await hybrid.SalesSkuPageAsync(new(){Search="乐泰680"})).Items).Id);
  p=await ws.ProductAsync(p.Id);target=(await ws.SpecificationsAsync(p.Id)).Single(s=>s.Id==target.Id);target.Active=false;await ws.SaveSpecificationsAsync(p.Id,p.Version,[target]);
  Assert.Empty((await ws.SalesSkuPageAsync(new(){Search="乐泰680"})).Items);
  Assert.Empty((await ws.ProductPageAsync(new(){Search="乐泰680",Status="active"})).Items);
  Assert.Equal(target.Id,Assert.Single(Assert.Single((await ws.ProductPageAsync(new(){Search="乐泰680",Status="all"})).Items).MatchedSkus).Id);
 });

 [PostgreSqlFact] public Task Catalog_keywords_use_one_sku_effective_brand_and_active_aliases()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var ws=f.Workspace;var brand=new ProductBrand{Name="乐泰 Loctite"};await ws.SaveProductBrandAsync(brand);
  var other=new ProductBrand{Name="其他品牌"};await ws.SaveProductBrandAsync(other);
  var p=await ws.ProductAsync(f.Product);p.BrandId=brand.Id;await ws.SaveProductAsync(p);
  var alias=new AliasSubmission{ProductId=p.Id,Term="客户胶水",Source="测试"};await ws.SubmitAliasAsync(alias);
  alias=Assert.Single((await ws.AliasPageAsync(new(){ProductId=p.Id})).Items);await ws.ReviewAliasAsync(alias.Id,alias.Version,p.Id,true,"核对",false);p=await ws.ProductAsync(p.Id);
  var target=new ProductSpecification{ProductId=p.Id,Code="GLUE-A",Name="标准包装",Values=[new(){Name="型号",Text="680"}]};
  var overrideBrand=new ProductSpecification{ProductId=p.Id,Code="GLUE-B",Name="标准包装",BrandId=other.Id,Values=[new(){Name="型号",Text="680"}]};
  var sibling=new ProductSpecification{ProductId=p.Id,Code="GLUE-C",Name="特殊包装",Values=[new(){Name="型号",Text="638"},new(){Name="容量",Text="500ml"}]};
  await ws.SaveSpecificationsAsync(p.Id,p.Version,[target,overrideBrand,sibling]);
  foreach(var query in new[]{"乐泰 680","loctite 680","客户胶水 680"}){
   var skus=(await ws.SalesSkuPageAsync(new(){Search=query})).Items;Assert.True(skus.Any(s=>s.Id==target.Id),query);
   if(!query.StartsWith("客户"))Assert.DoesNotContain(skus,s=>s.Id==overrideBrand.Id);
   Assert.DoesNotContain(skus,s=>s.Id==sibling.Id);
   var product=Assert.Single((await ws.ProductPageAsync(new(){Search=query})).Items);Assert.Contains(product.MatchedSkus,s=>s.Id==target.Id);Assert.DoesNotContain(product.MatchedSkus,s=>s.Id==sibling.Id);
  }
  Assert.Empty((await ws.ProductPageAsync(new(){Search="680 500ml"})).Items);
  Assert.Empty((await ws.SalesSkuPageAsync(new(){Search="680 500ml"})).Items);
  var viewer=await GroupUser(f,"catalog-denied",[]);var restricted=new WorkspaceService(new FixedUser(viewer.Id),f.Db);
  await Assert.ThrowsAsync<RuleViolation>(()=>restricted.ProductPageAsync(new(){Search="乐泰 680"}));
  await Assert.ThrowsAsync<RuleViolation>(()=>restricted.SalesSkuPageAsync(new(){Search="乐泰 680"}));
 });

 [PostgreSqlFact] public Task Agent_product_search_matching_sku_can_be_used_in_order_draft()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);
  var sku=new ProductSpecification{ProductId=p.Id,Code="MATCH-ORDER",Name="50ml 装",Values=[new(){Name="型号",Text="乐泰 680"}],Prices=[new(){UnitPrice=100}]};
  await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[sku]);
  var flow=await PrepareSequence(f,("search_customers",new{search="AGENT-C"}),("search_products",new{search="乐泰680"}),
   ("prepare_order",new{customerCode="AGENT-C",date=BusinessDate.Today,terms="",discountReason="",negotiatedGross=(decimal?)null,lines=new[]{new{skuCode=sku.Code,quantity=1,unitPrice=(decimal?)null,discountPercent=0,taxRate=(decimal?)null}}}));
  var id=await flow.Agent.ConfirmAsync(flow.Chat,flow.Proposal.Id,flow.Proposal.Hash);
  var order=await new SalesService(new FixedUser(f.User),f.Db).OrderAsync(id);
  Assert.Equal(sku.Id,LineSpecification.Read(Assert.Single(order.Lines).SpecificationJson).SpecificationId);
 });

 [PostgreSqlFact] public Task Agent_product_search_returns_bounded_matching_skus_without_prices()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);
  var skus=Enumerable.Range(1,5).Select(i=>new ProductSpecification{ProductId=p.Id,Code="MATCH-"+i,Name=i+" ml",Values=[new(){Name="型号",Text="乐泰 680"}],Prices=[new(){UnitPrice=123}]}).ToArray();
  await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,skus);
  var reader=await GroupUser(f,"catalog-price-hidden",[new("product.view",DataScope.All)]);var brain=new HistoryProbe();brain.Plan(new HistoryRequest("search_products",new{search="乐泰680"}));
  var agent=new AgentService(new FixedUser(reader.Id),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"查询目录中的规格");
  var result=Assert.Single(brain.Results);var product=Assert.Single(result.GetProperty("items").EnumerateArray());Assert.Equal("restricted",product.GetProperty("priceStatus").GetString());
  var matches=product.GetProperty("matchedSkus").EnumerateArray().ToArray();Assert.Equal(3,matches.Length);
  Assert.All(matches,s=>{Assert.Contains(s.GetProperty("id").GetGuid(),skus.Select(x=>x.Id));Assert.Equal("乐泰 680",s.GetProperty("values")[0].GetProperty("text").GetString());Assert.False(s.TryGetProperty("prices",out _));});
  Assert.False(product.TryGetProperty("defaultSkuPrices",out _));
 });
}
