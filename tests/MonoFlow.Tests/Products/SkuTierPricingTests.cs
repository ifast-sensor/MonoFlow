using Dapper;
using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 static ProductSpecification ChannelSku(Guid product,string code,decimal basePrice,decimal bulkPrice)=>new(){ProductId=product,Code=code,Name=code,Values=[new(){Name="通道数",Number=code.EndsWith("8")?8:16}],Prices=[new(){Minimum=1,Maximum=5,UnitPrice=basePrice},new(){Minimum=6,Maximum=50,UnitPrice=bulkPrice}]};
 [PostgreSqlFact]public Task Sku_tiers_match_independently_and_old_quote_order_snapshots_survive_price_changes()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);var eight=ChannelSku(p.Id,"CHANNEL-8",21800,15260);var sixteen=ChannelSku(p.Id,"CHANNEL-16",22600,15820);
  await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[eight,sixteen]);var skus=await f.Workspace.SpecificationsAsync(p.Id);eight=skus.Single(s=>s.Id==eight.Id);sixteen=skus.Single(s=>s.Id==sixteen.Id);var sales=new SalesService(new FixedUser(f.User),f.Db);
  Assert.Equal(21800,(await sales.SuggestSpecificationAsync(p.Id,eight.Id,5)).UnitPrice);Assert.Equal(15260,(await sales.SuggestSpecificationAsync(p.Id,eight.Id,6)).UnitPrice);Assert.Equal(15260,(await sales.SuggestSpecificationAsync(p.Id,eight.Id,50)).UnitPrice);await Assert.ThrowsAsync<RuleViolation>(()=>sales.SuggestSpecificationAsync(p.Id,eight.Id,51));
  var q=new QuoteDraft{CustomerId=f.Customer,Lines=[new(){ProductId=p.Id,SpecificationId=eight.Id,SpecificationVersion=eight.Version,Quantity=3,UnitPrice=21800},new(){ProductId=p.Id,SpecificationId=sixteen.Id,SpecificationVersion=sixteen.Version,Quantity=3,UnitPrice=22600}]};await sales.SaveQuoteAsync(q,Guid.NewGuid());var quote=await sales.QuoteAsync(q.Id);Assert.False(quote.NeedsReview);Assert.Equal(133200,quote.Gross);Assert.All(quote.Lines,l=>Assert.Equal(1,l.TierMinimum));
  var snapshots=quote.Lines.Select(l=>l.SpecificationJson).ToArray();p=await f.Workspace.ProductAsync(p.Id);await f.Workspace.SaveSpecificationPricesAsync(p.Id,p.Version,new(eight.Id,eight.Version,[new(){Minimum=1,Maximum=50,UnitPrice=30000}]));
  var old=await sales.QuoteAsync(q.Id);Assert.Equal(21800,old.Lines[0].UnitPrice);Assert.Equal(snapshots,old.Lines.Select(l=>l.SpecificationJson));var edit=(QuoteDraft)SalesService.Draft(old,"quotation");edit.Terms="保留原成交价格";await sales.SaveQuoteAsync(edit,Guid.NewGuid());old=await sales.QuoteAsync(q.Id);Assert.False(old.NeedsReview);Assert.Equal(1,old.Lines[0].PriceRevision);
  await sales.ActAsync(new(old.Id,old.Version,Guid.NewGuid()),"issue");old=await sales.QuoteAsync(q.Id);await sales.ActAsync(new(old.Id,old.Version,Guid.NewGuid(),"客户确认"),"accept");old=await sales.QuoteAsync(q.Id);var order=await sales.OrderAsync(await sales.ConvertAsync(new(old.Id,old.Version,Guid.NewGuid(),BusinessDate.Today,null)));Assert.Equal(21800,order.Lines[0].UnitPrice);Assert.Equal(snapshots,order.Lines.Select(l=>l.SpecificationJson));
  Assert.Equal(30000,(await sales.SuggestSpecificationAsync(p.Id,eight.Id,3)).UnitPrice);Assert.Equal(22600,(await sales.SuggestSpecificationAsync(p.Id,sixteen.Id,3)).UnitPrice);
  Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM sku_price_versions WHERE specification_id=@id",new{id=eight.Id}));
  if(Environment.GetEnvironmentVariable("MONOFLOW_SKU_QA_DIR") is {Length:>0} qa){Assert.True(TestDatabaseRetention.Enabled);Directory.CreateDirectory(qa);await File.WriteAllTextAsync(Path.Combine(qa,"fixture.json"),JsonSerializer.Serialize(new{database=new Npgsql.NpgsqlConnectionStringBuilder(cs).Database,product=p.Id,quotation=q.Id}));}
 });
 [PostgreSqlFact]public Task Price_only_role_can_update_sku_tiers_through_model_tool_without_attribute_write_permission()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);var s=ChannelSku(p.Id,"CHANNEL-8",21800,15260);await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[s]);s=(await f.Workspace.SpecificationsAsync(p.Id)).Single(x=>x.Id==s.Id);
  var user=await GroupUser(f,"sku-price-editor",[new("product.view",DataScope.All),new("product.price.read",DataScope.All),new("product.price.write",DataScope.All)]);var ws=new WorkspaceService(new FixedUser(user.Id),f.Db);var brain=new OperationSequenceBrain(("search_products",new{search="AGENT-P"}),("get_product",new{id=p.Id,sections=new[]{"specifications"}}),("prepare_sku_prices",new{id=p.Id,specificationId=s.Id,tiers=new[]{new{minimum=100,maximum=(decimal?)199,unitPrice=20000},new{minimum=200,maximum=(decimal?)500,unitPrice=14000}}}));var agent=new AgentService(new FixedUser(user.Id),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"更新这个 SKU 的未税价目");var view=await agent.GetAsync(chat);Assert.Equal("ready",view.Turns.Single().State);var proposal=Assert.Single(view.Proposals);Assert.Equal(21800,Assert.Single((await ws.SpecificationsAsync(p.Id)).Single(x=>x.Id==s.Id).Prices!,t=>t.Minimum==1).UnitPrice);await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  var actual=(await ws.SpecificationsAsync(p.Id)).Single(x=>x.Id==s.Id);Assert.Equal(14000,TierPricing.Match(actual.Prices!,200));Assert.Equal(500,actual.Prices![1].Maximum);Assert.Throws<RuleViolation>(()=>TierPricing.Match(actual.Prices!,99));Assert.Equal(s.Version,actual.Version);Assert.Equal(2,actual.PriceVersion);
  p=await ws.ProductAsync(p.Id);actual.Name="禁止的属性变更";await Assert.ThrowsAsync<RuleViolation>(()=>ws.SaveSpecificationsAsync(p.Id,p.Version,[actual]));
  var restricted=await GroupUser(f,"sku-price-hidden",[new("product.view",DataScope.All)]);Assert.All(await new WorkspaceService(new FixedUser(restricted.Id),f.Db).SpecificationsAsync(p.Id),x=>{Assert.Null(x.Prices);Assert.Equal(0,x.PriceVersion);});
 });
 [PostgreSqlFact]public Task Group_sku_price_clearing_requires_confirmation_and_keeps_prior_price_history()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var sku=(await f.Workspace.SpecificationsAsync(f.Product)).Single(x=>x.IsDefault);
  var viewer=await GroupUser(f,"sku-group-reader",[new("product.view",DataScope.All),new("product.price.read",DataScope.All)]);await viewer.Agent.SetPreferenceAsync("direct");
  var brain=new OperationSequenceBrain(("search_products",new{search="AGENT-P"}),("get_product",new{id=f.Product}),("prepare_sku_prices",new{id=f.Product,specificationId=sku.Id,tiers=Array.Empty<object>()}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateGroupAsync(new(Guid.NewGuid(),"SKU 价目清理",[viewer.Id]));await agent.SendAsync(chat,Guid.NewGuid(),"清除默认 SKU 价目，后续询价");
  var view=await agent.GetAsync(chat);var proposal=Assert.Single(view.Proposals);Assert.Equal(100,Assert.Single((await f.Workspace.SpecificationsAsync(f.Product)).Single(x=>x.IsDefault).Prices!).UnitPrice);Assert.Contains(view.Events,e=>e.Tool=="prepare_sku_prices"&&e.Text=="准备 SKU 阶梯价格");
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);var current=(await f.Workspace.SpecificationsAsync(f.Product)).Single(x=>x.IsDefault);Assert.Empty(current.Prices!);Assert.Equal(2,current.PriceVersion);
  Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM sku_price_versions WHERE specification_id=@Id",new{sku.Id}));
 });
 [Fact]public void Sku_price_tool_requires_explicit_sku_and_accepts_an_empty_price_list()
 {
  var a=new Actor(Guid.NewGuid(),Guid.NewGuid(),"test",true,PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToArray());var tools=AgentService.AvailableTools(a,true);
  Assert.DoesNotContain(tools,t=>t.Name=="prepare_product_prices");var schema=tools.Single(t=>t.Name=="prepare_sku_prices").Schema;
  Assert.Contains(schema.GetProperty("required").EnumerateArray(),p=>p.GetString()=="specificationId");Assert.Contains(schema.GetProperty("properties").GetProperty("specificationId").GetProperty("type").EnumerateArray(),t=>t.GetString()=="string");Assert.Equal(0,schema.GetProperty("properties").GetProperty("tiers").GetProperty("minItems").GetInt32());
  var fields=schema.GetProperty("properties").GetProperty("tiers").GetProperty("items").GetProperty("properties");
  foreach(var name in new[]{"minimum","maximum"}){var field=fields.GetProperty(name);Assert.Contains(field.GetProperty("type").EnumerateArray(),t=>t.GetString()=="number");Assert.DoesNotContain(field.GetProperty("type").EnumerateArray(),t=>t.GetString()=="integer");Assert.Equal(999999999999L,field.GetProperty("maximum").GetInt64());}
  Assert.Contains(fields.GetProperty("unitPrice").GetProperty("type").EnumerateArray(),t=>t.GetString()=="number");
  var specification=tools.Single(t=>t.Name=="prepare_product_specifications").Schema.GetProperty("properties").GetProperty("specifications").GetProperty("items").GetProperty("properties");
  Assert.Equal(schema.GetProperty("properties").GetProperty("tiers").GetRawText(),specification.GetProperty("prices").GetRawText());
  Assert.Contains(specification.GetProperty("values").GetProperty("items").GetProperty("properties").GetProperty("number").GetProperty("type").EnumerateArray(),t=>t.GetString()=="number");
 }
 [Theory][InlineData("6.005","50")][InlineData("6","50.005")]
 public void Tier_quantities_beyond_two_decimals_are_rejected_without_rounding(string minimum,string maximum)
 {
  var tier=new PriceTier{Minimum=decimal.Parse(minimum,System.Globalization.CultureInfo.InvariantCulture),Maximum=decimal.Parse(maximum,System.Globalization.CultureInfo.InvariantCulture),UnitPrice=10.123456m};
  Assert.Throws<RuleViolation>(()=>TierPricing.Validate([new(){Minimum=1,Maximum=5,UnitPrice=12},tier]));
  Assert.Equal(minimum,tier.Minimum.ToString(System.Globalization.CultureInfo.InvariantCulture));Assert.Equal(maximum,tier.Maximum!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
 }
 [Fact]public void Integer_tier_quantities_keep_fractional_prices_and_specification_values()
 {
  PriceTier[] tiers=[new(){Minimum=1.000000m,Maximum=5.000000m,UnitPrice=10.123456m},new(){Minimum=6.000000m,UnitPrice=8.654321m}];TierPricing.Validate(tiers);
  Assert.Equal(8.654321m,TierPricing.Match(tiers,6));Assert.Equal("1",BusinessNumberFormatter.Quantity(tiers[0].Minimum));Assert.Equal("5",BusinessNumberFormatter.Quantity(tiers[0].Maximum!.Value));
  var value=new SpecificationValue{Name="长度",Number=0.75m,Unit="m"};SpecificationValue.Validate([value]);Assert.Equal(0.75m,value.Number);
 }
 [Fact]public void Quantity_ceilings_gaps_and_overlapping_tiers_are_explicit()
 {
  PriceTier[] tiers=[new(){Minimum=1,Maximum=5,UnitPrice=10},new(){Minimum=10,Maximum=50,UnitPrice=8}];TierPricing.Validate(tiers);Assert.Throws<RuleViolation>(()=>TierPricing.Match(tiers,6));Assert.Throws<RuleViolation>(()=>TierPricing.Match(tiers,51));
  Assert.Throws<RuleViolation>(()=>TierPricing.Validate([new(){Minimum=1,Maximum=6,UnitPrice=10},new(){Minimum=6,UnitPrice=8}]));Assert.Throws<RuleViolation>(()=>TierPricing.Validate([new(){Minimum=1,Maximum=0.5m,UnitPrice=10}]));
  Assert.Equal(10,TierPricing.Match([new(){Minimum=1,UnitPrice=10}],999));
 }
 [Fact]public void First_tier_can_start_above_one_without_applying_its_price_below_the_threshold()
 {
  PriceTier[] tiers=[new(){Minimum=100,UnitPrice=25},new(){Minimum=200,UnitPrice=20}];
  TierPricing.Validate(tiers);Assert.Null(TierPricing.Find(tiers,99));
  var error=Assert.Throws<RuleViolation>(()=>TierPricing.Match(tiers,99));Assert.Equal("needs_input",error.Code);
  Assert.Equal(25,TierPricing.Match(tiers,100));Assert.Equal(25,TierPricing.Match(tiers,199));Assert.Equal(20,TierPricing.Match(tiers,200));
  Assert.Equal(25,TierPricing.Match([new(){Minimum=100,UnitPrice=25}],999));
  Assert.Throws<RuleViolation>(()=>TierPricing.Validate([]));Assert.Throws<RuleViolation>(()=>TierPricing.Validate(Enumerable.Range(1,101).Select(i=>new PriceTier{Minimum=i}).ToArray()));
 }
 [PostgreSqlFact]public Task Above_one_start_is_saved_and_selected_by_quantity_while_manual_prices_and_old_snapshots_stay_explicit()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);
  var sku=new ProductSpecification{ProductId=p.Id,Code="BULK-100",Name="100件起适用价格",Prices=[new(){Minimum=100,UnitPrice=25}]};
  await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[sku]);sku=(await f.Workspace.SpecificationsAsync(p.Id)).Single(s=>s.Id==sku.Id);
  var sales=new SalesService(new FixedUser(f.User),f.Db);
  var missing=await Assert.ThrowsAsync<RuleViolation>(()=>sales.SuggestSpecificationAsync(p.Id,sku.Id,99));Assert.Equal("needs_input",missing.Code);
  Assert.Equal(25,(await sales.SuggestSpecificationAsync(p.Id,sku.Id,100)).UnitPrice);
  var quote=new QuoteDraft{CustomerId=f.Customer,Lines=[new(){ProductId=p.Id,SpecificationId=sku.Id,SpecificationVersion=sku.Version,Quantity=100,UnitPrice=25}]};
  await sales.SaveQuoteAsync(quote,Guid.NewGuid());var saved=await sales.QuoteAsync(quote.Id);Assert.False(saved.NeedsReview);Assert.Equal(100,saved.Lines[0].TierMinimum);Assert.Equal("sku",saved.Lines[0].PriceSource);
  p=await f.Workspace.ProductAsync(p.Id);await f.Workspace.SaveSpecificationPricesAsync(p.Id,p.Version,new(sku.Id,sku.Version,[new(){Minimum=200,UnitPrice=24}]));
  await Assert.ThrowsAsync<RuleViolation>(()=>sales.SuggestSpecificationAsync(p.Id,sku.Id,100));Assert.Equal(24,(await sales.SuggestSpecificationAsync(p.Id,sku.Id,200)).UnitPrice);
  var old=(QuoteDraft)SalesService.Draft(await sales.QuoteAsync(quote.Id),"quotation");old.Terms="保留原成交价";await sales.SaveQuoteAsync(old,Guid.NewGuid());
  saved=await sales.QuoteAsync(quote.Id);Assert.Equal(25,saved.Lines[0].UnitPrice);Assert.Equal(100,saved.Lines[0].TierMinimum);Assert.Equal(1,saved.Lines[0].PriceRevision);Assert.False(saved.NeedsReview);
  var manual=new QuoteDraft{CustomerId=f.Customer,Lines=[new(){ProductId=p.Id,SpecificationId=sku.Id,SpecificationVersion=sku.Version,Quantity=99,UnitPrice=25}]};
  await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveQuoteAsync(manual,Guid.NewGuid()));manual.DiscountReason="询价后确认本次成交单价";await sales.SaveQuoteAsync(manual,Guid.NewGuid());
  var explicitPrice=await sales.QuoteAsync(manual.Id);Assert.Equal("manual",explicitPrice.Lines[0].PriceSource);Assert.True(explicitPrice.NeedsReview);Assert.Equal(2475,explicitPrice.Gross);
 });
 [Fact]public void Inclusive_sku_tiers_keep_legacy_json_and_validate_explicit_tax()
 {
  var legacy=new PriceTier{UnitPrice=100};Assert.Equal("{\"Minimum\":1,\"UnitPrice\":100,\"Maximum\":null}",JsonSerializer.Serialize(legacy));Assert.Null(JsonSerializer.Deserialize<PriceTier>(JsonSerializer.Serialize(legacy))!.TaxRate);
  foreach(var rate in new[]{0m,6m,13m,100m}){var tier=Assert.Single(TierPricing.Normalize([new(){GrossUnitPrice=20,TaxRate=rate}]));Assert.Equal(20,tier.GrossUnitPrice);Assert.Equal(PricingCalculator.NetUnitPrice(20,rate),tier.UnitPrice);Assert.Equal(tier.UnitPrice,TierPricing.Match([tier],200));}
  foreach(var invalid in new[]{new PriceTier{GrossUnitPrice=20},new(){GrossUnitPrice=-1,TaxRate=13},new(){GrossUnitPrice=20.0000001m,TaxRate=13},new(){UnitPrice=20,TaxRate=13.001m},new(){UnitPrice=20,TaxRate=101}})Assert.Throws<RuleViolation>(()=>TierPricing.Normalize([invalid]));
  var actor=new Actor(Guid.NewGuid(),Guid.NewGuid(),"test",true,PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToArray());var tools=AgentService.AvailableTools(actor,true);
  foreach(var name in new[]{"prepare_sku_prices","prepare_product"}){var properties=tools.Single(t=>t.Name==name).Schema.GetProperty("properties");if(name=="prepare_sku_prices")properties=properties.GetProperty("tiers").GetProperty("items").GetProperty("properties");Assert.True(properties.TryGetProperty("grossUnitPrice",out _));Assert.True(properties.TryGetProperty("taxRate",out _));}
 }
 [PostgreSqlFact]public Task Inclusive_sku_prices_flow_to_quotes_without_rounding_or_override_and_preserve_snapshots()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);var sku=(await f.Workspace.SpecificationsAsync(f.Product)).Single(s=>s.IsDefault);
  await f.Workspace.SaveSpecificationPricesAsync(product.Id,product.Version,new(sku.Id,sku.Version,[new(){Minimum=1,Maximum=199,GrossUnitPrice=200,TaxRate=13},new(){Minimum=200,GrossUnitPrice=20,TaxRate=13}]));
  sku=(await f.Workspace.SpecificationsAsync(f.Product)).Single(s=>s.IsDefault);Assert.Equal(2,sku.PriceVersion);Assert.Equal(176.991150m,sku.Prices![0].UnitPrice);Assert.Equal(20,sku.Prices[1].GrossUnitPrice);
  var user=await GroupUser(f,"gross-sales",[new("customer.view",DataScope.All),new("product.view",DataScope.All),new("product.price.read",DataScope.All),new("quotation.view",DataScope.Owner),new("quotation.write",DataScope.Owner),new("quotation.amount.read",DataScope.Owner)]);var sales=new SalesService(new FixedUser(user.Id),f.Db);
  var one=await sales.NewSkuLineAsync(product.Id,sku.Id,sku.Version);Assert.Equal(200,one.GrossUnitPrice);Assert.Equal(13,one.TaxRate);var many=await sales.NewSkuLineAsync(product.Id,sku.Id,sku.Version);many.Quantity=200;(await sales.SuggestSpecificationAsync(product.Id,sku.Id,200)).ApplyTo(many);Assert.Equal(20,many.GrossUnitPrice);Assert.Equal(20,(await sales.SuggestAsync(product.Id,200)).GrossUnitPrice);
  var draft=new QuoteDraft{CustomerId=f.Customer,PriceBasis=PricingCalculator.Inclusive,Lines=[one,many]};await sales.SaveQuoteAsync(draft,Guid.NewGuid());var saved=await sales.QuoteAsync(draft.Id);Assert.Equal(4200,saved.Gross);Assert.False(saved.NeedsReview);Assert.All(saved.Lines,l=>Assert.Equal("sku",l.PriceSource));
  product=await f.Workspace.ProductAsync(product.Id);await f.Workspace.SaveSpecificationPricesAsync(product.Id,product.Version,new(sku.Id,sku.Version,[new(){GrossUnitPrice=30,TaxRate=6}]));var retained=await sales.QuoteAsync(draft.Id);Assert.Equal(4200,retained.Gross);Assert.Equal(20,retained.Lines[1].GrossUnitPrice);Assert.Equal(13,retained.Lines[1].TaxRate);
  Assert.DoesNotContain("GrossUnitPrice",await f.Sql.QuerySingleAsync<string>("SELECT tiers_json::text FROM sku_price_versions WHERE specification_id=@id AND revision=1",new{id=sku.Id}));
  var hidden=await GroupUser(f,"gross-hidden",[new("product.view",DataScope.All)]);Assert.All(await new WorkspaceService(new FixedUser(hidden.Id),f.Db).SpecificationsAsync(product.Id),s=>Assert.Null(s.Prices));
 });
 [PostgreSqlFact]public Task Inclusive_sku_tools_persist_original_prices_and_use_catalog_tax_for_quotes_and_orders()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var sku=(await f.Workspace.SpecificationsAsync(f.Product)).Single(s=>s.IsDefault);
  var prices=await PrepareSequence(f,("search_products",new{search="AGENT-P"}),("get_product",new{id=f.Product}),("prepare_sku_prices",new{id=f.Product,specificationId=sku.Id,tiers=new[]{new{minimum=1,maximum=(decimal?)null,unitPrice=(decimal?)null,grossUnitPrice=20,taxRate=13}}}));await prices.Agent.ConfirmAsync(prices.Chat,prices.Proposal.Id,prices.Proposal.Hash);
  var actual=Assert.Single((await f.Workspace.SpecificationsAsync(f.Product)).Single(s=>s.Id==sku.Id).Prices!);Assert.Equal(20,actual.GrossUnitPrice);Assert.Equal(17.699115m,actual.UnitPrice);Assert.Equal(13,actual.TaxRate);
  foreach(var kind in new[]{"quotation","order"}){
   var args=new Dictionary<string,object?>{["customerCode"]="AGENT-C",["date"]=BusinessDate.Today,["terms"]="",["discountReason"]="",["negotiatedGross"]=null,["lines"]=new[]{new{skuCode=sku.Code,quantity=200,unitPrice=(decimal?)null,taxRate=(decimal?)null,discountPercent=0}}};if(kind=="quotation")args["validUntil"]=BusinessDate.Today.AddDays(30);
   var prepared=await PrepareSequence(f,("search_customers",new{search="AGENT-C"}),("search_sales_skus",new{search=sku.Code,page=1}),("prepare_"+kind,args));var preview=JsonSerializer.Deserialize<AgentQuotePreview>(prepared.Proposal.PreviewJson)!;Assert.Equal(4000,preview.Totals.Gross);Assert.False(preview.NeedsReview);
   var id=await prepared.Agent.ConfirmAsync(prepared.Chat,prepared.Proposal.Id,prepared.Proposal.Hash);var saved=await CommercialGet(f,kind,id);Assert.Equal(4000,saved.Gross);Assert.Equal(20,saved.Lines[0].GrossUnitPrice);Assert.Equal(13,saved.Lines[0].TaxRate);
  }
 });
 [PostgreSqlFact]public Task Inclusive_sku_product_creation_supports_quick_create_and_model_proposals()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);
  var id=await f.Workspace.CreateSalesProductAsync(Guid.NewGuid(),new("GROSS-QUICK","含税快速产品",product.CategoryId,"台",null){GrossUnitPrice=200,TaxRate=13});var quick=Assert.Single((await f.Workspace.SpecificationsAsync(id)).Single(s=>s.IsDefault).Prices!);Assert.Equal(200,quick.GrossUnitPrice);Assert.Equal(176.99115m,quick.UnitPrice);
  var serviceId=await f.Workspace.CreateSalesProductAsync(Guid.NewGuid(),new("DEFAULT-SERVICE","服务默认税率",product.CategoryId,"项",null){GrossUnitPrice=106,Kind=ProductKinds.Service});var servicePrice=Assert.Single((await f.Workspace.SpecificationsAsync(serviceId)).Single(s=>s.IsDefault).Prices!);Assert.Equal(6,servicePrice.TaxRate);Assert.Equal(100,servicePrice.UnitPrice);var sales=new SalesService(new FixedUser(f.User),f.Db);var serviceSku=(await f.Workspace.SpecificationsAsync(serviceId)).Single(s=>s.IsDefault);Assert.Equal(6,(await sales.NewSkuLineAsync(serviceId,serviceSku.Id,serviceSku.Version)).TaxRate);
  var prepared=await PrepareSequence(f,("list_product_categories",new{}),("prepare_product",new{code="GROSS-AGENT",name="含税产品",categoryId=product.CategoryId,unit="台",unitPrice=(decimal?)null,grossUnitPrice=20,taxRate=13}));var preview=JsonSerializer.Deserialize<SalesProductPreview>(prepared.Proposal.PreviewJson)!;Assert.Equal(20,preview.GrossUnitPrice);Assert.Equal(13,preview.TaxRate);
  id=await prepared.Agent.ConfirmAsync(prepared.Chat,prepared.Proposal.Id,prepared.Proposal.Hash);var saved=Assert.Single((await f.Workspace.SpecificationsAsync(id)).Single(s=>s.IsDefault).Prices!);Assert.Equal(20,saved.GrossUnitPrice);Assert.Equal(17.699115m,saved.UnitPrice);
 });
 [PostgreSqlFact]public Task Inclusive_sku_tool_reads_expose_prices_and_reject_ambiguous_prices_or_conflicting_tax_without_writes()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var sku=(await f.Workspace.SpecificationsAsync(f.Product)).Single(s=>s.IsDefault);
  var prepared=await PrepareSequence(f,("search_products",new{search="AGENT-P"}),("get_product",new{id=f.Product}),("prepare_product_specifications",new{id=f.Product,specifications=new[]{new{id=sku.Id,prices=new[]{new{minimum=1,unitPrice=(decimal?)null,grossUnitPrice=20,taxRate=(decimal?)null}}}}}));await prepared.Agent.ConfirmAsync(prepared.Chat,prepared.Proposal.Id,prepared.Proposal.Hash);
  foreach(var call in new (string Tool,object Args)[]{("search_products",new{search="AGENT-P"}),("search_sales_skus",new{search=sku.Code,page=1}),("get_product",new{id=f.Product})}){
   var brain=new OperationSequenceBrain(("search_products",new{search="AGENT-P"}),call);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"查看 SKU 价格");Assert.Contains("grossUnitPrice",brain.Feedback);Assert.Contains("taxRate",brain.Feedback);Assert.Contains("per_tier",brain.Feedback);
  }
  foreach(var invalid in new[]{new{minimum=1,unitPrice=(decimal?)10,grossUnitPrice=(decimal?)20,taxRate=(decimal?)13},new{minimum=1,unitPrice=(decimal?)null,grossUnitPrice=(decimal?)null,taxRate=(decimal?)13}}){
   var brain=new OperationSequenceBrain(("search_products",new{search="AGENT-P"}),("get_product",new{id=f.Product}),("prepare_sku_prices",new{id=f.Product,specificationId=sku.Id,tiers=new[]{invalid}}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"修改价目");Assert.Empty((await agent.GetAsync(chat)).Proposals);Assert.Contains("$.tiers[0].",brain.Feedback);Assert.Equal(20,Assert.Single((await f.Workspace.SpecificationsAsync(f.Product)).Single(s=>s.Id==sku.Id).Prices!).GrossUnitPrice);
  }
  var args=new{customerCode="AGENT-C",date=BusinessDate.Today,validUntil=BusinessDate.Today.AddDays(30),terms="",discountReason="",negotiatedGross=(decimal?)null,lines=new[]{new{skuCode=sku.Code,quantity=1,unitPrice=(decimal?)null,taxRate=6,discountPercent=0}}};
  var wrongTax=new OperationSequenceBrain(("search_customers",new{search="AGENT-C"}),("search_sales_skus",new{search=sku.Code,page=1}),("prepare_quotation",args));var invalidAgent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(wrongTax));var invalidChat=await invalidAgent.CreateAsync();await invalidAgent.SendAsync(invalidChat,Guid.NewGuid(),"按标准价报价");Assert.Empty((await invalidAgent.GetAsync(invalidChat)).Proposals);Assert.Contains("$.lines[0].taxRate",wrongTax.Feedback);
 });
 [PostgreSqlFact]public Task Inclusive_sku_new_document_defaults_use_product_kind_and_preserve_explicit_zero()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);var service=new Product{Code="DEFAULT-SVC",Name="服务测试",Kind=ProductKinds.Service,Unit="项",CategoryId=p.CategoryId};await f.Workspace.SaveProductAsync(service);var sku=(await f.Workspace.SpecificationsAsync(service.Id)).Single(s=>s.IsDefault);var sales=new SalesService(new FixedUser(f.User),f.Db);Assert.Equal(6,(await sales.NewSkuLineAsync(service.Id,sku.Id,sku.Version)).TaxRate);
  foreach(var (code,rate,expected) in new[]{("AGENT-P",(decimal?)null,13m),(sku.Code,(decimal?)null,6m),("AGENT-P",(decimal?)0,0m)}){
   var prepared=await PrepareSequence(f,("search_customers",new{search="AGENT-C"}),("search_sales_skus",new{search=code,page=1}),("prepare_quotation",new{customerCode="AGENT-C",date=BusinessDate.Today,validUntil=BusinessDate.Today.AddDays(30),terms="",discountReason="本次成交价",negotiatedGross=(decimal?)null,lines=new[]{new{skuCode=code,quantity=1,unitPrice=(decimal?)null,grossUnitPrice=106,taxRate=rate,discountPercent=0}}}));var preview=JsonSerializer.Deserialize<AgentQuotePreview>(prepared.Proposal.PreviewJson)!;Assert.Equal(expected,Assert.Single(preview.Lines).TaxRate);Assert.Equal(106,preview.Totals.Gross);Assert.Equal(PricingCalculator.Inclusive,preview.PriceBasis);
  }
 });
}
