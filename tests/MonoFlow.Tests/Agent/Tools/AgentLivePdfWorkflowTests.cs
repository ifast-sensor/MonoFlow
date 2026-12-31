using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.DataProtection;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Npgsql;
using UglyToad.PdfPig;
using Xunit;
namespace MonoFlow.Tests;

public sealed class LivePdfWorkflowFactAttribute:FactAttribute
{
 public LivePdfWorkflowFactAttribute(){if(Environment.GetEnvironmentVariable("MONOFLOW_REAL_AGENT_GATEWAY")!="1"||string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MONOFLOW_TEST_PDF_SOURCE")))Skip="Requires an explicitly authorized live model and external PDF fixture.";}
}
public sealed partial class AgentConversationTests
{
 // 外部原件只读，模型配置只读；产品、提案和资料均在临时数据库内验收。
 [LivePdfWorkflowFact]public Task Active_model_creates_product_edits_external_pdf_and_imports_the_confirmed_file()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  var path=Environment.GetEnvironmentVariable("MONOFLOW_TEST_PDF_SOURCE")!;
  var oldCode=Environment.GetEnvironmentVariable("MONOFLOW_TEST_PDF_OLD_CODE")!;
  var skuCode=Environment.GetEnvironmentVariable("MONOFLOW_TEST_PDF_SKU_CODE")!;
  var productCode=Environment.GetEnvironmentVariable("MONOFLOW_TEST_PDF_PRODUCT_CODE")!;
  var output=Environment.GetEnvironmentVariable("MONOFLOW_AGENT_ACCEPTANCE_OUTPUT")!;
  var sourceBytes=await File.ReadAllBytesAsync(path);var watch=Stopwatch.StartNew();var events=new List<object>();var requests=new List<CatalogRequestTiming>();
  await using var f=await Setup(cs);await EnableFileEditing(f);var current=new FixedUser(f.User);
  await using var source=new NpgsqlConnection(Environment.GetEnvironmentVariable("MONOFLOW_REAL_AGENT_SOURCE"));await source.OpenAsync();
  var connection=await source.QuerySingleAsync<ModelConnection>("""
   SELECT v.company_id AS CompanyId,v.id AS VersionId,v.base_url AS BaseUrl,v.model,v.ciphertext,
    v.context_window AS ContextWindow,COALESCE(to_jsonb(v)->>'reasoning_effort','') AS ReasoningEffort,
    v.tools,v.images,v.api_format AS ApiFormat,v.web_enabled AS WebEnabled,v.web_tools_json AS WebToolsJson
   FROM model_endpoints e JOIN model_endpoint_versions v ON v.id=e.active_version_id
   """);
  await f.Sql.ExecuteAsync("""
   UPDATE model_endpoint_versions SET base_url=@BaseUrl,model=@Model,context_window=@ContextWindow,
    reasoning_effort=@ReasoningEffort,tools=@Tools,images=@Images,api_format=@ApiFormat,
    web_enabled=@WebEnabled,web_tools_json=@WebToolsJson
   """,connection);
  var secret=new ModelSecretProtector(DataProtectionProvider.Create(new DirectoryInfo(Environment.GetEnvironmentVariable("MONOFLOW_REAL_AGENT_KEYS")!),o=>o.SetApplicationName("MonoFlow.ModelSecrets")));
  using var http=new HttpClient(ModelHttpTransport.Create()){Timeout=Timeout.InfiniteTimeSpan};var counter=new AgentTokenCounter();
  var model=new CatalogTimingModel(new AgentModel(http,new CatalogSourceSecrets(secret,connection),counter),requests);
  await using var embedding=new LocalKnowledgeEmbedding(Environment.GetEnvironmentVariable("MONOFLOW_TEST_BUSINESS_MODEL"));var catalog=new AgentToolCatalog(embedding);await catalog.WarmAsync();
  var agent=new AgentService(current,f.Db,model,embedding:embedding,tokenCounter:counter,toolCatalog:catalog,pdfEditor:PdfEditingTests.Editor());
  var chat=await agent.CreateAsync();await agent.SetPreferenceAsync("direct");var files=new ConversationAttachmentService(current,f.Db);
  var originalId=await files.UploadAsync(chat,Guid.NewGuid(),Path.GetFileName(path),new MemoryStream(sourceBytes));
  using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(12));
  async Task Report(){
   var view=await agent.GetAsync(chat);var receipts=(await f.Sql.QueryAsync<AgentToolResult>("SELECT turn_id,round,tool,arguments,result,outline_json FROM agent_tool_results WHERE turn_id IN (SELECT id FROM agent_turns WHERE conversation_id=@chat) ORDER BY turn_id,round",new{chat})).ToArray();
   await File.WriteAllTextAsync(output,JsonSerializer.Serialize(new{connection.Model,connection.ReasoningEffort,connection.ContextWindow,totalMs=watch.ElapsedMilliseconds,events,requests,receipts,turns=view.Turns.Select(t=>new{t.State,t.Answer,t.Error}),proposals=view.Proposals.Select(p=>new{p.Id,p.Kind,p.State,p.ResultId})},new JsonSerializerOptions{WriteIndented=true}));
  }
  Task Progress(AgentProgressEvent e){if(e.Kind is "tool_started" or "tool_completed" or "compacting" or "failed" or "completed"){events.Add(new{elapsedMs=watch.ElapsedMilliseconds,e.Kind,e.Tool,e.Status,e.DurationMs});Console.WriteLine($"PDF REPLAY {watch.ElapsedMilliseconds}ms {e.Kind} {e.Tool} {e.Status}");}return Task.CompletedTask;}
  async Task Send(string input){await agent.SendAsync(chat,Guid.NewGuid(),input,timeout.Token,progress:Progress);await Report();}
  async Task ConfirmPending(){for(var i=0;i<6;i++){var p=(await agent.GetAsync(chat)).Proposals.FirstOrDefault(p=>p.State=="pending"&&p.ApprovalReady);if(p is null)return;await agent.RespondToProposalAsync(chat,p.Id,p.Hash,true,timeout.Token,Progress);await Report();}throw new InvalidOperationException("Too many confirmation steps.");}
  try{
   Console.WriteLine($"PDF REPLAY MODEL {connection.Model}; effort={connection.ReasoningEffort}; context={connection.ContextWindow}");
   await Send($"本地验收需要先建立测试产品。搜索 {productCode}，如果没有，就新建内部产品编码 {productCode}，名称“探针探头·普通型”，使用已有“仪器”分类，单位“个”，默认销售 SKU 编码 {skuCode}，未税价176.99元。编码原样使用，其他数据不改，先准备让我确认。暂不处理上传的 PDF。");
   await ConfirmPending();var product=await f.Sql.ExecuteScalarAsync<Guid>("SELECT id FROM products WHERE code=@productCode",new{productCode});Assert.NotEqual(Guid.Empty,product);
   Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM product_specifications WHERE product_id=@product AND code=@skuCode",new{product,skuCode}));
   await Send($"编辑一下上传文档中的内部编码，使用系统里的对应编码，然后存入资料中心关联该设备。前面对照已明确：原文 {oldCode} 对应产品 {productCode} 下的销售 SKU {skuCode}，文档内该旧码全部替换为完整销售编码，侧出线等描述保留，其他参数和版式不变。资料内部共享，不对客户发布。直接编辑并保存修改副本，然后用修改后的文件准备入库提案，不要把旧原件入库。");
   await ConfirmPending();
   if(await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_documents WHERE product_id=@product",new{product})==0){await Send("继续完成刚才的要求：将已经确认的修改后 PDF 入库资料中心并关联同一产品，内部共享。请准备入库提案。");await ConfirmPending();}
   var proposals=(await agent.GetAsync(chat)).Proposals;var edited=Assert.Single(proposals,p=>p.Kind=="pdf"&&p.State=="confirmed");Assert.NotNull(edited.ResultId);
   var changed=await files.DownloadAsync(edited.ResultId!.Value);using var pdf=PdfDocument.Open(changed.Data);using var original=PdfDocument.Open(sourceBytes);
   Assert.Equal(original.NumberOfPages,pdf.NumberOfPages);var text=string.Join("\n",pdf.GetPages().Select(p=>p.Text));Assert.DoesNotContain(oldCode,text);Assert.Equal(3,text.Split(skuCode,StringSplitOptions.None).Length-1);
   var documents=(await Knowledge(f).ProductPageAsync(product,new())).Items;var document=Assert.Single(documents);Assert.Equal("shared",document.Visibility);Assert.Null(document.PublishedVersionId);
   var version=await Knowledge(f).VersionAsync(document.LatestVersionId,true);Assert.Equal(changed.Data,version.Data);Assert.Equal(sourceBytes,(await files.DownloadAsync(originalId)).Data);Assert.Equal(sourceBytes,await File.ReadAllBytesAsync(path));
   await File.WriteAllBytesAsync(Path.ChangeExtension(output,"pdf"),changed.Data);Console.WriteLine($"PDF REPLAY VERIFIED: pages={pdf.NumberOfPages}; replacements=3; linkedDocuments=1; originalSha256={Convert.ToHexString(SHA256.HashData(sourceBytes))}; elapsedMs={watch.ElapsedMilliseconds}");
  }finally{await Report();}
 });
}
