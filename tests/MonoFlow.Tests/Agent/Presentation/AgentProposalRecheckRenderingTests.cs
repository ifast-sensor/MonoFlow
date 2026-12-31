using System.Text.Json;
using Microsoft.AspNetCore.Components;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using MonoFlow.Web.Components.Agent;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentReplyProgressRenderingTests
{
 [Theory]
 [InlineData(true,false,"新增销售规格","确认新增")]
 [InlineData(false,true,"销售规格变更","确认保存变更")]
 [InlineData(true,true,"新增及变更销售规格","确认保存变更")]
 public async Task Sku_card_names_the_actual_changes_even_when_rows_are_reordered(bool add,bool edit,string title,string confirm)
 {
  var existing=new{id=Guid.NewGuid(),code="Q9",name="Q9"};
  var next=existing with{name=edit?"Q9 修订":existing.name};
  var added=new{id=Guid.NewGuid(),code="SMA",name="SMA"};
  var preview=new AgentMaintenancePreview("product","specifications",Guid.NewGuid(),1,"探头",
   JsonSerializer.SerializeToElement(new[]{existing}),JsonSerializer.SerializeToElement(add?new[]{added,next}:new[]{next}));
  var proposal=new AgentProposal{Kind="product",Operation="specifications",State="pending",ApprovalReady=true,
   ExpiresAt=DateTime.UtcNow.AddMinutes(10),PreviewJson=JsonSerializer.Serialize(preview)};
  var html=await Render<AgentMaintenanceCard>(new(){["Proposal"]=proposal});
  Assert.Contains(title,html);Assert.Contains(confirm,html);Assert.Equal(title,AgentProposalPresentation.Action(proposal));
 }
 [Theory][InlineData("docx",false)][InlineData("xlsx",true)]
 public async Task Output_links_and_xiaoyi_use_the_same_template_preview(string format,bool pdf)
 {
  var id=Guid.NewGuid();var html=await Render<MonoFlow.Web.Components.Documents.DocumentOutputLinks>(new(){["Id"]=id,["Format"]=format,["HasOffice"]=true,["HasPdf"]=pdf});
  Assert.Contains($"document-outputs/{id}/preview",html);Assert.Contains("预览并打印",html);Assert.Equal(pdf,html.Contains("系统版式 PDF"));
  var progress=new AgentProgressEvent(Guid.NewGuid(),1,1,"tool_completed","generate_document_output","","completed"){Outputs=[new(id,"DOC-001",format,"ready",1)]};
  html=await Render<AgentTurnOutputs>(new(){["Events"]=new[]{progress}});Assert.Contains($"document-outputs/{id}/preview",html);Assert.Contains("预览并打印",html);
  html=await Render<AgentTurnOutputs>(new(){["Events"]=new[]{progress with{Outputs=[new(id,"DOC-001",format,"failed",1)]}}});Assert.DoesNotContain("预览并打印",html);
 }
 [Theory][InlineData(false)][InlineData(true)]
 public async Task Confirmed_order_contact_card_shows_before_after_and_approval(bool clear)
 {
  var before=new CommercialUpdateValues(null,"","",null,new(100,100,0,100),false,false,[]){Contact=new(null,"原商务","111","")};
  var after=before with{Contact=clear?ContactSnapshot.Empty:new(null,"新商务","222","")};
  var preview=new CommercialUpdatePreview("order",Guid.NewGuid(),"SO-CONTACT",3,1,Guid.Empty,Guid.NewGuid(),"C-01","客户",1,Guid.NewGuid(),"负责人",Guid.NewGuid(),"确认人",BusinessDate.Today,"CNY","收货人","999","地址","","",before,after){AdjustmentReason="客户指定商务联系人"};
  var proposal=new AgentProposal{Id=Guid.NewGuid(),Kind="order",Operation="update",State="pending",ApprovalReady=true,ExpiresAt=DateTime.UtcNow.AddMinutes(10),PreviewJson=JsonSerializer.Serialize(preview)};
  var html=await Render<AgentCommercialUpdateCard>(new(){["Proposal"]=proposal});
  Assert.Contains("联系人变更",html);Assert.Contains("原商务",html);Assert.Contains("111",html);Assert.Contains("修改前",html);Assert.Contains("修改后",html);
  if(!clear){Assert.Contains("新商务",html);Assert.Contains("222",html);}
  Assert.Contains("确认保存单据修改",html);Assert.DoesNotContain("<table",html);Assert.DoesNotContain("暂时无法显示",html);
 }
 [Theory]
 [InlineData("pending",true,false,true)]
 [InlineData("pending",true,true,true)]
 [InlineData("pending",false,false,false)]
 [InlineData("confirmed",true,false,false)]
 [InlineData("cancelled",true,false,false)]
 [InlineData("superseded",true,false,false)]
 public async Task Expired_pending_cards_offer_recheck_and_disable_it_while_busy(string state,bool expired,bool busy,bool show)
 {
  var proposal=new AgentProposal{Id=Guid.NewGuid(),Kind="operations",Operation="batch",State=state,ExpiresAt=DateTime.UtcNow.AddMinutes(expired?-1:10),PreviewJson=JsonSerializer.Serialize(new AgentOperationsPlan([]))};
  var html=await Render<AgentProposalResult>(new(){["Proposal"]=proposal,["Busy"]=busy,["Rechecked"]=EventCallback.Factory.Create(new object(),()=>{})});
  Assert.Equal(show,html.Contains(">重新核对</button>"));Assert.Equal(show&&busy,html.Contains("disabled"));Assert.DoesNotContain("确认执行",html);
  var history=await Render<AgentProposalResult>(new(){["Proposal"]=proposal});Assert.DoesNotContain(">重新核对</button>",history);
 }
 [Theory][InlineData(true,"pending",true)][InlineData(true,"confirmed",false)][InlineData(false,"pending",false)]
 public async Task Shared_proposal_executor_display_does_not_designate_one_member(bool group,string state,bool shared)
 {
  RenderFragment child=builder=>{builder.OpenComponent<AgentProposalExecutor>(0);builder.AddAttribute(1,"Proposal",new AgentProposal{State=state});builder.AddAttribute(2,"Name","原准备人");builder.AddAttribute(3,"NewOwner",true);builder.CloseComponent();};
  var html=await Render<CascadingValue<bool>>(new(){["Name"]="GroupProposal",["Value"]=group,["ChildContent"]=child});
  Assert.Equal(shared,html.Contains("任一有权限成员确认，并成为负责人"));Assert.Equal(!shared,html.Contains("原准备人"));Assert.DoesNotContain("指定确认人",html);
 }
 [Fact]public async Task Operations_card_offers_precheck_and_locates_the_conflicting_step()
 {
  var actionId=Guid.NewGuid();var customerId=Guid.NewGuid();
  var actionJson=JsonSerializer.Serialize(new{Kind="order",Id=actionId,Number="SO-PRECHECK",Version=3,Action="confirm",Before="draft",After="confirmed",Note="",Date=(string?)null,FileId=(Guid?)null,OrderVersion=(long?)null,Effect="",ActionLabel="确认订单",Transition="",DefinitionId=Guid.Empty,FlowVersion=1,FromStage="草稿",ToStage="已确认",Quantities=Array.Empty<object>(),EvidenceName="",EvidenceHash=""});
  var action=new AgentProposal{Id=Guid.NewGuid(),Hash="a",Kind="order",Operation="action",State="pending",PreviewJson=actionJson};
  var before=JsonSerializer.SerializeToElement(new{id=customerId,version=2,name="客户甲",shortName="甲"});
  var after=JsonSerializer.SerializeToElement(new{name="客户甲",shortName="新简称"});
  var customerPreview=new AgentMaintenancePreview("customer","update",customerId,2,"客户甲",before,after);
  var customer=new AgentProposal{Id=Guid.NewGuid(),Hash="b",Kind="customer",Operation="update",State="pending",PreviewJson=JsonSerializer.Serialize(customerPreview)};
  var plan=new AgentOperationsPlan([new("confirm","prepare_business_action",[],action,actionId,3),new("rename","prepare_customer_update",[],customer,customerId,2)]);
  var parent=new AgentProposal{Id=Guid.NewGuid(),Hash="plan",Kind="operations",Operation="batch",State="pending",ExpiresAt=DateTime.UtcNow.AddMinutes(10),ApprovalReady=true,PreviewJson=JsonSerializer.Serialize(plan)};
  var plain=await Render<AgentOperationsCard>(new(){["Proposal"]=parent});
  Assert.DoesNotContain("核对来源与版本",plain);Assert.Contains("确认后会执行以下单据动作。",plain);Assert.Contains("确认订单",plain);Assert.Contains("草稿 → 已确认",plain);
  var precheck=new AgentOperationsPrecheck(false,"operation_conflict","组合操作的来源、版本或明细已变化，整组未保存，请重新准备。",[new("confirm","prepare_business_action","ready"),new("rename","prepare_customer_update","conflict","operation_conflict","组合操作的来源、版本或明细已变化，整组未保存，请重新准备。",["$.shortName: 甲 -> 新简称"])]);
  var noRecheck=await Render<AgentOperationsCard>(new(){["Proposal"]=parent,["Precheck"]=precheck,["Prechecked"]=EventCallback.Factory.Create(new object(),()=>{})});
  Assert.DoesNotContain("让小易重新核对并更新这张卡",noRecheck);
  var html=await Render<AgentOperationsCard>(new(){["Proposal"]=parent,["Precheck"]=precheck,["Prechecked"]=EventCallback.Factory.Create(new object(),()=>{}),["RecheckRequested"]=EventCallback.Factory.Create(new object(),()=>{})});
  Assert.Contains("核对来源与版本",html);Assert.Contains("组合操作的来源、版本或明细已变化",html);Assert.Contains("第 2 项",html);Assert.Contains("prepare_customer_update",html);Assert.Contains("$.shortName: 甲 -> 新简称",html);
  Assert.Contains("让小易重新核对并更新这张卡",html);Assert.Contains("不会自动确认或保存",html);
  parent.State="confirmed";
  var completed=await Render<AgentOperationsCard>(new(){["Proposal"]=parent});
  Assert.DoesNotContain("确认后会执行以下单据动作。",completed);
  Assert.Contains("以下操作已完成",completed);
 }
 [Theory]
 [InlineData("archived",120,true)]
 [InlineData("archived",100,false)]
 [InlineData("signed",120,false)]
 public async Task Contract_receipt_correction_warns_only_for_archived_total_changes(string status,int amount,bool expected)
 {
  var id=Guid.NewGuid();
  var document=new DocumentCorrectionDocument("contract",id,"CT-1",1,Guid.NewGuid(),status,[]){BeforeAmount=100,Amount=amount};
  var preview=new DocumentCorrectionPreview("contract",id,"CT-1","核对原件","",[document]);
  var html=await Render<MonoFlow.Web.Components.Sales.DocumentCorrectionChanges>(new(){["Preview"]=preview});
  Assert.Equal(expected,html.Contains("需重新复核结清"));
 }
 [Fact]public async Task Contract_receipt_reversal_shows_original_payment_without_addition_label()
 {
  var preview=new AgentMaintenancePreview("contract","receipt",Guid.NewGuid(),1,"采购合同",JsonSerializer.SerializeToElement(new{}),JsonSerializer.SerializeToElement(new{操作="冲销回款",原付款方="甲公司",原流水号="TX-102"})){Number="CT-47"};
  var proposal=new AgentProposal{Id=Guid.NewGuid(),Kind="contract",Operation="receipt",State="pending",PreviewJson=JsonSerializer.Serialize(preview)};
  var html=await Render<AgentMaintenanceCard>(new(){["Proposal"]=proposal,["ShowControls"]=false});
  Assert.Contains("CT-47",html);Assert.Contains("冲销回款",html);Assert.Contains("甲公司",html);Assert.Contains("TX-102",html);
  Assert.DoesNotContain("新增",html);
 }
 [Fact]public async Task Direct_archive_confirmation_renders_business_labels_and_contract_link()
 {
  var id=Guid.NewGuid();var preview=new AgentMaintenancePreview("contract","archive_import",id,0,"客户技术协议",JsonSerializer.SerializeToElement(new{}),JsonSerializer.SerializeToElement(new{customer="客户",title="客户技术协议",date="2026-11-04",amount=(decimal?)null,source="历史合同",meaning="历史备查，可按原件补录标的",file="合同.pdf"}));
  var p=new AgentProposal{Id=Guid.NewGuid(),Kind="contract",Operation="archive_import",State="pending",ApprovalReady=true,ExpiresAt=DateTime.UtcNow.AddHours(1),PreviewJson=JsonSerializer.Serialize(preview)};
  var html=await Render<AgentMaintenanceCard>(new(){["Proposal"]=p});Assert.Contains("历史合同归档",html);Assert.Contains("含税总额",html);Assert.Contains("未填写，可继续保存",html);Assert.Contains("合同.pdf",html);Assert.DoesNotContain("任务内容",html);
  p.State="confirmed";html=await Render<AgentMaintenanceCard>(new(){["Proposal"]=p});Assert.Contains($"/contracts/{id}?section=files",html);
 }
}
