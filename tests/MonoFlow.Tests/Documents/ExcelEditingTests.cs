using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class ExcelEditingTests
{
 static readonly XNamespace S="http://schemas.openxmlformats.org/spreadsheetml/2006/main",R="http://schemas.openxmlformats.org/officeDocument/2006/relationships";
 internal static Dictionary<string,byte[]> Parts(byte[] bytes){using var zip=new ZipArchive(new MemoryStream(bytes));return zip.Entries.ToDictionary(e=>e.FullName,e=>{using var input=e.Open();using var output=new MemoryStream();input.CopyTo(output);return output.ToArray();});}
 internal static XDocument Xml(byte[] bytes,string part="xl/worksheets/sheet1.xml")=>XDocument.Load(new MemoryStream(Parts(bytes)[part]));
 static byte[] Write(Dictionary<string,byte[]> parts){using var output=new MemoryStream();using(var zip=new ZipArchive(output,ZipArchiveMode.Create,true))foreach(var p in parts){using var stream=zip.CreateEntry(p.Key).Open();stream.Write(p.Value);}return output.ToArray();}
 static void Set(Dictionary<string,byte[]> parts,string name,string xml)=>parts[name]=System.Text.Encoding.UTF8.GetBytes(xml);
 internal static byte[] Source()
 {
  var bytes=new ExcelArtifactRenderer().Render("xlsx","report",new(new("销售表",[new("paragraph","测试原件")]),[]));var parts=Parts(bytes);
  Set(parts,"xl/worksheets/sheet1.xml","""
   <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><dimension ref="A1:F6"/><sheetViews><sheetView workbookViewId="0"/></sheetViews><sheetFormatPr defaultRowHeight="16"/><cols><col min="1" max="6" width="20" customWidth="1"/></cols><sheetData>
   <row r="1" ht="24" customHeight="1"><c r="A1" t="inlineStr"><is><t>报价说明</t></is></c><c r="B1" s="7"><v>2</v></c><c r="C1" s="7"><f>B1*3</f><v>6</v></c><c r="D1" t="b"><v>1</v></c><c r="E1" t="inlineStr"><is><t>=原始文字</t></is></c><c r="F1" t="s"><v>0</v></c></row>
   <row r="2"><c r="A2" t="inlineStr"><is><t>合并标题</t></is></c></row>
   <row r="3"><c r="B3"><f t="array" ref="B3:C3">SUM(B1)</f><v>2</v></c><c r="C3"><v>2</v></c></row>
   <row r="4"><c r="A4" t="inlineStr"><is><t>清除此说明</t></is></c></row>
   </sheetData><mergeCells count="1"><mergeCell ref="A2:B2"/></mergeCells><dataValidations count="1"><dataValidation type="whole" sqref="A6"><formula1>1</formula1><formula2>10</formula2></dataValidation></dataValidations></worksheet>
   """);
  Set(parts,"xl/worksheets/sheet2.xml","""<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData><row r="1"><c r="A1"><f>'销售表'!B1</f><v>2</v></c></row></sheetData></worksheet>""");
  var workbook=Xml(bytes,"xl/workbook.xml");workbook.Root!.Element(S+"sheets")!.Add(new XElement(S+"sheet",new XAttribute("name","汇总"),new XAttribute("sheetId","2"),new XAttribute("state","hidden"),new XAttribute(R+"id","sheet2")));Set(parts,"xl/workbook.xml",workbook.ToString());
  var relationships=Xml(bytes,"xl/_rels/workbook.xml.rels");var rel=relationships.Root!.Name.Namespace;
  foreach(var item in new[]{("sheet2","worksheet","worksheets/sheet2.xml"),("strings","sharedStrings","sharedStrings.xml"),("chain","calcChain","calcChain.xml")})relationships.Root.Add(new XElement(rel+"Relationship",new XAttribute("Id",item.Item1),new XAttribute("Type",R.NamespaceName+"/"+item.Item2),new XAttribute("Target",item.Item3)));
  Set(parts,"xl/_rels/workbook.xml.rels",relationships.ToString());var types=Xml(bytes,"[Content_Types].xml");var ns=types.Root!.Name.Namespace;
  foreach(var item in new[]{("worksheets/sheet2.xml","worksheet"),("sharedStrings.xml","sharedStrings"),("calcChain.xml","calcChain")})types.Root.Add(new XElement(ns+"Override",new XAttribute("PartName","/xl/"+item.Item1),new XAttribute("ContentType","application/vnd.openxmlformats-officedocument.spreadsheetml."+item.Item2+"+xml")));
  Set(parts,"[Content_Types].xml",types.ToString());Set(parts,"xl/sharedStrings.xml","""<sst xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" count="1" uniqueCount="1"><si><t>旧文本</t></si></sst>""");
  Set(parts,"xl/calcChain.xml","""<calcChain xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><c r="C1" i="1"/><c r="A1" i="2"/></calcChain>""");return Write(parts);
 }
 internal static ExcelEdit Edit(string cell,object?[][] values,string operation="set_values",string sheet="销售表")=>new(operation,sheet,cell,JsonSerializer.SerializeToElement(values).Deserialize<JsonElement[][]>()!);
 static byte[] Patch(byte[] bytes,string part,Action<XDocument> change){var parts=Parts(bytes);var xml=Xml(bytes,part);change(xml);Set(parts,part,xml.ToString());return Write(parts);}
 [Fact]public async Task Excel_edit_preserves_styles_values_and_source_and_invalidates_all_formula_caches()
 {
  var source=Source();var copy=source.ToArray();var result=await new XlsxEditor().EditAsync(source,[Edit("B1",[[4]]),Edit("C1",[["=SUM(B1,2)"]],"set_formulas"),Edit("F1",[["007"]]),Edit("A4",[[null]]),Edit("A7",[["新增产品",12.50m,true],["=这也是文字",8,false]])],default);
  Assert.Equal(copy,source);var before=Parts(source);var after=Parts(result.Data);Assert.Equal(before["xl/styles.xml"],after["xl/styles.xml"]);Assert.Equal(before["xl/sharedStrings.xml"],after["xl/sharedStrings.xml"]);
  var sheet=Xml(result.Data);XElement Cell(string address)=>sheet.Descendants(S+"c").Single(c=>(string?)c.Attribute("r")==address);
  Assert.Equal("7",(string?)Cell("B1").Attribute("s"));Assert.Equal("4",Cell("B1").Element(S+"v")!.Value);Assert.Equal("SUM(B1,2)",Cell("C1").Element(S+"f")!.Value);Assert.Null(Cell("C1").Element(S+"v"));
  Assert.Equal("inlineStr",(string?)Cell("F1").Attribute("t"));Assert.Equal("007",Cell("F1").Descendants(S+"t").Single().Value);Assert.Empty(Cell("A4").Elements());
  Assert.Equal("inlineStr",(string?)Cell("A8").Attribute("t"));Assert.Null(Cell("A8").Element(S+"f"));Assert.Equal("12.50",Cell("B7").Element(S+"v")!.Value);Assert.Equal("b",(string?)Cell("C7").Attribute("t"));
  Assert.Equal("A1:F8",(string?)sheet.Root!.Element(S+"dimension")!.Attribute("ref"));Assert.Equal(Xml(source).Root!.Element(S+"cols")!.ToString(),sheet.Root.Element(S+"cols")!.ToString());
  Assert.Equal(Xml(source).Descendants(S+"mergeCells").Single().ToString(),sheet.Descendants(S+"mergeCells").Single().ToString());
  Assert.Null(Cell("C3").Element(S+"v"));Assert.Null(Xml(result.Data,"xl/worksheets/sheet2.xml").Descendants(S+"c").Single().Element(S+"v"));Assert.DoesNotContain("xl/calcChain.xml",after.Keys);Assert.DoesNotContain("calcChain",Xml(result.Data,"xl/_rels/workbook.xml.rels").ToString());
  Assert.Equal("1",(string?)Xml(result.Data,"xl/workbook.xml").Root!.Element(S+"calcPr")!.Attribute("fullCalcOnLoad"));Assert.Equal(10,result.Changes.Count);
  Assert.Contains(OfficeDocumentReader.Read("edited.xlsx",result.Data).Sections,s=>s.Text.Contains("新增产品"));
  if(Environment.GetEnvironmentVariable("MONOFLOW_EXCEL_TEST_OUTPUT") is{} path){Directory.CreateDirectory(path);File.WriteAllBytes(Path.Combine(path,"before.xlsx"),source);File.WriteAllBytes(Path.Combine(path,"after.xlsx"),result.Data);}
 }
 [Fact]public async Task Excel_inspection_reports_hidden_sheets_readonly_cells_and_raw_formula_caches()
 {
  var editor=new XlsxEditor();var source=Source();var overview=await editor.InspectAsync(source,"","",default);Assert.Equal(2,overview.Sheets.Count);Assert.True(overview.Sheets.Single(s=>s.Name=="汇总").Hidden);
  var values=await editor.InspectAsync(source,"销售表","A1:F3",default);Assert.Equal("旧文本",values.Cells.Single(c=>c.Address=="F1").Value);Assert.Equal("6",values.Cells.Single(c=>c.Address=="C1").CachedValue);Assert.Equal("=B1*3",values.Cells.Single(c=>c.Address=="C1").Value);
  Assert.Equal("#,##0.00",values.Cells.Single(c=>c.Address=="B1").NumberFormat);Assert.Contains("SUM",values.SupportedFunctions);
  Assert.NotEmpty(values.Cells.Single(c=>c.Address=="B2").Limitation);Assert.NotEmpty(values.Cells.Single(c=>c.Address=="C3").Limitation);Assert.Empty(values.Cells.Single(c=>c.Address=="A2").Limitation);
  await Assert.ThrowsAsync<RuleViolation>(()=>editor.InspectAsync(source,"销售表","A1:Z100",default));
 }
 [Theory][InlineData("B2")][InlineData("B3")][InlineData("C3")][InlineData("A6")]
 public async Task Excel_rejects_protected_regions_atomically(string address)
 {var source=Source();var copy=source.ToArray();var error=await Assert.ThrowsAsync<RuleViolation>(()=>new XlsxEditor().EditAsync(source,[Edit("A1",[["已改"]]),Edit(address,[[7]])],default));Assert.Equal("excel_unsupported",error.Code);Assert.Equal(copy,source);}
 [Fact]public async Task Excel_rejects_overlap_bad_shapes_and_cancelled_edits()
 {
  var editor=new XlsxEditor();var source=Source();Assert.Equal("excel_conflict",(await Assert.ThrowsAsync<RuleViolation>(()=>editor.EditAsync(source,[Edit("A1",[["A",1]]),Edit("B1",[[2]])],default))).Code);
  await Assert.ThrowsAsync<RuleViolation>(()=>editor.EditAsync(source,[Edit("A1",[[1,2],[3]])],default));await Assert.ThrowsAsync<RuleViolation>(()=>editor.EditAsync(source,[Edit("XFE1",[[1]])],default));
  using var cancelled=new CancellationTokenSource();cancelled.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>editor.EditAsync(source,[Edit("A1",[[1]])],cancelled.Token));
 }
 [Theory][InlineData("=SUM(B1,2)")][InlineData("=IF(B1>1,\"合格\",\"不合格\")")][InlineData("='汇总'!A1+ROUND(B1*1.13,2)")][InlineData("=SUM($B$1:B1)/2%")]
 public async Task Excel_accepts_ordinary_formulas(string formula)
 {var result=await new XlsxEditor().EditAsync(Source(),[Edit("C1",[[formula]],"set_formulas")],default);Assert.Equal(formula[1..],Xml(result.Data).Descendants(S+"f").First().Value);}
 [Theory][InlineData("=WEBSERVICE(\"https://example.com\")")][InlineData("=cmd|' /C calc'!A0")][InlineData("='[secret.xlsx]Sheet1'!A1")][InlineData("=INDIRECT(\"A1\")")][InlineData("=SUM(A1:)")][InlineData("=Missing!A1")][InlineData("=SUM((B1)")]
 public async Task Excel_rejects_external_unsupported_and_invalid_formulas(string formula)
 {await Assert.ThrowsAsync<RuleViolation>(()=>new XlsxEditor().EditAsync(Source(),[Edit("C1",[[formula]],"set_formulas")],default));}
 [Theory][InlineData(1234567890123456d)][InlineData(1e308)][InlineData(1e-310)]
 public async Task Excel_rejects_numbers_that_would_lose_precision_or_overflow(double number)
 {var error=await Assert.ThrowsAsync<RuleViolation>(()=>new XlsxEditor().EditAsync(Source(),[Edit("B1",[[number]])],default));Assert.Equal("excel_parameters",error.Code);}
 [Fact]public async Task Excel_protection_and_unsafe_existing_formulas_are_reported_before_editing()
 {
  var editor=new XlsxEditor();var source=Patch(Source(),"xl/worksheets/sheet1.xml",xml=>xml.Root!.Add(new XElement(S+"sheetProtection",new XAttribute("sheet","1"))));
  Assert.NotEmpty((await editor.InspectAsync(source,"销售表","A1",default)).Cells[0].Limitation);await Assert.ThrowsAsync<RuleViolation>(()=>editor.EditAsync(source,[Edit("A1",[[1]])],default));
  source=Patch(Source(),"xl/worksheets/sheet2.xml",xml=>xml.Descendants(S+"f").Single().Value="WEBSERVICE(\"https://example.com\")");Assert.All((await editor.InspectAsync(source,"","",default)).Sheets,s=>Assert.NotEmpty(s.Limitation));await Assert.ThrowsAsync<RuleViolation>(()=>editor.EditAsync(source,[Edit("A1",[[1]])],default));
 }
}
