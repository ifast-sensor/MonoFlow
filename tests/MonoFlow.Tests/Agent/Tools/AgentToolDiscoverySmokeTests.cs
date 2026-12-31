using System.Diagnostics;
using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 // Real embeddings, MAF loading, business services and PostgreSQL; only model decisions are scripted.
 [BusinessModelFact] public Task Semantic_discovery_loads_and_executes_multiple_business_domains() => DbUpMigrationTests.InAgentDatabase(async cs =>
 {
  await using var f=await Setup(cs);var ids=await QueryDocumentsFixture(f);
  await using var embedding=new LocalKnowledgeEmbedding(Environment.GetEnvironmentVariable("MONOFLOW_TEST_BUSINESS_MODEL"));
  var catalog=new AgentToolCatalog(embedding);var watch=Stopwatch.StartNew();await catalog.WarmAsync();
  Console.WriteLine($"Tool catalog warm-up: {watch.ElapsedMilliseconds} ms");
  var current=new FixedUser(f.User);
  var templates=new TemplateService(current,f.Db,new OfficeTemplateInspector(),new ChatTemplateAnalyzer());
  var operations=new SystemOperationsService(current,f.Db);
  DiscoveryStep S(string query,string tool,object args,string? contains=null)=>new(query,tool,args,contains);
  DiscoveryStep[][] flows=
  [
   [S("按名字或编号找客户","search_customers",new{search="AGENT-C"},"AGENT-C"),
    S("把刚才跟客户电话里谈的事情记下来","prepare_customer_activity",new{customerId=f.Customer,occurredOn=BusinessDate.Today,channel="phone",contactName="张工",title="烟测沟通",body="客户询问仪器参数，约定发送资料",nextStep="发送资料",followUpOn=BusinessDate.Today.AddDays(1)},"prepared")],
   [S("查看客户以前的沟通记录","list_customer_activities",new{},"烟测沟通"),
    S("哪些客户该联系了","check_customer_follow_up",new{},"AGENT-C")],
   [S("按型号查找产品","search_products",new{search="AGENT-P"},"AGENT-P"),
    S("查看型号的规格参数和默认SKU","get_product",new{id=f.Product,sections=new[]{"parameters","specifications"}},"AGENT-P"),
    S("查询销售SKU和对应价目","search_sales_skus",new{search="AGENT-P",page=1},"AGENT-P")],
   [S("有哪些产品分类","list_product_categories",new{},"仪器"),
    S("查看厂商品牌目录","list_product_brands",new{})],
   [S("查找最近的报价单","search_quotations",new{search="",page=1},ids.Quote.ToString()),
    S("读取报价单详细内容","get_quotation",new{id=ids.Quote},"商务秘密条款")],
   [S("按单号或客户找订单","search_orders",new{search="",page=1},ids.Order.ToString()),
    S("查看订单明细和剩余待发数量","get_order",new{id=ids.Order},"remainingQuantity"),
    S("查看订单交付经办人和交付任务","get_order_delivery",new{orderId=ids.Order})],
   [S("查找销售合同","search_contracts",new{search="",page=1},ids.Contract.ToString()),
    S("读取合同详情和付款计划","get_contract",new{id=ids.Contract},"合同秘密条款")],
   [S("查找发货单","search_shipments",new{search="",page=1},ids.Shipment.ToString()),
    S("读取发货单详情和物流信息","get_shipment",new{id=ids.Shipment},"lines")],
   [S("看看借出去还没归还的设备","search_loans",new{status="open",page=1})],
   [S("浏览知识库里的资料清单","list_knowledge_documents",new{search="",page=1,productId=(Guid?)null})],
   [S("查找内部同事","search_people",new{search="admin"},"管理员"),
    S("列出我的商务待办","list_work_items",new{mine=true,status="all",page=1}),
    S("看看我的未读通知","list_inbox",new{section="notifications"})],
   [S("查看当前聊天上传的文件","list_conversation_files",new{})],
   [S("看看我设置过的定时任务","list_automation_tasks",new{page=1,taskId=(Guid?)null,runs=false})],
   [S("看看现在有哪些报价打印模板","list_print_templates",new{kind="quotation",search="",page=1})],
   [S("最近一次数据库备份是什么时候","get_backup_status",new{}),
    S("查看系统任务队列和资源使用状态","get_system_status",new{})]
  ];
  var failures=new List<string>();var executed=0;
  foreach(var steps in flows)
  {
   var brain=new DiscoverySmokeBrain(steps);var agent=new AgentService(current,f.Db,brain,toolCatalog:catalog,templates:templates,operations:operations);
   var chat=await agent.CreateAsync();watch.Restart();await agent.SendAsync(chat,Guid.NewGuid(),string.Join("；",steps.Select(s=>s.Query)));
   var view=await agent.GetAsync(chat);
   if(view.Turns.Single().State!="ready"||brain.Error is not null||brain.Completed!=steps.Length){failures.Add(string.Join(" / ",steps.Select(s=>s.Tool))+": "+brain.Error+"; state="+view.Turns.Single().State+"; completed="+brain.Completed);continue;}
   if(steps.Any(s=>s.Tool=="prepare_customer_activity"))
   {
    var proposal=Assert.Single(view.Proposals);Assert.Equal("pending",proposal.State);
    Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customer_activities"));
    await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
    Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customer_activities"));
   }
   else Assert.Empty(view.Proposals);
   executed+=brain.Completed;Console.WriteLine($"PASS {string.Join(", ",steps.Select(s=>s.Tool))}: {watch.ElapsedMilliseconds} ms; initial tools={brain.InitialTools}");
  }
  Assert.True(failures.Count==0,string.Join("\n",failures));Assert.Equal(flows.Sum(s=>s.Length),executed);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM shipments"));
 });

 sealed record DiscoveryStep(string Query,string Tool,object Arguments,string? Contains);
 sealed class DiscoverySmokeBrain(DiscoveryStep[] steps):IAgentModel
 {
  int phase,calls;public int Completed,InitialTools;public string? Error;
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   try
   {
    AgentModelReply Call(string tool,object args)=>new("",new("smoke-"+(++calls),tool,JsonSerializer.Serialize(args)));
    JsonElement Receipt(){var last=messages.Select(m=>JsonSerializer.SerializeToElement(m)).Last(m=>m.GetProperty("role").GetString()=="tool");return JsonSerializer.Deserialize<JsonElement>(last.GetProperty("content").GetString()!);}
    if(calls==0){InitialTools=tools.Count;Assert.Contains(tools,t=>t.Name=="search_tools");Assert.All(tools.Where(t=>!AgentToolCatalog.AlwaysAvailable(t.Name)),t=>Assert.Contains(t.Name,new[]{"search_customers","search_products","get_product","search_orders","search_shipments"}));}
    if(phase==2)
    {
     var receipt=Receipt();Assert.False(receipt.TryGetProperty("error",out _),receipt.ToString());
     if(receipt.TryGetProperty("status",out var status))Assert.DoesNotContain(status.GetString(),new[]{"needs_input","blocked","invalid_arguments","failed"});
     if(steps[Completed].Contains is {} expected)Assert.Contains(expected,receipt.ToString());
     Completed++;phase=0;
     if(status.ValueKind==JsonValueKind.String&&status.GetString()=="prepared")return Task.FromResult(Call("commit_proposal",new{proposalId=receipt.GetProperty("outcome").GetProperty("proposalId"),expectedHash=receipt.GetProperty("proposalHash")}));
    }
    if(Completed==steps.Length)return Task.FromResult(new AgentModelReply("已依据实际结果完成核对。"));
    var step=steps[Completed];
    if(phase==0){phase=1;return Task.FromResult(Call("search_tools",new{query=step.Query,limit=5}));}
    var found=Receipt();Assert.Equal("hybrid",found.GetProperty("mode").GetString());Assert.True(found.GetProperty("loaded").GetBoolean());
    Assert.True(found.GetProperty("items").EnumerateArray().Any(t=>t.GetProperty("name").GetString()==step.Tool),step.Query+": "+found);
    var definition=Assert.Single(tools,t=>t.Name==step.Tool);Assert.True(definition.Schema.TryGetProperty("properties",out var properties));
    foreach(var arg in JsonSerializer.SerializeToElement(step.Arguments).EnumerateObject())Assert.True(properties.TryGetProperty(arg.Name,out _),step.Tool+" missing parameter "+arg.Name);
    phase=2;return Task.FromResult(Call(step.Tool,step.Arguments));
   }
   catch(Exception ex){Error=ex.Message;throw;}
  }
 }
}
