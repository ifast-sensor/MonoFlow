using System.Text.Json;
using System.Xml.Linq;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class TemplateGroupingTests
{
    static readonly XNamespace W="http://schemas.openxmlformats.org/wordprocessingml/2006/main",S="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    [Theory][InlineData("docx")][InlineData("xlsx")]
    public void Separate_groups_render_once_in_template_order_and_empty_groups_do_not_copy_samples(string format)
    {
        var (source,structure,mapping)=Fixture(format);
        var sample=TemplateTrialData.Samples("quotation",mapping)[1];
        // Interleaved source order must still be routed to the right physical section.
        var data=sample with{Items=sample.Items.Take(3).Reverse().ToList()};
        var bytes=new OfficeTemplateRenderer().Render(format,"quotation",source,mapping,data);
        var filled=new OfficeTemplateInspector().Inspect("out."+format,bytes);
        var products=filled.Nodes.Where(n=>n.Text.StartsWith("测试产品")).Select(n=>n.Text).ToArray();
        Assert.Equal(new[]{data.Items[0]["item.name"],data.Items[2]["item.name"],data.Items[1]["item.name"]}.Select(s=>format=="docx"?s.Replace("\n",""):s),products);
        Assert.Contains(filled.Nodes,n=>n.Text=="第二分组标题");
        var onlyFirst=data with{Items=data.Items.Where(i=>i["item.group_name"]=="设备").ToList()};
        filled=new OfficeTemplateInspector().Inspect("empty."+format,new OfficeTemplateRenderer().Render(format,"quotation",source,mapping,onlyFirst));
        Assert.Equal(2,filled.Nodes.Count(n=>n.Text.StartsWith("测试产品")));
        var onlySecond=data with{Items=data.Items.Where(i=>i["item.group_name"]=="服务").ToList()};
        filled=new OfficeTemplateInspector().Inspect("empty-first."+format,new OfficeTemplateRenderer().Render(format,"quotation",source,mapping,onlySecond));
        Assert.Single(filled.Nodes,n=>n.Text.StartsWith("测试产品"));
        var unknown=data with{Items=[new(data.Items[0]){["item.group_name"]="未配置的组"}]};
        Assert.Contains("未配置的组",Assert.Throws<RuleViolation>(()=>new OfficeTemplateRenderer().Render(format,"quotation",source,mapping,unknown)).Message);
        mapping.RepeatGroups[mapping.Loops.Keys.Last()]="设备";
        Assert.Throws<RuleViolation>(()=>mapping.Validate("quotation",structure,false));
    }
    [Theory][InlineData("docx")][InlineData("xlsx")]
    public void Goods_and_service_sources_render_without_matching_section_names(string format)
    {
        var (source,structure,mapping)=Fixture(format);var keys=mapping.Loops.Keys.ToArray();mapping.SetLoops(new Dictionary<string,TemplateLoop>{{keys[0],new("goods")},{keys[1],new("service")}});
        mapping.Validate("quotation",structure,true);
        var sample=TemplateTrialData.Samples("quotation",mapping)[1];var items=sample.Items.Take(4).ToList();foreach(var item in items)item["item.group_name"]="任意报价展示分组";
        var bytes=new OfficeTemplateRenderer().Render(format,"quotation",source,mapping,sample with{Items=items});var output=new OfficeTemplateInspector().Inspect("out."+format,bytes);
        Assert.Equal(4,output.Nodes.Count(n=>n.Text.StartsWith("测试产品")||n.Text.StartsWith("测试服务")));Assert.All(items,item=>Assert.Single(output.Nodes,n=>n.Text==(format=="docx"?item["item.name"].Replace("\n",""):item["item.name"])));
        var serviceOnly=sample with{Items=items.Where(i=>i["item.kind"]=="service").ToList()};output=new OfficeTemplateInspector().Inspect("out."+format,new OfficeTemplateRenderer().Render(format,"quotation",source,mapping,serviceOnly));Assert.Equal(2,output.Nodes.Count(n=>n.Text.StartsWith("测试产品")||n.Text.StartsWith("测试服务")));
    }
    [Fact]
    public void Patch_roundtrip_replaces_legacy_loop_and_preserves_groups_in_followup_bindings()
    {
        var (_,structure,grouped)=Fixture("xlsx");var old=TemplateIntakeTests.GoodMapping("quotation",structure);
        // A full proposal can bind both sections in a single validated patch.
        var patch=new TemplatePatch(null,null,grouped.Bindings.Select(b=>new TemplatePatchBinding(b.Key,b.Field,"","")).ToArray(),[],"分组"){RepeatGroups=grouped.RepeatGroups};
        var result=TemplatePatchRules.Apply(patch,structure,"quotation",old);
        Assert.Equal(2,result.Loops.Count);Assert.Empty(result.RepeatGroup);
        var followup=new TemplatePatch(null,null,[],[],"保留分组");
        var saved=JsonSerializer.Deserialize<TemplateMapping>(JsonSerializer.Serialize(result))!;
        Assert.Equal(result.Loops,TemplatePatchRules.Apply(followup,structure,"quotation",saved).Loops);
        var second=result.Loops.Keys.Last();var quantity=result.Bindings.Single(b=>structure.Nodes.Single(n=>n.Key==b.Key).Group==second&&b.Field=="item.quantity");
        quantity.Field="$clear";Assert.Throws<RuleViolation>(()=>result.Validate("quotation",structure,true));
        var ungrouped=TemplateTrialData.Samples("quotation")[0];
        Assert.Throws<RuleViolation>(()=>ungrouped.Rows(grouped));
    }
    [Fact]
    public void Read_context_distinguishes_source_rows_from_business_groups_and_current_bindings()
    {
        var (_,structure,mapping)=Fixture("xlsx");
        var fixedNode=structure.Nodes.Single(n=>n.Text=="第二分组标题");
        var binding=mapping.Bindings.Single(b=>b.Key==fixedNode.Key);
        binding.Field="$text";binding.Text="新的分组标题";binding.Prefix="前缀";binding.Suffix="后缀";
        mapping.RowRoles[fixedNode.Group]=TemplateRoles.Group;
        var context=JsonSerializer.SerializeToElement(TemplateReadContext.Create("quotation",structure,mapping));
        var node=context.GetProperty("nodes").EnumerateArray().Single(n=>n.GetProperty("key").GetString()==fixedNode.Key);
        Assert.Equal(fixedNode.Text,node.GetProperty("text").GetString());
        Assert.Equal(binding.Text,node.GetProperty("replacementText").GetString());
        Assert.Equal(binding.Prefix,node.GetProperty("prefix").GetString());Assert.Equal(binding.Suffix,node.GetProperty("suffix").GetString());
        Assert.False(node.TryGetProperty("checked",out _));Assert.Equal(fixedNode.Group,node.GetProperty("group").GetString());
        Assert.Equal(TemplateRoles.Group,node.GetProperty("role").GetString());
        var caps=context.GetProperty("renderingCapabilities");Assert.True(caps.GetProperty("groupedItems").GetBoolean());Assert.False(caps.GetProperty("groupSubtotals").GetBoolean());
        Assert.Equal(TemplateReadContext.RepeatGroupsDescription,caps.GetProperty("repeatMeaning").GetString());
        Assert.Equal(2,context.GetProperty("repeatRegions").EnumerateObject().Count());
    }
    internal static (byte[] Source,TemplateStructure Structure,TemplateMapping Mapping) Fixture(string format)
    {
        var entries=TemplateIntakeTests.Entries("quotation",format);var name=format=="docx"?"word/document.xml":"xl/worksheets/sheet1.xml";
        var index=entries.FindIndex(e=>e.Name==name);var doc=XDocument.Parse(entries[index].Text);
        if(format=="docx")
        {
            var first=doc.Descendants(W+"tr").Single();var second=new XElement(first);
            first.AddAfterSelf(new XElement(W+"tr",new XElement(W+"tc",new XElement(W+"p",new XElement(W+"r",new XElement(W+"t","第二分组标题"))))),second);
        }
        else
        {
            var first=doc.Descendants(S+"row").Single(r=>(int)r.Attribute("r")! ==20);var second=new XElement(first);second.SetAttributeValue("r",23);
            foreach(var cell in second.Elements(S+"c"))cell.SetAttributeValue("r",((string)cell.Attribute("r")!).Replace("20","23"));
            first.AddAfterSelf(new XElement(S+"row",new XAttribute("r",22),new XElement(S+"c",new XAttribute("r","A22"),new XAttribute("t","inlineStr"),new XElement(S+"is",new XElement(S+"t","第二分组标题")))),second);
            var sheetData=doc.Root!.Element(S+"sheetData")!;var ordered=sheetData.Elements(S+"row").OrderBy(r=>(int)r.Attribute("r")!).ToArray();sheetData.ReplaceNodes(ordered);
        }
        entries[index]=(name,doc.ToString());var bytes=TemplateIntakeTests.Zip(entries);
        var structure=new OfficeTemplateInspector().Inspect("source."+format,bytes);var mapping=TemplateIntakeTests.GoodMapping("quotation",structure);
        var loops=structure.Nodes.Where(n=>n.Text=="item.name").Select(n=>n.Group).Distinct().ToArray();
        mapping.RepeatGroup="";mapping.RepeatGroups=new(){{loops[0],"设备"},{loops[1],"服务"}};
        foreach(var n in structure.Nodes.Where(n=>n.Text=="第二分组标题")){var b=mapping.Bindings.Single(b=>b.Key==n.Key);b.Field="$keep";}
        mapping.Validate("quotation",structure,true);return(bytes,structure,mapping);
    }
}
