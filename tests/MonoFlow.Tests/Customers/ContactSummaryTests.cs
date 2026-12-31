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
using MonoFlow.Web.Components.Shared;
using MonoFlow.Web.Components.Customers;
using MonoFlow.Web.Components.Fulfillment;
using Xunit;
namespace MonoFlow.Tests;
public sealed class ContactSummaryTests
{
 [Fact]public async Task Order_delivery_summary_keeps_units_separate_and_explains_terminated_quantities()
 {
  var html=await Render<OrderDeliveryQuantities>(new(){["Value"]=new DeliveryQuantity[]{new("检测仪","台",5,2,2,1),new("探头","套",3,0,3,0)}});
  var details=html.IndexOf("<details",StringComparison.Ordinal);
  Assert.True(details>0);Assert.Contains("检测仪",html[..details]);Assert.DoesNotContain("探头",html[..details]);Assert.Contains("探头",html[details..]);
  Assert.Contains("已发 2 / 5 台",html);Assert.Contains("终止 1 台",html);Assert.Contains("已发 0 / 3 套",html);Assert.DoesNotContain("/ 8",html);
 }
 [Fact]public async Task Customer_business_panel_links_each_list_to_customer_and_encodes_record_titles()
 {
  var customer=new Customer{Id=Guid.NewGuid(),Code="C-OVERVIEW",Name="概览客户"};var order=Guid.NewGuid();
  var data=new CustomerBusinessOverview(customer,new(){CustomerId=customer.Id,ContactName="张工",ContactPhone="0013800000000",OrderCount=1,OpenOrderCount=1},[
   new("order",1,[new(order,"SO-OVERVIEW","<设备采购>",BusinessDate.Today,"confirmed"){DeliveryStatus="unshipped"}]){Filters=[new("进行中","confirmed",1)]},new("loan",0,[]){Filters=[new("逾期","overdue",0)]}]);
  var html=await Render<CustomerBusinessPanel>(new(){["Data"]=data},decode:false);
  Assert.Contains($"orders?customer={customer.Id}",html);Assert.Contains($"loans?customer={customer.Id}",html);Assert.Contains($"orders/{order}",html);
  Assert.Contains("0013800000000",html);Assert.Contains("&lt;",html);Assert.DoesNotContain("<设备采购>",html);Assert.DoesNotContain("¥",html);
  Assert.DoesNotContain("contracts?customer",html);Assert.DoesNotContain("shipments?customer",html);
  Assert.Contains($"orders?customer={customer.Id}&amp;status=confirmed",html);Assert.Contains($"loans?customer={customer.Id}&amp;status=overdue",html);Assert.Contains("returnTo=customers%2F",html);
 }
 [Fact]public async Task Customer_followup_view_does_not_reuse_an_older_promise_when_latest_record_has_none()
 {
  var html=await Render<CustomerFollowUpView>(new(){["Value"]=new CustomerListSummary{LastContactOn=BusinessDate.Today}});
  Assert.Contains(BusinessDate.Today.ToString("yyyy-MM-dd"),html);Assert.DoesNotContain("约定联系",html);
  html=await Render<CustomerFollowUpView>(new(){["Value"]=new CustomerListSummary{LastContactOn=BusinessDate.Today.AddDays(-3),FollowUpOn=BusinessDate.Today}});
  Assert.Contains("约定联系",html);Assert.Contains("tag amber",html);
 }
 [Fact]public async Task Alias_proposal_shows_product_status_and_links_to_that_products_aliases()
 {
  var id=Guid.NewGuid();var before=JsonSerializer.SerializeToElement(new{status="unsubmitted",source=""});var after=JsonSerializer.SerializeToElement(new{status="pending",source="客户邮件",product=new{id,code="P-001",name="真实型号"}});
  var preview=new AgentMaintenancePreview("product_alias","submit",Guid.NewGuid(),0,"客户叫法",before,after);
  var p=new AgentProposal{Id=Guid.NewGuid(),Kind="product_alias",Operation="submit",State="confirmed",ResultId=preview.Id,ResultNumber="客户叫法",PreviewJson=JsonSerializer.Serialize(preview)};
  var html=await Render<AgentProposalResult>(new(){["Proposal"]=p});Assert.Contains("提交产品别名",html);Assert.Contains("真实型号",html);Assert.Contains("P-001",html);Assert.Contains("待审核",html);Assert.Contains("客户邮件",html);Assert.Contains($"/products/{id}/aliases",html);Assert.DoesNotContain("unsubmitted",html);
 }

 [Fact]public async Task Bank_details_share_read_only_rendering_and_keep_identifiers_as_text()
 {
  var html=await Render<BankDetailsFields>(new(){["AccountName"]="<账户>",["BankName"]="测试支行",["BankAccount"]="001234",["BankCode"]="003071000001"});
  Assert.Contains("001234",html);Assert.Contains("003071000001",html);Assert.Contains("银行行号",html);Assert.DoesNotContain("<input",html);
  var editable=await Render<BankDetailsFields>(new(){["Editable"]=true,["BankCode"]="003071000001"});Assert.Contains("value=\"003071000001\"",editable);Assert.DoesNotContain("type=\"number\"",editable);
 }

