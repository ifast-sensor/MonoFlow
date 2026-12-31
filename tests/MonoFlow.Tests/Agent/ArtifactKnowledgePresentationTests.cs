using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;

public sealed class ArtifactKnowledgePresentationTests
{
 [Fact]
 public async Task Word_result_shows_location_and_changes_without_confirmation_controls()
 {
  using var text=new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance);
  await using var services=new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton(new OperationNotices()).AddSingleton<IJSRuntime>(new Js()).BuildServiceProvider();
  await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  var preview=new OfficeEditPreview("修改副本.docx","原件.docx",[new("replace_text","正文 · 段落 2","J20","J30"),new("insert_after","正文 · 段落 3","锚点","新增说明")]);
  var proposal=new AgentProposal{Id=Guid.NewGuid(),ConversationId=Guid.NewGuid(),Kind="word",Operation="create",State="confirmed",PreviewJson=JsonSerializer.Serialize(preview)};
  var card=await renderer.Dispatcher.InvokeAsync(async()=>WebUtility.HtmlDecode((await renderer.RenderComponentAsync<AgentProposalCard>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"Proposal",proposal}}))).ToHtmlString()));
  Assert.Contains("Word 修改",card);Assert.Contains("正文 · 段落 2",card);Assert.Contains("J20",card);Assert.Contains("J30",card);Assert.Contains("在此后插入",card);Assert.DoesNotContain("确认保存文件",card);Assert.Contains("改变分页",card);
 }
 [Fact]
 public async Task Excel_result_reuses_office_card_and_explains_recalculation()
 {
  using var text=new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance);
  await using var services=new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton(new OperationNotices()).AddSingleton<IJSRuntime>(new Js()).BuildServiceProvider();
  await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  var preview=new OfficeEditPreview("修改副本.xlsx","原件.xlsx",[new("set_cell","销售表!A1","旧说明","新说明"),new("set_formula","销售表!C1","=B1*3","=SUM(B1,2)")]);
  var proposal=new AgentProposal{Id=Guid.NewGuid(),ConversationId=Guid.NewGuid(),Kind="excel",Operation="create",State="confirmed",PreviewJson=JsonSerializer.Serialize(preview)};
  var card=await renderer.Dispatcher.InvokeAsync(async()=>WebUtility.HtmlDecode((await renderer.RenderComponentAsync<AgentProposalCard>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"Proposal",proposal}}))).ToHtmlString()));
  Assert.Contains("Excel 修改",card);Assert.Contains("销售表!C1",card);Assert.Contains("=SUM(B1,2)",card);Assert.Contains("设置公式",card);Assert.DoesNotContain("确认保存文件",card);Assert.Contains("打开后重算",card);Assert.DoesNotContain("改变分页",card);
 }
 [Fact]
 public async Task Pdf_result_and_knowledge_provenance_use_result_download()
 {
  using var text=new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance);
  await using var services=new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton(new OperationNotices()).AddSingleton<IJSRuntime>(new Js()).BuildServiceProvider();
  await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  var version=Guid.NewGuid();var hash=new string('A',64);var conversation=Guid.NewGuid();
  var preview=new PdfEditPreview("修改副本.pdf","原件.pdf",hash,hash,1234,1,[new(2,[3],"J20","J30")],[2]);
  var proposal=new AgentProposal{Id=Guid.NewGuid(),ConversationId=conversation,Kind="pdf",Operation="create",State="confirmed",PreviewJson=JsonSerializer.Serialize(preview)};
  var card=await renderer.Dispatcher.InvokeAsync(async()=>WebUtility.HtmlDecode((await renderer.RenderComponentAsync<AgentPdfProposalCard>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"Proposal",proposal}}))).ToHtmlString()));
  Assert.Contains("修改副本.pdf",card);Assert.Contains("J20",card);Assert.Contains("J30",card);Assert.Contains("输出页码",card);Assert.DoesNotContain("/files/pdf-preview/",card);Assert.DoesNotContain(hash,card);
  var origin=new KnowledgeOrigin("pdf",conversation,Guid.Empty,0,[new("knowledge_version",version,"原件.pdf","",hash)]);
  var source=await renderer.Dispatcher.InvokeAsync(async()=>WebUtility.HtmlDecode((await renderer.RenderComponentAsync<KnowledgeOriginView>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"Origin",origin}}))).ToHtmlString()));
  Assert.Contains("PDF 修改副本",source);Assert.Contains("原件.pdf",source);Assert.Contains("<button",source);Assert.DoesNotContain("knowledge/citations",source);
 }
 [Fact]
 public async Task Import_preview_labels_fields_and_provenance_has_no_dead_conversation_link()
 {
  using var text=new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance);
  await using var services=new ServiceCollection().AddLogging().AddSingleton(text).BuildServiceProvider();
  await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  var artifact=Guid.NewGuid();var chat=Guid.NewGuid();var hash=new string('A',64);
  var preview=new AgentMaintenancePreview("knowledge","artifact_import",Guid.NewGuid(),0,"交付说明",JsonSerializer.SerializeToElement(new{}),JsonSerializer.SerializeToElement(new{title="交付说明",filename="交付说明.docx",format="docx",size=1234,sha256=hash,sourceArtifactId=artifact,visibility="private"}));
  var proposal=new AgentProposal{Kind="knowledge",Operation="artifact_import",State="pending",PreviewJson=JsonSerializer.Serialize(preview)};
  var card=await renderer.Dispatcher.InvokeAsync(async()=>WebUtility.HtmlDecode((await renderer.RenderComponentAsync<AgentMaintenanceCard>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"Proposal",proposal},{"ShowControls",false}}))).ToHtmlString()));
  Assert.Contains("产物存入资料库",card);Assert.Contains("资料标题",card);Assert.Contains("文件大小（字节）",card);Assert.Contains("交付说明.docx",card);Assert.DoesNotContain("sourceArtifactId",card);Assert.DoesNotContain(hash,card);Assert.DoesNotContain("任务内容",card);
  var origin=new KnowledgeOrigin("artifact",chat,Guid.Empty,0,[new("artifact",artifact,"交付说明","docx",hash)]);
  var source=await renderer.Dispatcher.InvokeAsync(async()=>WebUtility.HtmlDecode((await renderer.RenderComponentAsync<KnowledgeOriginView>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"Origin",origin}}))).ToHtmlString()));
  Assert.Contains("小易生成",source);Assert.Contains("DOCX",source);Assert.Contains(hash,source);Assert.DoesNotContain("href=",source);Assert.DoesNotContain(chat.ToString(),source);
 }
 sealed class Js:IJSRuntime
 {
  public ValueTask<T> InvokeAsync<T>(string name,object?[]? args)=>ValueTask.FromResult(default(T)!);
  public ValueTask<T> InvokeAsync<T>(string name,CancellationToken token,object?[]? args)=>InvokeAsync<T>(name,args);
 }
}
