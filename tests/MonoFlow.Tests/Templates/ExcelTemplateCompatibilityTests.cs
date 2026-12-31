using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class ExcelTemplateCompatibilityTests
{
    static readonly XNamespace S="http://schemas.openxmlformats.org/spreadsheetml/2006/main",D="http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing";
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Formula_bindings_replace_cached_prices_and_static_images_follow_expanded_rows(bool oneCell)
    {
        var inspector=new OfficeTemplateInspector();
        var plain=inspector.Inspect("test.xlsx",TemplateIntakeTests.Sample("quotation","xlsx"));
        var mapping=TemplateIntakeTests.GoodMapping("quotation",plain);
        var source=Workbook(oneCell);var structure=inspector.Inspect("test.xlsx",source);
        Assert.Empty(structure.Blockers);Assert.Single(structure.Images);
        var formula=Assert.Single(structure.Nodes,n=>n.Formula is not null);
        Assert.Equal("B20*C20",formula.Formula);Assert.Equal("999999",formula.Text);
        var context=JsonSerializer.Serialize(TemplateReadContext.Create("quotation",structure,mapping));
        Assert.Contains("B20*C20",context);Assert.Contains("formulaPolicy",context);Assert.Contains("images",context);
        foreach(var sample in TemplateTrialData.Samples("quotation"))
        {
            var output=new OfficeTemplateRenderer().Render("xlsx","quotation",source,mapping,sample);
            using var zip=new ZipArchive(new MemoryStream(output));
            var sheet=Read(zip,"xl/worksheets/sheet1.xml");var drawing=Read(zip,"xl/drawings/drawing1.xml");
            Assert.Empty(sheet.Descendants(S+"f"));Assert.DoesNotContain("999999",sheet.ToString());
            Assert.Equal(22+sample.Items.Count-2,int.Parse(drawing.Descendants(D+"from").Single().Element(D+"row")!.Value));
            if(!oneCell)Assert.Equal(24+sample.Items.Count-2,int.Parse(drawing.Descendants(D+"to").Single().Element(D+"row")!.Value));
            Assert.NotNull(zip.GetEntry("xl/media/logo.png"));Assert.Null(zip.GetEntry("xl/calcChain.xml"));
            Assert.Null(zip.GetEntry("xl/printerSettings/printerSettings1.bin"));
            var setup=sheet.Descendants(S+"pageSetup").Single();Assert.Equal("9",(string?)setup.Attribute("paperSize"));Assert.DoesNotContain(setup.Attributes(),a=>a.Name.LocalName=="id");
            var after=inspector.Inspect("filled.xlsx",output);Assert.Empty(after.Blockers);
            Assert.Equal(sample.Items.Count,after.Nodes.Count(n=>n.Text.StartsWith("测试产品")));
        }
        mapping.Bindings.Single(b=>b.Key==formula.Key).Field="$keep";
        Assert.Contains(formula.Location,Assert.Throws<RuleViolation>(()=>mapping.Validate("quotation",structure,true)).Message);
    }
    [Fact]
    public void Pictures_overlapping_detail_rows_are_not_repeatable_and_shapes_have_precise_blockers()
    {
        var source=Workbook(false,19);var inspector=new OfficeTemplateInspector();var structure=inspector.Inspect("test.xlsx",source);
        Assert.Contains("xl/worksheets/sheet1.xml/row/20",structure.UnrepeatableRows);
        var mapping=TemplateIntakeTests.GoodMapping("quotation",inspector.Inspect("test.xlsx",TemplateIntakeTests.Sample("quotation","xlsx")));
        Assert.Throws<RuleViolation>(()=>mapping.Validate("quotation",structure,true));
        var shape=Edit(source,"xl/drawings/drawing1.xml",x=>x.Replace("<xdr:pic>","<xdr:sp>").Replace("</xdr:pic>","</xdr:sp>"));
        Assert.Contains(inspector.Inspect("test.xlsx",shape).Blockers,b=>b.Contains("第 20 行")&&b.Contains("文本框"));
    }
    [Fact]
    public void Read_context_preserves_empty_formulas_and_required_alternatives_without_repeating_defaults()
    {
        var s=new TemplateStructure{Nodes=[new("word/document.xml/p/1","正文","名称","word/document.xml/row/1"),new("xl/worksheets/sheet1.xml/B1","B1","","xl/worksheets/sheet1.xml/row/1",Formula:"")]};
        var mapping=TemplateMapping.Empty(s);mapping.RepeatGroup=s.Nodes[0].Group;mapping.Bindings[0].Field="item.product_name";
        var context=JsonSerializer.SerializeToElement(TemplateReadContext.Create("quotation",s,mapping));
        var nodes=context.GetProperty("nodes").EnumerateArray().ToArray();
        Assert.False(nodes[0].TryGetProperty("formula",out _));Assert.Equal("",nodes[1].GetProperty("formula").GetString());
        Assert.False(context.GetProperty("nodeDefaults").GetProperty("covered").GetBoolean());
        Assert.Contains(context.GetProperty("requiredGroups").EnumerateArray(),g=>g.GetProperty("anyOf").EnumerateArray().Select(x=>x.GetString()).SequenceEqual(new[]{"item.name","item.product_name"}));
        var review=JsonSerializer.SerializeToElement(TemplateReadContext.ReviewState("quotation",s,mapping));
        Assert.DoesNotContain(review.GetProperty("missingRequiredGroups").EnumerateArray(),g=>g.GetProperty("anyOf").EnumerateArray().Any(x=>x.GetString()=="item.name"));
        Assert.Single(review.GetProperty("unresolved").EnumerateArray());
    }
    [Fact]
    public void Formula_without_cache_is_pending_and_patch_summary_uses_the_same_validated_merge()
    {
        var node=new TemplateNode("xl/worksheets/sheet1.xml/A1","Main · A1","","xl/worksheets/sheet1.xml/row/1",1,Formula:"",FormulaType:"shared",FormulaGroup:"0");
        var s=new TemplateStructure{Nodes=[node]};var mapping=TemplateMapping.Empty(s);
        Assert.Single(mapping.Pending(s));
        var patch=new TemplatePatch(null,null,[new(node.Key,"quotation.total","","")],[],"绑定金额");
        var impact=TemplatePatchRules.Impact(patch,s,"quotation",mapping);
        Assert.Equal(1,impact.Bound);Assert.Equal(0,impact.Pending);Assert.Single(mapping.Pending(s));
        Assert.Equal("$review",mapping.Bindings[0].Field);
    }
    [Theory]
    [InlineData("A1:SF500")][InlineData("A1:XFD1048576")][InlineData("A1:A9999999")][InlineData("B2:A1")][InlineData("invalid")]
    public void Oversized_or_invalid_merge_is_rejected_before_expansion(string range)
    {
        var bytes=WithSheet(xml=>xml.Root!.Add(new XElement(S+"mergeCells",new XElement(S+"mergeCell",new XAttribute("ref",range)))));
        Assert.Throws<RuleViolation>(()=>new OfficeTemplateInspector().Inspect("bounded.xlsx",bytes));
    }
    [Fact]
    public void Merge_aggregate_budget_and_overlap_are_rejected_and_small_merges_keep_coverage()
    {
        var large=WithSheet(xml=>xml.Root!.Add(new XElement(S+"mergeCells",new[]{"A1:GR100","A101:GR200","A201:GR300"}.Select(r=>new XElement(S+"mergeCell",new XAttribute("ref",r))))));
        Assert.Throws<RuleViolation>(()=>new OfficeTemplateInspector().Inspect("aggregate.xlsx",large));
        var overlap=WithSheet(xml=>xml.Root!.Add(new XElement(S+"mergeCells",new[]{"A1:B2","B2:C3"}.Select(r=>new XElement(S+"mergeCell",new XAttribute("ref",r))))));
        Assert.Throws<RuleViolation>(()=>new OfficeTemplateInspector().Inspect("overlap.xlsx",overlap));
        var small=WithSheet(xml=>{xml.Descendants(S+"sheetData").Single().ReplaceWith(new XElement(S+"sheetData",new XElement(S+"row",new XAttribute("r",1),new[]{"A1","B1"}.Select(r=>new XElement(S+"c",new XAttribute("r",r),new XAttribute("t","inlineStr"),new XElement(S+"is",new XElement(S+"t","text")))))));xml.Root!.Add(new XElement(S+"mergeCells",new XElement(S+"mergeCell",new XAttribute("ref","A1:B2"))));});
        var structure=new OfficeTemplateInspector().Inspect("small.xlsx",small);
        Assert.False(structure.Nodes.Single(n=>n.Key.EndsWith("/A1")).Covered);Assert.True(structure.Nodes.Single(n=>n.Key.EndsWith("/B1")).Covered);
        Assert.Contains("xl/worksheets/sheet1.xml/row/2",structure.UnrepeatableRows);
    }
    [Fact]
    public void Huge_print_area_and_sparse_far_cells_do_not_bypass_template_limits()
    {
        var plain=TemplateIntakeTests.Sample("quotation","xlsx");
        var print=Edit(plain,"xl/workbook.xml",text=>{var xml=XDocument.Parse(text);xml.Descendants(S+"definedNames").Remove();xml.Root!.Add(new XElement(S+"definedNames",new XElement(S+"definedName",new XAttribute("name","_xlnm.Print_Area"),new XAttribute("localSheetId",0),"Sheet1!$A$1:$XFD$1048576")));return xml.ToString();});
        Assert.Throws<RuleViolation>(()=>new OfficeTemplateInspector().Inspect("print.xlsx",print));
        var sparse=WithSheet(xml=>xml.Descendants(S+"c").First().SetAttributeValue("r","A9999999"));
        Assert.Throws<RuleViolation>(()=>new OfficeTemplateInspector().Inspect("sparse.xlsx",sparse));
    }
    static byte[] WithSheet(Action<XDocument> change)=>Edit(TemplateIntakeTests.Sample("quotation","xlsx"),"xl/worksheets/sheet1.xml",text=>{var xml=XDocument.Parse(text);xml.Descendants(S+"mergeCells").Remove();change(xml);return xml.ToString();});

    internal static byte[] Workbook(bool oneCell,int anchorRow=22)
    {
        var entries=TemplateIntakeTests.Entries("quotation","xlsx");
        var sheetIndex=entries.FindIndex(e=>e.Name=="xl/worksheets/sheet1.xml");
        var sheet=XDocument.Parse(entries[sheetIndex].Text);
        var cell=sheet.Descendants(S+"c").Single(c=>c.Value=="item.line_total");cell.Elements().Remove();cell.SetAttributeValue("t",null);cell.Add(new XElement(S+"f","B20*C20"),new XElement(S+"v","999999"));
        sheet.Root!.Add(new XElement(S+"drawing",new XAttribute(XName.Get("id","http://schemas.openxmlformats.org/officeDocument/2006/relationships"),"draw1")));
        sheet.Root.Add(new XElement(S+"pageSetup",new XAttribute("paperSize","9"),new XAttribute(XName.Get("id","http://schemas.openxmlformats.org/officeDocument/2006/relationships"),"printer1")));
        entries[sheetIndex]=(entries[sheetIndex].Name,sheet.ToString());
        const string rel="http://schemas.openxmlformats.org/package/2006/relationships",type="http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        entries.Add(("xl/worksheets/_rels/sheet1.xml.rels",$"<Relationships xmlns='{rel}'><Relationship Id='draw1' Type='{type}/drawing' Target='../drawings/drawing1.xml'/><Relationship Id='printer1' Type='{type}/printerSettings' Target='../printerSettings/printerSettings1.bin'/></Relationships>"));
        entries.Add(("xl/printerSettings/printerSettings1.bin","source printer settings"));
        entries.Add(("xl/drawings/_rels/drawing1.xml.rels",$"<Relationships xmlns='{rel}'><Relationship Id='pic1' Type='{type}/image' Target='../media/logo.png'/></Relationships>"));
        var anchor=oneCell?"oneCellAnchor":"twoCellAnchor";
        var end=oneCell?"<xdr:ext cx='100000' cy='100000'/>":$"<xdr:to><xdr:col>2</xdr:col><xdr:row>{anchorRow+2}</xdr:row></xdr:to>";
        entries.Add(("xl/drawings/drawing1.xml",$"<xdr:wsDr xmlns:xdr='{D}' xmlns:a='http://schemas.openxmlformats.org/drawingml/2006/main' xmlns:r='{type}'><xdr:{anchor}><xdr:from><xdr:col>0</xdr:col><xdr:row>{anchorRow}</xdr:row><xdr:rowOff>0</xdr:rowOff></xdr:from>{end}<xdr:pic><xdr:blipFill><a:blip r:embed='pic1'/></xdr:blipFill></xdr:pic><xdr:clientData/></xdr:{anchor}></xdr:wsDr>"));
        entries.Add(("xl/calcChain.xml",$"<calcChain xmlns='{S}'><c r='D20' i='1'/></calcChain>"));
        using var ms=new MemoryStream();using(var zip=new ZipArchive(ms,ZipArchiveMode.Create,true))
        {
            foreach(var e in entries){using var writer=new StreamWriter(zip.CreateEntry(e.Name).Open());writer.Write(e.Text);}
            using var image=zip.CreateEntry("xl/media/logo.png").Open();image.Write(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aixkAAAAASUVORK5CYII="));
        }
        return ms.ToArray();
    }
    static XDocument Read(ZipArchive zip,string part){using var stream=zip.GetEntry(part)!.Open();return XDocument.Load(stream);}
    static byte[] Edit(byte[] source,string part,Func<string,string> change)
    {
        using var input=new ZipArchive(new MemoryStream(source));using var ms=new MemoryStream();
        using(var output=new ZipArchive(ms,ZipArchiveMode.Create,true))foreach(var e in input.Entries)
        {using var from=e.Open();using var to=output.CreateEntry(e.FullName).Open();if(e.FullName==part){using var reader=new StreamReader(from);var text=Encoding.UTF8.GetBytes(change(reader.ReadToEnd()));to.Write(text);}else from.CopyTo(to);}
        return ms.ToArray();
    }
}