 [Theory][InlineData(false)][InlineData(true)]
 public async Task Missing_contact_is_one_neutral_summary(bool whitespace)
 {
  var contact=whitespace?new ContactSnapshot(null," ","\t","\n"):null;
  var html=await Render<ContactSnapshotView>(new(){["Value"]=contact,["Label"]="报价联系人"});
  Assert.Contains("暂未添加",html);Assert.DoesNotContain("document-empty-value",html);Assert.DoesNotContain("role=\"alert\"",html);
 }
 [Fact]public async Task Archived_contract_contact_review_shows_both_snapshots()
 {
  var id=Guid.NewGuid();
  var document=new DocumentCorrectionDocument("contract",id,"CT-1",1,Guid.NewGuid(),"archived",[]){
   HistoricalArchive=true,Contact=new(new(null,"陈工","111","before@example.com"),new(null,"陈工","222","after@example.com"))};
  var preview=new DocumentCorrectionPreview("contract",id,"CT-1","核对原件","",[document]);
  var html=await Render<MonoFlow.Web.Components.Sales.DocumentCorrectionChanges>(new(){["Preview"]=preview});
  Assert.Contains("修改前",html);Assert.Contains("修改后",html);
  Assert.Contains("111",html);Assert.Contains("222",html);Assert.Contains("before@example.com",html);Assert.Contains("after@example.com",html);
 }
 [Fact]public async Task Partial_contact_keeps_known_details_and_marks_only_the_missing_field()
 {
  var contact=new ContactSnapshot(null,"王工","13800000000","");
  var html=await Render<ContactSnapshotView>(new(){["Value"]=contact});
  Assert.Contains("王工",html);Assert.Contains("13800000000",html);Assert.Contains("document-empty-value",html);Assert.DoesNotContain("暂未添加",html);Assert.Equal("",contact.Email);
 }
 [Fact]public async Task Contact_text_is_encoded_instead_of_interpreted_as_markup()
 {
  var html=await Render<ContactSnapshotView>(new(){["Value"]=new ContactSnapshot(null,"<script>alert(1)</script>","","")},decode:false);
  Assert.DoesNotContain("<script>",html);Assert.Contains("&lt;script&gt;",html);
 }
 [Theory][InlineData(false)][InlineData(true)]
 public async Task Empty_editor_exposes_an_entry_only_in_edit_mode(bool editable)
 {
  var html=await Render<ContactEditor>(new(){["Editable"]=editable,["Value"]=ContactSnapshot.Empty});
  Assert.DoesNotContain("<input",html);Assert.Contains("暂未添加",html);Assert.Equal(editable,html.Contains("选择联系人"));
 }
 [Fact]public async Task Agent_preview_uses_the_same_empty_summary_without_optional_field_errors()
 {
  var d=new AgentQuotePreview("quotation",Guid.NewGuid(),"确认人",Guid.NewGuid(),"QA-C","客户",1,BusinessDate.Today,null,"","","","","",null,new(100,100,0,100),false,[]){Contact=ContactSnapshot.Empty};
  var proposal=new AgentProposal{Id=Guid.NewGuid(),Kind="quotation",State="pending",PreviewJson=JsonSerializer.Serialize(d)};
  var html=await Render<AgentProposalCard>(new(){["Proposal"]=proposal,["ShowControls"]=false});
  Assert.Contains("contact-summary",html);Assert.Contains("暂未添加",html);Assert.DoesNotContain("联系人电话未填写",html);
 }
 [Fact]public async Task Absent_readonly_billing_snapshot_does_not_instruct_users_to_save_it()
 {
  var html=await Render<BillingEditor>(new(){["Editable"]=false});Assert.Contains("本单据未保存开票资料。",html);Assert.DoesNotContain("首次保存",html);Assert.DoesNotContain("<button",html);
 }
 static async Task<string> Render<T>(Dictionary<string,object?> parameters,bool decode=true) where T:IComponent
 {
  using var text=new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance);
  await using var services=new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton<IJSRuntime>(new Js()).AddSingleton(new WorkspaceService(null!,null!)).BuildServiceProvider();
  await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  var html=await renderer.Dispatcher.InvokeAsync(async()=> (await renderer.RenderComponentAsync<T>(ParameterView.FromDictionary(parameters))).ToHtmlString());return decode?WebUtility.HtmlDecode(html):html;
 }
 sealed class Js:IJSRuntime
 {
  public ValueTask<T> InvokeAsync<T>(string id,object?[]? args)=>ValueTask.FromResult(default(T)!);
  public ValueTask<T> InvokeAsync<T>(string id,CancellationToken token,object?[]? args)=>InvokeAsync<T>(id,args);
 }
}
