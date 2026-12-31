using System.IO.Compression;
using System.Xml.Linq;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed class TemplateClearedRowsTests
{
    [Theory][InlineData(0)][InlineData(1)][InlineData(2)]
    public void Excel_removes_explicit_sample_rows_but_retains_intentional_blanks_and_shifts_print_area(int scenario)
    {
        var entries=TemplateIntakeTests.Entries("quotation","xlsx");
        entries=entries.Select(e=>(e.Name,e.Name=="xl/worksheets/sheet1.xml"?e.Text.Replace("</sheetData>","<row r='22' ht='24'><c r='A22'/></row><row r='23'><c r='A23' t='inlineStr'><is><t>固定说明</t></is></c></row></sheetData><mergeCells count='1'><mergeCell ref='A23:H23'/></mergeCells>"):
            e.Name=="xl/workbook.xml"?e.Text.Replace("</workbook>","<definedNames><definedName name='_xlnm.Print_Area' localSheetId='0'>'Main'!$A$1:$H$23</definedName></definedNames></workbook>"):e.Text)).ToList();
        var source=TemplateIntakeTests.Zip(entries);var inspector=new OfficeTemplateInspector();var structure=inspector.Inspect("source.xlsx",source);var mapping=TemplateIntakeTests.GoodMapping("quotation",structure);
        foreach(var b in mapping.Bindings.Where(b=>b.Key.EndsWith("22")))b.Field="$keep";
        mapping.Bindings.Single(b=>b.Key.EndsWith("/A23")).Field="$keep";
        var sample=TemplateTrialData.Samples("quotation")[scenario];var output=new OfficeTemplateRenderer().Render("xlsx","quotation",source,mapping,sample);
        using var zip=new ZipArchive(new MemoryStream(output));XDocument Read(string name){using var stream=zip.GetEntry(name)!.Open();return XDocument.Load(stream);}
        XNamespace s="http://schemas.openxmlformats.org/spreadsheetml/2006/main";var sheet=Read("xl/worksheets/sheet1.xml");var delta=sample.Items.Count-2;
        Assert.DoesNotContain("SAMPLE_PRIVATE",sheet.ToString());
        var blank=sheet.Descendants(s+"row").Single(r=>(int)r.Attribute("r")! ==22+delta);Assert.Equal("24",(string?)blank.Attribute("ht"));Assert.All(blank.Descendants(s+"t"),t=>Assert.Equal("",t.Value));
        Assert.Equal($"A{23+delta}:H{23+delta}",(string?)sheet.Descendants(s+"mergeCell").Single().Attribute("ref"));
        Assert.Equal($"'Main'!$A$1:$H${23+delta}",Read("xl/workbook.xml").Descendants(s+"definedName").Single().Value);
        Assert.Contains("固定说明",sheet.ToString());Assert.Equal(sample.Items.Count,inspector.Inspect("out.xlsx",output).Nodes.Count(n=>n.Text.StartsWith("测试产品")));
    }
}
