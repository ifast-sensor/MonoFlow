using System.Text.Json;
using Dapper;
using Microsoft.Extensions.AI;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 static AgentModelReply NativeCalls(params (string Tool,object Arguments)[] calls)=>new(""){Calls=calls.Select((c,i)=>new AgentCall(Guid.NewGuid().ToString("N"),c.Tool,JsonSerializer.Serialize(c.Arguments))).ToArray()};
 [Fact]public void Tool_definitions_are_stable_without_caching_actor_permissions()
 {
  var full=new Actor(Guid.NewGuid(),Guid.NewGuid(),"fixture",true,PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToArray());
  var first=AgentService.AvailableTools(full);var second=AgentService.AvailableTools(full);Assert.Same(first.Single(t=>t.Name=="get_product"),second.Single(t=>t.Name=="get_product"));
  Assert.DoesNotContain(AgentService.AvailableTools(full with{Grants=[]}),t=>t.Name=="get_product");Assert.DoesNotContain(first,t=>t.Name is "run_tools" or "finish_reply");Assert.Contains(first,t=>t.Name=="commit_proposal");
 }
 // Field-specific null semantics and proposal control meanings remain in the published contract.
 [Fact]public void Published_definitions_state_the_null_and_proposal_control_contracts()
 {
  var full=new Actor(Guid.NewGuid(),Guid.NewGuid(),"fixture",true,PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToArray());
  var knowledge=Assert.Single(AgentService.AvailableTools(full),t=>t.Name=="search_knowledge");
  Assert.Contains("productId",knowledge.Schema.GetProperty("required").EnumerateArray().Select(x=>x.GetString()));
  Assert.DoesNotContain("不传则",knowledge.Description);Assert.Contains("productId=null",knowledge.Description);
  var productId=knowledge.Schema.GetProperty("properties").GetProperty("productId");
  Assert.Contains("空字符串无效",productId.GetProperty("description").GetString());Assert.Contains("完整 UUID",productId.GetProperty("description").GetString());
  var quotation=Assert.Single(AgentService.AvailableTools(full),t=>t.Name=="prepare_quotation");var properties=quotation.Schema.GetProperty("properties");
  Assert.True(properties.TryGetProperty("contact",out var contact));Assert.Contains("不能传 null",contact.GetProperty("description").GetString());
  Assert.Contains("子项",properties.GetProperty("expectedHash").GetProperty("description").GetString());Assert.Contains("父级",properties.GetProperty("expectedHash").GetProperty("description").GetString());
  var line=properties.GetProperty("lines").GetProperty("items").GetProperty("properties");
  Assert.Contains("明细行",line.GetProperty("deliveryDate").GetProperty("description").GetString());Assert.False(properties.TryGetProperty("deliveryDate",out _));
  var operations=Assert.Single(AgentService.AvailableTools(full),t=>t.Name=="prepare_operations");
  Assert.Contains("子项不提交 expectedHash",operations.Description);
  Assert.Contains("替换与追加",operations.Schema.GetProperty("properties").GetProperty("steps").GetProperty("items").GetProperty("properties").GetProperty("arguments").GetProperty("description").GetString());
 }
 [Fact]public void Proposal_controls_follow_tool_metadata_not_name_prefix()
 {
  var full=new Actor(Guid.NewGuid(),Guid.NewGuid(),"fixture",true,PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToArray());
  var tools=AgentService.AvailableTools(full,stateActions:true,artifacts:true);
  var quotation=Assert.Single(tools,t=>t.Name=="prepare_quotation");Assert.Equal(AgentToolEffect.Prepare,quotation.Effect);Assert.True(quotation.SupportsRevision);Assert.False(quotation.Batchable);
  var operations=Assert.Single(tools,t=>t.Name=="prepare_operations");Assert.True(operations.SupportsRevision);Assert.True(operations.Batchable);Assert.True(operations.Schema.GetProperty("properties").TryGetProperty("expectedHash",out _));
  var pdf=Assert.Single(tools,t=>t.Name=="edit_pdf");Assert.Equal(AgentToolEffect.AuxiliaryWrite,pdf.Effect);Assert.False(pdf.SupportsRevision);Assert.False(pdf.Batchable);
  Assert.All(tools.Where(t=>t.Effect==AgentToolEffect.Prepare),t=>Assert.True(t.SupportsRevision));
  Assert.DoesNotContain(tools,t=>t.Name.StartsWith("prepare_",StringComparison.Ordinal)&&t.Effect!=AgentToolEffect.Prepare);
  Assert.DoesNotContain(tools,t=>t.Name.StartsWith("edit_",StringComparison.Ordinal)&&t.Effect!=AgentToolEffect.AuxiliaryWrite);
 }
 [Fact]public void Business_functions_expose_policy_metadata_to_maf()
 {
  var proposal=new AgentTool("prepare_quotation","",default){Effect=AgentToolEffect.Prepare};
  var operations=new AgentTool("prepare_operations","",default){Effect=AgentToolEffect.Prepare,Batchable=true};
  var function=new AgentBusinessFunction(proposal,(_,_)=>ValueTask.FromResult<object?>(null));
  var batch=new AgentBusinessFunction(operations,(_,_)=>ValueTask.FromResult<object?>(null));
  Assert.Equal("Prepare",function.AdditionalProperties![AgentToolMetadata.Effect]);
  Assert.Equal(true,function.AdditionalProperties[AgentToolMetadata.SupportsRevision]);
  Assert.Equal(false,function.AdditionalProperties[AgentToolMetadata.Batchable]);
  Assert.Equal(true,batch.AdditionalProperties![AgentToolMetadata.Batchable]);
 }
 [PostgreSqlFact]public Task Native_parallel_reads_are_bounded_and_every_result_is_persisted()=>DbUpMigrationTests.InAgentDatabase(async cs=>{  await using var f=await Setup(cs);var embedding=new ConcurrentEmbedding();var calls=Enumerable.Range(0,8).Select(i=>("search_products",(object)new{search="bounded-"+i})).ToArray();
  var brain=new ReplyCheckBrain([NativeCalls(calls),Final("八项查询已完成。")]);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),embedding);var chat=await agent.CreateAsync();var turn=Guid.NewGuid();await agent.SendAsync(chat,turn,"查询");
  Assert.Equal("ready",(await agent.GetAsync(chat)).Turns.Single().State);Assert.Equal(3,embedding.Maximum);Assert.Equal(8,embedding.Calls);Assert.Equal(8,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_tool_results WHERE turn_id=@turn AND tool='search_products'",new{turn}));
  Assert.Equal(8,brain.Requests[1].Count(m=>m.GetProperty("role").GetString()=="tool"));
 });
 [PostgreSqlFact]public Task Native_parallel_queries_merge_references_before_preparing_approval()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var embedding=new ConcurrentEmbedding();var brain=new ReplyCheckBrain([
   NativeCalls(("search_customers",new{search="AGENT-C"}),("search_products",new{search="AGENT-P"})),
   ReadCall("prepare_quotation",new{customerCode="AGENT-C",date=BusinessDate.Today,validUntil=BusinessDate.Today.AddDays(30),terms="",discountReason="",negotiatedGross=(decimal?)null,lines=new[]{new{productCode="AGENT-P",quantity=1,unitPrice=(decimal?)null,discountPercent=0,taxRate=13,deliveryDate=(DateOnly?)null}}}),Final("已准备，请确认。")]);
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),embedding);var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备报价");var view=await agent.GetAsync(chat);
  Assert.Equal("ready",view.Turns.Single().State);Assert.Equal(2,embedding.Maximum);Assert.True(Assert.Single(view.Proposals).ApprovalReady);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  Assert.Contains(view.Events.SelectMany(e=>e.Products),p=>p.Id==f.Product);Assert.Contains(view.Events.SelectMany(e=>e.Customers),p=>p.Id==f.Customer);
 });
 [PostgreSqlFact]public Task Model_selects_serial_calls_by_waiting_for_previous_result()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var embedding=new ConcurrentEmbedding();var brain=new ReplyCheckBrain([ReadCall("search_products",new{search="AGENT-P"}),ReadCall("search_products",new{search="测试"}),Final("已逐项查询。")]);
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),embedding);var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"逐项核对");Assert.Equal("ready",(await agent.GetAsync(chat)).Turns.Single().State);Assert.Equal(1,embedding.Maximum);Assert.Equal(2,embedding.Calls);
  Assert.Single(brain.Requests[1],m=>m.GetProperty("role").GetString()=="tool");
 });
 [PostgreSqlFact]public Task Native_parallel_timeout_keeps_successful_results_for_model_decision()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await SetRequestLimit(f,10);var brain=new ReplyCheckBrain([NativeCalls(("search_products",new{search="timeout"}),("list_product_categories",new{})),Final("型号查询超时，分类已取得。")]);
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),new ConcurrentEmbedding());var chat=await agent.CreateAsync();var turn=Guid.NewGuid();await agent.SendAsync(chat,turn,"查询");var view=await agent.GetAsync(chat);Assert.Equal("ready",view.Turns.Single().State);
  var rows=(await f.Sql.QueryAsync<AgentToolResult>("SELECT tool,result FROM agent_tool_results WHERE turn_id=@turn AND tool<>'search_tools'",new{turn})).ToArray();Assert.Equal(2,rows.Length);Assert.Equal("timeout",JsonDocument.Parse(rows.Single(r=>r.Tool=="search_products").Result).RootElement.GetProperty("status").GetString());Assert.Contains(view.Events,e=>e.Kind=="tool_completed"&&e.Tool=="list_product_categories"&&e.Status=="completed");
 });
 [PostgreSqlFact]public Task Native_parallel_results_do_not_leak_revoked_business_access()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var embedding=new ConcurrentEmbedding{During=()=>f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='product.view'")};var brain=new ReplyCheckBrain([NativeCalls(("search_products",new{search="AGENT-P"}),("usage_help",new{})),Final("权限已变化，未取得产品。")]);
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),embedding);var chat=await agent.CreateAsync();var turn=Guid.NewGuid();await agent.SendAsync(chat,turn,"查询");var view=await agent.GetAsync(chat);Assert.Empty(view.Events.SelectMany(e=>e.Products));Assert.Empty(view.Proposals);
  var receipt=await f.Sql.ExecuteScalarAsync<string>("SELECT result FROM agent_tool_results WHERE turn_id=@turn AND tool='search_products'",new{turn});Assert.Equal("blocked",JsonDocument.Parse(receipt!).RootElement.GetProperty("status").GetString());Assert.DoesNotContain(f.Product.ToString(),receipt);
 });
 [PostgreSqlFact]public Task Large_lists_return_complete_rows_with_continuation_and_persisted_receipts()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);for(var i=0;i<7;i++)await f.Workspace.SaveProductAsync(new(){CategoryId=p.CategoryId,Code="LARGE-"+i,Name="长说明型号 "+i,Description=new string('资',1800)});
  var brain=new ReplyCheckBrain([new("",new("list","list_products","{\"search\":\"\",\"status\":\"all\",\"page\":1}")),Final("目录有八项，当前仅展示部分。")]);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();var turn=Guid.NewGuid();await agent.SendAsync(chat,turn,"查看目录");
  using var projected=JsonDocument.Parse(Content(brain.Requests[1][^1]));var result=projected.RootElement;AssertUncutCatalogResult(result);Assert.InRange(result.GetProperty("items").GetArrayLength(),1,7);Assert.Equal(8,result.GetProperty("total").GetInt64());Assert.True(result.GetProperty("hasMore").GetBoolean());Assert.Equal(result.GetProperty("returnedCount").GetInt32(),result.GetProperty("next").GetProperty("offset").GetInt32());
  using var full=JsonDocument.Parse((await f.Sql.ExecuteScalarAsync<string>("SELECT result FROM agent_tool_results WHERE turn_id=@turn AND tool='list_products'",new{turn}))!);Assert.Equal(result.GetProperty("items").GetRawText(),full.RootElement.GetProperty("items").GetRawText());Assert.Contains("readback",Content(brain.Requests[1][^1]));
 });
 [PostgreSqlFact]public Task Batch_full_product_read_removes_stale_deleted_specification_versions()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);var sku=Cable(product.Id);await f.Workspace.SaveSpecificationsAsync(product.Id,product.Version,[sku]);
  var brain=new ReplyCheckBrain([new("",new("catalog","list_products","{\"search\":\"\",\"status\":\"all\",\"page\":1}")),new("",new("detail","get_product",JsonSerializer.Serialize(new{id=f.Product}))),Final("已读取。"),NativeCalls(("get_product",new{id=f.Product})),Final("已重新读取。")]);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"读取");
  product=await f.Workspace.ProductAsync(product.Id);sku=(await f.Workspace.SpecificationsAsync(product.Id)).Single(s=>s.Id==sku.Id);await f.Workspace.DeleteSpecificationAsync(product.Id,product.Version,sku.Id,sku.Version);await agent.SendAsync(chat,Guid.NewGuid(),"重新读取");
  var guard=JsonSerializer.Deserialize<AgentGuard>((await agent.GetAsync(chat)).Conversation.GuardJson)!;Assert.DoesNotContain($"specification/{product.Id}/{sku.Id}",guard.MasterEdits.Keys);Assert.Equal((await f.Workspace.ProductAsync(product.Id)).Version,guard.MasterEdits["product/"+product.Id]);
 });
 [PostgreSqlFact]public Task Unrelated_child_cannot_overwrite_a_fresh_sku_reference_with_its_baseline()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var sku=(await f.Workspace.SpecificationsAsync(f.Product)).Single(s=>s.IsDefault);var brain=new ReplyCheckBrain([
   NativeCalls(("search_sales_skus",new{search="AGENT-P",page=1}),("search_customers",new{search="AGENT-C"})),
   NativeCalls(("search_sales_skus",new{search="AGENT-P",page=1}),("usage_help",new{})),
   new("",new("prepare","prepare_quotation",JsonSerializer.Serialize(new{customerCode="AGENT-C",date=BusinessDate.Today,validUntil=BusinessDate.Today.AddDays(30),terms="",discountReason="",negotiatedGross=(decimal?)null,lines=new[]{new{skuCode=sku.Code,quantity=1,unitPrice=(decimal?)null,discountPercent=0,taxRate=13,deliveryDate=(DateOnly?)null}}}))),Final("已按新版本准备，待确认。")]);
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备",progress:async e=>{
   if(e.Round==1&&e.Kind=="tool_completed"&&e.Tool=="search_sales_skus"&&e.Tool=="search_sales_skus"){var p=await f.Workspace.ProductAsync(f.Product);sku.Name="当前规格版本";await f.Workspace.SaveSpecificationsAsync(p.Id,p.Version,[sku]);}
  });var view=await agent.GetAsync(chat);Assert.Equal("ready",view.Turns.Single().State);Assert.Equal("pending",Assert.Single(view.Proposals).State);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 sealed class ConcurrentEmbedding:IKnowledgeEmbedding
 {
  public EmbeddingProfile Profile{get;}=new("optimization-fixture","test","fixture","test");public EmbeddingRuntimeState State=>new("ready",Profile.Id,512,"");
  int active,maximum,calls;public int Maximum=>maximum;public int Calls=>calls;public Func<Task>? During;
  public async Task<float[]> EncodeAsync(string text,bool query,CancellationToken token=default){Interlocked.Increment(ref calls);var current=Interlocked.Increment(ref active);int old;do{old=maximum;if(current<=old)break;}while(Interlocked.CompareExchange(ref maximum,current,old)!=old);
   try{if(During is not null)await During();if(text=="timeout")await Task.Delay(Timeout.InfiniteTimeSpan,token);await Task.Delay(150,token);var vector=new float[512];vector[0]=1;return vector;}finally{Interlocked.Decrement(ref active);}
  }
 }
}
