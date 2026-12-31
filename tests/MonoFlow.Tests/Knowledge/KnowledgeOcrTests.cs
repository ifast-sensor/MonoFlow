using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed class LocalOcrFactAttribute:FactAttribute
{
 public LocalOcrFactAttribute(){if(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MONOFLOW_TEST_OCR_MODELS")))Skip="Set MONOFLOW_TEST_OCR_MODELS for real local OCR verification.";}
}
public sealed partial class AgentConversationTests
{
 static byte[] OcrImage(string name="zh.png")=>File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"Fixtures","knowledge-ocr-"+name));
 sealed class PageOcrFake:ILocalPageOcrService
 {
  public int Calls;public bool Low;public bool Rotate;public bool Unavailable;
  public Task<LocalPageOcrResult> RecognizeAsync(DocumentVisualImage image,CancellationToken cancellationToken=default){Calls++;var score=Low||Rotate&&Calls==1?.4:.99;return Task.FromResult(new LocalPageOcrResult(Unavailable?LocalPageOcrStatus.Unavailable:LocalPageOcrStatus.Succeeded,"扫描资料工作温度零下二十度",[new("扫描资料工作温度零下二十度",score,new(20,20,600,70))],PpOcrV5OnnxPageOcrService.ModelName,800,1000));}
 }
 sealed class VisualForTest(ILocalPageOcrService ocr):IKnowledgeExtractor
 {
  public KnowledgeExtraction Extract(string name,byte[] bytes)=>new KnowledgeVisualExtractor(ocr).Extract(name,bytes);
  public KnowledgeExtraction Extract(string name,byte[] bytes,Action<KnowledgeExtractionProgress> progress)=>new KnowledgeVisualExtractor(ocr).Extract(name,bytes,progress);
 }
 [Fact]public void Knowledge_ocr_mixed_pages_preserve_native_text_and_ocr_positions_without_duplicates()
 {
  var ocr=new PageOcrFake();List<KnowledgeExtractionProgress> progress=[];var result=new KnowledgeVisualExtractor(ocr).Extract("mixed.pdf",PdfFixture("mixed"),progress.Add);
  Assert.False(result.NeedsReview);Assert.Equal(2,result.Sections.Count);Assert.Null(result.Sections[0].Ocr);Assert.Contains("page 2",result.Sections[1].Location);Assert.Single(result.Sections[1].Ocr!.Lines);Assert.Equal(1,ocr.Calls);Assert.Equal(new KnowledgeExtractionProgress(2,2),progress.Last());
  ocr.Calls=0;var illustrated=new KnowledgeVisualExtractor(ocr).Extract("illustrated.pdf",PdfFixture("illustrated"));Assert.Single(illustrated.Sections);Assert.Equal(0,ocr.Calls);Assert.Null(illustrated.Sections[0].Ocr);Assert.False(illustrated.NeedsReview);Assert.Contains("工作温度",illustrated.Sections[0].Text);
 }
 [Fact]public void Knowledge_ocr_low_quality_is_review_only_and_rotation_can_recover_quality()
 {
  var poor=new KnowledgeVisualExtractor(new PageOcrFake{Low=true}).Extract("image.png",OcrImage());Assert.True(poor.NeedsReview);Assert.Equal("low_confidence",poor.Sections[0].Ocr!.Reason);
  var ocr=new PageOcrFake{Rotate=true};var good=new KnowledgeVisualExtractor(ocr).Extract("image.png",OcrImage());Assert.False(good.NeedsReview);Assert.Equal(90,good.Sections[0].Ocr!.Rotation);Assert.Equal(2,ocr.Calls);
 }
 [Fact]public void Knowledge_ocr_missing_model_forms_and_graphics_never_become_searchable_text()
 {
  var extractor=new KnowledgeVisualExtractor(new PageOcrFake{Unavailable=true});Assert.Equal("ocr_unavailable",Assert.Throws<RuleViolation>(()=>extractor.Extract("scan.pdf",PdfFixture("scan"))).Message);
  Assert.False(extractor.Extract("vector.pdf",PdfFixture("vector")).NeedsReview);
  Assert.Equal("ocr_unavailable",Assert.Throws<RuleViolation>(()=>extractor.Extract("form.pdf",PdfFixture("form"))).Message);
  Assert.Equal("image/png",KnowledgeService.Validate("image.png",OcrImage()));Assert.Throws<RuleViolation>(()=>KnowledgeService.Validate("image.jpg",OcrImage()));
 }
 [Fact]public void Conversation_visual_pages_can_be_read_with_review_while_knowledge_uses_the_text_layer()
 {
  foreach(var name in new[]{"vector","form"}){
   var sections=new List<KnowledgeSection>();var slice=new KnowledgeVisualExtractor(new PageOcrFake(),conversation:true).ExtractSlice(name+".pdf",PdfFixture(name),1,p=>sections.AddRange(p.Sections));Assert.True(slice.NeedsReview);Assert.NotEmpty(sections);Assert.All(sections,s=>Assert.Equal("visual_layout",s.Ocr!.Reason));
   var knowledge=new KnowledgeVisualExtractor(new PageOcrFake()).Extract(name+".pdf",PdfFixture(name));Assert.NotEmpty(knowledge.Sections);Assert.Equal(name=="form",knowledge.NeedsReview);
  }
 }
 [Fact]public void Knowledge_ocr_quality_gate_rejects_ambiguous_columns_even_with_high_confidence()
 {
  var lines=Enumerable.Range(0,8).Select(i=>new LocalOcrLine("产品参数",.99,new(i%2==0?10:450,i/2*50,i%2==0?200:700,i/2*50+30))).ToArray();var result=new LocalPageOcrResult(LocalPageOcrStatus.Succeeded,string.Join("\n",lines.Select(l=>l.Text)),lines,"test",800,1000);Assert.False(new LocalOcrQualityGate().Evaluate(result,new()).Accepted);
 }
 [PostgreSqlFact]public Task Knowledge_ocr_review_preserves_old_index_and_candidate_evidence_without_publishing()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=Knowledge(f);var id=await IndexedKnowledge(f,"已有资料","旧有效工作温度资料");var before=await service.GetAsync(id);var old=Assert.Single(await service.SearchAsync("旧有效"));
  await service.UploadAsync(new(id,before.Version,Guid.NewGuid(),before.Title),"scan.png",new MemoryStream(OcrImage()));await new KnowledgeProcessor(f.Db,new VisualForTest(new PageOcrFake{Low=true})).ProcessOneAsync();var failed=await service.GetAsync(id);Assert.Equal("ocr_review",failed.ErrorCode);Assert.Equal(before.ActiveVersionId,failed.ActiveVersionId);Assert.False(await new KnowledgeIndexer(f.Db,new KnowledgeChunker()).ProcessOneAsync());var version=await service.VersionAsync(failed.LatestVersionId);Assert.Equal(1,version.ProgressPage);Assert.True(JsonSerializer.Deserialize<List<KnowledgeSection>>(version.SectionsJson)![0].Ocr!.NeedsReview);Assert.Empty(await service.SearchAsync("扫描资料"));Assert.Equal(old.Id,Assert.Single(await service.SearchAsync("旧有效")).Id);
  await service.ActAsync(new(id,failed.Version,Guid.NewGuid()),"retry");await new KnowledgeProcessor(f.Db,new VisualForTest(new PageOcrFake())).ProcessOneAsync();await new KnowledgeIndexer(f.Db,new KnowledgeChunker()).ProcessOneAsync();Assert.Single(await service.SearchAsync("扫描资料"));Assert.False((await service.CitationAsync(old.Id)).Current);
 });
 [PostgreSqlFact]public Task Knowledge_pdf_partial_ocr_review_indexes_readable_pages_only()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=Knowledge(f);var id=Guid.NewGuid();await s.UploadAsync(new(id,0,Guid.NewGuid(),"混合手册"),"mixed.pdf",new MemoryStream(PdfFixture("mixed")));
  var processor=new KnowledgeProcessor(f.Db,new VisualForTest(new PageOcrFake{Low=true}));Assert.True(await processor.ProcessOneAsync());
  var d=await s.GetAsync(id);Assert.Equal("extracted",d.Status);Assert.Equal("ocr_review",d.ErrorCode);
  Assert.True(await new KnowledgeIndexer(f.Db,new KnowledgeChunker()).ProcessOneAsync());var ready=await s.GetAsync(id);Assert.Equal("ready",ready.IndexStatus);
  Assert.Contains(await s.SearchAsync("工作温度"),hit=>hit.Location.Contains("page 1"));Assert.Empty(await s.SearchAsync("扫描资料"));
 });
 [PostgreSqlFact]public Task Knowledge_ocr_cancelled_and_superseded_progress_and_finish_are_rejected()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=Knowledge(f);var id=Guid.NewGuid();await service.UploadAsync(new(id,0,Guid.NewGuid(),"扫描"),"scan.png",new MemoryStream(OcrImage()));var job=(await f.Db.RunBusinessAsync(db=>db.ClaimKnowledgeAsync()))!;Assert.True(await f.Db.RunBusinessAsync(db=>db.ProgressKnowledgeAsync(job,new(0,1))));var d=await service.GetAsync(id);await service.ActAsync(new(id,d.Version,Guid.NewGuid()),"cancel");Assert.False(await f.Db.RunBusinessAsync(db=>db.ProgressKnowledgeAsync(job,new(1,1))));Assert.False(await f.Db.RunBusinessAsync(db=>db.FinishKnowledgeAsync(job,new("test",[new("page 1","stale")]),"")));
  d=await service.GetAsync(id);await service.ActAsync(new(id,d.Version,Guid.NewGuid()),"retry");job=(await f.Db.RunBusinessAsync(db=>db.ClaimKnowledgeAsync()))!;d=await service.GetAsync(id);await service.UploadAsync(new(id,d.Version,Guid.NewGuid(),d.Title),"new.png",new MemoryStream(OcrImage()));Assert.False(await f.Db.RunBusinessAsync(db=>db.ProgressKnowledgeAsync(job,new(1,1))));Assert.False(await f.Db.RunBusinessAsync(db=>db.FinishKnowledgeAsync(job,new("test",[new("page 1","stale")]),"")));
 });
 [LocalOcrFact]public void Knowledge_ocr_real_onnx_reads_chinese_scans_rotated_images_and_rejects_blank()
 {
  using var ocr=new PpOcrV5OnnxPageOcrService(Environment.GetEnvironmentVariable("MONOFLOW_TEST_OCR_MODELS")!);var extractor=new KnowledgeVisualExtractor(ocr);
  foreach(var name in new[]{"zh.png","zh.jpg","rotated.png"}){var result=extractor.Extract("image"+Path.GetExtension(name),OcrImage(name));Assert.False(result.NeedsReview);Assert.Contains("零下二十",result.Sections[0].Text);Assert.True(result.Sections[0].Ocr!.Lines.Count>=3);}
  var scan=extractor.Extract("scan.pdf",PdfFixture("scan"));Assert.False(scan.NeedsReview);Assert.Contains("SCANNED",scan.Sections[0].Text);Assert.True(extractor.Extract("blank.png",OcrImage("blank.png")).NeedsReview);
 }
}
