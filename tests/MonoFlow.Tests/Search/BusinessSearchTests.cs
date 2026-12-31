using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 static async Task DrainBusinessSearch(Fixture f,IKnowledgeEmbedding embedding)
 {
  var worker=new BusinessSearchIndexWorker(f.Db,embedding,new(new KnowledgeChunker()));
  for(var n=0;n<100;n++)if(!await worker.ProcessOneAsync())return;
  throw new InvalidOperationException("Search queue did not drain");
 }
 sealed class BusinessEmbedding:IKnowledgeEmbedding
 {
  public bool Offline;
  public EmbeddingProfile Profile{get;}=new("business-test","model","tokenizer","test");
  public EmbeddingRuntimeState State=>new("ready",Profile.Id,512,"");
  public Task<float[]> EncodeAsync(string text,bool query,CancellationToken token=default)
  {
   if(Offline)throw new InvalidOperationException("offline");var v=new float[512];v[text.Contains("连续监测")||text.Contains("长期监测")||text.Contains("LONG-TERM")?0:text.Contains("保理")?2:1]=1;return Task.FromResult(v);
  }
 }
 [PostgreSqlFact]
 public Task Business_search_prioritizes_exact_code_and_invalidates_changed_specs_before_reindex()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var model=new BusinessEmbedding();var service=new WorkspaceService(new FixedUser(f.User),f.Db,model);
  var p=await service.ProductAsync(f.Product);p.Description="用于户外连续监测的工业主机";await service.SaveProductAsync(p);await DrainBusinessSearch(f,model);
  var found=await service.ProductPageAsync(new(){Search="LONG-TERM"});Assert.Equal("hybrid",found.SearchMode);Assert.Equal(f.Product,Assert.Single(found.Items).Id);
  var cat=p.CategoryId;var exact=new Product{Code="LONG-TERM",Name="按编号优先的型号",CategoryId=cat};await service.SaveProductAsync(exact);
  found=await service.ProductPageAsync(new(){Search="LONG-TERM"});Assert.Equal(exact.Id,Assert.Single(found.Items).Id);Assert.Equal(1,found.Total);
  p=await service.ProductAsync(f.Product);p.Description="实验室单次测量";await service.SaveProductAsync(p);
  found=await service.ProductPageAsync(new(){Search="LONG-TERM"});Assert.DoesNotContain(found.Items,x=>x.Id==f.Product);
  await DrainBusinessSearch(f,model);found=await service.ProductPageAsync(new(){Search="LONG-TERM"});Assert.DoesNotContain(found.Items,x=>x.Id==f.Product);
  model.Offline=true;found=await service.ProductPageAsync(new(){Search=exact.Code});Assert.Equal("keyword_only",found.SearchMode);Assert.Equal(exact.Id,Assert.Single(found.Items).Id);
 });
 [PostgreSqlFact]
 public Task Business_search_authorizes_customer_and_commercial_terms_before_counting_and_paging()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var embedding=new BusinessEmbedding();var customer=await f.Workspace.CustomerAsync(f.Customer);customer.PaymentTerms="保理方案";await f.Workspace.SaveCustomerAsync(customer);
  var sales=new SalesService(new FixedUser(f.User),f.Db,embedding);var order=new OrderDraft{CustomerId=f.Customer,Terms="保理付款方案",Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100,TaxRate=13}]};await sales.SaveDirectOrderAsync(order,Guid.NewGuid());await DrainBusinessSearch(f,embedding);
  var owner=new WorkspaceService(new FixedUser(f.User),f.Db,embedding);Assert.Equal(f.Customer,Assert.Single((await owner.CustomerPageAsync(new(){Search="保理"})).Items).Id);
  var peer=await GroupUser(f,"search-limited",[new("customer.view",DataScope.Owner),new("order.view",DataScope.All),new("product.view",DataScope.All)]);
  var hidden=await new WorkspaceService(new FixedUser(peer.Id),f.Db,embedding).CustomerPageAsync(new(){Search="保理"});Assert.Empty(hidden.Items);Assert.Equal(0,hidden.Total);
  var limitedSales=new SalesService(new FixedUser(peer.Id),f.Db,embedding);Assert.Empty((await limitedSales.PageAsync(new(){Search="保理"},true)).Items);
  var found=await sales.PageAsync(new(){Search="保理"},true);Assert.Equal(order.Id,Assert.Single(found.Items).Id);
  Assert.Empty((await sales.PageAsync(new(){Search="保理",Status="confirmed"},true)).Items);
  var a=await owner.MeAsync();var b=await new WorkspaceService(new FixedUser(peer.Id),f.Db).MeAsync();var vector=new EmbeddingQuery(embedding.Profile,await embedding.EncodeAsync("保理",true));
  var group=await f.Db.RunAsync(db=>db.SalesPageAsync(a,new(){Search="保理",BusinessSearch=new(vector,[a,b])},true));Assert.Empty(group.Items);Assert.Equal(0,group.Total);
 });
 [PostgreSqlFact]
 public Task Customer_activity_search_uses_semantics_respects_customer_scope_and_drops_deleted_records()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var embedding=new BusinessEmbedding();var activities=new CustomerActivityService(new FixedUser(f.User),f.Db,embedding);
  var id=await activities.SaveAsync(new(){CustomerId=f.Customer,OccurredOn=BusinessDate.Today,Channel="phone",ContactName="张工",Title="交期沟通",Body="客户要求长期监测，月底前交货",NextStep="确认排产"},Guid.NewGuid());
  await DrainBusinessSearch(f,embedding);
  var found=await activities.PageAsync(new(){CustomerId=f.Customer,Search="连续监测"});Assert.Equal("hybrid",found.SearchMode);Assert.Equal(id,Assert.Single(found.Items).Id);
  embedding.Offline=true;found=await activities.PageAsync(new(){CustomerId=f.Customer,Search="月底前交货"});Assert.Equal("keyword_only",found.SearchMode);Assert.Equal(id,Assert.Single(found.Items).Id);embedding.Offline=false;
  var peer=await GroupUser(f,"activity-search-scope",[new("customer.view",DataScope.Owner),new("customer.write",DataScope.Owner)]);
  var admin=await f.Workspace.MeAsync();var reader=await new WorkspaceService(new FixedUser(peer.Id),f.Db).MeAsync();
  var vector=new EmbeddingQuery(embedding.Profile,await embedding.EncodeAsync("连续监测",true));
  var group=await f.Db.RunAsync(db=>db.CustomerActivityPageAsync([admin,reader],new(){Search="连续监测",BusinessSearch=new(vector,[admin,reader])}));
  Assert.Empty(group.Items);Assert.Equal(0,group.Total);
  await f.Sql.ExecuteAsync("DELETE FROM customer_activities WHERE id=@id",new{id});await DrainBusinessSearch(f,embedding);
  Assert.Empty((await activities.PageAsync(new(){CustomerId=f.Customer,Search="连续监测"})).Items);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM business_search_chunks WHERE kind='customer_activity' AND entity_id=@id",new{id}));
 });
 [PostgreSqlFact]
 public Task Agent_customer_activity_search_uses_the_same_semantic_index()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var embedding=new BusinessEmbedding();var activities=new CustomerActivityService(new FixedUser(f.User),f.Db,embedding);
  var id=await activities.SaveAsync(new(){CustomerId=f.Customer,Title="交期沟通",Body="客户要求长期监测，月底前交货"},Guid.NewGuid());
  await DrainBusinessSearch(f,embedding);
  var brain=new OperationSequenceBrain(("list_customer_activities",new{search="连续监测"}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),embedding);var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"找出和长期监测有关的沟通记录");
  using var envelope=JsonDocument.Parse(brain.Feedback);using var result=JsonDocument.Parse(envelope.RootElement.GetProperty("content").GetString()!);
  Assert.Equal("hybrid",result.RootElement.GetProperty("mode").GetString());Assert.Equal(id,Assert.Single(result.RootElement.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
 });
 [PostgreSqlFact]
 public Task Business_index_lease_rejects_stale_completion_and_projection_excludes_prices()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var embedding=new BusinessEmbedding();await DrainBusinessSearch(f,embedding);
  var p=await f.Workspace.ProductAsync(f.Product);p.Description="连续监测";await f.Workspace.SaveProductAsync(p);
  var job=await f.Db.RunAsync(db=>db.ClaimBusinessSearchAsync(embedding.Profile.Id));Assert.NotNull(job);
  var sections=await f.Db.RunAsync(db=>db.BusinessSearchSourceAsync(job));Assert.DoesNotContain("UnitPrice",string.Join("",sections.Select(x=>x.Text)));
  p=await f.Workspace.ProductAsync(f.Product);p.Description="已调整";await f.Workspace.SaveProductAsync(p);
  Assert.False(await f.Db.RunAsync(async db=>await db.FinishBusinessSearchSliceAsync(job,new(1,"过期结果",false,await embedding.EncodeAsync("连续监测",false)),"")));
  await DrainBusinessSearch(f,embedding);Assert.DoesNotContain("过期结果",await f.Sql.ExecuteScalarAsync<string>("SELECT coalesce(string_agg(body,''),'') FROM business_search_chunks"));
 });
 [PostgreSqlFact]
 public Task Agent_business_search_uses_same_semantic_results_and_reports_actual_mode()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var embedding=new BusinessEmbedding();var p=await f.Workspace.ProductAsync(f.Product);p.Description="连续监测";await f.Workspace.SaveProductAsync(p);await DrainBusinessSearch(f,embedding);
  var brain=new BusinessSearchBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),embedding);var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"找适合长期监测的产品");
  var result=JsonDocument.Parse(brain.Result).RootElement;Assert.Equal("hybrid",result.GetProperty("mode").GetString());Assert.Equal(f.Product,result.GetProperty("items")[0].GetProperty("id").GetGuid());
 });
 [PostgreSqlFact]
 public Task Business_search_applies_exact_ranges_and_current_quotation_revision()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var embedding=new BusinessEmbedding();var sales=new SalesService(new FixedUser(f.User),f.Db,embedding);
  var draft=new QuoteDraft{CustomerId=f.Customer,Terms="连续监测方案",Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100,TaxRate=13}]};
  await sales.SaveQuoteAsync(draft,Guid.NewGuid());await DrainBusinessSearch(f,embedding);
  var found=await sales.PageAsync(new(){Search="长期监测",DateFrom=draft.Date,DateTo=draft.Date,MinGross=113,MaxGross=113});Assert.Equal(draft.Id,Assert.Single(found.Items).Id);
  Assert.Empty((await sales.PageAsync(new(){Search="长期监测",DateFrom=draft.Date.AddDays(1)})).Items);
  Assert.Empty((await sales.PageAsync(new(){Search="长期监测",MaxGross=112})).Items);
  await Assert.ThrowsAsync<RuleViolation>(()=>sales.PageAsync(new(){MinGross=100,MaxGross=1}));
  var peer=await GroupUser(f,"amount-scope",[new("quotation.view",DataScope.All),new("quotation.amount.read",DataScope.Owner)]);
  Assert.Empty((await new SalesService(new FixedUser(peer.Id),f.Db,embedding).PageAsync(new(){MinGross=1})).Items);
  var quote=await sales.QuoteAsync(draft.Id);if(quote.NeedsReview){await sales.ActAsync(new(quote.Id,quote.Version,Guid.NewGuid(),"test"),"review");quote=await sales.QuoteAsync(draft.Id);}
  await sales.ActAsync(new(quote.Id,quote.Version,Guid.NewGuid()),"issue");quote=await sales.QuoteAsync(draft.Id);
  await sales.ActAsync(new(quote.Id,quote.Version,Guid.NewGuid()),"revise");quote=await sales.QuoteAsync(draft.Id);
  draft.Version=quote.Version;draft.Terms="实验室单次测量";await sales.SaveQuoteAsync(draft,Guid.NewGuid());
  Assert.Empty((await sales.PageAsync(new(){Search="长期监测"})).Items);await DrainBusinessSearch(f,embedding);
  Assert.Empty((await sales.PageAsync(new(){Search="长期监测"})).Items);
 });
 [PostgreSqlFact]
 public Task Business_index_retains_keywords_when_offline_and_recovers_after_backoff()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var embedding=new BusinessEmbedding{Offline=true};var products=new WorkspaceService(new FixedUser(f.User),f.Db,embedding);
  var p=await products.ProductAsync(f.Product);p.Description="连续监测";await products.SaveProductAsync(p);await DrainBusinessSearch(f,embedding);
  var found=await products.ProductPageAsync(new(){Search="连续监测"});Assert.Equal("keyword_only",found.SearchMode);Assert.Equal(p.Id,Assert.Single(found.Items).Id);
  await f.Sql.ExecuteAsync("UPDATE business_search_jobs SET attempts=3,updated_at=now()-interval '31 minutes' WHERE state='failed'");embedding.Offline=false;await DrainBusinessSearch(f,embedding);
  found=await products.ProductPageAsync(new(){Search="长期监测"});Assert.Equal("hybrid",found.SearchMode);Assert.Equal(p.Id,Assert.Single(found.Items).Id);
  await f.Sql.ExecuteAsync("UPDATE products SET active=false WHERE id=@id",new{id=p.Id});
  Assert.Empty((await products.ProductPageAsync(new(){Search=p.Code,Status="active"})).Items);
  Assert.DoesNotContain("BusinessSearch",JsonSerializer.Serialize(new ProductQuery{BusinessSearch=new(new(embedding.Profile,await embedding.EncodeAsync("长期监测",true)),[])}));
 });
 [BusinessModelFact]
 public Task Real_business_embedding_matches_application_description_and_preserves_exact_codes()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);await using var embedding=new LocalKnowledgeEmbedding(Environment.GetEnvironmentVariable("MONOFLOW_TEST_BUSINESS_MODEL"));
  var products=new WorkspaceService(new FixedUser(f.User),f.Db,embedding);var p=await products.ProductAsync(f.Product);p.Code="FIELD-24";p.Name="多通道监测主机";p.Description="固定安装在现场，支持二十四通道全天连续采集，长期跟踪螺栓轴力变化，适用于长期在线监测。";await products.SaveProductAsync(p);
  var lab=new Product{Code="LAB-01",Name="便携式单通道检测仪",CategoryId=p.CategoryId,Description="用于实验室临时抽检，手动触发单次测量。"};await products.SaveProductAsync(lab);
  var unrelated=new Product{Code="OFFICE-01",Name="办公打印机",CategoryId=p.CategoryId,Description="在办公室打印纸质文档。"};await products.SaveProductAsync(unrelated);
  await DrainBusinessSearch(f,embedding);
  var results=await products.ProductPageAsync(new(){Search="能一直放在现场自动采集的设备"});Assert.Equal("hybrid",results.SearchMode);Assert.NotEmpty(results.Items);Assert.True(f.Product==results.Items[0].Id,"Ranked: "+string.Join(",",results.Items.Select(x=>x.Code))+"; scores: "+string.Join(";",await f.Sql.QueryAsync<string>("SELECT body || ' score=' || (1-(embedding <=> CAST(@v AS vector))) FROM business_search_chunks WHERE kind='product' ORDER BY 1",new{v="["+string.Join(",",(await embedding.EncodeAsync("能一直放在现场自动采集的设备",true)).Select(x=>x.ToString(System.Globalization.CultureInfo.InvariantCulture)))+"]"})));
  Assert.Equal(lab.Id,(await products.ProductPageAsync(new(){Search="LAB-01"})).Items[0].Id);
 });
 sealed class BusinessSearchBrain:IAgentModel
 {
  public string Result="";
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   var last=JsonSerializer.SerializeToElement(messages).EnumerateArray().Last();if(last.GetProperty("role").GetString()=="tool"){Result=last.GetProperty("content").GetString()!;return Task.FromResult(new AgentModelReply("已找到候选产品。"));}
   return Task.FromResult(new AgentModelReply("",new("business-search","search_products","{\"search\":\"长期监测\"}")));
  }
 }
}

public sealed class BusinessModelFactAttribute:FactAttribute
{
 public BusinessModelFactAttribute(){if(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MONOFLOW_TEST_BUSINESS_MODEL"))||string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MONOFLOW_TEST_ADMIN")))Skip="Set MONOFLOW_TEST_BUSINESS_MODEL and MONOFLOW_TEST_ADMIN for real semantic verification.";}
}
