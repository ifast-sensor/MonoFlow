using MonoFlow.Domain;
namespace MonoFlow.Application;
// Business figures reach a conversational artifact only through the print lane's own source reader.
// That reuses three things instead of duplicating them: TemplateFields.For(kind) as the only field
// whitelist, the label dictionary for captions, and Source()'s kind.print / kind.amount.read checks.
public static class AgentArtifactData
{
 internal static async Task<ArtifactSnapshot> ResolveAsync(IWorkspace db,Actor a,ArtifactContent content)
 {
  var sources=new Dictionary<string,DocumentPrintSource>(StringComparer.Ordinal);
  var documents=new List<ResolvedDocument>();
  foreach(var block in content.Blocks)
  {
   if(block.Kind!="document")continue;
   var data=block.Data!;
   var key=data.Kind+"/"+data.Id.ToString("N")+"/"+(data.Revision?.ToString()?? "-");
   if(!sources.TryGetValue(key,out var source))
   {
    source=await DocumentPrintService.Source(db,a,new PrintTarget(data.Kind,data.Id,data.Revision));
    sources[key]=source;
   }
   documents.Add(Build(data,source));
  }
  return new ArtifactSnapshot(content,documents);
 }
 static ResolvedDocument Build(ArtifactData data,DocumentPrintSource source)
 {
  var labels=TemplateFields.For(data.Kind).ToDictionary(f=>f.Code,f=>f.Label,StringComparer.Ordinal);
  var fields=new List<ArtifactField>();
  var columns=new List<string>();
  foreach(var code in data.Fields)
  {
   if(!labels.TryGetValue(code,out var label))throw new RuleViolation($"字段 {code} 不属于{TemplateFields.KindLabel(data.Kind)}；可用编码：{string.Join("、",labels.Keys)}。");
   if(code.StartsWith("item.",StringComparison.Ordinal))
   {
    if(!columns.Contains(code))columns.Add(code);
    continue;
   }
   if(!source.Data.Fields.TryGetValue(code,out var value))value="";
   fields.Add(new ArtifactField(label,value));
  }
  var tables=new List<ArtifactTable>();
  if(columns.Count>0)
  {
   var rows=new List<IReadOnlyList<string>>();
   foreach(var line in source.Data.Items)rows.Add([..columns.Select(code=>line.TryGetValue(code,out var value)?value:"")]);
   tables.Add(new ArtifactTable([..columns.Select(code=>labels[code])],rows));
  }
  return new ResolvedDocument(data,source.Number,$"{TemplateFields.KindLabel(data.Kind)} {source.Number} · V{source.Version}",fields,tables);
 }
 public static IReadOnlyList<string> Fields(string kind)=>[..TemplateFields.For(kind).Select(f=>f.Code)];
}
