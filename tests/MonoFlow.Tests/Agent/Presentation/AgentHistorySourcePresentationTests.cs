using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Domain;
using MonoFlow.Application;
using MonoFlow.Web;
using MonoFlow.Web.Components.Agent;
using MonoFlow.Web.Components.Knowledge;
using Xunit;
namespace MonoFlow.Tests;
public sealed class AgentHistorySourcePresentationTests
{
 [Fact]public async Task Inclusive_quote_card_keeps_original_prices_and_hides_unused_discount_fields()
 {
  List<SalesLine> lines=[new(){ProductName="电源线",Unit="套",Quantity=1,GrossUnitPrice=200,TaxRate=13,DiscountPercent=0},new(){ProductName="贴片",Unit="只",Quantity=200,GrossUnitPrice=20,TaxRate=13,DiscountPercent=0}];
  var totals=PricingCalculator.Calculate(lines,null);
  var preview=new AgentQuotePreview("quotation",Guid.NewGuid(),"经办人",Guid.NewGuid(),"C1","客户",1,BusinessDate.Today,null,"","","","","",null,totals,false,lines){PriceBasis="inclusive"};
  var proposal=new AgentProposal{Kind="quotation",Operation="create",State="confirmed",PreviewJson=JsonSerializer.Serialize(preview)};
  var html=await Render<AgentProposalCard>(new(){["Proposal"]=proposal,["ShowControls"]=false});
  Assert.Contains("含税单价",html);Assert.Contains("200.00",html);Assert.Contains("20.00",html);Assert.Contains("4,200.00",html);Assert.DoesNotContain("优惠分摊",html);Assert.DoesNotContain("优惠前含税总额",html);Assert.DoesNotContain("整单优惠总价输入",html);
  totals=PricingCalculator.Calculate(lines,4000);proposal.PreviewJson=JsonSerializer.Serialize(preview with{Totals=totals});
  html=await Render<AgentProposalCard>(new(){["Proposal"]=proposal,["ShowControls"]=false});Assert.Contains("优惠分摊",html);Assert.Contains("整单优惠",html);
 }
 [Fact]public async Task Confirmed_order_adjustment_card_shows_customization_differences_without_draft_or_repricing_claims()
 {
  var id=Guid.NewGuid();var before=new SalesLine{Id=id,ProductId=Guid.NewGuid(),ProductCode="OLD-SKU-MODEL",Position=1,ProductName="传感器",Description="原说明",GroupName="原分组",SpecificationJson=JsonSerializer.Serialize(new LineSpecification{Kind="custom",Values=[new(){Name="长度",Number=3,Unit="m"}]})};
  var after=new SalesLine{Id=id,ProductId=Guid.NewGuid(),ProductCode="NEW-SKU-MODEL",Position=2,ProductName="纠正后传感器",Description="新说明",GroupName="新分组",SpecificationJson=JsonSerializer.Serialize(new LineSpecification{Kind="custom",Values=[new(){Name="长度",Number=5,Unit="m"}]})};
  CommercialUpdateValues Values(SalesLine line,string title)=>new(null,"","",null,new(100,100,0,100),true,true,[line],title);
  var preview=new CommercialUpdatePreview("order",Guid.NewGuid(),"SO-TEST",1,1,Guid.Empty,Guid.NewGuid(),"C","客户",1,Guid.NewGuid(),"负责人",Guid.NewGuid(),"执行人",BusinessDate.Today,"CNY","","","","","",Values(before,"原标题"),Values(after,"新标题")){AdjustmentReason="客户确认延长线缆",RelatedShipments=[new(Guid.NewGuid(),"SH-SYNC-TEST",3,[new(Guid.NewGuid(),id,before.SpecificationJson,after.SpecificationJson)])]};
  var proposal=new AgentProposal{Kind="order",Operation="update",State="confirmed",PreviewJson=JsonSerializer.Serialize(preview)};
  Assert.Equal("调整订单资料",AgentProposalPresentation.Action(proposal));
  var html=await Render<AgentCommercialUpdateCard>(new(){["Proposal"]=proposal});
  foreach(var text in new[]{"调整订单资料","原说明","新说明","原分组","新分组","原标题","新标题","长度：3 m","长度：5 m","客户确认延长线缆","显示顺序"})Assert.Contains(text,html);
  Assert.DoesNotContain("修改直接订单草稿",html);Assert.DoesNotContain("清除原优惠复核",html);Assert.Contains("成交与履约记录保留",html);
  Assert.Contains("来源订单标题在重新生成文件时读取当前订单",html);Assert.Contains("SH-SYNC-TEST",html);Assert.Contains("同步销售规格",html);Assert.Contains("OLD-SKU-MODEL",html);Assert.Contains("NEW-SKU-MODEL",html);Assert.Contains("纠正后传感器",html);
 }
 [Fact]public async Task Commercial_creation_card_shows_title_and_preserves_legacy_preview_shape()
 {
  var preview=new AgentQuotePreview("order",Guid.NewGuid(),"经办人",Guid.NewGuid(),"C1","客户",1,BusinessDate.Today,null,"","","","","",null,new(0,0,0,0),false,[]);
  var legacy=JsonSerializer.Serialize(preview);
  Assert.DoesNotContain("\"Title\"",legacy);
  Assert.Equal(legacy,JsonSerializer.Serialize(JsonSerializer.Deserialize<AgentQuotePreview>(legacy)));
  foreach(var kind in new[]{"order","quotation"})
  {
   var proposal=new AgentProposal{Kind=kind,Operation="create",State="confirmed",PreviewJson=JsonSerializer.Serialize(preview with{Kind=kind,Title="整线检测 <B>"})};
   var html=await Render<AgentProposalCard>(new(){["Proposal"]=proposal,["ShowControls"]=false});
   Assert.Contains("标题",html);Assert.Contains("整线检测 <B>",html);
  }
 }
 [Fact]public async Task Unavailable_sources_keep_labels_and_versions_without_live_links()
 {
  var chunk=Guid.NewGuid();var document=Guid.NewGuid();var file=Guid.NewGuid();var live=Guid.NewGuid();
  var events=new[]{new AgentProgressEvent(Guid.NewGuid(),1,1,"tool","search_knowledge","","completed"){
   Files=[new(file,"旧原件.pdf","hash",["P1"])],Knowledge=[new(chunk,Guid.NewGuid(),"旧手册",2,"L1","hash"),new(live,Guid.NewGuid(),"当前手册",3,"L2","live")],KnowledgeDocuments=[new(document,"已删除资料",4)]}};
  var html=await Render<AgentTurnSources>(new(){["Events"]=events,["UnavailableSources"]=new HashSet<string>{"knowledge/"+chunk,"knowledge-document/"+document,"file/"+file}});
  Assert.Contains("旧原件.pdf",html);Assert.Contains("旧手册 · V2 · L1",html);Assert.Contains("已删除资料 · V4",html);Assert.Contains("来源已失效",html);Assert.DoesNotContain("knowledge/citations/"+chunk,html);Assert.DoesNotContain("knowledge/"+document,html);Assert.DoesNotContain("<button",html);Assert.Contains("knowledge/citations/"+live,html);
 }
 [Fact]public async Task Historical_unbound_citation_uses_the_same_unavailable_state()
 {
  var reference=new KnowledgeReference(Guid.NewGuid(),Guid.NewGuid(),"旧手册",1,"P1","hash");var view=new AgentConversationView(new(),[new(){UnavailableSources=["knowledge/"+reference.ChunkId]}],[]){Knowledge=[reference]};
  var html=await Render<ConversationHistoricalReferences>(new(){["View"]=view});Assert.Contains("旧手册",html);Assert.Contains("来源已失效",html);Assert.DoesNotContain("href=",html);
 }
 [Fact]public async Task Removed_results_keep_single_and_batch_receipts_without_open_links()
 {
  var id=Guid.NewGuid();var preview=new AgentMaintenancePreview("knowledge","remove",id,1,"旧资料",JsonSerializer.SerializeToElement(new{status="extracted"}),JsonSerializer.SerializeToElement(new{action="remove",reason="清理旧版"}));
  var child=new AgentProposal{Kind="knowledge",Operation="remove",State="confirmed",ResultId=id,ResultUnavailable=true,PreviewJson=JsonSerializer.Serialize(preview)};
  var single=await Render<AgentProposalResult>(new(){["Proposal"]=child});Assert.Contains("移除知识资料",single);Assert.Contains("清理旧版",single);Assert.DoesNotContain("href=",single);
  var parent=new AgentProposal{Kind="operations",Operation="batch",State="confirmed",PreviewJson=JsonSerializer.Serialize(new AgentOperationsPlan([new("remove","prepare_knowledge_action",[],child,id,2)]))};
  var batch=await Render<AgentProposalResult>(new(){["Proposal"]=parent});Assert.Contains("旧资料",batch);Assert.DoesNotContain("href=",batch);
 }
 [Fact]public async Task Nested_publication_provenance_also_disables_unavailable_sources()
 {
  var file=Guid.NewGuid();var chunk=Guid.NewGuid();var origin=new KnowledgeOrigin("compose",Guid.NewGuid(),Guid.Empty,0,[new("file",file,"旧文件","P1","hash"),new("citation",chunk,"旧引文","L1","hash")]);
  var html=await Render<KnowledgeOriginView>(new(){["Origin"]=origin,["UnavailableSources"]=new HashSet<string>{"file/"+file,"knowledge/"+chunk}});Assert.Contains("旧文件",html);Assert.Contains("旧引文",html);Assert.DoesNotContain("href=",html);Assert.DoesNotContain("<button",html);
 }
 [Theory][InlineData("conversation")][InlineData("knowledge")]
 public async Task File_rename_cards_show_names_and_valid_single_and_batch_links(string source)
 {
  var id=Guid.NewGuid();var doc=Guid.NewGuid();var draft=new FileRenameDraft(source,id,source=="knowledge"?doc:null,1,"image.png","标准版转运箱.png","hash");
  var preview=new AgentMaintenancePreview("file","rename",id,1,draft.Before,JsonSerializer.SerializeToElement(new{filename=draft.Before}),JsonSerializer.SerializeToElement(new{filename=draft.Name}));
  var p=new AgentProposal{Kind="file",Operation="rename",State="confirmed",ResultId=id,ResultNumber=draft.Name,PayloadJson=JsonSerializer.Serialize(draft),PreviewJson=JsonSerializer.Serialize(preview)};
  var url=source=="conversation"?"/files/conversation/"+id:"/knowledge/"+doc;
  var html=await Render<AgentProposalResult>(new(){["Proposal"]=p});Assert.Contains("重命名文件",html);Assert.Contains(draft.Before,html);Assert.Contains(draft.Name,html);Assert.Contains(url,html);
  var parent=new AgentProposal{Kind="operations",Operation="batch",State="confirmed",PreviewJson=JsonSerializer.Serialize(new AgentOperationsPlan([new("rename","prepare_file_rename",[],p,id,2)]))};
  html=await Render<AgentOperationsCard>(new(){["Proposal"]=parent});Assert.Contains(url,html);Assert.Contains("查看资料",html);
 }
 static async Task<string> Render<T>(Dictionary<string,object?> parameters) where T:IComponent
 {
  using var text=new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance);
  await using var services=new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton<IJSRuntime>(new Js()).AddSingleton<OperationNotices>().BuildServiceProvider();await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  return await renderer.Dispatcher.InvokeAsync(async()=>WebUtility.HtmlDecode((await renderer.RenderComponentAsync<T>(ParameterView.FromDictionary(parameters))).ToHtmlString()));
 }
 sealed class Js:IJSRuntime
 {
  public ValueTask<T> InvokeAsync<T>(string id,object?[]? args)=>ValueTask.FromResult(default(T)!);
  public ValueTask<T> InvokeAsync<T>(string id,CancellationToken token,object?[]? args)=>InvokeAsync<T>(id,args);
 }
}
