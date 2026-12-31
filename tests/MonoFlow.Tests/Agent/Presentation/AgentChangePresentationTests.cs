using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;

namespace MonoFlow.Tests;

public sealed class AgentChangePresentationTests
{
 static JsonElement Json(string json)=>JsonSerializer.Deserialize<JsonElement>(json);
 static IReadOnlyList<AgentChangePresentation.Group> Diff(string before,string after)=>AgentChangePresentation.Groups(Json(before),Json(after),"产品",s=>s,v=>v.ToString());

 [Fact]public void Updated_sku_moved_to_end_is_compared_with_its_own_identity()
 {
  var groups=Diff("""[{"id":"mini","code":"MINI","name":"Mini","isDefault":true},{"id":"std","code":"STD","name":"Standard","isDefault":false}]""",
   """[{"id":"std","code":"STD","name":"Standard","isDefault":true},{"id":"mini","code":"MINI","name":"Mini","isDefault":false}]""");
  Assert.Equal(2,groups.Count);Assert.All(groups,g=>{Assert.Equal("修改",g.Action);Assert.Equal("isDefault",Assert.Single(g.Rows).Label);});
  Assert.Equal("STD · Standard",groups[0].Title);Assert.Equal("True",groups[0].Rows[0].After);
 }
 [Fact]public void Reordered_attributes_and_version_counters_are_not_business_changes()
 {
  Assert.Empty(Diff("""[{"id":"a","name":"箱子","version":1,"priceVersion":1,"values":[{"name":"尺寸","text":"26×23"},{"name":"型号","text":"S3035"}]}]""",
   """[{"id":"a","name":"箱子","version":2,"priceVersion":2,"values":[{"name":"型号","text":"S3035"},{"name":"尺寸","text":"26×23"}]}]"""));
 }
 [Fact]public void Added_and_removed_objects_are_distinct_even_when_their_names_match()
 {
  var groups=Diff("""[{"id":"old","code":"OLD","name":"箱子"}]""","""[{"id":"new","code":"NEW","name":"箱子"}]""");
  Assert.Equal(new[]{"新增","删除"},groups.Select(g=>g.Action));
  Assert.All(groups[0].Rows,r=>Assert.Equal("—",r.Before));Assert.All(groups[1].Rows,r=>Assert.Equal("—",r.After));
 }
 [Fact]public void Attribute_changes_include_the_name_and_unit_without_positional_paths()
 {
  var group=Assert.Single(Diff("""[{"id":"a","name":"箱子","values":[{"name":"长度","number":26,"unit":"cm"},{"name":"型号","text":"S3035"}]}]""",
   """[{"id":"a","name":"箱子","values":[{"name":"型号","text":"S3035"},{"name":"长度","number":30,"unit":"cm"}]}]"""));
  var row=Assert.Single(group.Rows);Assert.Equal("values · 长度",row.Label);Assert.Equal("26 cm",row.Before);Assert.Equal("30 cm",row.After);
 }
 [Fact]public void Price_tiers_match_by_numeric_threshold_and_report_removed_tiers()
 {
  var groups=Diff("""{"prices":[{"minimum":1.00,"unitPrice":100},{"minimum":10,"unitPrice":90}]}""",
   """{"prices":[{"minimum":10,"unitPrice":80},{"minimum":20,"unitPrice":70}]}""");
  Assert.Equal(new[]{"修改","新增","删除"},groups.Select(g=>g.Action));Assert.Equal("unitPrice",Assert.Single(groups[0].Rows).Label);
  Assert.Equal("90",groups[0].Rows[0].Before);Assert.Equal("80",groups[0].Rows[0].After);
 }
 [Fact]public void Ambiguous_collections_use_whole_snapshots_instead_of_invented_pairs()
 {
  var group=Assert.Single(Diff("""{"members":[{"name":"同名","role":"a"},{"name":"同名","role":"b"}]}""",
   """{"members":[{"name":"同名","role":"c"},{"name":"同名","role":"b"}]}"""));
  Assert.Equal("members",Assert.Single(group.Rows).Label);
 }
 [Fact]public void Nested_contacts_and_parameters_use_ids_not_order()
 {
  Assert.Empty(Diff("""{"contacts":[{"id":"a","name":"甲"},{"id":"b","name":"乙"}],"parameters":[{"definitionId":"x","numberValue":1},{"definitionId":"y","numberValue":2}]}""",
   """{"contacts":[{"id":"b","name":"乙"},{"id":"a","name":"甲"}],"parameters":[{"definitionId":"y","numberValue":2},{"definitionId":"x","numberValue":1.0}]}"""));
 }
}

public sealed partial class AgentReplyProgressRenderingTests
{
 [Fact]public async Task Maintenance_card_groups_changes_and_completed_result_links_to_specifications()
 {
  var id=Guid.NewGuid();
  var preview=new AgentMaintenancePreview("product","specifications",id,1,"EX-CASE · 仪器转运箱",
   JsonSerializer.Deserialize<JsonElement>("""[{"id":"mini","code":"MINI","name":"Mini 版","isDefault":true,"priceVersion":0}]"""),
   JsonSerializer.Deserialize<JsonElement>("""[{"id":"std","code":"STD","name":"专家版","isDefault":true,"priceVersion":1},{"id":"mini","code":"MINI","name":"Mini 版","isDefault":false,"priceVersion":0}]"""));
  var proposal=new AgentProposal{Kind="product",Operation="specifications",State="confirmed",ResultId=id,ResultNumber="EX-CASE",PreviewJson=JsonSerializer.Serialize(preview)};
  var html=await Render<AgentMaintenanceCard>(new(){["Proposal"]=proposal,["ShowControls"]=false});
  Assert.Contains("STD · 专家版",html);Assert.Contains("MINI · Mini 版",html);Assert.Contains("新增",html);Assert.Contains("修改",html);
  Assert.DoesNotContain("价格版本",html);Assert.DoesNotContain("1 · 编码",html);Assert.DoesNotContain("<table",html);
  html=await Render<AgentProposalResult>(new(){["Proposal"]=proposal});
  Assert.Contains("已执行 · 新增及变更销售规格",html);Assert.Contains("查看变更",html);Assert.Contains($"/products/{id}/specifications",html);Assert.DoesNotMatch("<details[^>]*\\sopen",html);
 }
 [Theory][InlineData("cancelled","已取消")][InlineData("pending","已过期")][InlineData("invalid","已失效")]
 public async Task Inactive_body_card_never_claims_it_is_waiting_for_confirmation(string state,string expected)
 {
  var proposal=new AgentProposal{Kind="contract",Operation="body_output",State=state,ExpiresAt=DateTime.UtcNow.AddDays(-1),PreviewJson=JsonSerializer.Serialize(new ContractOutputPreview(Guid.NewGuid(),"CT-1",1,1,Guid.NewGuid(),"docx","合同","",""))};
  var html=await Render<AgentContractBodyCard>(new(){["Proposal"]=proposal});
  Assert.Contains(expected,html);Assert.DoesNotContain("待核对确认",html);Assert.DoesNotContain("agent-review-controls",html);
 }
}
