using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed class AgentDocumentWindowTests
{
 static ConversationExtraction Document(params KnowledgeSection[] sections)=>new("fixture",1,1,sections,[],[]);
 [Fact]public void Short_paragraphs_are_returned_together_with_stable_locations_and_local_warnings()
 {
  var sections=Enumerable.Range(1,192).Select(i=>new KnowledgeSection($"word/document.xml · 段落 {i}",new string('文',23))).ToArray();
  var extraction=Document(sections) with{Office=new([],[],["word/footer1.xml：只读取已保存的域显示值，未更新域。"])};
  var window=AgentService.ReadDocumentWindow(extraction,0);
  Assert.True(window.Sections.Count>1);Assert.Equal(window.Sections.Count,window.NextOffset);
  Assert.Equal(sections.Take(window.Sections.Count).Select(s=>s.Text),window.Sections.Select(s=>s.GetProperty("text").GetString()));Assert.Equal(sections.Take(window.Sections.Count).Select(s=>s.Location),window.Sections.Select(s=>s.GetProperty("location").GetString()));
 }
 [Fact]public void Capacity_paging_retains_every_section_without_overlaps_or_false_full_read_claims()
 {
  var extraction=Document(Enumerable.Range(1,30).Select(i=>new KnowledgeSection($"P{i}",new string((char)('a'+i%20),3000))).ToArray());
  var offset=0;var all=new List<JsonElement>();
  do{var window=AgentService.ReadDocumentWindow(extraction,offset);Assert.NotEmpty(window.Sections);Assert.False(window.IsComplete);Assert.True(window.Sections.Sum(s=>s.GetRawText().Length+1)+2<AgentToolResultProjection.DefaultMaximum);Assert.Equal(offset+window.Sections.Count,window.NextOffset);all.AddRange(window.Sections);offset=window.NextOffset;if(!window.HasMoreSections)break;}while(true);
  Assert.Equal(extraction.Sections.Select(s=>s.Text),all.Select(s=>s.GetProperty("text").GetString()));Assert.Equal(30,offset);
  var tail=AgentService.ReadDocumentWindow(extraction,30);Assert.Empty(tail.Sections);Assert.False(tail.IsComplete);Assert.False(tail.HasMoreSections);
 }
 [Theory][InlineData(false)][InlineData(true)]public void Final_receipt_budget_preserves_text_and_cursor_through_model_projection(bool attachment)
 {
  var extraction=Document(Enumerable.Range(1,12).Select(i=>new KnowledgeSection($"P{i}",new string('文',3000)+i)).ToArray());
  var offset=0;var texts=new List<string>();
  object Render(AgentService.DocumentReadWindow w)=>new{source=new{name="合同.pdf",sha256=new string('a',64)},office=new{warnings=new[]{new string('警',2000)}},attachment,offset,nextOffset=w.NextOffset,hasMoreSections=w.HasMoreSections,sections=w.Sections};
  do{
   var window=AgentService.ReadDocumentWindow(extraction,offset,render:Render);var raw=JsonSerializer.Serialize(Render(window),AgentService.ContextJson);
   Assert.True(raw.Length<=AgentToolResultProjection.DefaultMaximum-512);
   var projected=AgentToolResultProjection.Reduce(raw,Guid.NewGuid(),1);using var json=JsonDocument.Parse(projected);
   Assert.False(json.RootElement.TryGetProperty("resultTruncated",out _));Assert.False(json.RootElement.TryGetProperty("fieldsShortened",out _));
   texts.AddRange(json.RootElement.GetProperty("sections").EnumerateArray().Select(s=>s.GetProperty("text").GetString()!));
   Assert.Equal(offset+window.Sections.Count,json.RootElement.GetProperty("nextOffset").GetInt32());offset=window.NextOffset;if(!window.HasMoreSections)break;
  }while(true);
  Assert.Equal(extraction.Sections.Select(s=>s.Text),texts);
 }
 [Fact]public void Explicit_smaller_limits_and_unread_or_failed_pages_keep_their_meaning()
 {
  var document=Document(new("P1","one"),new("P2","two"));var first=AgentService.ReadDocumentWindow(document,0,1);Assert.Single(first.Sections);Assert.True(first.HasMoreSections);Assert.False(first.IsComplete);
  var last=AgentService.ReadDocumentWindow(document,1,1);Assert.False(last.IsComplete);Assert.False(last.HasMoreSections);
  Assert.False(AgentService.ReadDocumentWindow(document with{Office=new([],[],[]){HasUnreadContent=true}},0).IsComplete);
  Assert.False(AgentService.ReadDocumentWindow(document with{TotalPages=2,FailedPages=[new(2,"unreadable")]},0).IsComplete);
 }
 [Fact]public void Progress_shows_the_returned_range_and_does_not_claim_skipped_content_was_read()
 {
  var result=JsonSerializer.Serialize(new{source=new{name="contract.docx"},offset=180,totalSections=192,sections=new object[]{new{},new{}},isComplete=false});
  var summary=AgentProgressSummaries.FromResult("read_conversation_file",result)!;Assert.Equal(new[]{"contract.docx","181","182","192"},summary.Values);Assert.DoesNotContain("全文已返回",summary.Key);
 }
}
