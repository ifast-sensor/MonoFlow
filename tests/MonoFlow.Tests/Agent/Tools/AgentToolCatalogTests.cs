using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class AgentToolCatalogTests
{
 [Fact]public async Task Exact_search_recognizes_authorized_permanent_tools_without_exposing_them_in_directory()
 {
  var catalog=new AgentToolCatalog();AgentTool[] tools=[Tool("commit_proposal","提交。"),Tool("get_order","读取订单。")];
  var result=await catalog.SearchAsync(tools,"commit_proposal get_order");Assert.Equal(new[]{"commit_proposal","get_order"},result.Tools.Select(t=>t.Name));
  Assert.DoesNotContain((await catalog.SearchAsync(tools,"")).Tools,t=>t.Name=="commit_proposal");
  Assert.Empty((await catalog.SearchAsync([tools[1]],"commit_proposal")).Tools);
 }
 [Fact]public void Composite_entry_is_always_available_when_authorized()
 {
  var prepare=new AgentTool("prepare_shipment","",default){Effect=AgentToolEffect.Prepare};
  var operations=new AgentTool("prepare_operations","",default){Effect=AgentToolEffect.Prepare,Batchable=true};
  var loaded=AgentToolCatalog.InitialTools([prepare,operations],[],100,_=>1);
  Assert.Contains(loaded,t=>t.Name=="prepare_operations");
  Assert.DoesNotContain(AgentToolCatalog.InitialTools([prepare],["prepare_shipment"],100,_=>1),t=>t.Name=="prepare_operations");
 }
 [Fact]public void Visible_files_prioritize_authorized_readers_within_the_existing_budget()
 {
  var tools=new[]{Tool("get_product",""),Tool("read_conversation_file",""),Tool("inspect_conversation_page",""),Tool("search_tools","")};
  var loaded=AgentToolCatalog.InitialTools(tools,["get_product"],20,_=>10,hasFiles:true);
  Assert.Equal(new[]{"search_tools","inspect_conversation_page","read_conversation_file"},loaded.Select(t=>t.Name));
  loaded=AgentToolCatalog.InitialTools(tools.Where(t=>t.Name!="inspect_conversation_page"),[],20,_=>10,hasFiles:true);
  Assert.DoesNotContain(loaded,t=>t.Name=="inspect_conversation_page");Assert.Contains(loaded,t=>t.Name=="read_conversation_file");
  Assert.DoesNotContain(AgentToolCatalog.InitialTools(tools,[],20,_=>10),t=>t.Name=="read_conversation_file");
 }
 [Fact]public void Visible_files_preload_sales_searches_after_authorized_readers()
 {
  var tools=new[]{Tool("get_product",""),Tool("search_products",""),Tool("search_customers",""),Tool("read_conversation_file",""),Tool("inspect_conversation_page",""),Tool("search_tools","")};
  var loaded=AgentToolCatalog.InitialTools(tools,["get_product"],100,_=>1,hasFiles:true);
  Assert.Contains(loaded,t=>t.Name=="search_products");Assert.Contains(loaded,t=>t.Name=="search_customers");
  Assert.Contains(loaded,t=>t.Name=="read_conversation_file");Assert.Contains(loaded,t=>t.Name=="inspect_conversation_page");
  Assert.Contains(AgentToolCatalog.InitialTools(tools,["get_product"],100,_=>1),t=>t.Name=="search_products");
 }
 [Fact]public void Document_search_declares_count_scope_and_only_relevant_filters()
 {
  var actor=new Actor(Guid.Empty,Guid.Empty,"test",true,PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToArray());
  var tools=AgentService.AvailableTools(actor);
  foreach(var name in new[]{"search_orders","search_shipments","search_quotations","search_contracts"}){
   var definition=Assert.Single(tools,t=>t.Name==name);
   Assert.Contains("total",definition.Description);Assert.Contains("群聊不提供总数",definition.Description);
   var financial=name is "search_contracts" or "search_orders";
   Assert.Equal(financial,definition.Description.Contains("collectionStatus"));
   Assert.Equal(financial,definition.Schema.GetProperty("properties").TryGetProperty("invoiceStatus",out _));
  }
 }
 [Fact]public void Product_tools_publish_the_ascii_code_contract_and_alias_handoff()
 {
  var actor=new Actor(Guid.Empty,Guid.Empty,"test",true,PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToArray());var tools=AgentService.AvailableTools(actor);
  var product=tools.Single(t=>t.Name=="prepare_product");Assert.Contains("编码只允许字母",product.Description);Assert.Contains("别名",product.Description);
  const string pattern="^[A-Za-z0-9][A-Za-z0-9._/-]*$";var properties=product.Schema.GetProperty("properties");
  Assert.Equal(pattern,properties.GetProperty("code").GetProperty("pattern").GetString());Assert.Equal(pattern,properties.GetProperty("skuCode").GetProperty("pattern").GetString());
  var specifications=tools.Single(t=>t.Name=="prepare_product_specifications").Schema.GetProperty("properties").GetProperty("specifications").GetProperty("items").GetProperty("properties");
  Assert.Equal(pattern,specifications.GetProperty("code").GetProperty("pattern").GetString());
  Assert.Contains("先保存后再提交别名",tools.Single(t=>t.Name=="prepare_product_alias_submission").Description);
 }
 static AgentTool Tool(string name,string description)=>new(name,description,JsonSerializer.SerializeToElement(new{type="object",properties=new{},additionalProperties=false}));
 sealed class Embedding:IKnowledgeEmbedding
 {
  public EmbeddingProfile Profile{get;}=new("tool-test","model","tokenizer","pipeline");
  public EmbeddingRuntimeState State=>new("ready",Profile.Id,512,"");
  public int Documents,Queries;public bool Fail;
  public Task<float[]> EncodeAsync(string text,bool query,CancellationToken token=default){
   token.ThrowIfCancellationRequested();if(Fail)throw new InvalidOperationException("unavailable");
   if(query)Queries++;else Documents++;
   var vector=new float[512];vector[query||text.Contains("check_customer_follow_up")?0:1]=1;return Task.FromResult(vector);
  }
 }
 [Fact]public async Task Directory_is_stable_authorized_and_discoverable_even_with_no_preload_budget()
 {
  var catalog=new AgentToolCatalog();
  AgentTool[] tools=[Tool("search_tools","搜索"),Tool("list_work_items","待办"),Tool("prepare_order","销售") with{Effect=AgentToolEffect.Prepare}];
  var directory=AgentToolCatalog.Capabilities(tools);
  Assert.Equal(directory,AgentToolCatalog.Capabilities(Enumerable.Reverse(tools)));
  Assert.Contains("list_work_items",directory);Assert.Contains("prepare_order",directory);
  Assert.DoesNotContain("prepare_order",AgentToolCatalog.Capabilities(tools.Take(2)));
  var deferred=AgentToolCatalog.Capabilities(tools,loaded:new HashSet<string>{"list_work_items"});
  Assert.Contains("待办",deferred);Assert.DoesNotContain("list_work_items",deferred);Assert.Contains("prepare_order",deferred);
  var compact=AgentToolCatalog.Capabilities(tools,0);
  Assert.Contains("待办",compact);Assert.DoesNotContain("list_work_items",compact);
  Assert.Equal("search_tools",Assert.Single(AgentToolCatalog.InitialTools(tools,[],0,_=>1)).Name);
  Assert.Equal("prepare_order",Assert.Single((await catalog.SearchAsync(tools,"prepare_order")).Tools).Name);
 }
 [Fact]public async Task Query_vectors_share_only_identical_terms_within_one_turn()
 {
  var model=new Embedding();var vectors=new AgentQueryVectors(model,default);
  var same=await Task.WhenAll(vectors.GetAsync("甲",default),vectors.GetAsync("甲",default));
  Assert.NotNull(same[0]);Assert.Same(same[0],same[1]);Assert.Equal(1,model.Queries);
  await vectors.GetAsync("乙",default);
  await new AgentQueryVectors(model,default).GetAsync("甲",default);
  Assert.Equal(3,model.Queries);
  model.Fail=true;Assert.Null(await vectors.GetAsync("丙",default));
  model.Fail=false;Assert.NotNull(await vectors.GetAsync("丙",default));
  await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>vectors.GetAsync("甲",new CancellationToken(true)));
 }
 [Fact]public async Task Semantic_search_recalls_different_wording_and_reuses_cached_vectors()
 {
  var embedding=new Embedding();var catalog=new AgentToolCatalog(embedding);
  AgentTool[] tools=[Tool("check_customer_follow_up","检查客户沟通约定。"),Tool("get_product","读取型号规格。")];
  await catalog.WarmAsync(tools);await catalog.WarmAsync(tools);
  var result=await catalog.SearchAsync(tools,"有没有应该回访的",limit:1);
  Assert.Equal("hybrid",result.Mode);Assert.Equal("check_customer_follow_up",Assert.Single(result.Tools).Name);
  Assert.Equal(2,embedding.Documents);Assert.Equal(1,embedding.Queries);
  Assert.Equal("get_product",Assert.Single((await catalog.SearchAsync(tools,"get_product",limit:1)).Tools).Name);
  Assert.Equal(1,embedding.Queries);
 }
 [Fact]public async Task Warmed_tools_outside_the_authorized_catalog_are_never_returned()
 {
  var catalog=new AgentToolCatalog(new Embedding());var allowed=Tool("get_product","读取型号规格。");var hidden=Tool("check_customer_follow_up","检查客户沟通约定。");
  await catalog.WarmAsync([allowed,hidden]);
  var found=await catalog.SearchAsync([allowed],"check_customer_follow_up");Assert.DoesNotContain(found.Tools,t=>t.Name==hidden.Name);
  Assert.Empty((await catalog.SearchAsync([allowed],"",group:"customer")).Tools);
  Assert.DoesNotContain("customer",AgentToolCatalog.Capabilities([allowed]));
 }
 [Fact]public async Task Directory_paging_and_keyword_fallback_remain_available_without_embeddings()
 {
  var embedding=new Embedding();var catalog=new AgentToolCatalog(embedding);
  AgentTool[] tools=[Tool("get_product","读取型号规格。"),Tool("search_products","搜索产品。"),Tool("get_customer","读取客户资料。")];
  var page=await catalog.SearchAsync(tools,"",group:"product",limit:1);Assert.Equal("directory",page.Mode);Assert.True(page.HasMore);Assert.Equal(2,page.Total);
  Assert.NotEqual(page.Tools[0].Name,Assert.Single((await catalog.SearchAsync(tools,"",group:"product",offset:1,limit:1)).Tools).Name);
  await catalog.WarmAsync(tools);embedding.Fail=true;
  var found=await catalog.SearchAsync(tools,"产品",limit:1);Assert.Equal("keyword_only",found.Mode);Assert.NotEmpty(found.Tools);
 }
 [Fact]public async Task Tool_description_changes_get_a_new_vector_and_cancellation_is_not_swallowed()
 {
  var embedding=new Embedding();var catalog=new AgentToolCatalog(embedding);var tool=Tool("get_product","读取型号规格。");
  await catalog.WarmAsync([tool]);await catalog.WarmAsync([tool with{Description="查询产品价格。"}]);Assert.Equal(2,embedding.Documents);
  using var cancelled=new CancellationTokenSource();cancelled.Cancel();
  await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>catalog.SearchAsync([tool],"产品",token:cancelled.Token));
 }
 [Fact]public async Task Exact_names_load_only_authorized_matches_without_embedding_and_preserve_paging()
 {
  var embedding=new Embedding();var catalog=new AgentToolCatalog(embedding);
  AgentTool[] tools=[Tool("get_product","产品详情。"),Tool("search_products","搜索产品。"),Tool("get_customer","客户详情。")];await catalog.WarmAsync(tools);
  var query="SEARCH_PRODUCTS missing_tool get_product search_products";
  var first=await catalog.SearchAsync(tools,query,limit:1);var second=await catalog.SearchAsync(tools,query,offset:1,limit:1);
  Assert.Equal("exact",first.Mode);Assert.Equal(2,first.Total);Assert.True(first.HasMore);Assert.Equal("search_products",Assert.Single(first.Tools).Name);Assert.Equal("get_product",Assert.Single(second.Tools).Name);Assert.False(second.HasMore);
  Assert.Empty((await catalog.SearchAsync(tools.Take(2).ToArray(),"get_customer")).Tools);
  Assert.Empty((await catalog.SearchAsync(tools,"get_product",group:"customer")).Tools);
  Assert.Equal(0,embedding.Queries);
 }
 [Fact]public void Retention_counts_only_authorized_business_tools_and_honors_recency_and_token_budget()
 {
  var tools=Enumerable.Range(0,14).Select(i=>Tool("business_"+i,"小工具。")).Append(Tool("commit_proposal","提交。")).Append(Tool("search_tools","搜索。")).ToArray();
  var recent=tools.Select(t=>t.Name).Append("revoked_tool").ToArray();
  var retained=AgentToolCatalog.InitialTools(tools,recent,10000,_=>100);
  Assert.Equal(12,retained.Count);Assert.Contains(retained,t=>t.Name=="business_4");Assert.DoesNotContain(retained,t=>t.Name=="business_3");Assert.Contains(retained,t=>t.Name=="commit_proposal");
  retained=AgentToolCatalog.InitialTools(tools,recent,250,t=>t[0].Name=="business_13"?300:100);
  Assert.Equal(new[]{"search_tools","commit_proposal","business_11","business_12"},retained.Select(t=>t.Name));
 }
 [Fact]public void Retention_reads_loaded_search_results_in_rank_order_and_ignores_directory_or_invalid_receipts()
 {
  AgentToolResult[] receipts=[new(){Tool="get_product"},new(){Tool="search_tools",Result="""{"loaded":true,"items":[{"name":"search_products"},{"name":"get_customer"}],"relatedTools":[{"name":"prepare_operations"}]}"""},new(){Tool="search_tools",Result="""{"loaded":false,"items":[{"name":"not_loaded"}]}"""},new(){Tool="search_tools",Result="invalid"},new(){Tool="commit_proposal"}];
  var names=AgentToolCatalog.RecentToolNames(receipts).ToArray();
  Assert.DoesNotContain("not_loaded",names);Assert.DoesNotContain("search_tools",names);
  var tools=new[]{Tool("get_product",""),Tool("search_products",""),Tool("get_customer",""),Tool("prepare_operations",""),Tool("commit_proposal","")};
  var retained=AgentToolCatalog.InitialTools(tools,names,20,_=>10);
  Assert.Equal(new[]{"commit_proposal","prepare_operations","get_customer","search_products"},retained.Select(t=>t.Name));
 }
 [BusinessModelFact]public async Task Real_local_embeddings_find_tools_from_business_intent()
 {
  await using var embedding=new LocalKnowledgeEmbedding(Environment.GetEnvironmentVariable("MONOFLOW_TEST_BUSINESS_MODEL"));
  var catalog=new AgentToolCatalog(embedding);
  var actor=new Actor(Guid.NewGuid(),Guid.NewGuid(),"test",true,PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToArray());
  var tools=AgentService.AvailableTools(actor,stateActions:true,artifacts:true);
  await catalog.WarmAsync(tools);
  foreach(var (query,expected) in new[]{("收款","prepare_receipt"),("无合同订单收款","prepare_receipt"),("合同回款","prepare_receipt"),("订单开票","prepare_invoice"),("合同开票","prepare_invoice"),("哪些客户该联系了","check_customer_follow_up"),("把刚才跟客户电话里谈的事情记下来","prepare_customer_activity"),("找一找以前聊过的事情","search_conversation_history"),("查看 Excel 工作簿有哪些工作表和单元格","inspect_excel"),("修改 Excel 几个单元格并保存副本","edit_excel")}){
   var result=await catalog.SearchAsync(tools,query);
   Assert.Equal("hybrid",result.Mode);Assert.True(result.Tools.Any(t=>t.Name==expected),query+": "+string.Join(", ",result.Tools.Select(t=>t.Name)));
  }
 }
 [Fact]public void Raw_sql_maintenance_is_never_an_agent_tool()
 {
  var actor=new Actor(Guid.NewGuid(),Guid.NewGuid(),"test",true,PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToArray());
  var tools=AgentService.AvailableTools(actor,stateActions:true,artifacts:true);
  Assert.DoesNotContain(tools,t=>t.Name.Contains("sql",StringComparison.OrdinalIgnoreCase));
  Assert.DoesNotContain(tools,t=>t.Description.Contains("数据修复",StringComparison.Ordinal)||t.Description.Contains("UPDATE 或 DELETE",StringComparison.Ordinal));
 }
}

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Uploaded_file_can_be_read_on_first_request_without_rediscovery()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();
  var file=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(chat,Guid.NewGuid(),"说明.txt",new MemoryStream(System.Text.Encoding.UTF8.GetBytes("数量108，含税单价95元。")));
  var brain=new ReplyCheckBrain([FluencyCall("read_conversation_file",new{fileId=file,offset=0}),Final("已读取说明。")]);
  var agent=new AgentService(new FixedUser(f.User),f.Db,brain,documents:new(new FixedUser(f.User),f.Db,new KnowledgeExtractor()));
  await agent.SendAsync(chat,Guid.NewGuid(),"读取会话里的说明文件");var view=await agent.GetAsync(chat);
  Assert.Equal("ready",view.Turns.Single().State);Assert.Contains("read_conversation_file",brain.Tools[0]);
  Assert.DoesNotContain(view.Events,e=>e.Tool=="search_tools");Assert.Contains(view.Events,e=>e.Kind=="tool_completed"&&e.Tool=="read_conversation_file"&&e.Status=="completed");
  Assert.Contains(brain.Requests[1],r=>Content(r).Contains("数量108"));
 });
 [PostgreSqlFact]public Task Discovery_of_preparation_also_loads_composition_without_consuming_search_page()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var steps=new[]{"甲品牌","乙品牌"}.Select((name,i)=>new{key="brand"+i,tool="prepare_product_brand",dependsOn=Array.Empty<string>(),arguments=new{id=(Guid?)null,changes=new{name}}}).ToArray();
  var brain=new ReplyCheckBrain([FluencyCall("search_tools",new{query="prepare_product_brand",limit=1}),FluencyCall("prepare_operations",new{steps}),Final("已准备两项品牌操作。")]);
  var service=new AgentService(new FixedUser(f.User),f.Db,brain);var chat=await service.CreateAsync();await service.SendAsync(chat,Guid.NewGuid(),"新增甲品牌和乙品牌");
  var view=await service.GetAsync(chat);Assert.Equal("ready",view.Turns.Single().State);Assert.Equal(3,brain.Requests.Count);
  Assert.Contains("prepare_operations",brain.Tools[0]);Assert.Contains("prepare_operations",brain.Tools[1]);Assert.Contains("prepare_product_brand",brain.Tools[1]);
  var found=JsonSerializer.Deserialize<JsonElement>(Content(brain.Requests[1][^1]));Assert.True(found.GetProperty("loaded").GetBoolean());Assert.Equal(0,found.GetProperty("offset").GetInt32());
  Assert.Equal(new[]{"prepare_product_brand"},found.GetProperty("newlyLoaded").EnumerateArray().Select(v=>v.GetString()));Assert.Equal(new[]{"prepare_operations"},found.GetProperty("alreadyLoaded").EnumerateArray().Select(v=>v.GetString()));
  Assert.Equal("prepare_product_brand",Assert.Single(found.GetProperty("items").EnumerateArray()).GetProperty("name").GetString());
  Assert.Equal("prepare_operations",Assert.Single(found.GetProperty("relatedTools").EnumerateArray()).GetProperty("name").GetString());
  var proposal=Assert.Single(view.Proposals);Assert.Equal("operations",proposal.Kind);Assert.Equal("pending",proposal.State);Assert.Equal(2,JsonSerializer.Deserialize<AgentOperationsPlan>(proposal.PayloadJson)!.Steps.Count);
  Assert.Empty(await f.Workspace.ProductBrandsAsync());
 });
 [PostgreSqlFact]public Task Discovery_of_reads_or_directory_does_not_load_composition()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  foreach(var args in new object[]{new{query="get_product",limit=1},new{group="product",limit=10}}){
   var brain=new ReplyCheckBrain([FluencyCall("search_tools",args),Final("已查阅工具目录。")]);var service=new AgentService(new FixedUser(f.User),f.Db,brain);var chat=await service.CreateAsync();await service.SendAsync(chat,Guid.NewGuid(),"查看目录");
   Assert.Equal("ready",(await service.GetAsync(chat)).Turns.Single().State);Assert.Equal(2,brain.Requests.Count);Assert.DoesNotContain(brain.Tools[1],name=>name.StartsWith("prepare_",StringComparison.Ordinal)&&name!="prepare_operations");
   var found=JsonSerializer.Deserialize<JsonElement>(Content(brain.Requests[1][^1]));Assert.Empty(found.GetProperty("relatedTools").EnumerateArray());
   if(found.GetProperty("mode").GetString()=="directory"){Assert.False(found.GetProperty("loaded").GetBoolean());Assert.Empty(found.GetProperty("newlyLoaded").EnumerateArray());Assert.Empty(found.GetProperty("alreadyLoaded").EnumerateArray());Assert.Equal(brain.Tools[0],brain.Tools[1]);}
  }
 });
 [PostgreSqlFact]public Task Search_tool_page_limit_is_corrected_as_an_argument_not_a_permission_block()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var brain=new ReplyCheckBrain([FluencyCall("search_tools",new{query="get_product",limit=20}),FluencyCall("search_tools",new{query="get_product",limit=1}),Final("已查阅工具目录。")]);
  var service=new AgentService(new FixedUser(f.User),f.Db,brain);var chat=await service.CreateAsync();await service.SendAsync(chat,Guid.NewGuid(),"查看产品工具");
  var view=await service.GetAsync(chat);Assert.Equal("ready",view.Turns.Single().State);Assert.Equal(3,brain.Requests.Count);
  var receipt=JsonSerializer.Deserialize<JsonElement>(Content(brain.Requests[1][^1]));
  Assert.Equal("invalid_arguments",receipt.GetProperty("status").GetString());Assert.Equal("$.limit",receipt.GetProperty("path").GetString());
  var failed=Assert.Single(view.Events,e=>e.Kind=="tool_completed"&&e.Tool=="search_tools"&&e.Status=="invalid_arguments");
  // The model receives the correction path; the public progress feed keeps the friendly summary.
  Assert.Equal("有一项内容不符合要求，需修正后重试。",failed.Summary!.Key);Assert.Empty(failed.Summary.Values);
 });
 [PostgreSqlFact]public Task Parallel_and_repeated_preparation_discoveries_keep_one_composition_definition()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var brain=new ReplyCheckBrain([NativeCalls(("search_tools",new{query="prepare_product_brand",limit=1}),("search_tools",new{query="prepare_customer",limit=1})),FluencyCall("search_tools",new{query="prepare_operations",limit=1}),Final("已核对准备工具。")]);
  var service=new AgentService(new FixedUser(f.User),f.Db,brain);var chat=await service.CreateAsync();await service.SendAsync(chat,Guid.NewGuid(),"查找准备工具");
  Assert.Equal("ready",(await service.GetAsync(chat)).Turns.Single().State);Assert.Equal(3,brain.Requests.Count);
  foreach(var names in brain.Tools.Skip(1)){Assert.Equal(names.Length,names.Distinct().Count());Assert.Contains("prepare_operations",names);Assert.Contains("prepare_customer",names);Assert.Contains("prepare_product_brand",names);}
  var found=JsonSerializer.Deserialize<JsonElement>(Content(brain.Requests[2][^1]));Assert.Empty(found.GetProperty("relatedTools").EnumerateArray());Assert.Empty(found.GetProperty("newlyLoaded").EnumerateArray());Assert.Equal("prepare_operations",Assert.Single(found.GetProperty("alreadyLoaded").EnumerateArray()).GetString());
 });
 [PostgreSqlFact]public Task Discovery_reuses_called_and_loaded_tools_across_private_and_group_turns()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var peer=await GroupUser(f,"retention-peer",[new("product.view",DataScope.All)]);await peer.Agent.SetPreferenceAsync("direct");
  foreach(var group in new[]{false,true}){
   var brain=new ReplyCheckBrain([FluencyCall("search_tools",new{query="list_product_categories list_product_brands get_product",limit=3}),FluencyCall("list_product_categories",new{}),Final("已查分类。"),FluencyCall("list_product_brands",new{}),Final("已查品牌。"),Final("新会话。")]);
   var service=new AgentService(new FixedUser(f.User),f.Db,brain);var chat=group?await service.CreateGroupAsync(new(Guid.NewGuid(),"工具继承",[peer.Id])):await service.CreateAsync();
   await service.SendAsync(chat,Guid.NewGuid(),"查分类，再准备查询品牌和型号");
   // 重新创建服务也能继承，依赖的是授权历史回执而非进程内会话缓存。
   service=new AgentService(new FixedUser(f.User),f.Db,brain);await service.SendAsync(chat,Guid.NewGuid(),"继续查品牌");
   var view=await service.GetAsync(chat);Assert.All(view.Turns,t=>Assert.True(t.State=="ready",t.Error));Assert.Equal(5,brain.Requests.Count);
   Assert.Contains("get_product",brain.Tools[0]);Assert.Contains("get_product",brain.Tools[3]);
   foreach(var name in new[]{"list_product_categories","list_product_brands"}){Assert.DoesNotContain(name,brain.Tools[0]);Assert.Contains(name,brain.Tools[3]);}
   Assert.Single(view.Events,e=>e.Kind=="tool_completed"&&e.Tool=="search_tools");
   var fresh=await service.CreateAsync();await service.SendAsync(fresh,Guid.NewGuid(),"你好");Assert.DoesNotContain("list_product_brands",brain.Tools[^1]);
  }
 });
 [PostgreSqlFact]public Task Retained_discoveries_are_filtered_again_after_permission_revocation()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new ReplyCheckBrain([FluencyCall("search_tools",new{query="list_product_brands",limit=1}),Final("功能已加载。"),Final("权限已更新。")]);
  var service=new AgentService(new FixedUser(f.User),f.Db,brain);var chat=await service.CreateAsync();await service.SendAsync(chat,Guid.NewGuid(),"查看产品功能");
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='product.view'");await service.SendAsync(chat,Guid.NewGuid(),"继续");
  Assert.Contains("list_product_brands",brain.Tools[1]);Assert.DoesNotContain("list_product_brands",brain.Tools[2]);Assert.All((await service.GetAsync(chat)).Turns,t=>Assert.Equal("ready",t.State));
 });
 [PostgreSqlFact]public Task Approval_continuation_retains_a_loaded_followup_tool_without_searching_again()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new RetentionApprovalBrain();var service=new AgentService(new FixedUser(f.User),f.Db,brain);var chat=await service.CreateAsync();
  await service.SendAsync(chat,Guid.NewGuid(),"新增分类，确认后查看品牌");var proposal=Assert.Single((await service.GetAsync(chat)).Proposals);Assert.True(proposal.ApprovalReady);
  await service.ConfirmAsync(chat,proposal.Id,proposal.Hash);var view=await service.GetAsync(chat);Assert.All(view.Turns,t=>Assert.True(t.State=="ready",t.Error));Assert.Equal("confirmed",Assert.Single(view.Proposals).State);
  Assert.Equal(5,brain.Calls);Assert.Single(view.Events,e=>e.Kind=="tool_completed"&&e.Tool=="search_tools");Assert.Contains(view.Events,e=>e.Kind=="tool_completed"&&e.Tool=="list_product_brands"&&e.Status=="completed");
 });
 sealed class RetentionApprovalBrain:IAgentModel
 {
  public int Calls;
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   if(++Calls==1)return Task.FromResult(FluencyCall("search_tools",new{query="prepare_product_category list_product_brands",limit=2}));
   if(Calls==2)return Task.FromResult(FluencyCall("prepare_product_category",new{name="继承工具测试",parentId=(Guid?)null}));
   if(Calls==3){var receipt=JsonSerializer.SerializeToElement(messages[^1]).GetProperty("content").GetString()!;using var json=JsonDocument.Parse(receipt);return Task.FromResult(FluencyCall("commit_proposal",new{proposalId=json.RootElement.GetProperty("outcome").GetProperty("proposalId").GetGuid(),expectedHash=json.RootElement.GetProperty("proposalHash").GetString()}));}
   if(Calls==4){Assert.Contains(tools,t=>t.Name=="list_product_brands");return Task.FromResult(FluencyCall("list_product_brands",new{}));}
   return Task.FromResult(Final("已保存并查询品牌。"));
  }
 }
 [PostgreSqlFact]public Task Parallel_discoveries_merge_and_group_discovery_respects_shared_permissions()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new ParallelDiscoveryBrain();var service=new AgentService(new FixedUser(f.User),f.Db,brain);
  var chat=await service.CreateAsync();await service.SendAsync(chat,Guid.NewGuid(),"查找两个工具");Assert.Equal("ready",(await service.GetAsync(chat)).Turns.Single().State);Assert.Equal(2,brain.Calls);
  var peer=await GroupUser(f,"discovery-product-only",[new("product.view",DataScope.All)]);await peer.Agent.SetPreferenceAsync("direct");
  var restricted=new ParallelDiscoveryBrain{Restricted=true};service=new AgentService(new FixedUser(f.User),f.Db,restricted);
  var group=await service.CreateGroupAsync(new(Guid.NewGuid(),"工具目录权限",[peer.Id]));await service.SendAsync(group,Guid.NewGuid(),"查找客户记录工具");
  Assert.Equal("ready",(await service.GetAsync(group)).Turns.Single().State);Assert.Equal(2,restricted.Calls);
 });
 sealed class ParallelDiscoveryBrain:IAgentModel
 {
  public int Calls;public bool Restricted;
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   if(++Calls==1)return Task.FromResult(NativeCalls(("search_tools",new{query=Restricted?"prepare_customer_activity":"list_customer_activities",limit=1}),("search_tools",new{query="get_product",limit=1})));
   Assert.Contains(tools,t=>t.Name=="get_product");
   if(Restricted){Assert.DoesNotContain(tools,t=>t.Name.Contains("customer")||t.Name.StartsWith("prepare_",StringComparison.Ordinal)&&t.Name!="prepare_operations");var composition=Assert.Single(tools,t=>t.Name=="prepare_operations");Assert.DoesNotContain(composition.Schema.GetProperty("properties").GetProperty("tool").GetProperty("enum").EnumerateArray(),t=>t.GetString()!.Contains("customer"));var context=JsonSerializer.Serialize(messages);Assert.DoesNotContain("\"name\":\"list_customer_activities\",\"group\"",context);}
   else Assert.Contains(tools,t=>t.Name=="list_customer_activities");
   return Task.FromResult(new AgentModelReply("已核对可用工具。"));
  }
 }
}
