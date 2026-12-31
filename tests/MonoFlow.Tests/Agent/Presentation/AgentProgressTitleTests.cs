using System.Globalization;
using System.Resources;
using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;

public sealed class AgentProgressTitleTests
{
 [Fact]public void Registered_tools_have_specific_business_labels()
 {
  var actor=new Actor(Guid.NewGuid(),Guid.NewGuid(),"test",true,PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToArray());
  var generic=new[]{"准备并核对业务提案","查找业务单据","核对单据详情","处理当前操作"};
  var missing=AgentService.AvailableTools(actor,stateActions:true,artifacts:true).Where(t=>generic.Contains(AgentProgressTitles.Label(t.Name))).Select(t=>t.Name);
  Assert.Empty(missing);
  var resources=new ResourceManager("MonoFlow.Web.Resources.Interface",typeof(UiText).Assembly);
  foreach(var tool in AgentService.AvailableTools(actor,stateActions:true,artifacts:true))foreach(var language in new[]{"zh-CN","en-US"})Assert.NotNull(resources.GetString(AgentProgressTitles.Label(tool.Name),CultureInfo.GetCultureInfo(language)));
 }
 [Theory]
 [InlineData("search_products","{\"search\":\"IF-PB\",\"page\":2}","{0} · 第 {1} 页","IF-PB","2")]
 [InlineData("search_tools","{\"query\":\"prepare_product_specifications\"}","准备调整销售规格")]
 [InlineData("search_tools","{\"query\":\"get_products search_products list_products\"}","{0} 项指定功能","3")]
 [InlineData("search_tools","{\"group\":\"document\"}","文档与模板功能")]
 [InlineData("get_products","{\"ids\":[\"one\",\"two\"]}","{0} 个型号","2")]
 [InlineData("prepare_operations","{\"steps\":[{},{}]}","{0} 项操作","2")]
 [InlineData("edit_word","{\"name\":\"客户报价.docx\"}","{0}","客户报价.docx")]
 public void Active_titles_show_search_scope_names_or_counts(string tool,string arguments,string key,params string[] values)
 {
  var title=AgentProgressTitles.ForCall(tool,arguments);Assert.NotNull(title);Assert.Equal(key,title.Key);Assert.Equal(values,title.Values);
 }
 [Fact]public void Titles_keep_raw_bodies_prices_and_internal_ids_out_and_bound_long_values()
 {
  var id=Guid.NewGuid();var arguments=JsonSerializer.Serialize(new{customerId=id,terms="secret terms",lines=new[]{new{skuCode="A",unitPrice=12345}}});
  Assert.Equal(new[]{"1"},AgentProgressTitles.ForCall("prepare_order",arguments)!.Values);
  Assert.Null(AgentProgressTitles.ForCall("get_product",JsonSerializer.Serialize(new{id})));
  var title=AgentProgressTitles.ForCall("search_products",JsonSerializer.Serialize(new{search="很长\n"+new string('名',200)}))!;
  Assert.InRange(title.Values[0].Length,1,37);Assert.DoesNotContain('\n',title.Values[0]);
  Assert.Null(AgentProgressTitles.ForCall("get_products","broken JSON"));
  Assert.Null(AgentProgressTitles.FromResult("get_product","{\"status\":\"blocked\",\"product\":{\"code\":\"secret\"}}"));
  Assert.Equal(new[]{"IF-1"},AgentProgressTitles.FromResult("get_product","{\"product\":{\"code\":\"IF-1\",\"name\":\"产品\",\"price\":12345},\"body\":\"secret\"}")!.Values);
 }
 [Fact]public void Dynamic_titles_translate_labels_but_preserve_business_names_and_legacy_labels_upgrade()
 {
  var resources=new ResourceManager("MonoFlow.Web.Resources.Interface",typeof(UiText).Assembly);
  string Translate(string key)=>resources.GetString(key,CultureInfo.GetCultureInfo("en-US"))??key;
  var call=new AgentProgressEvent(Guid.Empty,1,1,"tool_started","prepare_product_update","准备并核对业务提案","running"){TitleDetail=new("{0}","IF-1")};
  Assert.Equal("Preparing product changes · IF-1",AgentProgressHeading.ToolTitle(call,Translate));
  var model=call with{Sequence=3,Kind="model",Text="正在组织回复或选择工具",TitleDetail=null};
  var result=call with{Sequence=2,Kind="tool_completed",Status="completed"};
  Assert.Equal("Checking the result: Preparing product changes · IF-1",AgentProgressHeading.Text([call,result,model],true,false,false,Translate));
  Assert.Equal("Checking the result…",AgentProgressHeading.Text([call,result,result with{Sequence=3,Tool="commit_proposal",TitleDetail=null},model with{Sequence=4}],true,false,false,Translate));
 }
}

public sealed partial class AgentReplyProgressRenderingTests
{
 [Fact]public async Task Tool_and_stage_titles_share_authorized_result_details_and_escape_names()
 {
  var first=Turn("ready");var second=Turn("running");second.ContinuationProposalId=Guid.NewGuid();
  var start=Event(first,1,"tool_started","读取型号详情") with{Tool="get_product"};
  var end=Event(first,2,"tool_completed","读取型号详情") with{Tool="get_product",TitleDetail=new("{0}","IF-PB<script>")};
  var next=Event(second,1,"tool_started","准备组合操作","running") with{Tool="prepare_operations",TitleDetail=new("{0} 项操作","8")};
  var html=await Render<MonoFlow.Web.Components.Agent.AgentTurnProgress>(new(){["Turns"]=new[]{first,second},["Events"]=new[]{start,end,next},["Running"]=true},decode:false);
  var decoded=System.Net.WebUtility.HtmlDecode(html);
  Assert.Contains("第 1 阶段 · 查看产品详情 · IF-PB<script>",decoded);
  Assert.Contains("第 2 阶段 · 准备组合操作 · 8 项操作",decoded);
  Assert.Contains("准备组合操作 · 8 项操作</span>",decoded);Assert.DoesNotContain("<script>",html);
 }
}
