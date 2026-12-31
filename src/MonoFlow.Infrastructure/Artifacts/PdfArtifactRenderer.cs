using MonoFlow.Application;
using MonoFlow.Domain;
using SkiaSharp;
namespace MonoFlow.Infrastructure;
// The artifact lane draws the same intermediate representation the html lane does, through the shared sheet,
// so a figure that reads correctly on the web page reads correctly here. Layout is fixed by code: a PDF is
// chosen precisely because the arrangement must not move.
public sealed class PdfArtifactRenderer:IArtifactRenderer,IDisposable
{
 readonly PdfFontSet fonts=new();
 public string Engine=>"artifact-pdf-skia-v1";
 public IReadOnlyList<string> Formats=>["pdf"];
 public byte[] Render(string format,string layout,ArtifactSnapshot snapshot)
 {
  if(format!="pdf")throw new RuleViolation("当前渲染器不支持该产物格式。");
  if(!PdfFontSet.AssetsPresent())throw new RuleViolation("产物 PDF 所需字体文件缺失，请联系部署管理员。");
  var content=snapshot.Content;
  content.Validate();
  ArtifactLayouts.Label(layout);
  fonts.Preflight([..Strings(content,snapshot),ArtifactNotice.Banner,ArtifactNotice.Footer]);
  List<string> written;int overflow;
  using var buffer=new MemoryStream();
  using(var document=SKDocument.CreatePdf(buffer,new SKDocumentPdfMetadata{Title=content.Title,Creator="MonoFlow",Producer=Engine}))
  {
   if(document is null)throw new RuleViolation("PDF 文档无法创建。");
   using var sheet=new PdfSheet(document,fonts);
   sheet.Title(content.Title);
   sheet.Note(ArtifactNotice.Banner);
   foreach(var block in content.Blocks)Block(sheet,block,snapshot);
   sheet.Footer(ArtifactNotice.Footer);
   sheet.Close();
   written=sheet.Written;overflow=sheet.Overflow;
  }
  var bytes=buffer.ToArray();
  if(bytes.Length is <1 or >GeneratedFileLimits.MaximumBytes)throw new RuleViolation("产物 PDF 为空或超过大小上限。");
  PdfSelfCheck.Verify(bytes,written,overflow);
  return bytes;
 }
 static void Block(PdfSheet sheet,ArtifactBlock block,ArtifactSnapshot snapshot)
 {
  switch(block.Kind)
  {
   case "heading":sheet.Heading(block.Text);break;
   case "table":sheet.Grid([..block.Table!.Columns],block.Table.Rows);break;
   case "image":sheet.Figure(ArtifactSvg.Render(block.Svg!).Png,block.Text);break;
   case "document":
    {
     var read=snapshot.Documents.FirstOrDefault(d=>Same(d.Data,block.Data))??throw new RuleViolation("单据数据未读取到，请重新生成。");
     sheet.Subheading(read.Caption);
     if(block.Text.Length>0)sheet.Caption(block.Text);
     // Three fields to a band: captions above their own values, because a forty-column row is not readable
     // and one value repeated across caption columns would misreport the document.
     foreach(var batch in read.Fields.Chunk(3))sheet.Grid([..batch.Select(f=>f.Caption)],[batch.Select(f=>f.Value).ToArray()]);
     foreach(var table in read.Tables)sheet.Grid([..table.Columns],table.Rows);
     break;
    }
   default:sheet.Body(block.Text);break;
  }
 }
 static bool Same(ArtifactData left,ArtifactData? right)=>right is not null&&left.Kind==right.Kind&&left.Id==right.Id&&left.Revision==right.Revision;
 static IEnumerable<string> Strings(ArtifactContent content,ArtifactSnapshot snapshot)
 {
  yield return content.Title;
  foreach(var block in content.Blocks)
  {
   yield return block.Text;
   if(block.Table is not null)foreach(var cell in block.Table.Columns.Concat(block.Table.Rows.SelectMany(r=>r)))yield return cell;
   if(block.Kind=="image"&&block.Svg is not null)foreach(var text in ArtifactSvg.Texts(ArtifactSvg.Sanitize(block.Svg)))yield return text;
  }
  foreach(var document in snapshot.Documents)
  {
   yield return document.Caption;
   foreach(var field in document.Fields){yield return field.Caption;yield return field.Value;}
   foreach(var table in document.Tables)foreach(var cell in table.Columns.Concat(table.Rows.SelectMany(r=>r)))yield return cell;
  }
 }
 public void Dispose()=>fonts.Dispose();
}
