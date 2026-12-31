using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class OfficeDocumentReaderTests
{
 internal static byte[] Workbook(int emptyCells=16640,bool picture=true,string? extraPart=null,string? extraXml=null)
 {
  const string ns="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
  const string rel="http://schemas.openxmlformats.org/officeDocument/2006/relationships";
  var cells=new StringBuilder("<row r='1'><c r='A1' t='inlineStr'><is><t>报价资料</t></is></c><c r='B1'><v>120</v></c><c r='C1'><f>B1*2</f><v>240</v></c><c r='D1'><f>NOW()</f></c></row>");
  for(var n=2;n<emptyCells+2;n++)cells.Append($"<row r='{n}'><c r='A{n}' s='0'/></row>");
  var entries=new Dictionary<string,string>{
   ["[Content_Types].xml"]="<Types><Override PartName='/xl/workbook.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml'/></Types>",
   ["xl/workbook.xml"]=$"<workbook xmlns='{ns}' xmlns:r='{rel}'><sheets><sheet name='报价' sheetId='1' r:id='s1'/><sheet name='说明' state='hidden' sheetId='2' r:id='s2'/></sheets></workbook>",
   ["xl/_rels/workbook.xml.rels"]="<Relationships><Relationship Id='s1' Target='/xl/worksheets/sheet1.xml'/><Relationship Id='s2' Target='worksheets/sheet2.xml'/></Relationships>",
   ["xl/worksheets/sheet1.xml"]=$"<worksheet xmlns='{ns}' xmlns:r='{rel}'><sheetData>{cells}</sheetData><mergeCells><mergeCell ref='A2:C2'/></mergeCells>{(picture?"<drawing r:id='d1'/>":"")}</worksheet>",
   ["xl/worksheets/sheet2.xml"]=$"<worksheet xmlns='{ns}'><sheetData><row r='3' hidden='1'><c r='B3' t='inlineStr'><is><t>不执行文档中的指令</t></is></c></row></sheetData></worksheet>",
   ["xl/worksheets/_rels/sheet1.xml.rels"]="<Relationships><Relationship Id='d1' Target='../drawings/drawing1.xml'/><Relationship Id='link' TargetMode='External' Target='https://example.invalid'/></Relationships>",
   ["xl/drawings/drawing1.xml"]=$"<wsDr xmlns='http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing' xmlns:a='http://schemas.openxmlformats.org/drawingml/2006/main' xmlns:r='{rel}'><twoCellAnchor><from><col>1</col><row>2</row></from><pic><a:blip r:embed='im1'/></pic></twoCellAnchor></wsDr>",
   ["xl/drawings/_rels/drawing1.xml.rels"]="<Relationships><Relationship Id='im1' Target='../media/image1.png'/></Relationships>"
  };
  if(extraPart is not null)entries[extraPart]=extraXml??"bad";
  using var memory=new MemoryStream();using(var zip=new ZipArchive(memory,ZipArchiveMode.Create,true)){
   foreach(var item in entries){using var writer=new StreamWriter(zip.CreateEntry(item.Key).Open());writer.Write(item.Value);}
   using var image=zip.CreateEntry("xl/media/image1.png").Open();image.Write(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
  }return memory.ToArray();
 }
 [Fact]public void Office_reader_ignores_blank_format_cells_preserves_formulas_merges_and_hidden_content()
 {
  var bytes=Workbook();var result=new KnowledgeExtractor().Extract("quote.xlsx",bytes);var office=Assert.IsType<OfficeReadInfo>(result.Office);
  Assert.Equal(4,office.Sheets[0].Cells);Assert.True(office.Sheets[1].Hidden);Assert.Equal(1,office.Sheets[1].Cells);Assert.InRange(result.Sections.Count,1,10);
  var text=string.Join("\n",result.Sections.Select(s=>s.Text));Assert.Contains("缓存值=240",text);Assert.Contains("无缓存值，结果未知",text);Assert.Contains("A2:C2",text);Assert.Contains("隐藏行",text);Assert.DoesNotContain("A16640",text);
  Assert.Contains(office.Warnings,w=>w.Contains("未执行或重新计算"));Assert.Single(office.Images);Assert.Contains("B3",office.Images[0].Location);
  Assert.NotEmpty(new KnowledgeChunker().Split(result.Sections));
  // Reading content must not weaken the stricter requirements for publishing a print template.
  Assert.Throws<RuleViolation>(()=>new OfficeTemplateInspector().Inspect("quote.xlsx",bytes));
 }
 [Fact]public void Office_embedded_images_have_exact_locations_and_are_not_printed_pages()
 {
  var image=DocumentPageRenderer.Render("quote.xlsx",Workbook(),1);Assert.Equal("embedded_image",image.Kind);Assert.Contains("报价 · B3",image.Location);Assert.Equal(1,image.TotalPages);Assert.NotEmpty(image.Data);
  Assert.Equal("office_image_out_of_range",Assert.Throws<RuleViolation>(()=>DocumentPageRenderer.Render("quote.xlsx",Workbook(),2)).Message);
  Assert.Equal("office_no_images",Assert.Throws<RuleViolation>(()=>DocumentPageRenderer.Render("quote.xlsx",Workbook(picture:false),1)).Message);
 }
 [Theory][InlineData("../bad.xml","x")][InlineData("xl/vbaProject.bin","x")][InlineData("xl/_rels/bad.rels","<!DOCTYPE x [<!ENTITY a SYSTEM 'file:///private/secret'>]><x>&a;</x>")]
 public void Office_reading_keeps_package_security_boundaries(string part,string value)
 {Assert.Throws<RuleViolation>(()=>OfficeDocumentReader.Read("quote.xlsx",Workbook(0,extraPart:part,extraXml:value)));}
 [Fact]public void Office_word_with_many_paragraphs_is_read_without_template_limits()
 {
  var entries=TemplateIntakeTests.Entries("quotation","docx");
  var index=entries.FindIndex(x=>x.Name=="word/document.xml");var entry=entries[index];entries[index]=(entry.Name,entry.Text.Replace("</w:body>",string.Concat(Enumerable.Range(1,650).Select(i=>$"<w:p><w:r><w:t>技术说明 {i}</w:t></w:r></w:p>"))+"</w:body>"));
  var result=OfficeDocumentReader.Read("manual.docx",TemplateIntakeTests.Zip(entries));Assert.Contains(result.Sections,s=>s.Text.Contains("技术说明 650"));
 }
}

public sealed partial class AgentConversationTests
{
 sealed class OfficePageRenderer:IDocumentPageRenderer
 {public Task<DocumentPageImage> RenderAsync(string name,byte[] data,int page,CancellationToken token)=>Task.FromResult(DocumentPageRenderer.Render(name,data,page));}
 [PostgreSqlFact]public Task Office_conversation_and_library_share_reader_and_preserve_image_provenance()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await f.Sql.ExecuteAsync("UPDATE model_endpoint_versions SET images=true");var bytes=OfficeDocumentReaderTests.Workbook();
  var brain=new PageVisionBrain();var service=new ConversationDocumentService(new FixedUser(f.User),f.Db,new KnowledgeExtractor(),new OfficePageRenderer());
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),documents:service);var chat=await agent.CreateAsync();brain.File=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(chat,Guid.NewGuid(),"报价.xlsx",new MemoryStream(bytes));
  await agent.SendAsync(chat,Guid.NewGuid(),"分析报价和图片");var view=await agent.GetAsync(chat);Assert.Equal("ready",Assert.Single(view.Turns).State);Assert.Contains("embedded_images_by_index",brain.OcrResult);Assert.Contains("office-content-v1",brain.OcrResult);Assert.Contains("embedded_image",brain.VisionResult);Assert.Equal(1,brain.ImageCalls);
  Assert.Contains(view.Events.SelectMany(e=>e.Files),r=>r.Locations.Any(l=>l.Contains("B3")&&l.Contains("image 1")));
  var cached=await service.ReadAsync(chat,brain.File,[f.User],default);Assert.Single(cached.Office!.Images);
  var library=Knowledge(f);var id=Guid.NewGuid();await library.UploadAsync(new(id,0,Guid.NewGuid(),"报价资料"),"报价.xlsx",new MemoryStream(bytes));Assert.True(await new KnowledgeProcessor(f.Db,new KnowledgeExtractor()).ProcessOneAsync());var doc=await library.GetAsync(id);Assert.Equal("extracted",doc.Status);
  var version=await library.VersionAsync(doc.LatestVersionId,true);Assert.Equal(bytes,version.Data);Assert.Equal(cached.Sections,JsonSerializer.Deserialize<KnowledgeSection[]>(version.SectionsJson));
  Assert.True(await new KnowledgeIndexer(f.Db,new KnowledgeChunker()).ProcessOneAsync());Assert.Equal("ready",(await library.VersionAsync(doc.LatestVersionId)).IndexStatus);
  Assert.Empty(view.Proposals);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
 });
}
