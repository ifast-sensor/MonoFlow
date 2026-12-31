using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using MonoFlow.Web.Components.Agent;
using Xunit;
namespace MonoFlow.Tests;
public sealed class AgentShipmentCardTests
{
 [Theory][InlineData("order")][InlineData("contract")][InlineData("shipment")][InlineData("loan")]
 public async Task Recording_correction_card_shows_all_documents_and_identity_differences(string kind)
 {
  var id=Guid.NewGuid();var before=new DocumentLineIdentity(Guid.NewGuid(),"OLD-P","原产品","","","goods","件","[]",JsonSerializer.Serialize(new LineSpecification{Kind="standard",Code="OLD-SKU"}));var after=before with{ProductCode="NEW-P",ProductName="正确产品",SpecificationJson=JsonSerializer.Serialize(new LineSpecification{Kind="standard",Code="NEW-SKU"})};
  var preview=new DocumentCorrectionPreview(kind,id,"DOC-01","选错型号","原件第 2 页",new[]{"order","contract","shipment"}.Select(k=>new DocumentCorrectionDocument(k,Guid.NewGuid(),k+"-01",1,null,k=="order"?"confirmed":k=="contract"?"signed":"received",[new(Guid.NewGuid(),1,2,before,after)])).ToArray());
  var p=new AgentProposal{Id=Guid.NewGuid(),Kind=kind,Operation="update",PayloadJson=JsonSerializer.Serialize(new DocumentCorrectionInput{Kind=kind,Id=id}),PreviewJson=JsonSerializer.Serialize(preview),ApprovalReady=true,ExpiresAt=DateTime.UtcNow.AddMinutes(10)};
  var html=await Render<AgentProposalCard>(p,isolated:false,showControls:true);Assert.DoesNotContain("暂时无法显示",html);foreach(var code in new[]{"OLD-P","NEW-P","OLD-SKU","NEW-SKU","order-01","contract-01","shipment-01","原件第 2 页","确认保存单据修改"})Assert.Contains(code,html);
 }
 [Fact]
 public async Task Contract_owner_card_shows_conflicting_order_owner_alongside_the_confirmer()
 {
  var preview=new AgentContractPreview(Guid.NewGuid(),"SO-01",1,"客户",Guid.NewGuid(),"代录同事",BusinessDate.Today,"销售合同","",null,null,"","CNY",100,[],[])
   {OwnerName="原件负责人",DifferentOrderOwnerName="订单同事"};
  var proposal=new AgentProposal{Kind="contract",PreviewJson=JsonSerializer.Serialize(preview)};
  var html=await Render<AgentContractProposalCard>(proposal);
  foreach(var text in new[]{"合同负责人","原件负责人","来源订单负责人","订单同事","代录同事"})Assert.Contains(text,html);
 }
 [Fact]public async Task Document_correction_card_preserves_deleted_reordered_and_replaced_payment_obligations()
 {
  var id=Guid.NewGuid();var before=new List<PaymentMilestone>{new(){Position=1,Label="预付款",Amount=100,Percentage=20.5m,Trigger="签署后"},new(){Position=2,Label="删除的验收款",Amount=200,Percentage=40,Trigger="验收后",DueDate=new(2026,12,1)},new(){Position=3,Label="尾款",Amount=200,Percentage=40,Trigger="约定日期",DueDate=new(2027,1,1)}};
  var after=new List<PaymentMilestone>{new(){Position=1,Label="尾款",Amount=300,Percentage=50,Trigger="发货前",DueDate=new(2026,12,20)},new(){Position=2,Label="替换后的预付款",Amount=300,Percentage=50,Trigger="签署后"}};
  var preview=new DocumentCorrectionPreview("contract",id,"CT-01","原件核对","",[new("contract",id,"CT-01",1,null,"signed",[]){BeforePayments=before,Payments=after}]);
  var p=new AgentProposal{Kind="contract",Operation="update",PayloadJson=JsonSerializer.Serialize(new DocumentCorrectionInput{Kind="contract",Id=id}),PreviewJson=JsonSerializer.Serialize(preview)};
  var html=await Render<AgentDocumentCorrectionCard>(p);var table=html[html.IndexOf("payment-plan-comparison",StringComparison.Ordinal)..];
  var cells=System.Text.RegularExpressions.Regex.Matches(table,@"<td>(.*?)</td>",System.Text.RegularExpressions.RegexOptions.Singleline).Select(m=>m.Groups[1].Value).ToArray();Assert.Equal(2,cells.Length);
  Assert.Contains("删除的验收款",cells[0]);Assert.DoesNotContain("删除的验收款",cells[1]);Assert.Contains("验收后",cells[0]);Assert.Contains("2026-12-01",cells[0]);Assert.Contains("2027-01-01",cells[0]);Assert.Contains("40%",cells[0]);Assert.Contains("20.5%",cells[0]);
  Assert.Contains("发货前",cells[1]);Assert.Contains("2026-12-20",cells[1]);Assert.Contains("50%",cells[1]);Assert.True(cells[0].IndexOf("预付款")<cells[0].IndexOf("尾款"));Assert.True(cells[1].IndexOf("尾款")<cells[1].IndexOf("替换后的预付款"));
 }
 [Fact]public async Task Document_correction_card_renders_dates_amounts_and_loan_status_changes()
 {
  var id=Guid.NewGuid();var preview=new DocumentCorrectionPreview("loan",id,"LO-01","原件核对","",[new("loan",id,"LO-01",1,null,"open",[]){Date=new(2026,11,20),CorrectedDate=new(2026,10,20),CorrectedStatus="returned"}]);
  var proposal=new AgentProposal{Id=Guid.NewGuid(),Kind="loan",Operation="update",PayloadJson=JsonSerializer.Serialize(new DocumentCorrectionInput{Kind="loan",Id=id}),PreviewJson=JsonSerializer.Serialize(preview),ApprovalReady=true,ExpiresAt=DateTime.UtcNow.AddMinutes(10)};
  var html=await Render<AgentProposalCard>(proposal,isolated:false,showControls:true);Assert.Contains("2026-11-20",html);Assert.Contains("2026-10-20",html);Assert.Contains("租借状态",html);Assert.Contains("确认保存单据修改",html);Assert.DoesNotContain("暂时无法显示",html);
 }
 [Fact]
 public async Task Combined_shipment_preview_identifies_each_order_next_to_the_same_product()
 {
  var first=new AgentShipmentPreviewLine(Guid.NewGuid(),1,"SKU-1","传感器","只",3,0,3,3,null,"[]"){SourceOrderNumber="SO-A"};
  var second=first with{OrderItemId=Guid.NewGuid(),Position=2,Ordered=2,Remaining=2,Quantity=2,SourceOrderNumber="SO-B"};
  var preview=new AgentShipmentPreview(Guid.NewGuid(),"SO-A、SO-B",1,"客户",Guid.NewGuid(),"仓库",BusinessDate.Today,null,"王工","","收货地址","","","",false,false,[first,second]);
  var proposal=new AgentProposal{Id=Guid.NewGuid(),Kind="shipment",PreviewJson=JsonSerializer.Serialize(preview)};
  var html=await Render<AgentShipmentProposalCard>(proposal);
  Assert.Contains("<small>SO-A</small>",html);
  Assert.Contains("<small>SO-B</small>",html);
 }
 [Fact]public async Task Shipment_update_with_legacy_parameters_keeps_confirmation_controls_visible()
 {
  var values=new AgentShipmentValues(null,"收货人","123","地址","","","");
  var line=new AgentShipmentUpdateLine(null,1,"P-01","型号甲","台",0,0,0,1,2,null,"""[{"Label":"超声通道","Value":{"NumberValue":20}}]""");
  var preview=new AgentShipmentUpdatePreview(Guid.NewGuid(),"DN-001",1,null,"",0,"客户",Guid.NewGuid(),"确认人",BusinessDate.Today,values,values,false,false,[line]){SourceKind="direct"};
  var p=new AgentProposal{Id=Guid.NewGuid(),Kind="shipment",Operation="update",PreviewJson=JsonSerializer.Serialize(preview),ApprovalReady=true,ExpiresAt=DateTime.UtcNow.AddMinutes(10)};
  var html=await Render<AgentProposalCard>(p,isolated:true,showControls:true);
  Assert.Contains("超声通道：20",html);Assert.Contains("确认保存发货修改",html);Assert.DoesNotContain("暂时无法显示",html);
 }
 [Theory][InlineData("项目甲 · 第一批", "项目甲 · 第一批")][InlineData("", "自动生成")]
 public async Task Shipment_title_changes_are_reviewable_without_hiding_confirmation(string title,string expected)
 {
  var before=new AgentShipmentValues(null,"收货人","123","地址","","","");
  var preview=new AgentShipmentUpdatePreview(Guid.NewGuid(),"DN-001",1,null,"",0,"客户",Guid.NewGuid(),"确认人",BusinessDate.Today,before with{Title="旧标题"},before with{Title=title},false,false,[]){SourceKind="direct"};
  var proposal=new AgentProposal{Id=Guid.NewGuid(),Kind="shipment",Operation="update",PreviewJson=JsonSerializer.Serialize(preview),ApprovalReady=true,ExpiresAt=DateTime.UtcNow.AddMinutes(10)};
  var html=await Render<AgentProposalCard>(proposal,isolated:true,showControls:true);
  Assert.Contains("业务标题",html);Assert.Contains("旧标题",html);Assert.Contains(expected,html);Assert.Contains("确认保存发货修改",html);Assert.DoesNotContain("暂时无法显示",html);
  Assert.DoesNotContain("Title",JsonSerializer.Serialize(before)); // Preserve hashes of pre-title pending proposals.
 }
 [Theory]
 [InlineData("", "超声通道：20")]
 [InlineData(",\"Unit\":null", "超声通道：20")]
 [InlineData(",\"Unit\":\"路\"", "超声通道：20 路")]
 public async Task Direct_shipment_parameters_keep_confirmation_controls_visible(string unit,string expected)
 {
  var snapshot="[{\"Label\":\"超声通道\""+unit+",\"Value\":{\"NumberValue\":20}}]";
  var proposal=Card("{}",snapshot);proposal.ApprovalReady=true;
  var html=await Render<AgentProposalCard>(proposal,isolated:true,showControls:true);
  Assert.Contains(expected,html);Assert.Contains("确认保存发货单",html);
  Assert.Contains("type=\"checkbox\"",html);Assert.DoesNotContain("暂时无法显示",html);
 }
 [Fact]public async Task Card_shows_the_product_code_and_the_specification_snapshot()
 {
  var spec=JsonSerializer.Serialize(new LineSpecification{Kind="standard",SpecificationId=Guid.NewGuid(),Version=1,Code="SKU-01",Name="标准规格",Values=[new SpecificationValue{Name="量程",Text="0-10m"}]});
  var html=await Render(Card(spec));
  Assert.Contains("P-01",html);Assert.Contains("型号甲",html);Assert.Contains("SKU-01",html);Assert.Contains("量程",html);
 }
 [Fact]public async Task Card_still_identifies_the_product_when_no_specification_snapshot_exists()
 {
  var html=await Render(Card("{}"));
  Assert.Contains("P-01",html);Assert.Contains("型号甲",html);Assert.DoesNotContain("specification-summary",html);
 }
 [Fact]public async Task Actual_shipment_action_card_shows_the_line_specification()
 {
  var spec=JsonSerializer.Serialize(new LineSpecification{Kind="standard",SpecificationId=Guid.NewGuid(),Version=1,Code="SKU-01",Name="标准规格",Values=[new SpecificationValue{Name="量程",Text="0-10m"}]});
  var preview=new AgentActionPreview("shipment",Guid.NewGuid(),"DN-001",1,"post","draft","posted","",BusinessDate.Today,null,null,"确认实际发货"){Quantities=[new DocumentActionLine("P-01","型号甲","台",2){SpecificationJson=spec}]};
  var proposal=new AgentProposal{Id=Guid.NewGuid(),Kind="shipment",Operation="action",State="pending",PreviewJson=JsonSerializer.Serialize(preview)};
  var html=await Render<AgentActionCard>(proposal);
  Assert.Contains("P-01",html);Assert.Contains("SKU-01",html);Assert.Contains("量程",html);
 }
 [Theory]
 [InlineData("shipment","attachment_receipt","标记签收凭证")]
 [InlineData("contract","attachment_remove","移除单据附件")]
 [InlineData("contract","comment","保存单据备注")]
 [InlineData("order","comment","保存单据备注")]
 [InlineData("order","delivery","更新订单交付资料")]
 public async Task Document_maintenance_history_uses_its_own_preview(string kind,string operation,string title)
 {
  var preview=new AgentMaintenancePreview(kind,operation,Guid.NewGuid(),1,"DN-HISTORY",JsonSerializer.SerializeToElement(new{note="修改前"}),JsonSerializer.SerializeToElement(new{note="历史变更内容"}));
  var proposal=new AgentProposal{Id=Guid.NewGuid(),Kind=kind,Operation=operation,State="confirmed",PreviewJson=JsonSerializer.Serialize(preview)};
  var html=await Render<AgentProposalCard>(proposal);
  Assert.Contains(title,html);Assert.Contains("历史变更内容",html);
  Assert.DoesNotContain("新增发货草稿",html);Assert.DoesNotContain("新增合同草稿",html);
 }
 [Fact]public async Task Invalid_historical_preview_is_isolated_to_its_card()
 {
  var proposal=Card("{}");proposal.PreviewJson="{";
  var html=await Render<AgentProposalCard>(proposal,isolated:true);
  Assert.Contains("此提案详情暂时无法显示",html);
 }
 [Fact]public async Task History_error_boundary_keeps_valid_content_visible()
 {
  var html=await Render<AgentProposalCard>(Card("{}"),isolated:true);
  Assert.Contains("P-01",html);Assert.Contains("型号甲",html);
 }
 [Theory]
 [InlineData("shipment","attachment_receipt","shipments")]
 [InlineData("contract","comment","contracts")]
 public async Task Maintenance_result_links_to_document_instead_of_attachment_or_comment(string kind,string operation,string route)
 {
  var document=Guid.NewGuid();var result=Guid.NewGuid();
  var preview=new AgentMaintenancePreview(kind,operation,document,1,"HISTORY",JsonSerializer.SerializeToElement(new{note="修改前"}),JsonSerializer.SerializeToElement(new{note="修改后"}));
  var proposal=new AgentProposal{Id=Guid.NewGuid(),Kind=kind,Operation=operation,State="confirmed",ResultId=result,PreviewJson=JsonSerializer.Serialize(preview)};
  var html=await Render<AgentProposalResult>(proposal);
  Assert.Contains($"/{route}/{document}",html);Assert.DoesNotContain($"/{route}/{result}",html);
 }
 [Theory]
 [InlineData(false)]
 [InlineData(true)]
 public async Task Switching_history_context_or_revising_same_proposal_recovers_from_previous_render_failure(bool reviseProposal)
 {
  await using var services=new ServiceCollection().AddLogging().AddSingleton<IErrorBoundaryLogger>(new BoundaryLogger()).BuildServiceProvider();
  await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);BoundaryHost? host=null;
  await renderer.Dispatcher.InvokeAsync(async()=>{
   var rendered=await renderer.RenderComponentAsync<BoundaryHost>(ParameterView.FromDictionary(new Dictionary<string,object?>{["Ready"]=(Action<BoundaryHost>)(value=>host=value),["ReviseProposal"]=reviseProposal}));
   Assert.Contains("failed",rendered.ToHtmlString());
   host!.SwitchConversation();
   Assert.Contains("valid history",rendered.ToHtmlString());Assert.DoesNotContain("failed",rendered.ToHtmlString());
  });
 }
 public sealed class BoundaryHost:ComponentBase
 {
  [Parameter]public bool ReviseProposal{get;set;}
  readonly AgentProposal proposal=new(){Id=Guid.NewGuid(),Hash="before"};
  [Parameter]public Action<BoundaryHost> Ready{get;set;}=null!;bool changed;
  protected override void OnInitialized()=>Ready(this);
  public void SwitchConversation(){changed=true;proposal.Hash="after";StateHasChanged();}
  protected override void BuildRenderTree(RenderTreeBuilder b)
  {
   b.OpenComponent<AgentErrorBoundary>(0);b.AddAttribute(1,"Context",ReviseProposal?AgentProposalPresentation.RenderContext(proposal):changed?"second":"first");
   b.AddAttribute(2,"ChildContent",(RenderFragment)(child=>{if(!changed)throw new InvalidOperationException("broken historical card");child.AddContent(0,"valid history");}));
   b.AddAttribute(3,"ErrorContent",(RenderFragment<Exception>)(_=>child=>child.AddContent(0,"failed")));b.CloseComponent();
  }
 }
 static AgentProposal Card(string specification,string parameters="[]")
 {
  var line=new AgentShipmentPreviewLine(null,1,"P-01","型号甲","台",0,0,0,2,null,parameters){SpecificationJson=specification};
  var preview=new AgentShipmentPreview(null,"",0,"客户",Guid.NewGuid(),"确认人",BusinessDate.Today,null,"收货人","123","地址","","","",false,false,[line]){SourceKind="direct",Purpose="sale"};
  return new AgentProposal{Id=Guid.NewGuid(),Kind="shipment",Operation="create",State="pending",PreviewJson=JsonSerializer.Serialize(preview),ExpiresAt=DateTime.UtcNow.AddMinutes(10)};
 }
 static Task<string> Render(AgentProposal proposal)=>Render<AgentShipmentProposalCard>(proposal);
 static async Task<string> Render<T>(AgentProposal proposal,bool isolated=false,bool showControls=false) where T:IComponent
 {
  using var text=new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance);
  await using var services=new ServiceCollection().AddLogging().AddSingleton<IErrorBoundaryLogger>(new BoundaryLogger()).AddSingleton(text).AddSingleton<IJSRuntime>(new Js()).AddSingleton(new WorkspaceService(null!,null!)).BuildServiceProvider();
  await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  var html=await renderer.Dispatcher.InvokeAsync(async()=> {
   var parameters=new Dictionary<string,object?>{["Proposal"]=proposal};
   if(typeof(T).GetProperty("ShowControls") is not null)parameters["ShowControls"]=showControls;
   if(!isolated)return (await renderer.RenderComponentAsync<T>(ParameterView.FromDictionary(parameters))).ToHtmlString();
   RenderFragment child=b=>{b.OpenComponent<T>(0);b.AddAttribute(1,"Proposal",proposal);b.AddAttribute(2,"ShowControls",showControls);b.CloseComponent();};
   RenderFragment<Exception> error=_=>b=>b.AddContent(0,"此提案详情暂时无法显示");
   return (await renderer.RenderComponentAsync<AgentErrorBoundary>(ParameterView.FromDictionary(new Dictionary<string,object?>{["Context"]="card:"+proposal.Id,["ChildContent"]=child,["ErrorContent"]=error}))).ToHtmlString();
  });
  return WebUtility.HtmlDecode(html);
 }
 sealed class BoundaryLogger:IErrorBoundaryLogger{public ValueTask LogErrorAsync(Exception exception)=>ValueTask.CompletedTask;}
 sealed class Js:IJSRuntime
 {
  public ValueTask<T> InvokeAsync<T>(string id,object?[]? args)=>ValueTask.FromResult(default(T)!);
  public ValueTask<T> InvokeAsync<T>(string id,CancellationToken token,object?[]? args)=>InvokeAsync<T>(id,args);
 }
}
