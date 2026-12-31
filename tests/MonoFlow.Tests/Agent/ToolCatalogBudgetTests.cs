using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.AI;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
using Xunit.Abstractions;
namespace MonoFlow.Tests;

// The complete authorized catalog is an inventory, not the payload of every request.
// Keep its growth visible; enforce capacity at the existing request boundary instead.
public sealed class ToolCatalogBudgetTests(ITestOutputHelper output)
{
 static Actor Grant(IEnumerable<string> permissions)=>new(Guid.NewGuid(),Guid.NewGuid(),"test",true,permissions.Select(p=>new Grant(p,DataScope.All)).ToArray());
 static IReadOnlyList<AgentTool> Catalog(bool full)=>AgentService.AvailableTools(Grant(full?PermissionCatalog.All.Select(p=>p.Code):["quotation.view","quotation.write","quotation.amount.read","order.view","order.write","order.amount.read","customer.view","product.view","product.price.read"]),stateActions:full,artifacts:full);
 static AgentTool SearchTool=>(AgentTool)typeof(AgentService).GetField("SearchToolsTool",BindingFlags.NonPublic|BindingFlags.Static)!.GetValue(null)!;
 static AITool Function(AgentTool tool)=>new AgentBusinessFunction(tool,(_,_)=>throw new InvalidOperationException("Only measuring definitions"));
 static AgentTool[] Definitions(ChatOptions options)=>options.Tools!.OfType<AIFunctionDeclaration>().Select(t=>new AgentTool(t.Name,t.Description,t.JsonSchema)).ToArray();
 void Report(string label,IReadOnlyList<AgentTool> tools,int previousKb)
 {
  var size=AgentToolFootprint.Measure(tools);var largest=tools.MaxBy(t=>AgentToolFootprint.Measure([t]).TotalBytes)!;
  output.WriteLine($"{label}: {size.Count} tools; {size.TotalBytes/1024.0:F1} KB (previous inventory baseline {previousKb} KB; change {size.TotalBytes/1024.0-previousKb:+0.0;-0.0;0.0} KB); descriptions {size.DescriptionBytes/1024.0:F1}, schemas {size.SchemaBytes/1024.0:F1}; largest {largest.Name} {AgentToolFootprint.Measure([largest]).TotalBytes/1024.0:F2} KB");
  Assert.NotEmpty(tools);Assert.Equal(tools.Count,tools.Select(t=>t.Name).Distinct().Count());
 }
 [Fact] public void Catalog_inventory_reports_growth_without_limiting_authorized_capabilities()
 {
  Report("Full",Catalog(true),232);Report("Commercial",Catalog(false),80);
 }
 [Fact] public void Large_window_includes_common_queries_and_keeps_other_tools_discoverable()
 {
  var tools=Catalog(true);var counter=new AgentTokenCounter();
  var connection=new ModelConnection{CompanyId=Guid.NewGuid(),VersionId=Guid.NewGuid(),BaseUrl="https://model.invalid",Model="deepseek-v4.1-flash-1214",Ciphertext="test",ContextWindow=128000,ApiFormat=ModelApi.Responses};
  var initial=AgentToolCatalog.InitialTools(tools,[],AgentContextPolicy.ToolRetentionBudget(connection),items=>counter.CountForCompaction(connection,[],items));
  foreach(var name in new[]{"search_customers","search_products","get_product","search_orders","search_shipments"})Assert.Contains(initial,t=>t.Name==name);
  Assert.DoesNotContain(initial,t=>t.Name=="list_work_items");
  Assert.Contains("待办",AgentToolCatalog.Capabilities(tools));
 }
 [Theory][InlineData(false,false)][InlineData(true,false)][InlineData(true,true)]
 public async Task Initial_and_dynamically_loaded_definitions_use_the_actual_request_budget(bool full,bool hasFiles)
 {
  var catalog=Catalog(full);var connection=new ModelConnection{CompanyId=Guid.NewGuid(),VersionId=Guid.NewGuid(),BaseUrl="https://model.invalid",Model="test",Ciphertext="test",ContextWindow=32768};
  var counter=new AgentTokenCounter();var initial=AgentToolCatalog.InitialTools(catalog,[],AgentContextPolicy.ToolRetentionBudget(connection),t=>counter.CountForCompaction(connection,[],t),hasFiles).Append(SearchTool).ToArray();
  Assert.Contains(initial,t=>!AgentToolCatalog.AlwaysAvailable(t.Name));Assert.All(initial.Where(t=>!AgentToolCatalog.AlwaysAvailable(t.Name)),t=>Assert.Equal(AgentToolEffect.Read,t.Effect));
  var options=new ChatOptions{Tools=initial.Select(Function).ToList()};var measurements=new List<AgentContextTiming>();var session=new AgentRequestContext.Session();
  ChatMessage[] input=[new(ChatRole.User,"查询资料并准备草稿")];
  await Check(input);
  // Discovery may add definitions after the initial request. They must be measured again.
  var requested=new[]{"search_products","prepare_order"};var discovered=catalog.Where(t=>requested.Contains(t.Name)).ToArray();Assert.Equal(2,discovered.Length);
  options.Tools=options.Tools.Concat(discovered.Select(Function)).DistinctBy(t=>t.Name).ToList();
  input=[..input,new(ChatRole.Assistant,[new FunctionCallContent("load","search_tools",new Dictionary<string,object?>())]),new(ChatRole.Tool,[new FunctionResultContent("load",JsonSerializer.Serialize(new{loaded=true,items=requested.Select(name=>new{name})}))])];
  await Check(input);Assert.All(requested,n=>Assert.Contains(options.Tools,t=>t.Name==n));
  // A long run may accumulate old definitions; reuse the same pruning and context policy.
  options.Tools=options.Tools.Concat(catalog.Select(Function)).DistinctBy(t=>t.Name).ToList();
  await Check(input);Assert.True(options.Tools.Count<catalog.Count);Assert.All(requested,n=>Assert.Contains(options.Tools,t=>t.Name==n));
  async Task Check(ChatMessage[] messages)
  {
   var sent=await AgentRequestContext.PrepareAsync(messages,options,connection,counter,null,default,session,report:measurements.Add,includeToolAvailability:true);
   Assert.Contains(options.Tools,t=>t.Name=="search_tools");
   var actual=Definitions(options);var measured=measurements.Last();var footprint=AgentToolFootprint.Measure(actual);
   Assert.Equal(actual.Length,measured.ToolCount);Assert.Equal(footprint.TotalBytes,measured.ToolDefinitionBytes);Assert.True(measured.ToolEstimatedTokens>0);
   Assert.True(counter.Count(connection,AgentMessages.ToProvider(sent),actual)<AgentContextPolicy.RequestLimit(connection));
   output.WriteLine($"Actual request: {measured.ToolCount} tools; {measured.ToolDefinitionBytes/1024.0:F1} KB; tool estimate {measured.ToolEstimatedTokens}; total estimate {measured.AfterTokens}/{measured.InputLimit}");
  }
 }
}
