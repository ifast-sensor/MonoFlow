using System.Reflection;
using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class KnowledgeReadingTests
{
 static KnowledgeSection Paragraph(int n,string text)=>new($"word/document.xml · 段落 {n}",text);
 static KnowledgeChunk Hit(KnowledgeSection s,string? body=null)=>new(){Location=s.Location+" · chars 1–10",Body=body??s.Text,Sha256="original-hash"};
 [Fact]public void Old_short_paragraphs_return_complete_text_including_unmatched_pros_and_cons()
 {
  var sections=new[]{Paragraph(1,"应变片法"),Paragraph(2,"优点："),Paragraph(3,"灵敏度较高"),Paragraph(4,"缺点："),Paragraph(5,"安装复杂")};
  var reading=KnowledgeService.BuildSearchContext(sections,[Hit(sections[0]),Hit(sections[2])],5000);
  Assert.Equal("complete_extracted_text",reading.Coverage);var passage=Assert.Single(reading.Passages);
  Assert.Equal(string.Join('\n',sections.Select(s=>s.Text)),passage.Text);Assert.Equal(sections[0].Location,passage.StartLocation);Assert.Equal(sections[^1].Location,passage.EndLocation);
 }
 [Fact]public void Long_document_expands_late_hit_and_unions_overlapping_neighborhoods()
 {
  var sections=Enumerable.Range(1,100).Select(n=>Paragraph(n,$"section-{n}:"+new string('x',120))).ToArray();
  var reading=KnowledgeService.BuildSearchContext(sections,[Hit(sections[80]),Hit(sections[81]),Hit(sections[80])],3000);
  Assert.Equal("near_matches",reading.Coverage);var passage=Assert.Single(reading.Passages);Assert.Contains("section-81:",passage.Text);Assert.Contains("section-82:",passage.Text);Assert.DoesNotContain("section-1:",passage.Text);Assert.InRange(passage.Text.Length,1,3000);
 }
 [Fact]public void Long_single_section_and_later_packed_chunks_keep_the_actual_hit()
 {
  var section=Paragraph(1,new string('a',6000)+"LATE UNIQUE MATCH"+new string('z',6000));
  var reading=KnowledgeService.BuildSearchContext([section],[Hit(section,"LATE UNIQUE MATCH")],1000);
  Assert.Contains("LATE UNIQUE MATCH",Assert.Single(reading.Passages).Text);
  var sections=Enumerable.Range(1,20).Select(n=>Paragraph(n,string.Concat(Enumerable.Repeat($"内容{n}😀。",80)))).ToArray();
  var chunks=new KnowledgeChunker().Split(sections);var last=chunks[^1];
  Assert.Contains(last.Body,Assert.Single(KnowledgeService.BuildSearchContext(sections,[last],5000).Passages).Text);
 }
 [Fact]public void Missing_or_unmapped_sections_fall_back_without_claiming_full_text()
 {
  Assert.Equal("matched_chunk_only",KnowledgeService.BuildSearchContext([],[],500).Coverage);
  Assert.Equal("matched_chunk_only",KnowledgeService.BuildSearchContext([Paragraph(1,new string('x',1000))],[Hit(Paragraph(2,"missing"))],500).Coverage);
 }
 [Fact]public void Repeated_text_uses_the_hit_character_offset_instead_of_the_first_occurrence()
 {
  var section=Paragraph(1,"重复短句"+new string('x',5000)+"后文：重复短句");var hit=Hit(section,"重复短句");var start=section.Text.LastIndexOf(hit.Body,StringComparison.Ordinal);
  hit.Location=section.Location+$" · chars {start+1}–{start+hit.Body.Length}";
  var text=Assert.Single(KnowledgeService.BuildSearchContext([section],[hit],1000).Passages).Text;Assert.Contains("后文：重复短句",text);
 }
 [Fact]public void Unicode_windows_are_bounded_and_context_is_preserved()
 {
  var sections=new[]{new KnowledgeSection("sheet1",new string('x',1000)+"😀目标😀"+string.Concat(Enumerable.Repeat("😀",1000)),"型号 A")};
  var hit=Hit(sections[0],"型号 A\n😀目标😀");
  var reading=KnowledgeService.BuildSearchContext(sections,[hit],503);var text=Assert.Single(reading.Passages).Text;
  Assert.Contains("目标",text);Assert.InRange(text.Length,1,503);Assert.False(char.IsLowSurrogate(text[0]));Assert.False(char.IsHighSurrogate(text[^1]));
  Assert.Contains("型号 A",Assert.Single(KnowledgeService.BuildSearchContext(sections,[hit],10000).Passages).Text);
 }
 sealed class Fixture
 {
  public Actor Actor=new(Guid.NewGuid(),Guid.NewGuid(),"reader",true,[new("knowledge.view",DataScope.All)]);
  public KnowledgeDocument Document=new(){Id=Guid.NewGuid(),Visibility="shared"};public KnowledgeVersion Version=new(){Id=Guid.NewGuid()};
  public IReadOnlyList<KnowledgeChunk> Hits=[];public int VersionReads;public IWorkspace Db;
  public Fixture(){Document.CompanyId=Actor.CompanyId;Document.OwnerId=Actor.Id;Document.ActiveVersionId=Version.Id;Version.DocumentId=Document.Id;Version.CompanyId=Actor.CompanyId;
   Db=DispatchProxy.Create<IWorkspace,AgentOptionalReadToolTests.ReadWorkspace>();((AgentOptionalReadToolTests.ReadWorkspace)Db).Read=(name,args)=>name switch{
    nameof(IWorkspace.KnowledgeAsync)=>Task.FromResult<KnowledgeDocument?>(Document),
    nameof(IWorkspace.KnowledgeVersionAsync)=>ReadVersion(args),
    nameof(IWorkspace.SearchKnowledgeAsync)=>Task.FromResult(Hits),
    nameof(IWorkspace.UpdateAgentGuardAsync)=>Task.CompletedTask,
    _=>throw new InvalidOperationException(name)};
  }
  Task<KnowledgeVersion?> ReadVersion(object?[] args){VersionReads++;Assert.False((bool)args[2]!);Assert.Equal(Version.Id,args[1]);return Task.FromResult<KnowledgeVersion?>(Version);}
  public void SetSections(KnowledgeSection[] sections){Version.SectionsJson=JsonSerializer.Serialize(sections);Hits=sections.Take(10).Select(s=>{var h=Hit(s);h.DocumentId=Document.Id;h.VersionId=Version.Id;h.Filename="source.docx";h.Revision=1;return h;}).ToArray();}
 }
 [Theory][InlineData("private")][InlineData("customer-unpublished")][InlineData("removed")][InlineData("other-company")][InlineData("missing-permission")][InlineData("stale-version")]
 public async Task Expansion_rechecks_the_whole_audience_before_loading_text(string denied)
 {
  var f=new Fixture();f.SetSections([Paragraph(1,"secret")]);var viewer=f.Actor with{Id=Guid.NewGuid()};
  switch(denied){case "private":f.Document.Visibility="private";break;case "customer-unpublished":viewer=viewer with{CustomerId=Guid.NewGuid()};f.Document.Visibility="customer";f.Document.PublishedVersionId=Guid.NewGuid();break;case "removed":f.Document.RemovedAt=DateTimeOffset.UtcNow;break;case "other-company":viewer=viewer with{CompanyId=Guid.NewGuid()};break;case "missing-permission":viewer=viewer with{Grants=[]};break;case "stale-version":f.Document.ActiveVersionId=Guid.NewGuid();break;}
  await Assert.ThrowsAsync<RuleViolation>(()=>KnowledgeService.ReadSearchContext(f.Db,f.Actor,[f.Actor,viewer],f.Hits,5000));Assert.Equal(0,f.VersionReads);
 }
 [Fact]public async Task Customer_group_reads_published_hit_version_even_with_newer_internal_version()
 {
  var f=new Fixture();f.SetSections([Paragraph(1,"published")]);f.Document.Visibility="customer";f.Document.PublishedVersionId=f.Version.Id;f.Document.ActiveVersionId=Guid.NewGuid();
  var reading=await KnowledgeService.ReadSearchContext(f.Db,f.Actor,[f.Actor,f.Actor with{Id=Guid.NewGuid(),CustomerId=Guid.NewGuid()}],f.Hits,5000);
  Assert.Equal("published",Assert.Single(reading.Passages).Text);Assert.Equal(1,f.VersionReads);
 }
 [Fact]public async Task Tool_groups_ten_hits_once_keeps_original_citation_and_reports_documents()
 {
  var f=new Fixture();f.SetSections(Enumerable.Range(1,53).Select(n=>Paragraph(n,"第"+n+"段正文")).ToArray());var guard=new AgentGuard();
  using var args=JsonDocument.Parse("""{"query":"正文","productId":null}""");
  var method=typeof(AgentService).GetMethod("QueryKnowledge",BindingFlags.Static|BindingFlags.NonPublic)!;
  var (text,_)=await (Task<(string,bool)>)method.Invoke(null,[f.Db,f.Actor,new[]{f.Actor},Guid.NewGuid(),args.RootElement,guard,null])!;
  using var result=JsonDocument.Parse(text);var row=Assert.Single(result.RootElement.GetProperty("items").EnumerateArray());
  Assert.Equal(1,f.VersionReads);Assert.Equal(10,guard.Knowledge.Count);Assert.Equal(f.Hits[0].Id,row.GetProperty("id").GetGuid());Assert.Equal(f.Hits[0].Body,row.GetProperty("body").GetString());Assert.Equal(f.Hits[0].Sha256,row.GetProperty("sha256").GetString());
  Assert.Equal("complete_extracted_text",row.GetProperty("reading").GetProperty("coverage").GetString());Assert.Contains("第53段正文",text);Assert.True(text.Length<12000);
  Assert.Equal("已查阅 {0} 份资料，相关正文已合并；来源：{1}。",AgentProgressSummaries.FromResult("search_knowledge",text)!.Key);
 }
 [Theory][InlineData(false,false)][InlineData(true,false)][InlineData(true,true)]public async Task Multiple_documents_share_a_serialized_budget_and_clipping_never_claims_complete(bool escaped,bool control)
 {
  var f=new Fixture();f.SetSections(Enumerable.Range(1,53).Select(n=>Paragraph(n,"短文本"+n)).ToArray());
  var other=new Fixture();other.Actor=f.Actor;other.Document.CompanyId=f.Actor.CompanyId;other.Version.CompanyId=f.Actor.CompanyId;
  other.SetSections(Enumerable.Range(1,control?100:330).Select(n=>Paragraph(n,(control?new string('\u0001',30):escaped?new string('\\',60):"较长计算方法正文说明")+n)).ToArray());
  var db=DispatchProxy.Create<IWorkspace,AgentOptionalReadToolTests.ReadWorkspace>();
  ((AgentOptionalReadToolTests.ReadWorkspace)db).Read=(method,args)=>method switch{
   nameof(IWorkspace.KnowledgeAsync)=>Task.FromResult<KnowledgeDocument?>((Guid)args[1]! ==f.Document.Id?f.Document:other.Document),
   nameof(IWorkspace.KnowledgeVersionAsync)=>Task.FromResult<KnowledgeVersion?>((Guid)args[1]! ==f.Version.Id?f.Version:other.Version),
   nameof(IWorkspace.SearchKnowledgeAsync)=>Task.FromResult<IReadOnlyList<KnowledgeChunk>>(f.Hits.Take(5).Concat(other.Hits.Take(5)).ToArray()),
   nameof(IWorkspace.UpdateAgentGuardAsync)=>Task.CompletedTask,_=>throw new InvalidOperationException(method)};
  using var args=JsonDocument.Parse("""{"query":"正文","productId":null}""");
  var method=typeof(AgentService).GetMethod("QueryKnowledge",BindingFlags.Static|BindingFlags.NonPublic)!;
  var (text,_)=await (Task<(string,bool)>)method.Invoke(null,[db,f.Actor,new[]{f.Actor},Guid.NewGuid(),args.RootElement,new AgentGuard(),null])!;
  Assert.True(text.Length<12000);using var result=JsonDocument.Parse(text);var rows=result.RootElement.GetProperty("items").EnumerateArray().ToArray();Assert.Equal(2,rows.Length);
  Assert.Equal("complete_extracted_text",rows[0].GetProperty("reading").GetProperty("coverage").GetString());
  Assert.Equal(control?"partial_extracted_text":escaped?"near_matches":"complete_extracted_text",rows[1].GetProperty("reading").GetProperty("coverage").GetString());
 }
}
