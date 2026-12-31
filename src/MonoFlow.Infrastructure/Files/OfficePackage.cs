using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

// Read package-local data only. Relationship targets are never fetched or executed.
internal sealed class OfficePackage : IDisposable
{
 public ZipArchive Archive { get; }
 OfficePackage(byte[] bytes)=>Archive=new(new MemoryStream(bytes),ZipArchiveMode.Read);
 public static OfficePackage Open(string name,byte[] bytes,int maximumBytes)
 {
  var ext=Path.GetExtension(name).ToLowerInvariant();
  if(ext is not(".docx" or ".xlsx")||bytes.Length==0||bytes.Length>maximumBytes)throw new RuleViolation("invalid_structure");
  var package=new OfficePackage(bytes);
  try{
   var entries=package.Archive.Entries;
   if(entries.Count>1000||entries.Sum(e=>e.Length)>64*1024*1024||entries.Any(e=>e.Length>16*1024*1024)||entries.Select(e=>e.FullName).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=entries.Count)throw new RuleViolation("extraction_limit");
   foreach(var e in entries){var n=e.FullName;if(n.StartsWith('/')||n.Contains('\\')||n.Split('/').Any(p=>p is "." or "..")||n.Contains(':'))throw new RuleViolation("invalid_structure");
    if(new[]{"vbaproject","activex","embeddings/","externallinks/","connections.xml","querytables/"}.Any(v=>n.Contains(v,StringComparison.OrdinalIgnoreCase)))throw new RuleViolation("unsupported_structure");
    // Parse relationship XML even when its targets are not used (DTD/entities remain prohibited).
    if(n.EndsWith(".rels",StringComparison.OrdinalIgnoreCase))ReadXml(e);
   }
   var types=package.Xml("[Content_Types].xml");var part=ext==".docx"?"word/document.xml":"xl/workbook.xml";
   var mime=ext==".docx"?"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml":"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml";
   // OPC permits a Default content type when all otherwise-untyped XML parts share it.
   var mainType=types.Descendants().FirstOrDefault(x=>(string?)x.Attribute("PartName")=="/"+part)?.Attribute("ContentType")?.Value
       ??types.Descendants().FirstOrDefault(x=>x.Name.LocalName=="Default"&&(string?)x.Attribute("Extension")=="xml")?.Attribute("ContentType")?.Value;
   if(mainType!=mime||types.Descendants().Attributes("ContentType").Any(x=>x.Value.Contains("macro",StringComparison.OrdinalIgnoreCase)))throw new RuleViolation("invalid_structure");
   return package;
  }catch{package.Dispose();throw;}
 }
 const string HyperlinkRelationship="http://schemas.openxmlformats.org/officeDocument/2006/relationships/hyperlink";
 // Office writes TargetMode="External" for every hyperlink, so the type and scheme decide: a browsing link is inert because no path here fetches a relationship target.
 public void RequireTemplateSafeRelationships()
 {
  foreach(var e in Archive.Entries.Where(e=>e.FullName.EndsWith(".rels",StringComparison.OrdinalIgnoreCase)))
   foreach(var rel in ReadXml(e).Descendants().Where(x=>x.Name.LocalName=="Relationship"))
    if(IsExternal(rel)&&!IsBrowsingHyperlink(rel))throw new RuleViolation($"文件含外部链接或外部资源（{e.FullName} 的 {(string?)rel.Attribute("Id")??"未命名关系"}：{(string?)rel.Attribute("Type")??"未声明类型"} → {Truncate((string?)rel.Attribute("Target")??"",200)}），请移除后上传。");
 }
 static bool IsBrowsingHyperlink(XElement rel)=>string.Equals((string?)rel.Attribute("Type"),HyperlinkRelationship,StringComparison.OrdinalIgnoreCase)&&((string?)rel.Attribute("Target") is {} target&&Uri.TryCreate(target,UriKind.Absolute,out var uri)&&(uri.Scheme is "http" or "https" or "mailto"));
 static string Truncate(string value,int max)=>value.Length<=max?value:value[..max]+"…";
 public XDocument Xml(string part)=>ReadXml(Archive.GetEntry(part)??throw new RuleViolation("invalid_structure"));
 public static XDocument ReadXml(ZipArchiveEntry entry)
 {using var stream=entry.Open();using var reader=XmlReader.Create(stream,new(){DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=16*1024*1024});return XDocument.Load(reader);}
 public string? Resolve(string part,string id)
 {
  var slash=part.LastIndexOf('/');var relPath=part[..(slash+1)]+"_rels/"+part[(slash+1)..]+".rels";
  var entry=Archive.GetEntry(relPath);if(entry is null)throw new RuleViolation("invalid_structure");
  var rel=ReadXml(entry).Descendants().SingleOrDefault(x=>x.Name.LocalName=="Relationship"&&(string?)x.Attribute("Id")==id)??throw new RuleViolation("invalid_structure");
  if(IsExternal(rel))return null;
  var target=(string?)rel.Attribute("Target")??throw new RuleViolation("invalid_structure");
  if(target.Contains('\\')||target.Contains('#')||target.Contains('?'))throw new RuleViolation("invalid_structure");
  var resolved=new Uri(new Uri("https://package.invalid/"+part),target);
  if(resolved.Host!="package.invalid")throw new RuleViolation("invalid_structure");
  var path=Uri.UnescapeDataString(resolved.AbsolutePath.TrimStart('/'));
  if(Archive.GetEntry(path) is null)throw new RuleViolation("invalid_structure");return path;
 }
 static bool IsExternal(XElement rel)=>string.Equals((string?)rel.Attribute("TargetMode"),"External",StringComparison.OrdinalIgnoreCase)||((string?)rel.Attribute("Target") is{} target&&!target.StartsWith('/')&&Uri.TryCreate(target,UriKind.Absolute,out _));
 public byte[] Bytes(string part){using var input=(Archive.GetEntry(part)??throw new RuleViolation("invalid_structure")).Open();using var output=new MemoryStream();input.CopyTo(output);return output.ToArray();}
 // 未修改部件直接复制原字节；调用方只提交需要重写的 XML。
 public static byte[] Write(IReadOnlyDictionary<string,byte[]> parts,IReadOnlyDictionary<string,XDocument> changes,IReadOnlySet<string>? removed=null,SaveOptions options=SaveOptions.None)
 {
  using var output=new MemoryStream();using(var zip=new ZipArchive(output,ZipArchiveMode.Create,true))
   foreach(var name in parts.Keys.Concat(changes.Keys).Distinct().Where(n=>removed?.Contains(n)!=true)){
    using var target=zip.CreateEntry(name,CompressionLevel.Fastest).Open();if(changes.TryGetValue(name,out var doc))doc.Save(target,options);else target.Write(parts[name]);
   }
  return output.ToArray();
 }
 public void Dispose()=>Archive.Dispose();
}
