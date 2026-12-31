using System.Diagnostics;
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

public sealed partial class AgentConversationTests
{
 // 验收模型自己写 SVG、系统栅格化并排进两页 PDF；建立的对话和产物都在临时库内。
 [RealAgentGatewayFact]
 public Task Active_model_builds_a_two_page_pdf_with_an_svg_figure()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  var output=Environment.GetEnvironmentVariable("MONOFLOW_AGENT_ACCEPTANCE_OUTPUT")!;
  await using var f=await Setup(cs);
  var current=new FixedUser(f.User);
  await f.Db.RunAsync(async db=>{
   var actor=await db.ActorAsync(f.User);var policy=await db.AgentPolicyAsync(actor.CompanyId);
   policy.EnableArtifacts=true;await db.SaveAgentPolicyAsync(actor,policy);return true;
  });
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
  using var http=new HttpClient(ModelHttpTransport.Create()){Timeout=Timeout.InfiniteTimeSpan};
  var model=new TimedLiveToolModel(new AgentModel(http,secret),connection);
  await using var embedding=new LocalKnowledgeEmbedding(Environment.GetEnvironmentVariable("MONOFLOW_TEST_BUSINESS_MODEL"));
  var catalog=new AgentToolCatalog(embedding);await catalog.WarmAsync();
  using var renderer=new ArtifactRenderers([new HtmlArtifactRenderer(),new PdfArtifactRenderer(),new WordArtifactRenderer(),new ExcelArtifactRenderer()]);
  var artifacts=new AgentArtifactService(current,f.Db,renderer);
  var agent=new AgentService(current,f.Db,model,embedding:embedding,artifacts:artifacts,toolCatalog:catalog);
  var chat=await agent.CreateAsync();using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(10));
  var prompt="准备一份产物草稿，标题《两页图示测试》，版式 report。这是产物制作，不查询任何业务单据。第一页放标题、一段约 300 字的中文说明和一个 10 行两列的表格；第二页只放一张你自己用 SVG 画的月度趋势图，图注“月度趋势”，图要占页面大半。图示要用基本图形和文字，不要引用外部图片。先准备草稿让我确认。";
  var watch=Stopwatch.StartNew();
  await agent.SendAsync(chat,Guid.NewGuid(),prompt,timeout.Token);
  var view=await agent.GetAsync(chat);var proposal=view.Proposals.SingleOrDefault(p=>p.Kind=="artifact"&&p.State=="pending")??throw new InvalidOperationException("模型未准备可确认的产物草稿："+string.Join(" / ",view.Proposals.Select(p=>p.Kind+":"+p.State)));
  var id=await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  var file=await artifacts.RenderAsync(new RenderArtifact(id,"pdf"),timeout.Token);
  var pdf=await artifacts.DownloadAsync(id,"pdf");
  var pdfPath=Path.ChangeExtension(output,"pdf");Directory.CreateDirectory(Path.GetDirectoryName(pdfPath)!);await File.WriteAllBytesAsync(pdfPath,pdf.Data);
  using var document=PdfDocument.Open(pdf.Data);
  var imagePages=document.GetPages().Where(p=>p.NumberOfImages>0).Select(p=>p.Number).ToArray();
  Assert.Equal(2,document.NumberOfPages);
  Assert.Contains(2,imagePages);
  Assert.DoesNotContain(1,imagePages);
  await File.WriteAllTextAsync(output,JsonSerializer.Serialize(new{model=connection.Model,pages=document.NumberOfPages,imagePages,artifact=id,title=file.Title,bytes=pdf.Data.Length,elapsedMs=watch.ElapsedMilliseconds},new JsonSerializerOptions{WriteIndented=true}));
  Console.WriteLine($"ARTIFACT LIVE: pages={document.NumberOfPages}; imagePages={string.Join(',',imagePages)}; bytes={pdf.Data.Length}; {watch.ElapsedMilliseconds} ms");
 });
}