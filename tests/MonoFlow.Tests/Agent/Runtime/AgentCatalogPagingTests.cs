using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Catalog_pages_follow_continuations_without_losing_rows_or_fields()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var original=await f.Workspace.ProductAsync(f.Product);var products=new List<Guid>();var skus=new List<Guid>();
  for(var i=0;i<25;i++){
   var p=i==0?original:new Product{CategoryId=original.CategoryId,Code=$"PAGED-{i:00}",Name=$"分页型号 {i:00}"};p.Description=new string('资',1500);await f.Workspace.SaveProductAsync(p);p=await f.Workspace.ProductAsync(p.Id);products.Add(p.Id);
   var sku=(await f.Workspace.SpecificationsAsync(p.Id)).Single();sku.Values=Enumerable.Range(0,3).Select(n=>new SpecificationValue{Name="属性"+n,Text=new string('值',300)}).ToList();await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[sku]);skus.Add(sku.Id);
  }
  foreach(var tool in new[]{"list_products","search_sales_skus"}){
   var brain=new CatalogPageBrain(tool);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"检查完整目录");
   var turn=(await agent.GetAsync(chat)).Turns.Single();Assert.True(turn.State=="ready",turn.Error);Assert.True(brain.Results.Count>2);
   Assert.Equal(1,brain.Results[0].GetProperty("next").GetProperty("page").GetInt32());Assert.True(brain.Results[0].GetProperty("next").GetProperty("offset").GetInt32()>0);
   var rows=brain.Results.SelectMany(r=>r.GetProperty("items").EnumerateArray()).ToArray();var ids=rows.Select(r=>r.GetProperty("id").GetGuid()).ToArray();Assert.Equal(25,ids.Length);Assert.Equal(25,ids.Distinct().Count());Assert.Equal((tool=="list_products"?products:skus).Order(),ids.Order());
   foreach(var result in brain.Results){Assert.Equal(25,result.GetProperty("total").GetInt64());Assert.Equal(20,result.GetProperty("pageSize").GetInt32());AssertUncutCatalogResult(result);Assert.Equal(result.GetProperty("items").GetArrayLength(),result.GetProperty("returnedCount").GetInt32());}
   if(tool=="list_products")Assert.All(rows,r=>Assert.Equal(1500,r.GetProperty("description").GetString()!.Length));
   else Assert.All(rows,r=>Assert.All(r.GetProperty("values").EnumerateArray(),v=>Assert.Equal(300,v.GetProperty("text").GetString()!.Length)));
   Assert.False(brain.Results[^1].GetProperty("hasMore").GetBoolean());Assert.Equal(JsonValueKind.Null,brain.Results[^1].GetProperty("next").ValueKind);
   var guard=JsonSerializer.Deserialize<AgentGuard>((await agent.GetAsync(chat)).Conversation.GuardJson)!;Assert.Equal(25,guard.Products.Count);
   if(tool=="search_sales_skus"){Assert.Equal(25,guard.MasterEdits.Count(p=>p.Key.StartsWith("product/")));Assert.Equal(25,guard.MasterEdits.Count(p=>p.Key.StartsWith("specification/")));}
  }
 });

 [PostgreSqlFact]public Task Catalog_batch_budget_returns_whole_products_and_explicit_remaining_ids()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var original=await f.Workspace.ProductAsync(f.Product);var ids=new List<Guid>();
  for(var i=0;i<10;i++){
   var p=i==0?original:new Product{CategoryId=original.CategoryId,Code=$"BATCH-{i:00}",Name=$"批量型号 {i:00}"};p.Description=new string('资',1500);await f.Workspace.SaveProductAsync(p);p=await f.Workspace.ProductAsync(p.Id);ids.Add(p.Id);
   var sku=(await f.Workspace.SpecificationsAsync(p.Id)).Single();sku.Name=new string('名',120);sku.Values=Enumerable.Range(0,i==0?30:3).Select(n=>new SpecificationValue{Name="属性"+n,Text=new string('值',300)}).ToList();await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[sku]);
  }
  var brain=new CatalogBatchBrain(ids.ToArray());var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"读取这些型号");
  var turn=(await agent.GetAsync(chat)).Turns.Single();Assert.True(turn.State=="ready",turn.Error);Assert.True(brain.Results.Count>1);Assert.All(brain.Results,AssertUncutCatalogResult);
  var returned=brain.Results.SelectMany(r=>r.GetProperty("items").EnumerateArray()).ToArray();Assert.Equal(9,returned.Length);Assert.Equal(ids.Skip(1).Order(),returned.Select(r=>r.GetProperty("product").GetProperty("id").GetGuid()).Order());
  Assert.Equal(ids[0],Assert.Single(brain.Results.SelectMany(r=>r.GetProperty("oversizedIds").EnumerateArray())).GetGuid());
  Assert.All(returned,r=>{Assert.Equal(1500,r.GetProperty("product").GetProperty("description").GetString()!.Length);Assert.Equal(3,Assert.Single(r.GetProperty("specifications").EnumerateArray()).GetProperty("values").GetArrayLength());});
  var guard=JsonSerializer.Deserialize<AgentGuard>((await agent.GetAsync(chat)).Conversation.GuardJson)!;Assert.DoesNotContain(ids[0],guard.Products);Assert.DoesNotContain("product/"+ids[0],guard.MasterEdits.Keys);
 });

 [PostgreSqlFact]public Task Catalog_sku_lookup_can_prepare_partial_rename_and_still_reject_concurrent_edits()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var sku=(await f.Workspace.SpecificationsAsync(f.Product)).Single();
  async Task<(AgentService Agent,Guid Chat,AgentProposal Proposal)> Prepare()=>await PrepareSequence(f,("search_sales_skus",new{search="",code=sku.Code,page=1,includePrices=false}),("prepare_product_specifications",new{id=f.Product,specifications=new[]{new{id=sku.Id,name="简洁规格"}}}));
  var prepared=await Prepare();var input=JsonSerializer.Deserialize<AgentMaintenanceInput>(prepared.Proposal.PayloadJson)!;Assert.Equal((await f.Workspace.ProductAsync(f.Product)).Version,input.Version);await prepared.Agent.ConfirmAsync(prepared.Chat,prepared.Proposal.Id,prepared.Proposal.Hash);
  var saved=(await f.Workspace.SpecificationsAsync(f.Product)).Single();Assert.Equal("简洁规格",saved.Name);Assert.Equal(sku.Code,saved.Code);Assert.Equal(sku.ValuesJson,saved.ValuesJson);Assert.Equal(sku.PricesJson,saved.PricesJson);
  prepared=await Prepare();var product=await f.Workspace.ProductAsync(f.Product);product.Description="人工修改";await f.Workspace.SaveProductAsync(product);
  await Assert.ThrowsAsync<RuleViolation>(()=>prepared.Agent.ConfirmAsync(prepared.Chat,prepared.Proposal.Id,prepared.Proposal.Hash));Assert.Equal("人工修改",(await f.Workspace.ProductAsync(f.Product)).Description);
 });

 [PostgreSqlFact]public Task Catalog_sku_price_projection_preserves_attributes_filter_scope_and_price_access_tracking()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var sku=(await f.Workspace.SpecificationsAsync(f.Product)).Single();var results=new List<JsonElement>();
  foreach(var mode in new[]{"default","omit","filter"}){
   var args=new Dictionary<string,object?>{{"search",""},{"code",sku.Code},{"page",1}};if(mode!="default")args["includePrices"]=false;if(mode=="filter")args["priceStatus"]="configured";
   var brain=new HistoryProbe();brain.Plan(new HistoryRequest("search_sales_skus",args));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"核对规格");
   var view=await agent.GetAsync(chat);Assert.Equal("ready",view.Turns.Single().State);var result=Assert.Single(brain.Results);results.Add(result);var row=Assert.Single(result.GetProperty("items").EnumerateArray());
   Assert.Equal(sku.Id,row.GetProperty("id").GetGuid());Assert.True(row.GetProperty("productVersion").GetInt64()>0);Assert.True(row.TryGetProperty("values",out _));Assert.Equal(mode=="default",row.TryGetProperty("prices",out _));Assert.Equal(mode=="default",row.TryGetProperty("priceStatus",out _));Assert.Equal(mode=="default",result.GetProperty("pricesIncluded").GetBoolean());
   var guard=JsonSerializer.Deserialize<AgentGuard>(view.Conversation.GuardJson)!;Assert.Equal(mode!="omit",guard.ProductPrices);Assert.Contains($"specification/{f.Product}/{sku.Id}",guard.MasterEdits.Keys);
  }
  Assert.True(results[1].GetRawText().Length<results[0].GetRawText().Length);Assert.Equal(results[0].GetProperty("total").GetInt64(),results[1].GetProperty("total").GetInt64());
 });

 [PostgreSqlFact]public Task Catalog_specification_pages_preserve_earlier_references_across_turns()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);var first=(await f.Workspace.SpecificationsAsync(f.Product)).Single();
  await f.Workspace.SaveSpecificationsAsync(product.Id,product.Version,Enumerable.Range(1,22).Select(i=>new ProductSpecification{ProductId=product.Id,Code=$"PAGE-S{i:00}",Name="分页规格 "+i,Prices=[new(){UnitPrice=100}]}).ToArray());
  var brain=new HistoryProbe();brain.Plan(new("search_customers",new{search="AGENT-C"}),new("get_product",new{id=product.Id,sections=new[]{"specifications"},page=1}),new("get_product",new{id=product.Id,sections=new[]{"specifications"},page=2}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"先读取规格");
  var guard=JsonSerializer.Deserialize<AgentGuard>((await agent.GetAsync(chat)).Conversation.GuardJson)!;Assert.Equal(23,guard.MasterEdits.Count(p=>p.Key.StartsWith("specification/")));
  brain.Plan(new HistoryRequest("prepare_order",FluencyOrder(first.Code)));await agent.SendAsync(chat,Guid.NewGuid(),"用之前读过的默认规格准备订单");Assert.Single((await agent.GetAsync(chat)).Proposals);
 });

 [PostgreSqlFact]public Task Catalog_new_parent_version_invalidates_old_sku_observations()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);var first=(await f.Workspace.SpecificationsAsync(f.Product)).Single();var second=new ProductSpecification{ProductId=product.Id,Code="SECOND-SKU",Name="另一规格",Prices=[new(){UnitPrice=100}]};await f.Workspace.SaveSpecificationsAsync(product.Id,product.Version,[second]);
  var brain=new HistoryProbe();brain.Plan(new HistoryRequest("search_sales_skus",new{search="",code=first.Code,page=1}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"读取第一项");
  product=await f.Workspace.ProductAsync(product.Id);product.Description="人工修改";await f.Workspace.SaveProductAsync(product);
  brain.Plan(new HistoryRequest("search_sales_skus",new{search="",code=second.Code,page=1}));await agent.SendAsync(chat,Guid.NewGuid(),"读取第二项");
  var guard=JsonSerializer.Deserialize<AgentGuard>((await agent.GetAsync(chat)).Conversation.GuardJson)!;Assert.DoesNotContain($"specification/{product.Id}/{first.Id}",guard.MasterEdits.Keys);Assert.Contains($"specification/{product.Id}/{second.Id}",guard.MasterEdits.Keys);Assert.Equal((await f.Workspace.ProductAsync(product.Id)).Version,guard.MasterEdits["product/"+product.Id]);
  brain.Plan(new("search_customers",new{search="AGENT-C"}),new("prepare_order",FluencyOrder(first.Code)));await agent.SendAsync(chat,Guid.NewGuid(),"尝试使用旧规格信息");Assert.Empty((await agent.GetAsync(chat)).Proposals);Assert.Contains(brain.Results,r=>r.TryGetProperty("code",out var code)&&code.GetString()=="reference_not_in_results");
  guard=JsonSerializer.Deserialize<AgentGuard>((await agent.GetAsync(chat)).Conversation.GuardJson)!;Assert.DoesNotContain($"specification/{product.Id}/{first.Id}",guard.MasterEdits.Keys);
 });

 static void AssertUncutCatalogResult(JsonElement result){Assert.True(result.GetRawText().Length<=AgentToolResultProjection.DefaultMaximum);Assert.False(result.TryGetProperty("resultTruncated",out var truncated)&&truncated.GetBoolean());Assert.False(result.TryGetProperty("fieldsShortened",out var shortened)&&shortened.GetBoolean());}
 sealed class CatalogPageBrain(string tool):IAgentModel
 {
  public List<JsonElement> Results=[];bool started;
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token){
   var page=1;var offset=0;
   if(started){var last=JsonSerializer.SerializeToElement(messages.Last());using var json=JsonDocument.Parse(last.GetProperty("content").GetString()!);var result=json.RootElement.Clone();Results.Add(result);var next=result.GetProperty("next");if(next.ValueKind==JsonValueKind.Null)return Task.FromResult(new AgentModelReply("已读完目录。"));page=next.GetProperty("page").GetInt32();offset=next.GetProperty("offset").GetInt32();}
   started=true;Assert.True(Results.Count<30);object args=tool=="list_products"?new{search="",status="all",page,offset}:new{search="",page,offset};return Task.FromResult(FluencyCall(tool,args));
  }
 }
 sealed class CatalogBatchBrain(Guid[] ids):IAgentModel
 {
  public List<JsonElement> Results=[];bool started;
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token){
   if(started){var last=JsonSerializer.SerializeToElement(messages.Last());using var json=JsonDocument.Parse(last.GetProperty("content").GetString()!);var result=json.RootElement.Clone();Results.Add(result);ids=result.GetProperty("remainingIds").EnumerateArray().Select(v=>v.GetGuid()).ToArray();if(ids.Length==0)return Task.FromResult(new AgentModelReply("已读取，超大项另行读取。"));}
   started=true;Assert.True(Results.Count<10);return Task.FromResult(FluencyCall("get_products",new{ids,sections=new[]{"specifications"}}));
  }
 }
}
