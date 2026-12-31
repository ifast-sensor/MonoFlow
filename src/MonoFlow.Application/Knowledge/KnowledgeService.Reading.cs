using System.Text;
using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

internal sealed record KnowledgePassage(string StartLocation,string EndLocation,string Text);
internal sealed record KnowledgeReading(string Coverage,IReadOnlyList<KnowledgePassage> Passages);
public sealed partial class KnowledgeService
{
 // Expand the exact search version, never the latest upload. No original-file parsing or OCR here.
 internal static async Task<KnowledgeReading> ReadSearchContext(IWorkspace db,Actor actor,IReadOnlyList<Actor> audience,IReadOnlyList<KnowledgeChunk> hits,int maximum)
 {
  var first=hits[0];
  var document=await db.KnowledgeAsync(actor.CompanyId,first.DocumentId);
  if(document is null||document.Id!=first.DocumentId||audience.Count==0||!audience.Any(a=>a.Id==actor.Id)||audience.Any(a=>!KnowledgeAccess.CanReadVersion(a,document,first.VersionId))||
   (audience.Any(a=>a.IsCustomer)?document.PublishedVersionId:document.ActiveVersionId)!=first.VersionId)
   throw new RuleViolation("资料不可访问。");
  if(maximum<200)return new("matched_chunk_only",[]);
  var version=await db.KnowledgeVersionAsync(actor.CompanyId,first.VersionId);
  if(version is null||version.CompanyId!=actor.CompanyId||version.DocumentId!=first.DocumentId||version.Id!=first.VersionId)throw new RuleViolation("资料不可访问。");
  IReadOnlyList<KnowledgeSection> sections;
  try{sections=JsonSerializer.Deserialize<List<KnowledgeSection>>(version.SectionsJson)??[];}
  catch(JsonException){return new("matched_chunk_only",[]);}
  return BuildSearchContext(sections,hits,maximum);
 }

 internal static KnowledgeReading BuildSearchContext(IReadOnlyList<KnowledgeSection> sections,IReadOnlyList<KnowledgeChunk> hits,int maximum)
 {
  if(maximum<=0)return new("matched_chunk_only",[]);
  var text=new StringBuilder();var positions=new List<(KnowledgeSection Section,int Start,int BodyStart,int End)>();string context="";
  foreach(var section in sections){if(string.IsNullOrWhiteSpace(section.Text))continue;if(text.Length>0)text.Append('\n');var start=text.Length;
   if(section.Context!=context&&!string.IsNullOrWhiteSpace(section.Context))text.Append(section.Context.Trim()).Append('\n');context=section.Context;
   var bodyStart=text.Length;text.Append(section.Text.Trim());positions.Add((section,start,bodyStart,text.Length));}
  if(positions.Count==0)return new("matched_chunk_only",[]);
  var body=text.ToString();
  if(body.Length<=maximum)return new("complete_extracted_text",[new(positions[0].Section.Location,positions[^1].Section.Location,body)]);
  var ranges=new List<(int Start,int End)>();
  foreach(var hit in hits){
   var locations=hit.Location.Split(" · chars ",StringSplitOptions.None)[0].Split(" → ",StringSplitOptions.None);var location=locations[0];
   var index=positions.FindIndex(p=>p.Section.Location==location);if(index<0)continue;
   var p=positions[index];var needle=hit.Body;
   var prefix=p.Section.Context.Trim()+"\n";if(!string.IsNullOrWhiteSpace(p.Section.Context)&&needle.StartsWith(prefix,StringComparison.Ordinal))needle=needle[prefix.Length..];
   // A packed chunk may span several sections. Restrict lookup to its source start, so repeated headings cannot jump to another chapter.
   var sourceEnd=locations.Length>1?positions.FindLastIndex(s=>s.Section.Location==locations[^1]):index;
   if(sourceEnd<index)continue;
   var chars=System.Text.RegularExpressions.Regex.Match(hit.Location,@" · chars (\d+)–\d+$");
   var expected=chars.Success&&int.TryParse(chars.Groups[1].Value,out var offset)?(long)p.BodyStart+offset-1:-1;
   var match=expected>=p.BodyStart&&expected<=positions[sourceEnd].End-needle.Length&&body.AsSpan((int)expected,needle.Length).SequenceEqual(needle)
    ?(int)expected:body.IndexOf(needle,p.BodyStart,StringComparison.Ordinal);
   if(match<0||match+needle.Length>positions[sourceEnd].End)continue;
   ranges.Add((Math.Max(0,match-250),Math.Min(body.Length,match+needle.Length+250)));
  }
  // Union overlapping neighborhoods in source order, then return disjoint passages within a fixed budget.
  var merged=new List<(int Start,int End)>();
  foreach(var range in ranges.OrderBy(r=>r.Start)){if(merged.Count>0&&range.Start<=merged[^1].End)merged[^1]=(merged[^1].Start,Math.Max(merged[^1].End,range.End));else merged.Add(range);}
  var passages=new List<KnowledgePassage>();var remaining=maximum;
  foreach(var range in merged){if(remaining<=0)break;var start=range.Start;var end=Math.Min(range.End,start+remaining);
   if(start>0&&char.IsLowSurrogate(body[start]))start++;if(end<body.Length&&end>start&&char.IsHighSurrogate(body[end-1]))end--;
   if(end<=start)continue;passages.Add(new(positions.First(p=>p.End>start).Section.Location,positions.Last(p=>p.Start<end).Section.Location,body[start..end]));remaining-=end-start;}
  return new(passages.Count==0?"matched_chunk_only":"near_matches",passages);
 }
}
