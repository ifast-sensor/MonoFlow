using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact] public Task Sales_sku_search_resolves_exact_ids_in_one_call_without_embedding_or_paging()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);var five=Cable(p.Id);var ten=Cable(p.Id,"CABLE-10M",10);await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[five,ten]);
  var page=await f.Workspace.SalesSkuPageAsync(new(){Ids=[five.Id]});
  Assert.Equal("exact",page.SearchMode);Assert.Equal(five.Id,Assert.Single(page.Items).Id);Assert.Equal("exact_id",page.Items[0].MatchKind);
  Assert.Equal(2,(await f.Workspace.SalesSkuPageAsync(new(){Ids=[five.Id,ten.Id]})).Total);
  Assert.Empty((await f.Workspace.SalesSkuPageAsync(new(){Ids=[Guid.NewGuid()]})).Items);
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.SalesSkuPageAsync(new(){Ids=Enumerable.Range(0,21).Select(_=>Guid.NewGuid()).ToArray()}));
 });
 [PostgreSqlFact] public Task Sales_sku_search_pages_actual_skus_ranks_exact_codes_and_hides_retired_inactive_products()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);var five=Cable(p.Id);var ten=Cable(p.Id,"CABLE-10M",10);await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[five,ten]);
  var page=await f.Workspace.SalesSkuPageAsync(new(){Search="CABLE-10M",PageSize=1});Assert.Equal(ten.Id,Assert.Single(page.Items).Id);Assert.Equal(p.Id,page.Items[0].ProductId);Assert.Equal(50,Assert.Single(page.Items[0].Prices!).UnitPrice);
  page=await f.Workspace.SalesSkuPageAsync(new(){Search=p.Name,PageSize=1});Assert.Equal(3,page.Total);Assert.Single(page.Items);Assert.Equal(3,page.TotalPages);Assert.Equal(1,page.Page);
  page=await f.Workspace.SalesSkuPageAsync(new(){Search=p.Name,Page=3,PageSize=1});Assert.Equal(3,page.Page);Assert.Single(page.Items);
  p=await f.Workspace.ProductAsync(p.Id);five=(await f.Workspace.SpecificationsAsync(p.Id)).Single(s=>s.Id==five.Id);await f.Workspace.DeleteSpecificationAsync(p.Id,p.Version,five.Id,five.Version);
  p=await f.Workspace.ProductAsync(p.Id);ten=(await f.Workspace.SpecificationsAsync(p.Id)).Single(s=>s.Id==ten.Id);ten.Active=false;await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[ten]);Assert.Equal(1,(await f.Workspace.SalesSkuPageAsync(new())).Total);Assert.Empty((await f.Workspace.SalesSkuPageAsync(new(){Search="CABLE"})).Items);
  p=await f.Workspace.ProductAsync(p.Id);p.Active=false;await f.Workspace.SaveProductAsync(p);Assert.Empty((await f.Workspace.SalesSkuPageAsync(new())).Items);
 });
 [PostgreSqlFact] public Task Sales_sku_selection_validates_versions_and_preserves_selected_price_and_print_snapshot()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);var sku=Cable(p.Id);await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[sku]);sku=(await f.Workspace.SpecificationsAsync(p.Id)).Single(s=>s.Id==sku.Id);var sales=new SalesService(new FixedUser(f.User),f.Db);
  var line=await sales.NewSkuLineAsync(p.Id,sku.Id,sku.Version);Assert.Equal(sku.Id,line.SpecificationId);Assert.Equal(sku.Version,line.SpecificationVersion);Assert.Equal(50,line.UnitPrice);
  line.TaxRate=13;var quote=new QuoteDraft{CustomerId=f.Customer,Lines=[line]};await sales.SaveQuoteAsync(quote,Guid.NewGuid());var saved=await sales.QuoteAsync(quote.Id);var snapshot=saved.Lines[0].SpecificationJson;
  p=await f.Workspace.ProductAsync(p.Id);sku.Code="RENAMED-5M";sku.Name="改名规格";sku.Prices=[new(){UnitPrice=60}];await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[sku]);await Assert.ThrowsAsync<RuleViolation>(()=>sales.NewSkuLineAsync(p.Id,sku.Id,sku.Version));
  saved=await sales.QuoteAsync(quote.Id);Assert.Equal(snapshot,saved.Lines[0].SpecificationJson);Assert.Equal(50,saved.Lines[0].UnitPrice);
  await f.Db.RunAsync(async db=>{var print=await DocumentPrintService.Source(db,await db.ActorAsync(f.User),new("quotation",quote.Id,saved.Revision));Assert.Equal("CABLE-5M",print.Data.Items[0]["item.code"]);Assert.Equal("AGENT-P",print.Data.Items[0]["item.product_code"]);return true;});
 });
 [PostgreSqlFact] public Task Direct_sku_search_and_draft_tool_need_no_product_code_or_detail_round_and_keep_multiple_skus()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);var five=Cable(p.Id);var ten=Cable(p.Id,"CABLE-10M",10);ten.Prices=[new(){UnitPrice=70}];await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[five,ten]);
  var flow=await PrepareSequence(f,("search_customers",new{search="AGENT-C"}),("search_sales_skus",new{search=p.Name,page=1}),("prepare_order",new{customerCode="AGENT-C",date=BusinessDate.Today,terms="",discountReason="",negotiatedGross=(decimal?)null,lines=new[]{new{skuCode=five.Code,quantity=2,unitPrice=(decimal?)null,discountPercent=0,taxRate=0,deliveryDate=(DateOnly?)null},new{skuCode=ten.Code,quantity=3,unitPrice=(decimal?)null,discountPercent=0,taxRate=0,deliveryDate=(DateOnly?)null}}}));
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));var preview=JsonSerializer.Deserialize<AgentQuotePreview>(flow.Proposal.PreviewJson)!;Assert.Equal(310,preview.Totals.Gross);
  var id=await flow.Agent.ConfirmAsync(flow.Chat,flow.Proposal.Id,flow.Proposal.Hash);var saved=await new SalesService(new FixedUser(f.User),f.Db).OrderAsync(id);Assert.Equal(new[]{five.Id,ten.Id},saved.Lines.Select(l=>LineSpecification.Read(l.SpecificationJson).SpecificationId!.Value));Assert.All(saved.Lines,l=>Assert.Equal(p.Id,l.ProductId));
  var view=await flow.Agent.GetAsync(flow.Chat);Assert.Contains(view.Events,e=>e.Tool=="search_sales_skus"&&e.Text=="查找销售 SKU");Assert.Contains(view.Events,e=>e.Products.Any(x=>x.Id==p.Id));
 });
 [PostgreSqlFact] public Task Sku_search_without_price_permission_contains_no_prices_and_draft_rejects_unqueried_sku()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var reader=await GroupUser(f,"sku-selection-reader",[new("product.view",DataScope.All)]);var ws=new WorkspaceService(new FixedUser(reader.Id),f.Db);var page=await ws.SalesSkuPageAsync(new(){Search="AGENT-P"});Assert.All(page.Items,s=>{Assert.Null(s.Prices);Assert.Equal(0,s.PriceVersion);});
  var brain=new OperationSequenceBrain(("search_sales_skus",new{search="AGENT-P",page=1}));var agent=new AgentService(new FixedUser(reader.Id),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"查询 SKU");Assert.DoesNotContain("priceBasis",brain.Feedback);Assert.DoesNotContain("priceVersion",brain.Feedback);Assert.Contains("restricted",brain.Feedback);
  brain=new OperationSequenceBrain(("search_customers",new{search="AGENT-C"}),("prepare_order",new{customerCode="AGENT-C",date=BusinessDate.Today,terms="",discountReason="",negotiatedGross=(decimal?)null,lines=new[]{new{skuCode="AGENT-P",quantity=1,unitPrice=(decimal?)null,discountPercent=0,taxRate=0,deliveryDate=(DateOnly?)null}}}));agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备订单");var rejected=await agent.GetAsync(chat);Assert.Empty(rejected.Proposals);Assert.Equal("ready",rejected.Turns.Single().State);Assert.Contains("reference_not_in_results",brain.Feedback);Assert.Contains("skuCode",brain.Feedback);
 });
 [PostgreSqlFact] public Task Automatic_product_code_and_optional_sales_code_create_separate_identities_atomically()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var parent=await f.Workspace.ProductAsync(f.Product);var p=new Product{CategoryId=parent.CategoryId,Name="自动编码产品"};await f.Workspace.SaveProductAsync(p);var stored=await f.Workspace.ProductAsync(p.Id);Assert.StartsWith("P-",stored.Code);var sku=Assert.Single(await f.Workspace.SpecificationsAsync(p.Id));Assert.StartsWith("SKU-",sku.Code);Assert.NotEqual(stored.Code,sku.Code);
  var key=Guid.NewGuid();var input=new SalesProductCreate("","快捷产品",parent.CategoryId,"台",12.345678m){SkuCode="QUICK-SKU"};var id=await f.Workspace.CreateSalesProductAsync(key,input);Assert.Equal(id,await f.Workspace.CreateSalesProductAsync(key,input));stored=await f.Workspace.ProductAsync(id);sku=Assert.Single(await f.Workspace.SpecificationsAsync(id));Assert.Equal("QUICK-SKU",sku.Code);Assert.StartsWith("P-",stored.Code);Assert.Equal(12.345678m,Assert.Single(sku.Prices!).UnitPrice);
  if(Environment.GetEnvironmentVariable("MONOFLOW_PRODUCT_SKU_QA_DIR") is {Length:>0} qa){Assert.True(TestDatabaseRetention.Enabled);Directory.CreateDirectory(qa);await File.WriteAllTextAsync(Path.Combine(qa,"fixture.json"),JsonSerializer.Serialize(new{database=new Npgsql.NpgsqlConnectionStringBuilder(cs).Database,product=parent.Id,automatic=p.Id,quick=id}));}
 });
 [PostgreSqlFact] public Task Multiple_sales_skus_require_a_choice_instead_of_silently_using_default()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[Cable(p.Id)]);
  var brain=new OperationSequenceBrain(("search_customers",new{search="AGENT-C"}),("search_products",new{search="AGENT-P"}),("prepare_order",new{customerCode="AGENT-C",date=BusinessDate.Today,terms="",discountReason="",negotiatedGross=(decimal?)null,lines=new[]{new{productCode="AGENT-P",quantity=1,unitPrice=(decimal?)null,discountPercent=0,taxRate=0,deliveryDate=(DateOnly?)null}}}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备订单");Assert.Empty((await agent.GetAsync(chat)).Proposals);Assert.Contains("needs_input",brain.Feedback);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
 });
 [PostgreSqlFact] public Task Agent_composed_product_default_sku_can_be_sold_by_result_reference()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var parent=await f.Workspace.ProductAsync(f.Product);
  var productArgs=new{name="组合产品",skuCode="COMPOSED-SKU",categoryId=parent.CategoryId,unit="台",unitPrice=(decimal?)20};
  var orderArgs=new{customerCode="AGENT-C",date=BusinessDate.Today,terms="",discountReason="",negotiatedGross=(decimal?)null,
   lines=new[]{new{skuCode=new Dictionary<string,string>{{"$ref","product.specifications.0.code"}},quantity=3,unitPrice=(decimal?)null,discountPercent=0,taxRate=0,deliveryDate=(DateOnly?)null}}};
  var steps=new object[]{new{key="product",tool="prepare_product",dependsOn=Array.Empty<string>(),arguments=productArgs},new{key="order",tool="prepare_order",dependsOn=new[]{"product"},arguments=orderArgs}};
  var flow=await PrepareSequence(f,("search_customers",new{search="AGENT-C"}),("list_product_categories",new{}),("prepare_operations",new{steps}));
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM products WHERE name='组合产品'"));await flow.Agent.ConfirmAsync(flow.Chat,flow.Proposal.Id,flow.Proposal.Hash);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));Assert.Equal(60,await f.Sql.ExecuteScalarAsync<decimal>("SELECT gross FROM orders"));
 });
}
