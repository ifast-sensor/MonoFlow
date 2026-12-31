using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed class KnowledgeChunkPackingTests
{
 static KnowledgeSection Paragraph(int n,string text,string context="")=>new($"word/document.xml · 段落 {n}",text,context);
 [Fact]public void Short_word_paragraphs_are_packed_without_losing_source_range_or_text()
 {
  var sections=Enumerable.Range(1,53).Select(n=>Paragraph(n,$"第{n}段短文本")).ToArray();var chunk=Assert.Single(new KnowledgeChunker().Split(sections));
  Assert.Equal(string.Join('\n',sections.Select(s=>s.Text)),chunk.Body);Assert.Contains("段落 1 → word/document.xml · 段落 53",chunk.Location);Assert.Contains("pack-v2",chunk.Rule);Assert.InRange(chunk.TokenCount,1,700);
  Assert.Equal(chunk.Sha256,Assert.Single(new KnowledgeChunker().Split(sections)).Sha256);
 }
 [Fact]public void Pages_parts_contexts_and_worksheet_blocks_are_not_mixed()
 {
  KnowledgeSection[] sections=[new("P1","第一页"),new("P2","第二页"),Paragraph(1,"正文"),new("word/header1.xml · 段落 1","页眉"),Paragraph(2,"型号甲","甲"),Paragraph(3,"型号乙","乙"),new("Sheet1 · A1–D20","行1\t值1","表头甲"),new("Sheet2 · A1–D20","行2\t值2","表头乙")];
  var chunks=new KnowledgeChunker().Split(sections);Assert.Equal(sections.Length,chunks.Count);Assert.Contains("行1\t值1",chunks[^2].Body);Assert.DoesNotContain("行2",chunks[^2].Body);
 }
 [Fact]public void Plain_text_ranges_pack_and_empty_sections_do_not_add_noise()
 {
  var chunk=Assert.Single(new KnowledgeChunker().Split([new("L1–L2","标题"),new("L3–L4"," "),new("L5–L7","说明")]));Assert.Equal("标题\n说明",chunk.Body);Assert.Contains("L1–L2 → L5–L7",chunk.Location);
 }
 [Fact]public void Heading_stays_with_following_paragraph_when_target_budget_is_exceeded()
 {
  var text=string.Concat(Enumerable.Repeat("测量",550));var sections=new[]{Paragraph(1,text),Paragraph(2,"2. 应变片法"),Paragraph(3,"优点："),Paragraph(4,string.Concat(Enumerable.Repeat("灵敏",100)))};
  var chunks=new KnowledgeChunker().Split(sections);Assert.True(chunks.Count>1);
  var headed=Assert.Single(chunks,c=>c.Body.Contains("2. 应变片法"));Assert.Contains("优点：\n灵敏",headed.Body);
  Assert.All(chunks,c=>Assert.InRange(c.TokenCount,1,700));
 }
 [Fact]public void Packed_long_text_preserves_all_paragraphs_and_unicode_with_bounded_chunks()
 {
  var sections=Enumerable.Range(1,40).Select(n=>Paragraph(n,$"唯一段落{n}:"+string.Concat(Enumerable.Repeat("测量😀 data。",30)))).ToArray();
  var chunks=new KnowledgeChunker().Split(sections);Assert.True(chunks.Count<sections.Length);
  foreach(var section in sections)Assert.Contains(chunks,c=>c.Body.Contains(section.Text));
  Assert.All(chunks,c=>{Assert.Equal(KnowledgeChunker.Count(c.Body),c.TokenCount);Assert.InRange(c.TokenCount,1,700);Assert.DoesNotContain("\uFFFD",c.Body);});
 }
}
