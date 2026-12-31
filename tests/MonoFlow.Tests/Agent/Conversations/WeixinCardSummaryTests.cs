using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;

namespace MonoFlow.Tests;

public sealed class WeixinCardSummaryTests
{
 static AgentProposal Card(string kind,string operation,object preview)=>new(){Id=Guid.NewGuid(),Kind=kind,Operation=operation,PreviewJson=JsonSerializer.Serialize(preview),Hash="reviewed"};

 [Fact]public void Every_registered_preview_has_a_review_card()
 {
  Assert.All(AgentService.RegisteredProposalPreviewTypes,type=>Assert.True(type==typeof(AgentQuotePreview)||AgentProposalCards.Component(type)!=null,type.Name));
 }

 [Fact]public async Task Single_notices_render_the_target_and_effect_in_the_outgoing_message()
 {
  using var services=new ServiceCollection().AddLogging().AddSingleton(new UiText(null!,null!,new LanguageNotifications(),null!,NullLogger<UiText>.Instance)).BuildServiceProvider();
  var summaries=new WeixinCardSummary(services,NullLoggerFactory.Instance);
  var id=Guid.NewGuid();
  var archive=Card("contract","action",new AgentActionPreview("contract",id,"CT-47",7,"archive","signed","archived","",null,null,null,"保留签署原件"){ActionLabel="归档合同"});
  var copy=Card("order","copy",new AgentCopyPreview(id,"SO-1","order","测试客户",2,1200,null));
  var deletion=Card("deletion","records",new AgentDeletePreview("product",[new{label="P-1",action="删除",explanation="清理重复型号"}],"重复建档"));
  AgentProposal Change(string kind,string op,string name)=>Card(kind,op,new AgentMaintenancePreview(kind,op,id,1,name,JsonSerializer.SerializeToElement(new{title="旧资料"}),JsonSerializer.SerializeToElement(new{title="新资料"})));
  var receipt=Card("contract","receipt",new AgentMaintenancePreview("contract","receipt",id,1,"仪器采购",JsonSerializer.SerializeToElement(new{}),JsonSerializer.SerializeToElement(new{操作="登记回款",合同编号="CT-47",金额=6000,剩余未收="4000"})));
  var category=Change("category","update","配件");
  var replace=Change("contract","attachment_replace","合同原件");
  foreach(var (card,expected) in new[]{(receipt,new[]{"合同回款","仪器采购","CT-47","6000","4000"}),(archive,new[]{"归档合同","CT-47","已签署","已归档","保留签署原件"}),(category,new[]{"修改分类","配件","旧资料","新资料"}),(replace,new[]{"替换凭证","合同原件","旧资料","新资料"}),(copy,new[]{"SO-1","测试客户","1200"}),(deletion,new[]{"P-1","清理重复型号","重复建档"})}){
   var notice=await summaries.DescribeAsync(card);
   Assert.True(notice.CanConfirm,notice.Summary);
   if(card==archive)Assert.StartsWith("归档合同 · CT-47",notice.Summary);
   var text=WeixinDelivery.ReplyWithConfirmation("","/review",[card],[notice],true).Replace(",","");
   Assert.All(expected,s=>Assert.Contains(s,text));
   Assert.Contains("可直接用自己的话回复",text);
  }
 }

 [Fact]public async Task Weixin_contract_batch_shows_price_payments_file_and_signing_date_and_binds_only_the_parent()
 {
  using var services=new ServiceCollection().AddLogging().AddSingleton(new UiText(null!,null!,new LanguageNotifications(),null!,NullLogger<UiText>.Instance)).BuildServiceProvider();
  var summaries=new WeixinCardSummary(services,NullLoggerFactory.Instance);
  var id=Guid.NewGuid();
  var identity=new DocumentLineIdentity(Guid.NewGuid(),"P-9","现场电控箱","","","goods","套","[]","{}");
  var row=new DocumentCorrectionRow(Guid.NewGuid(),9,3,identity,identity){
   BeforeCommercial=new(){GrossUnitPrice=1200,Gross=3600},Commercial=new(){GrossUnitPrice=1300,Gross=3900}
  };
  var doc=new DocumentCorrectionDocument("contract",id,"CT-47",6,null,"approved",[row]){
   BeforeAmount=29000,Amount=29300,BeforePayments=[new(){Label="预付款",Amount=29000}],Payments=[new(){Label="预付款",Amount=29300}]
  };
  var correction=Card("contract","update",new DocumentCorrectionPreview("contract",id,"CT-47","按双签原件纠正","",[doc]));
  correction.PayloadJson=JsonSerializer.Serialize(new DocumentCorrectionInput{Kind="contract",Id=id});
  var fileId=Guid.NewGuid();
  var attachment=Card("contract","attachment",new AgentFileAttachmentPreview(fileId,"双签件<终稿>.pdf","abcd",123,"contract",id,6,"CT-47",null,"签署件","",true));
  var signing=Card("contract","action",new AgentActionPreview("contract",id,"CT-47",6,"sign","已批准","已签署","",new(2026,11,23),fileId,null,"登记签署"){ActionLabel="登记签署"});
  var plan=new AgentOperationsPlan([new("correct","prepare_contract_update",[],correction,id,6),new("attach","prepare_file_attachment",["correct"],attachment,id,7),new("sign","prepare_business_action",["attach"],signing,id,8)]);
  var batch=Card("operations","batch",plan);
  var notice=await summaries.DescribeAsync(batch);
  Assert.True(notice.CanConfirm,notice.Summary);
  Assert.Equal(batch.Id,notice.Target.ProposalId);
  var text=notice.Summary.Replace(",","");
  foreach(var detail in new[]{"现场电控箱","1200","1300","29000","29300","预付款","双签件<终稿>.pdf","登记签署","2026-11-23","依赖 2"})Assert.Contains(detail,text);
  var standalone=await summaries.DescribeAsync(attachment);
  Assert.True(standalone.CanConfirm);
  Assert.Contains("双签件<终稿>.pdf",standalone.Summary);
  var longAttachment=Card("contract","attachment",new AgentFileAttachmentPreview(fileId,"完整附件.pdf","abcd",123,"contract",id,6,"CT-47",null,"签署件",new string('甲',4000),true));
  batch.PreviewJson=JsonSerializer.Serialize(new AgentOperationsPlan([plan.Steps[0],plan.Steps[1] with{Proposal=longAttachment},plan.Steps[2]]));
  var shortened=await summaries.DescribeAsync(batch);
  Assert.False(shortened.CanConfirm);
  Assert.Contains("完整明细",shortened.Summary);
  Assert.Contains("2026-11-23",shortened.Summary);
  batch.PreviewJson=JsonSerializer.Serialize(new AgentOperationsPlan([..plan.Steps,new("missing","other",[],Card("unknown","unknown",new{}),id,9)]));
  Assert.False((await summaries.DescribeAsync(batch)).CanConfirm);
 }
}
