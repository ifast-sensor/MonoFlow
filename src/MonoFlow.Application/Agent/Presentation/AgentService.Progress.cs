using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class AgentService
{
 // Source identities come only from successful authorized results, never from model prose.
 static AgentProgressEvent ProjectSources(Guid turn,int sequence,int round,string tool,string result)
 {
  using var json=JsonDocument.Parse(result);var root=json.RootElement;
  if(tool=="run_tools"&&root.TryGetProperty("items",out var batch)){
   var children=batch.EnumerateArray().Where(x=>x.GetProperty("status").GetString()=="completed").Select(x=>ProjectSources(turn,sequence,round,x.GetProperty("tool").GetString()!,x.GetProperty("result").GetRawText())).ToArray();
   return new(turn,sequence,round,"sources",tool,"本轮查询依据","completed"){Customers=children.SelectMany(c=>c.Customers).Distinct().ToArray(),Products=children.SelectMany(c=>c.Products).Distinct().ToArray(),Documents=children.SelectMany(c=>c.Documents).Distinct().ToArray(),Files=children.SelectMany(c=>c.Files).Distinct().ToArray(),GeneratedFiles=children.SelectMany(c=>c.GeneratedFiles).Distinct().ToArray(),Knowledge=children.SelectMany(c=>c.Knowledge).Distinct().ToArray(),KnowledgeDocuments=children.SelectMany(c=>c.KnowledgeDocuments).Distinct().ToArray()};
  }
var files=new List<AgentFileReference>();var generated=new List<AgentGeneratedFileReference>();var knowledge=new List<KnowledgeReference>();var products=new List<AgentProductReference>();var documents=new List<AgentDocumentReference>();var customers=new List<AgentProductReference>();var knowledgeDocuments=new List<AgentKnowledgeDocumentReference>();
  if((tool is "edit_pdf" or "edit_word" or "edit_excel" or "optimize_image")&&root.TryGetProperty("status",out var editStatus)&&editStatus.GetString()=="completed"&&root.TryGetProperty("file",out var edited))
   generated.Add(new(edited.GetProperty("id").GetGuid(),edited.GetProperty("name").GetString()!,tool=="optimize_image"?Path.GetExtension(edited.GetProperty("name").GetString()!)[1..]:tool[5..],edited.GetProperty("size").GetInt64()));
  if((tool is "read_conversation_file" or "inspect_conversation_page")&&root.TryGetProperty("sections",out var sections)){var source=root.GetProperty("source");files.Add(new(source.GetProperty("id").GetGuid(),source.GetProperty("name").GetString()!,source.GetProperty("sha256").GetString()!,sections.EnumerateArray().Select(s=>s.GetProperty("location").GetString()!).ToArray()){TotalPages=tool=="read_conversation_file"&&root.TryGetProperty("totalPages",out var total)&&total.ValueKind==JsonValueKind.Number?total.GetInt32():null,ReadPages=root.TryGetProperty("readPages",out var read)&&read.ValueKind==JsonValueKind.Number?read.GetInt32():null,IsComplete=root.TryGetProperty("isComplete",out var complete)?complete.GetBoolean():null,ReviewPages=root.TryGetProperty("reviewPages",out var review)?review.Deserialize<int[]>()??[]:[]});}
  if(tool=="search_knowledge")foreach(var item in root.GetProperty("items").EnumerateArray())
   knowledge.Add(new(item.GetProperty("id").GetGuid(),item.GetProperty("versionId").GetGuid(),item.GetProperty("source").GetString()!,item.GetProperty("revision").GetInt32(),item.GetProperty("location").GetString()!,item.GetProperty("sha256").GetString()!));
  var observed=root.TryGetProperty("observedAt",out var time)?time.GetDateTime():DateTime.UtcNow;
  void Product(JsonElement p)=>products.Add(new(p.GetProperty("id").GetGuid(),p.GetProperty("code").GetString()!,p.GetProperty("name").GetString()!,p.GetProperty("version").GetInt64(),observed));
  if(tool is "list_products" or "search_products")foreach(var p in root.GetProperty("items").EnumerateArray())Product(p);
  if(tool=="search_sales_skus")foreach(var s in root.GetProperty("items").EnumerateArray())products.Add(new(s.GetProperty("productId").GetGuid(),s.GetProperty("productCode").GetString()!,s.GetProperty("productName").GetString()!,s.GetProperty("productVersion").GetInt64(),observed));
  if(tool is "list_customers" or "search_customers")foreach(var customer in root.GetProperty("items").EnumerateArray())customers.Add(new(customer.GetProperty("id").GetGuid(),customer.GetProperty("code").GetString()!,customer.GetProperty("name").GetString()!,customer.TryGetProperty("version",out var customerVersion)?customerVersion.GetInt64():0,observed));
  if(tool=="get_customer")customers.Add(new(root.GetProperty("id").GetGuid(),root.GetProperty("code").GetString()!,root.GetProperty("name").GetString()!,root.GetProperty("version").GetInt64(),observed));
  if(tool=="list_knowledge_documents")foreach(var document in root.GetProperty("items").EnumerateArray())knowledgeDocuments.Add(new(document.GetProperty("id").GetGuid(),document.GetProperty("title").GetString()!,document.GetProperty("version").GetInt64()));
  if(tool=="get_product")Product(root.GetProperty("product"));
  if(tool=="get_products")foreach(var item in root.GetProperty("items").EnumerateArray())Product(item.GetProperty("product"));
  if(IsDocumentTool(tool))
  {
   var kind=root.GetProperty("kind").GetString()!;
   void Document(JsonElement d)=>documents.Add(new(kind,d.GetProperty("id").GetGuid(),d.GetProperty("number").GetString()!,d.TryGetProperty("amountVisible",out var amount)&&amount.GetBoolean()));
   if(root.TryGetProperty("items",out var items))foreach(var d in items.EnumerateArray())Document(d);
   else if(root.TryGetProperty("detail",out var detail))Document(detail.GetProperty("summary"));
  }
  var outputs=new List<AgentOutputReference>();if(tool=="generate_document_output"&&root.TryGetProperty("output",out var output))outputs.Add(new(output.GetProperty("id").GetGuid(),output.GetProperty("number").GetString()!,output.GetProperty("format").GetString()!,output.GetProperty("state").GetString()!,output.GetProperty("sourceVersion").GetInt64()));
  var artifacts=new List<AgentArtifactReference>();if(tool=="render_artifact"&&root.TryGetProperty("artifact",out var artifact))artifacts.Add(new(artifact.GetProperty("id").GetGuid(),artifact.GetProperty("title").GetString()!,artifact.GetProperty("layout").GetString()!,artifact.GetProperty("format").GetString()!,artifact.GetProperty("size").GetInt64()));
  var templateRefs=new List<AgentTemplateReference>();if((tool is "import_print_template" or "analyze_print_template" or "read_template_status" or "generate_template_trials" or "revise_print_template")&&root.TryGetProperty("template",out var template))templateRefs.Add(new(template.GetProperty("id").GetGuid(),template.GetProperty("kind").GetString()!,template.GetProperty("name").GetString()!,template.GetProperty("version").GetInt64(),template.GetProperty("revision").GetInt32(),template.GetProperty("state").GetString()!));
  return new(turn,sequence,round,"sources",tool,"本轮查询依据","completed"){Templates=templateRefs,Customers=customers,KnowledgeDocuments=knowledgeDocuments,Outputs=outputs,Artifacts=artifacts,Files=files,GeneratedFiles=generated,Knowledge=knowledge,Products=products,Documents=documents,CreatedAt=observed};
 }
 // 进度写入只核对回合仍存活；完整鉴权在轮次起点、工具调用、租约续期和收尾完成。
 // 一批事件一条 INSERT：小易一轮可产生上千行，逐行事务会把每行都变成一次公司级写入排队。
 async Task PersistProgress(Guid conversation,IReadOnlyList<AgentProgressEvent> items)
 {
  try
  {
   await run.AgentWrite(async(db,a)=>{if(!await db.AgentTurnRunningAsync(a,conversation,items[0].TurnId))throw new RuleViolation("回合已结束或超时，请刷新。");await db.AppendAgentEventsAsync(a,items);return true;});
  }
  catch(RuleViolation ex) when(ex.Code is "data_conflict" or "maintenance_busy")
  {
   // 进度是诊断记录；最终答复、回执和提案会单独落库，不能因为一批进度没写进去终止业务回合。
   Console.Error.WriteLine($"[agent-progress] dropped {items.Count} events turn={items[0].TurnId} code={ex.Code}");
  }
 }
}
