using System.Xml;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using MonoFlow.Application;
using MonoFlow.Domain;
using static MonoFlow.Infrastructure.OfficeWordText;
namespace MonoFlow.Infrastructure;

// 只修改已定位的文字和普通段落，原件与未修改部件均保留。
public sealed class DocxEditor(DocumentResourceRuntime? resources=null):IWordEditor
{
 readonly DocumentResourceRuntime limits=resources??new();
 const int MaximumBytes=20*1024*1024;
 const string Limitation="仅编辑 DOCX 普通文字和正文段落。新文字继承替换起点样式；增删段落仅适用于无编号、引用或分节的普通正文。含域、修订、链接、图片或控件的段落只读。修改可能改变分页，下载后用 Word/WPS 核对。";
 sealed record Block(string Id,string Part,string Location,XElement Paragraph,string Text,string Reason,bool Structural);
 sealed record Change(WordEdit Edit,Block Block,int Start,int End);
 public async Task<WordInspection> InspectAsync(byte[] source,string query,int offset,CancellationToken token)
 {
  using var slot=await limits.EnterOfficeAsync(token);
  return await Task.Run(()=>Guard(()=>{
   if(offset<0||offset>20000||query is null||query.Length>200)throw Error("word_parameters","检索文字或起始位置无效。");
   using var package=OfficePackage.Open("source.docx",source,MaximumBytes);var reason=DocumentRestriction(package);
   var blocks=ReadBlocks(package,token).Where(b=>query.Length==0||b.Text.Contains(query,StringComparison.OrdinalIgnoreCase)).ToArray();
   var visible=new List<WordBlock>();var characters=0;
   foreach(var block in blocks.Skip(offset).Take(40)){
    var text=block.Text.Length>8000?block.Text[..2000]:block.Text;
    if(visible.Count>0&&characters+text.Length>16000)break;characters+=text.Length;
    visible.Add(new(block.Id,block.Location,text,reason.Length>0||block.Reason.Length>0?[]:block.Structural?["replace_text","insert_before","insert_after","delete_paragraph"]:["replace_text"],reason.Length>0?reason:block.Reason));
   }
   return new WordInspection(offset,blocks.Length,visible,Limitation);
  }),token);
 }
 public async Task<OfficeEditResult> EditAsync(byte[] source,IReadOnlyList<WordEdit> edits,CancellationToken token)
 {
  using var slot=await limits.EnterOfficeAsync(token);
  return await Task.Run(()=>Guard(()=>Edit(source,edits,token)),token);
 }
 static OfficeEditResult Edit(byte[] source,IReadOnlyList<WordEdit> edits,CancellationToken token)
 {
  if(edits is null||edits.Count is <1 or >30)throw Error("word_parameters","单次须提供 1～30 项修改。");
  using var package=OfficePackage.Open("source.docx",source,MaximumBytes);
  package.RequireTemplateSafeRelationships();var restriction=DocumentRestriction(package);if(restriction.Length>0)throw Error("word_unsupported",restriction);
  var blocks=ReadBlocks(package,token).ToDictionary(b=>b.Id,StringComparer.Ordinal);var changes=new List<Change>();
  // 所有定位都使用原件快照；先排除重叠操作，再从后往前替换文字。
  foreach(var edit in edits){
   token.ThrowIfCancellationRequested();
   if(edit is null||edit.BlockId is null||!blocks.TryGetValue(edit.BlockId,out var block))throw Error("word_stale_text","段落不存在，请重新检查原件。");
   if(block.Reason.Length>0)throw Error("word_unsupported",block.Reason);
   if(edit.ExpectedText is null||edit.ExpectedText.Length>8000||edit.Text is null||edit.Text.Length>8000||edit.Text.Any(char.IsControl))throw Error("word_parameters","文字须为单段内容，最多 8000 字，不含换行或控制字符。");
   int start=0,end=block.Text.Length;
   if(edit.Operation=="replace_text"){
    if(edit.ExpectedText.Length==0||edit.ExpectedText==edit.Text)throw Error("word_parameters","替换原文不能为空，修改前后不能相同。");
    start=block.Text.IndexOf(edit.ExpectedText,StringComparison.Ordinal);
    if(start<0)throw Error("word_stale_text","原文不匹配，请重新检查原件。");
    if(block.Text.IndexOf(edit.ExpectedText,start+1,StringComparison.Ordinal)>=0)throw Error("word_ambiguous_text","该段存在多处相同文字，请提供更完整的原文以唯一定位。");
    end=start+edit.ExpectedText.Length;
    if(start>0&&char.IsLowSurrogate(block.Text[start])||end<block.Text.Length&&char.IsLowSurrogate(block.Text[end]))throw Error("word_parameters","不能拆分 Unicode 字符。");
   }else{
    if(edit.Operation is not("insert_before" or "insert_after" or "delete_paragraph"))throw Error("word_parameters","段落操作无效。");
    if(!block.Structural)throw Error("word_unsupported","只能增删无编号、引用和分节的普通正文段落。");
    if(block.Text!=edit.ExpectedText)throw Error("word_stale_text","段落原文不匹配，请重新检查原件。");
    if(edit.Operation=="delete_paragraph"?edit.Text.Length!=0:string.IsNullOrWhiteSpace(edit.Text))throw Error("word_parameters","插入须提供文字；删除不能提供替换文字。");
   }
   if(changes.Any(c=>c.Block.Id==block.Id&&(edit.Operation!="replace_text"||c.Edit.Operation!="replace_text"||start<c.End&&end>c.Start)))throw Error("word_conflict","同一段落的修改存在重叠，请合并后提交。");
   changes.Add(new(edit,block,start,end));
  }
  var beforeErrors=ValidationErrors(source,token);var originals=package.Archive.Entries.Where(e=>!e.FullName.EndsWith('/')).ToDictionary(e=>e.FullName,e=>package.Bytes(e.FullName));
  var touched=changes.Select(c=>c.Block.Part).ToHashSet(StringComparer.Ordinal);
  var documents=blocks.Values.GroupBy(b=>b.Part).ToDictionary(g=>g.Key,g=>g.First().Paragraph.Document!);
  var expected=new Dictionary<XElement,string>();var inserted=new List<XElement>();var deleted=new HashSet<XElement>();
  foreach(var change in changes.OrderBy(c=>c.Block.Id,StringComparer.Ordinal).ThenByDescending(c=>c.Start)){
   token.ThrowIfCancellationRequested();var p=change.Block.Paragraph;var e=change.Edit;
   if(e.Operation=="replace_text"){
    var current=expected.GetValueOrDefault(p,change.Block.Text);expected[p]=current[..change.Start]+e.Text+current[change.End..];ReplaceText(p,change.Start,change.End,e.Text);
   }else if(e.Operation=="delete_paragraph"){p.Remove();deleted.Add(p);}
   else{var added=InsertParagraph(p,e.Text,e.Operation=="insert_before");inserted.Add(added);expected[added]=e.Text;}
  }
  var output=OfficePackage.Write(originals,documents.Where(x=>touched.Contains(x.Key)).ToDictionary(x=>x.Key,x=>x.Value),options:SaveOptions.DisableFormatting);
  if(output.Length>MaximumBytes)throw Error("word_limit","修改后的 Word 超过 20 MB。");
  ValidateResult(output,originals,touched,documents,blocks.Values,expected,inserted,deleted,beforeErrors,token);
  return new(output,changes.Select(c=>new OfficeEditChange(c.Edit.Operation,c.Block.Location,c.Edit.ExpectedText,c.Edit.Text)).ToArray());
 }
 static string DocumentRestriction(OfficePackage package)
 {
  if(package.Archive.Entries.Any(e=>e.FullName.StartsWith("_xmlsignatures/",StringComparison.OrdinalIgnoreCase)))return "数字签名文档不支持修改。";
  if(package.Archive.GetEntry("word/settings.xml") is{} entry){
   var settings=OfficePackage.ReadXml(entry);
   if(settings.Descendants(W+"documentProtection").Any(x=>(string?)x.Attribute(W+"enforcement") is not("0" or "false" or "off")))return "受保护的 Word 文档不支持修改。";
   if(settings.Descendants(W+"trackRevisions").Any(x=>(string?)x.Attribute(W+"val") is not("0" or "false" or "off")))return "请先在 Word 中关闭修订，再准备修改副本。";
  }
  return "";
 }
 static List<Block> ReadBlocks(OfficePackage package,CancellationToken token)
 {
  var result=new List<Block>();var characters=0;
  var styles=package.Archive.GetEntry("word/styles.xml") is{} stylesEntry?OfficePackage.ReadXml(stylesEntry):null;
  bool Numbered(XElement p){
   if(p.Descendants(W+"numPr").Any()||p.Descendants(W+"outlineLvl").Any())return true;
   var id=(string?)p.Element(W+"pPr")?.Element(W+"pStyle")?.Attribute(W+"val");var seen=new HashSet<string>();
   while(id is not null){if(!seen.Add(id))return true;var style=styles?.Root?.Elements(W+"style").SingleOrDefault(s=>(string?)s.Attribute(W+"styleId")==id);if(style?.Descendants().Any(x=>x.Name==W+"numPr"||x.Name==W+"outlineLvl")==true)return true;id=(string?)style?.Element(W+"basedOn")?.Attribute(W+"val");}
   return false;
  }
  foreach(var entry in package.Archive.Entries.Where(e=>e.FullName=="word/document.xml"||e.FullName.StartsWith("word/header",StringComparison.Ordinal)&&e.FullName.EndsWith(".xml",StringComparison.Ordinal)||e.FullName.StartsWith("word/footer",StringComparison.Ordinal)&&e.FullName.EndsWith(".xml",StringComparison.Ordinal))){
   token.ThrowIfCancellationRequested();var doc=OfficePackage.ReadXml(entry);
   if(doc.Root?.Name.Namespace!=W)throw Error("word_unsupported","该 Word XML 格式暂不支持，请另存为标准 DOCX 后重试。");
   var index=0;var fieldDepth=0;var ranges=new HashSet<string>();
   foreach(var p in doc.Descendants(W+"p")){
    token.ThrowIfCancellationRequested();var text=ParagraphText(p);characters+=text.Length;if(++index>20000||result.Count>=20000||characters>2000000)throw Error("word_limit","Word 内容过多，请拆分后处理。");
    var simple=p.Elements().All(x=>x.Name==W+"pPr"||x.Name==W+"r"||x.Name==W+"proofErr")&&p.Elements(W+"r").All(r=>r.Elements().All(x=>x.Name==W+"rPr"||x.Name==W+"t"));
    var unsafeProperties=p.Descendants().Any(x=>x.Name.Namespace==W&&(x.Name.LocalName.EndsWith("Change",StringComparison.Ordinal)||x.Name.LocalName is "vanish" or "webHidden" or "sectPr"));
    var wrapped=p.Ancestors().Any(x=>x.Name.Namespace==W&&x.Name.LocalName is "sdt" or "ins" or "del" or "moveFrom" or "moveTo" or "txbxContent");
    // 域和引用可以跨越多段；中间没有标记的段落也属于只读范围。
    var inRange=fieldDepth>0||ranges.Count>0;
    foreach(var mark in p.Descendants().Where(x=>x.Ancestors(W+"p").FirstOrDefault()==p)){
     if(mark.Name==W+"fldChar"){var type=(string?)mark.Attribute(W+"fldCharType");if(type=="begin")fieldDepth++;else if(type=="end")fieldDepth=Math.Max(0,fieldDepth-1);inRange=true;}
     if(mark.Name.Namespace!=W)continue;var name=mark.Name.LocalName;var id=(string?)mark.Attribute(W+"id")??"";
     if(name is "bookmarkStart" or "commentRangeStart" or "permStart"){ranges.Add(name.Replace("Start","")+id);inRange=true;}
     else if(name is "bookmarkEnd" or "commentRangeEnd" or "permEnd"){ranges.Remove(name.Replace("End","")+id);inRange=true;}
    }
    var reason=!simple||unsafeProperties||wrapped||inRange?"该段含域、修订、链接、图片、引用或其他复杂结构，暂为只读。":text.Length>8000?"该段超过 8000 字，已截取前 2000 字供查看，暂不支持修改。":"";
    var label=entry.FullName=="word/document.xml"?(p.Ancestors(W+"tc").Any()?"正文表格":"正文"):entry.FullName.StartsWith("word/header",StringComparison.Ordinal)?"页眉":"页脚";
    result.Add(new(entry.FullName+"/p/"+index,entry.FullName,label+" · 段落 "+index,p,text,reason,reason.Length==0&&p.Parent?.Name==W+"body"&&!Numbered(p)));
   }
  }
  return result;
 }
 // 按字符范围分配到现有文本节点；替换内容继承起点格式，其余节点样式不动。
 static void ReplaceText(XElement p,int start,int end,string replacement)
 {
  var offset=0;var inserted=false;
  foreach(var text in p.Elements(W+"r").Elements(W+"t")){
   var original=text.Value;var next=offset+original.Length;
   if(offset<end&&next>start){
    var left=Math.Max(0,start-offset);var right=Math.Min(original.Length,end-offset);
    var value=original[..left]+(inserted?"":replacement)+original[right..];text.RemoveNodes();if(value.Length>0)text.Add(new XText(value));text.SetAttributeValue(XNamespace.Xml+"space","preserve");inserted=true;
   }
   offset=next;
  }
  if(!inserted)throw Error("word_stale_text","未能定位替换文字。");
 }
 static XElement InsertParagraph(XElement anchor,string text,bool before)
 {
  var p=new XElement(W+"p");if(anchor.Element(W+"pPr") is{} properties)p.Add(new XElement(properties));
  var run=new XElement(W+"r");if(anchor.Elements(W+"r").FirstOrDefault()?.Element(W+"rPr") is{} style)run.Add(new XElement(style));AppendLines(run,text);p.Add(run);
  if(before)anchor.AddBeforeSelf(p);else anchor.AddAfterSelf(p);return p;
 }
 static HashSet<string> ValidationErrors(byte[] bytes,CancellationToken token)=>OfficeEditValidation.Errors(bytes,false,token);
 // 结构校验与版式检查分开：这里验证文字和部件完整性，不宣称分页相同。
 static void ValidateResult(byte[] output,Dictionary<string,byte[]> originals,HashSet<string> touched,Dictionary<string,XDocument> documents,IEnumerable<Block> blocks,Dictionary<XElement,string> expected,List<XElement> inserted,HashSet<XElement> deleted,HashSet<string> beforeErrors,CancellationToken token)
 {
  using var package=OfficePackage.Open("result.docx",output,MaximumBytes);
  if(!originals.Keys.ToHashSet().SetEquals(package.Archive.Entries.Select(e=>e.FullName)))throw Error("word_verification_failed","文件部件校验未通过。");
  foreach(var original in originals){token.ThrowIfCancellationRequested();if(!touched.Contains(original.Key)&&!original.Value.AsSpan().SequenceEqual(package.Bytes(original.Key)))throw Error("word_verification_failed","未修改部件发生变化。");}
  foreach(var block in blocks.Where(b=>!deleted.Contains(b.Paragraph)))if(ParagraphText(block.Paragraph)!=expected.GetValueOrDefault(block.Paragraph,block.Text))throw Error("word_verification_failed","文字校验未通过。");
  foreach(var p in inserted)if(ParagraphText(p)!=expected[p])throw Error("word_verification_failed","新增段落校验未通过。");
  foreach(var part in touched)if(!XNode.DeepEquals(documents[part].Root,package.Xml(part).Root))throw Error("word_verification_failed","保存后的结构不一致。");
  if(ValidationErrors(output,token).Except(beforeErrors).Any())throw Error("word_verification_failed","修改引入了新的文档结构错误，未保存结果。");
 }
 static RuleViolation Error(string code,string message)=>new(message,code);
 static T Guard<T>(Func<T> action)
 {
  try{return action();}catch(RuleViolation){throw;}catch(OperationCanceledException){throw;}
  catch(Exception ex)when(ex is InvalidDataException or IOException or XmlException or InvalidOperationException or ArgumentException or OpenXmlPackageException){throw Error("word_invalid","无法处理此 DOCX，请检查文件结构或另存后重试。");}
 }
}
