using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 static byte[] PdfFixture(string kind)=>File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"Fixtures","knowledge-"+kind+".pdf"));
 static byte[] WithScannerHeader(string fixture)
 {
  var bytes=PdfFixture(fixture);
  // Reuse the fixture's binary-comment line so the cross-reference offsets stay valid.
  var end=Array.IndexOf(bytes,(byte)'\n',9);
  var suffix=bytes.AsSpan(8,end-8);
  suffix.Fill((byte)' ');
  ReadOnlySpan<byte> description=" Sharp Scanned ImagePDF"u8;
  description[..Math.Min(description.Length,suffix.Length)].CopyTo(suffix);
  return bytes;
 }

 [Fact]public void Scanner_pdf_header_supports_text_ocr_and_both_previews_without_changing_source()
 {
  var reader=new PdfKnowledgeExtractor();
  Assert.Contains("零下二十",reader.Extract(WithScannerHeader("text")).Sections[0].Text);

  var scan=WithScannerHeader("scan");
  var original=(byte[])scan.Clone();
  Assert.Equal("pdf_requires_ocr",Assert.Throws<RuleViolation>(()=>reader.Extract(scan)).Message);
  var section=Assert.Single(new KnowledgeVisualExtractor(new PageOcrFake(),conversation:true).Extract("scan.pdf",scan).Sections);
  Assert.NotNull(section.Ocr);
  Assert.Contains("扫描资料",section.Text);
  var preview=DocumentPageRenderer.Render("scan.pdf",scan,1);
  var vision=DocumentPageRenderer.RenderVision("scan.pdf",scan,1);
  Assert.Equal(DocumentPageRenderer.Render("scan.pdf",PdfFixture("scan"),1).Data,preview.Data);
  Assert.Equal(DocumentPageRenderer.RenderVision("scan.pdf",PdfFixture("scan"),1).Data,vision.Data);
  Assert.Equal(original,scan);
 }

 [Theory]
 [InlineData("encrypted","pdf_encrypted")]
 [InlineData("damaged","pdf_invalid")]
 public void Scanner_pdf_header_preserves_reader_errors(string fixture,string expected)
 {
  var bytes=fixture=="damaged"?"%PDF-1.4 Sharp Scanned ImagePDF\nnot a real PDF\n%%EOF"u8.ToArray():WithScannerHeader(fixture);
  Assert.Equal(expected,Assert.Throws<RuleViolation>(()=>new PdfKnowledgeExtractor().Extract(bytes)).Message);
  Assert.Equal(expected,Assert.Throws<RuleViolation>(()=>DocumentPageRenderer.Render("scan.pdf",bytes,1)).Message);
 }
 [Fact]public void Knowledge_pdf_text_preserves_unicode_pages_and_rejects_incomplete_visual_content()
 {
  var reader=new PdfKnowledgeExtractor();var result=reader.Extract(PdfFixture("text"));Assert.Equal("pdfpig-0.1.14-text-v1",result.Extractor);Assert.Equal(2,result.Sections.Count);Assert.Equal("PDF · page 1",result.Sections[0].Location);Assert.Contains("零下二十",result.Sections[0].Text);Assert.Contains("Storage",result.Sections[1].Text);Assert.Equal("PDF · page 2",result.Sections[1].Location);
  // 有文字层的图示、矢量图和表单不再整份拒绝；只有没有文字层的页面才需要 OCR。
  Assert.Contains("工作温度",reader.Extract(PdfFixture("illustrated")).Sections[0].Text);
  Assert.Contains("Diagram",reader.Extract(PdfFixture("vector")).Sections[0].Text);
  Assert.Equal("pdf_requires_ocr",Assert.Throws<RuleViolation>(()=>reader.Extract(PdfFixture("form"))).Message);
  foreach(var (file,code) in new[]{("scan","pdf_requires_ocr"),("mixed","pdf_requires_ocr"),("encrypted","pdf_encrypted"),("damaged","pdf_invalid"),("limit","extraction_limit"),("blank","empty_text")})Assert.Equal(code,Assert.Throws<RuleViolation>(()=>reader.Extract(PdfFixture(file))).Message);
 }
 [PostgreSqlFact]public Task Knowledge_pdf_failed_scan_keeps_original_and_old_searchable_version_until_replacement()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=Knowledge(f);var id=Guid.NewGuid();await s.UploadAsync(new(id,0,Guid.NewGuid(),"PDF说明"),"manual.pdf",new MemoryStream(PdfFixture("text")));var processor=new KnowledgeProcessor(f.Db,new KnowledgeExtractor());var indexer=new KnowledgeIndexer(f.Db,new KnowledgeChunker());Assert.True(await processor.ProcessOneAsync());Assert.True(await indexer.ProcessOneAsync());var original=await s.GetAsync(id);var hit=Assert.Single(await s.SearchAsync("Storage"));Assert.Contains("page 2",hit.Location);
  await s.UploadAsync(new(id,original.Version,Guid.NewGuid(),"PDF说明"),"scan.pdf",new MemoryStream(PdfFixture("scan")));await processor.ProcessOneAsync();Assert.False(await indexer.ProcessOneAsync());var failed=await s.GetAsync(id);Assert.Equal("failed",failed.Status);Assert.Equal("pdf_requires_ocr",failed.ErrorCode);Assert.Equal(original.ActiveVersionId,failed.ActiveVersionId);Assert.Equal(PdfFixture("scan"),(await s.VersionAsync(failed.LatestVersionId,true)).Data);Assert.Equal(hit.Id,Assert.Single(await s.SearchAsync("Storage")).Id);
  await s.ActAsync(new(id,failed.Version,Guid.NewGuid()),"retry");await processor.ProcessOneAsync();Assert.Equal("pdf_requires_ocr",(await s.GetAsync(id)).ErrorCode);
  var current=await s.GetAsync(id);await s.UploadAsync(new(id,current.Version,Guid.NewGuid(),current.Title),"corrected.pdf",new MemoryStream(PdfFixture("text")));await processor.ProcessOneAsync();await indexer.ProcessOneAsync();var ready=await s.GetAsync(id);Assert.NotEqual(original.ActiveVersionId,ready.ActiveVersionId);Assert.False((await s.CitationAsync(hit.Id)).Current);Assert.Equal(3,(await s.VersionsAsync(id)).Count);
 });
 [PostgreSqlFact]public Task Knowledge_pdf_with_vector_graphics_and_text_layer_is_indexed_without_review()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=Knowledge(f);var id=Guid.NewGuid();await s.UploadAsync(new(id,0,Guid.NewGuid(),"图示手册"),"manual.pdf",new MemoryStream(PdfFixture("illustrated")));
  Assert.True(await new KnowledgeProcessor(f.Db,new KnowledgeExtractor()).ProcessOneAsync());Assert.True(await new KnowledgeIndexer(f.Db,new KnowledgeChunker()).ProcessOneAsync());
  var d=await s.GetAsync(id);Assert.Equal("extracted",d.Status);Assert.Equal("",d.ErrorCode);Assert.Equal("ready",d.IndexStatus);
  var hit=Assert.Single(await s.SearchAsync("工作温度"));Assert.Contains("page 1",hit.Location);
 });
 [PostgreSqlFact]public Task Knowledge_pdf_sources_and_downloads_obey_visibility_and_current_grants()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=Knowledge(f);var id=Guid.NewGuid();await s.UploadAsync(new(id,0,Guid.NewGuid(),"PDF资料"),"manual.pdf",new MemoryStream(PdfFixture("text")));await new KnowledgeProcessor(f.Db,new KnowledgeExtractor()).ProcessOneAsync();await new KnowledgeIndexer(f.Db,new KnowledgeChunker()).ProcessOneAsync();var reader=await GroupUser(f,"pdf-reader",[new("knowledge.view",DataScope.All)]);var rs=Knowledge(f,reader.Id);var d=await s.GetAsync(id);await Assert.ThrowsAsync<RuleViolation>(()=>rs.VersionAsync(d.LatestVersionId,true));await s.ActAsync(new(id,d.Version,Guid.NewGuid(),"shared"),"visibility");var hit=Assert.Single(await rs.SearchAsync("Storage"));Assert.Equal("application/pdf",(await rs.VersionAsync(hit.VersionId,true)).ContentType);d=await s.GetAsync(id);await s.ActAsync(new(id,d.Version,Guid.NewGuid(),"private"),"visibility");await Assert.ThrowsAsync<RuleViolation>(()=>rs.CitationAsync(hit.Id));await Assert.ThrowsAsync<RuleViolation>(()=>rs.VersionAsync(hit.VersionId,true));
 });
 [Fact]public void Knowledge_pdf_process_timeout_kills_worker_and_cleans_input()
 {
  if(OperatingSystem.IsWindows())return;var script=Path.Combine(Path.GetTempPath(),"monoflow-pdf-timeout-test-"+Guid.NewGuid().ToString("N")+".sh");var marker=script+".path";
  try{File.WriteAllText(script,"printf '%s' \"$2\" > '"+marker+"'\nsleep 10\n");var e=new IsolatedKnowledgePdfExtractor("/bin/sh",script,1);Assert.Equal("pdf_timeout",Assert.Throws<RuleViolation>(()=>e.Extract(PdfFixture("text"))).Message);Assert.False(File.Exists(File.ReadAllText(marker)));}finally{File.Delete(script);File.Delete(marker);}
 }
 [Fact]public void Isolated_pdf_slice_bound_matches_conversation_and_knowledge_batches()
 {
  IsolatedKnowledgePdfExtractor.ValidateSlice(new(28,8,false),5,true);
  Assert.Throws<RuleViolation>(()=>IsolatedKnowledgePdfExtractor.ValidateSlice(new(28,9,false),5,true));
  IsolatedKnowledgePdfExtractor.ValidateSlice(new(28,6,false),5,false);
  Assert.Throws<RuleViolation>(()=>IsolatedKnowledgePdfExtractor.ValidateSlice(new(28,7,false),5,false));
  Assert.Throws<RuleViolation>(()=>IsolatedKnowledgePdfExtractor.ValidateSlice(new(28,4,false),5,true));
 }
 [Fact]public void Knowledge_pdf_process_adapter_never_exposes_host_error_details()
 {var extractor=new IsolatedKnowledgePdfExtractor("/not-a-real-monoflow-pdf-executable");Assert.Equal("pdf_worker_unavailable",Assert.Throws<RuleViolation>(()=>extractor.Extract(PdfFixture("text"))).Message);}
}
