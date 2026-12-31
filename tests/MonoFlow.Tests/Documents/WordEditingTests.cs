using System.IO.Compression;
using System.Xml.Linq;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class WordEditingTests
{
 static readonly XNamespace W="http://schemas.openxmlformats.org/wordprocessingml/2006/main";
 internal static byte[] Source()
 {
  var parts=new Dictionary<string,string>{
   ["[Content_Types].xml"]="""
    <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Default Extension="png" ContentType="image/png"/><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/><Override PartName="/word/header1.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.header+xml"/><Override PartName="/word/footer1.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.footer+xml"/><Override PartName="/word/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml"/></Types>
    """,
   ["_rels/.rels"]="""
    <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/></Relationships>
    """,
   ["word/_rels/document.xml.rels"]="""
    <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="header" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/header" Target="header1.xml"/><Relationship Id="footer" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/footer" Target="footer1.xml"/><Relationship Id="styles" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/><Relationship Id="link" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/hyperlink" Target="https://example.com/" TargetMode="External"/></Relationships>
    """,
   ["word/styles.xml"]="""
    <w:styles xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:docDefaults><w:rPrDefault><w:rPr><w:rFonts w:ascii="Arial" w:eastAsia="PingFang SC"/><w:sz w:val="24"/></w:rPr></w:rPrDefault></w:docDefaults><w:style w:type="paragraph" w:default="1" w:styleId="Normal"><w:name w:val="Normal"/></w:style></w:styles>
    """,
   ["word/document.xml"]="""
    <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><w:body>
    <w:p><w:pPr><w:spacing w:after="160"/></w:pPr><w:r><w:rPr><w:b/><w:sz w:val="32"/></w:rPr><w:t>设备交付说明</w:t></w:r></w:p>
    <w:p><w:r><w:t>设备型号：</w:t></w:r><w:r><w:rPr><w:b/></w:rPr><w:t>J</w:t></w:r><w:r><w:rPr><w:b/></w:rPr><w:t>20</w:t></w:r><w:r><w:rPr><w:i/></w:rPr><w:t xml:space="preserve"> 数量：30</w:t></w:r></w:p>
    <w:p><w:r><w:t>插入锚点</w:t></w:r></w:p>
    <w:p><w:r><w:t>删除旧说明</w:t></w:r></w:p>
    <w:p><w:r><w:t>重复 重复</w:t></w:r></w:p>
    <w:tbl><w:tblPr><w:tblW w:w="7000" w:type="dxa"/></w:tblPr><w:tblGrid><w:gridCol w:w="3500"/><w:gridCol w:w="3500"/></w:tblGrid><w:tr><w:tc><w:tcPr><w:tcW w:w="3500" w:type="dxa"/></w:tcPr><w:p><w:r><w:t>规格</w:t></w:r></w:p></w:tc><w:tc><w:tcPr><w:tcW w:w="3500" w:type="dxa"/></w:tcPr><w:p><w:r><w:t>30x30</w:t></w:r></w:p></w:tc></w:tr></w:tbl>
    <w:p><w:hyperlink r:id="link"><w:r><w:rPr><w:color w:val="006699"/><w:u w:val="single"/></w:rPr><w:t>保留网站链接</w:t></w:r></w:hyperlink></w:p>
    <w:p><w:fldSimple w:instr="PAGE"><w:r><w:t>1</w:t></w:r></w:fldSimple></w:p>
    <w:sectPr><w:headerReference w:type="default" r:id="header"/><w:footerReference w:type="default" r:id="footer"/><w:pgSz w:w="11906" w:h="16838"/><w:pgMar w:top="1440" w:right="1440" w:bottom="1440" w:left="1440" w:header="720" w:footer="720" w:gutter="0"/></w:sectPr>
    </w:body></w:document>
    """,
   ["word/header1.xml"]="""
    <w:hdr xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:p><w:r><w:t>产品资料 V1</w:t></w:r></w:p></w:hdr>
    """,
   ["word/footer1.xml"]="""
    <w:ftr xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:p><w:r><w:t>售后联系说明</w:t></w:r></w:p></w:ftr>
    """
  };
  using var output=new MemoryStream();using(var zip=new ZipArchive(output,ZipArchiveMode.Create,true))foreach(var part in parts){using var writer=new StreamWriter(zip.CreateEntry(part.Key).Open());writer.Write(part.Value);}return output.ToArray();
 }
 static Dictionary<string,byte[]> Parts(byte[] bytes){using var zip=new ZipArchive(new MemoryStream(bytes));return zip.Entries.ToDictionary(e=>e.FullName,e=>{using var stream=e.Open();using var result=new MemoryStream();stream.CopyTo(result);return result.ToArray();});}
 static XDocument Xml(byte[] bytes,string part="word/document.xml")=>XDocument.Load(new MemoryStream(Parts(bytes)[part]));
 static byte[] Patch(byte[] bytes,string part,Action<XDocument> update)
 {
  var parts=Parts(bytes);var doc=Xml(bytes,part);update(doc);using(var output=new MemoryStream()){doc.Save(output);parts[part]=output.ToArray();}
  using var result=new MemoryStream();using(var zip=new ZipArchive(result,ZipArchiveMode.Create,true))foreach(var p in parts){using var stream=zip.CreateEntry(p.Key).Open();stream.Write(p.Value);}return result.ToArray();
 }
 [Fact]
 public async Task Word_edit_preserves_mixed_styles_tables_relationships_and_untouched_parts()
 {
  var editor=new DocxEditor();var source=Source();var inspection=await editor.InspectAsync(source,"",0,default);WordBlock Block(string text)=>inspection.Blocks.Single(b=>b.Text==text);
  var result=await editor.EditAsync(source,[new("replace_text",Block("设备型号：J20 数量：30").BlockId,"J20","J30（升级版）"),new("replace_text",Block("设备型号：J20 数量：30").BlockId,"30","40"),new("replace_text",Block("30x30").BlockId,"30x30","40x40"),new("replace_text",Block("产品资料 V1").BlockId,"V1","V2"),new("insert_after",Block("插入锚点").BlockId,"插入锚点","请核对交付数量与规格。"),new("delete_paragraph",Block("删除旧说明").BlockId,"删除旧说明")],default);
  var xml=Xml(result.Data);var model=xml.Descendants(W+"p").Single(p=>string.Concat(p.Descendants(W+"t").Select(t=>t.Value)).StartsWith("设备型号"));
  Assert.Equal("设备型号：J30（升级版） 数量：40",string.Concat(model.Descendants(W+"t").Select(t=>t.Value)));
  Assert.NotNull(model.Elements(W+"r").Single(run=>run.Element(W+"t")?.Value=="J30（升级版）").Element(W+"rPr")?.Element(W+"b"));
  Assert.NotNull(model.Elements(W+"r").Single(run=>run.Element(W+"t")?.Value==" 数量：40").Element(W+"rPr")?.Element(W+"i"));
  Assert.Contains("40x40",xml.ToString());Assert.DoesNotContain("删除旧说明",xml.ToString());Assert.Contains("请核对交付数量与规格。",xml.ToString());
  var before=Parts(source);var after=Parts(result.Data);foreach(var part in before.Keys.Except(["word/document.xml","word/header1.xml"]))Assert.Equal(before[part],after[part]);
  Assert.Equal(Xml(source).Descendants(W+"tblPr").Single().ToString(),xml.Descendants(W+"tblPr").Single().ToString());
  Assert.Equal(Xml(source).Descendants(W+"hyperlink").Single().ToString(),xml.Descendants(W+"hyperlink").Single().ToString());
  if(Environment.GetEnvironmentVariable("MONOFLOW_WORD_TEST_OUTPUT") is{} path){Directory.CreateDirectory(path);File.WriteAllBytes(Path.Combine(path,"before.docx"),source);File.WriteAllBytes(Path.Combine(path,"after.docx"),result.Data);}
 }
 [Theory]
 [InlineData("stale","word_stale_text")][InlineData("ambiguous","word_ambiguous_text")][InlineData("overlap","word_conflict")][InlineData("table_delete","word_unsupported")][InlineData("link","word_unsupported")][InlineData("field","word_unsupported")][InlineData("newline","word_parameters")][InlineData("bad_operation","word_parameters")]
 public async Task Word_edit_rejects_invalid_target_without_changing_source(string scenario,string code)
 {
  var source=Source();var copy=source.ToArray();var editor=new DocxEditor();var blocks=(await editor.InspectAsync(source,"",0,default)).Blocks;var target=blocks.Single(b=>b.Text==(scenario switch{"ambiguous"=>"重复 重复","table_delete"=>"30x30","link"=>"保留网站链接","field"=>"1",_=>"插入锚点"}));
  var edit=new WordEdit(scenario switch{"table_delete"=>"delete_paragraph","bad_operation"=>"delete_all",_=>"replace_text"},target.BlockId,scenario=="stale"?"不是原文":scenario=="ambiguous"?"重复":target.Text,scenario=="table_delete"?"":scenario=="newline"?"两行\n文字":"新文字");
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>editor.EditAsync(source,scenario=="overlap"?[edit,edit]:[edit],default));Assert.Equal(code,error.Code);Assert.Equal(copy,source);
 }
 [Fact]
 public async Task Word_inspection_search_and_original_anchors_survive_other_insertions()
 {
  var editor=new DocxEditor();var source=Source();var first=await editor.InspectAsync(source,"插入锚点",0,default);Assert.Single(first.Blocks);
  var block=Assert.Single((await editor.InspectAsync(source,"售后",0,default)).Blocks);
  var result=await editor.EditAsync(source,[new("insert_before",first.Blocks[0].BlockId,"插入锚点","在前面新增"),new("replace_text",block.BlockId,"售后联系说明","售后联系已更新")],default);
  Assert.Contains("售后联系已更新",Xml(result.Data,"word/footer1.xml").ToString());Assert.Contains("在前面新增",Xml(result.Data).ToString());
  Assert.Empty((await editor.InspectAsync(source,"不存在",0,default)).Blocks);Assert.Empty((await editor.InspectAsync(source,"",40,default)).Blocks);
 }
 [Fact]
 public async Task Word_revision_ranges_are_read_only_and_cancellation_is_respected()
 {
  var source=Patch(Source(),"word/document.xml",doc=>{var p=doc.Descendants(W+"p").First();p.Add(new XElement(W+"ins",new XAttribute(W+"id","1"),new XAttribute(W+"author","tester"),new XElement(W+"r",new XElement(W+"t","修订"))));});
  var editor=new DocxEditor();var block=Assert.Single((await editor.InspectAsync(source,"修订",0,default)).Blocks);Assert.Empty(block.Operations);
  using var cancel=new CancellationTokenSource();cancel.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>editor.EditAsync(Source(),[new("replace_text","x","x","y")],cancel.Token));
 }
 [Theory][InlineData("field")][InlineData("bookmark")][InlineData("commentRange")]
 public async Task Word_cross_paragraph_ranges_protect_the_unmarked_middle(string kind)
 {
  var source=Patch(Source(),"word/document.xml",doc=>{
   var paragraphs=doc.Root!.Element(W+"body")!.Elements(W+"p").Take(3).ToArray();
   if(kind=="field"){
    paragraphs[0].Add(new XElement(W+"r",new XElement(W+"fldChar",new XAttribute(W+"fldCharType","begin"))));
    paragraphs[2].AddFirst(new XElement(W+"r",new XElement(W+"fldChar",new XAttribute(W+"fldCharType","end"))));
   }else{
    paragraphs[0].Add(new XElement(W+(kind+"Start"),new XAttribute(W+"id","12")));
    paragraphs[2].AddFirst(new XElement(W+(kind+"End"),new XAttribute(W+"id","12")));
   }
  });
  var editor=new DocxEditor();var blocks=(await editor.InspectAsync(source,"",0,default)).Blocks;
  var middle=blocks.Single(b=>b.Text=="设备型号：J20 数量：30");Assert.Empty(middle.Operations);
  Assert.Contains("delete_paragraph",blocks.Single(b=>b.Text=="删除旧说明").Operations);
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>editor.EditAsync(source,[new("replace_text",middle.BlockId,"J20","J30")],default));Assert.Equal("word_unsupported",error.Code);
 }
 [Fact]
 public async Task Word_inspection_bounds_large_text_and_rejects_unknown_namespaces()
 {
  var source=Patch(Source(),"word/document.xml",doc=>{
   var body=doc.Root!.Element(W+"body")!;body.AddFirst(Enumerable.Range(0,4).Select(_=>new XElement(W+"p",new XElement(W+"r",new XElement(W+"t",new string('甲',6000))))));
  });
  var editor=new DocxEditor();var page=await editor.InspectAsync(source,"",0,default);Assert.Equal(2,page.Blocks.Count);Assert.Equal(12000,page.Blocks.Sum(b=>b.Text.Length));
  var next=await editor.InspectAsync(source,"",page.Blocks.Count,default);Assert.NotEmpty(next.Blocks);Assert.DoesNotContain(next.Blocks,b=>page.Blocks.Any(p=>p.BlockId==b.BlockId));
  var unknown=Patch(Source(),"word/document.xml",doc=>doc.Root!.Name=XName.Get("document","http://purl.oclc.org/ooxml/wordprocessingml/main"));
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>editor.InspectAsync(unknown,"",0,default));Assert.Equal("word_unsupported",error.Code);
 }
}
