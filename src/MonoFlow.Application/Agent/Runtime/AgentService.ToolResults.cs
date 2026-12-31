using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed class AgentToolResult
{
 // 记忆和跨会话回忆须按当前授权重新查询。历史仅保留调用名称和轮次用于统计。
 public static IReadOnlyList<string> MemoryTools {get;}=[
  "search_memory","save_memory","update_memory","forget_memory","search_company_memory",
  "search_past_conversations","read_past_conversation"];
 // 历史回读只供当前轮使用，避免把检索结果再次当成历史证据。
 public static IReadOnlyList<string> TransientTools {get;}=[..MemoryTools,"search_conversation_history","read_conversation_message"];
 public Guid TurnId{get;set;}public int Round{get;set;}public string Tool{get;set;}="";
 public string Arguments{get;set;}="{}";public string Result{get;set;}="";public string OutlineJson{get;set;}="{}";public DateTime ObservedAt{get;set;}
}
public sealed record AgentToolResultMatch(Guid TurnId,int Round,string Tool,string Excerpt);
public partial interface IWorkspace
{
 Task AppendAgentToolResultAsync(Actor actor,AgentToolResult result);
 Task<IReadOnlyList<AgentToolResult>> AgentToolResultsAsync(Actor actor,Guid turn,bool includeResults=false,int? round=null);
 Task<IReadOnlyList<AgentToolResultMatch>> SearchAgentToolResultsAsync(Actor actor,IReadOnlyList<Guid> turns,string query,int offset,int limit);
}
public sealed partial class AgentService
{
 static int ReadPageOffset(JsonElement args)
 {
  var offset=args.TryGetProperty("offset",out var value)?ReadInteger(value,"$.offset"):0;
  if(offset is <0 or >=20)throw new ToolArgumentsException("$.offset",expected:"0～19 的页内位置，续读使用 next 返回的值");
  return (int)offset;
 }
 // 业务回执先落库，记忆原文只供当前轮使用。
 async Task RememberToolResult(Guid conversation,Guid turn,int round,AgentCall call,string result,AgentProgressEvent? sources)
 {
  var receipt=new AgentToolResult{TurnId=turn,Round=round,Tool=call.Name,Result="{}"};
  if(!AgentToolResult.TransientTools.Contains(call.Name)){
   receipt.Arguments=call.Arguments;
   receipt.Result=result;
   receipt.OutlineJson=ToolResultOutline(call.Name,result,sources);
  }
  await run.AgentWrite(async(db,a)=>{await Running(db,a,conversation,turn);await db.AppendAgentToolResultAsync(a,receipt);return true;});
 }
 static string ToolResultOutline(string tool,string result,AgentProgressEvent? sources)
 {
  using var json=JsonDocument.Parse(result);var root=json.RootElement;
  object? Field(string name)=>root.ValueKind==JsonValueKind.Object&&root.TryGetProperty(name,out var value)?value.Clone():null;
  return JsonSerializer.Serialize(new{summary=sources is null?null:AgentProgressSummaries.FromResult(tool,result),status=Field("status"),reason=Field("reason"),total=Field("total"),page=Field("page"),hasMore=Field("hasMore"),next=Field("next"),nextOffset=Field("nextOffset"),sources=sources is null?null:new{sources.Products,sources.Customers,sources.Documents,sources.Files,sources.Knowledge,sources.KnowledgeDocuments,sources.Outputs,sources.Templates}},ContextJson);
 }
 static bool ReusableQuery(string tool)=>tool is "search_customers" or "list_customers" or "get_customer" or "search_products" or "list_products" or "get_product" or "get_products" or "search_sales_skus" or "list_product_categories";
}
