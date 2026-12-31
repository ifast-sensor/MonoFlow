using MonoFlow.Application;
using MonoFlow.Domain;
using SkiaSharp;
namespace MonoFlow.Infrastructure;
// 将单据已授权的数据渲染为固定版式 PDF，作为内容载体。
// 不转换上传的 Office 模板；模板版式预览由浏览器统一入口处理。
public sealed class DocumentPdfRenderer:IDocumentPdfRenderer,IDisposable
{
 readonly PdfFontSet fonts=new();
 public string Engine=>"document-pdf-skia-v2";
 static readonly IReadOnlyList<string> Common=["company.name","customer.name","document.number","document.date"];
 static readonly IReadOnlyList<string> Priced=["item.index","item.code","item.product_name","item.specification","item.quantity","item.unit","item.gross_unit_price","item.line_total"];
 static readonly IReadOnlyList<string> Unpriced=["item.index","item.code","item.product_name","item.specification","item.quantity","item.unit"];
 static readonly IReadOnlyList<string> PartyBank=["party.account_name","party.bank_name","party.bank_account","party.bank_code"];
 static readonly IReadOnlyList<string> CustomerBank=["customer.account_name","customer.bank_name","customer.bank_account","customer.bank_code"];
 // Amount columns are sized for a full "9999999.99": a token that cannot wrap would trip the self-check, so the
 // weights are a layout contract with the widest figure the document can carry, not a guess.
 static readonly IReadOnlyList<int> Weights=[6,14,20,18,8,6,13,15];
 public byte[] Render(string kind,DocumentPrintSource source)
 {
  if(!PdfFontSet.AssetsPresent())throw new RuleViolation("单据 PDF 所需字体文件缺失，请联系部署管理员。");
  var fields=TemplateFields.For(kind);
  // Labels cover retired codes too: the completeness bar only counts offered fields, while this fixed layout may
  // still be asked to name a cell an older document carried.
  var label=TemplateFields.For(kind,true).ToDictionary(f=>f.Code,f=>f.Label);
  var data=source.Data;
  if(kind=="quotation"&&data.Fields.TryGetValue("quotation.total_label",out var totalLabel))label["quotation.total"]=totalLabel;
  // The completeness bar is the one the template gate already uses: same Required flags, no new rules. Header
  // fields live on the document, detail fields live on every row, so the two are checked where they actually are.
  var missing=fields.Where(f=>f.Required&&!f.Code.StartsWith("item.")&&Blank(data,f.Code)).Select(f=>f.Label)
   .Concat(fields.Where(f=>f.Required&&f.Code.StartsWith("item.")&&data.Items.Any(row=>string.IsNullOrWhiteSpace(row.GetValueOrDefault(f.Code))&&(f.RequiredAlternative is null||string.IsNullOrWhiteSpace(row.GetValueOrDefault(f.RequiredAlternative))))).Select(f=>f.Label))
   .Concat(kind!="shipment"&&data.Items.Any(row=>string.IsNullOrWhiteSpace(row.GetValueOrDefault("item.gross_unit_price")))?new[]{"明细 · 含税单价"}:Array.Empty<string>())
   .Distinct().ToArray();
  if(missing.Length>0)throw new RuleViolation("单据缺少必填内容，不能生成 PDF 载体："+string.Join("、",missing)+"。");
  List<string> written;int overflow;
  using var buffer=new MemoryStream();
  using(var document=SKDocument.CreatePdf(buffer,new SKDocumentPdfMetadata{Title=TemplateFields.KindLabel(kind)+" "+source.Number,Creator="MonoFlow",Producer=Engine}))
  {
   if(document is null)throw new RuleViolation("PDF 文档无法创建。");
   using var sheet=new PdfSheet(document,fonts);
   sheet.Title(TemplateFields.KindLabel(kind)+" · "+source.Number);
   if(!string.IsNullOrWhiteSpace(data.Banner))sheet.Note(data.Banner);
   Band(sheet,label,data,Common);
   if(kind=="quotation")Band(sheet,label,data,["quotation.title"]);
   if(kind=="contract")Contract(sheet,label,data);
   if(kind is "quotation" or "contract")
   {
    if(kind=="quotation")
    {
     Band(sheet,label,data,["quotation.contact_name","quotation.contact_phone","quotation.contact_email","quotation.valid_until"]);
     Band(sheet,label,data,["handler.name","handler.phone","handler.email"]);
     Items(sheet,label,data,Priced);
     Band(sheet,label,data,["quotation.total"]);
     Note(sheet,label,data,"quotation.tax_basis");
     Section(sheet,label,data,"quotation.terms");
    }
    else Items(sheet,label,data,Priced);
    Band(sheet,label,data,PartyBank);
    Band(sheet,label,data,CustomerBank);
   }
   else
   {
    Band(sheet,label,data,["shipment.title"]);
    Band(sheet,label,data,["shipment.source_type","shipment.source_number","shipment.purpose","shipment.recipient","shipment.phone","shipment.address","shipment.tracking"]);
    Items(sheet,label,data,Unpriced);
    Section(sheet,label,data,"shipment.signature");
   }
   Section(sheet,label,data,"document.note");
   sheet.Footer(TemplateFields.KindLabel(kind)+" "+source.Number+" · 由系统按当前版本生成");
   sheet.Close();
   written=sheet.Written;overflow=sheet.Overflow;
  }
  var bytes=buffer.ToArray();
  if(bytes.Length is <1 or >GeneratedFileLimits.MaximumBytes)throw new RuleViolation("单据 PDF 为空或超过大小上限。");
  PdfSelfCheck.Verify(bytes,written,overflow);
  return bytes;
 }
 void Contract(PdfSheet sheet,IReadOnlyDictionary<string,string> label,OfficeRenderData data)
 {
  sheet.Heading("甲方（我方）");
  Band(sheet,label,data,["party.name","party.english_name","party.tax_number","party.address","party.contact","party.phone","party.email","party.legal_representative"]);
  sheet.Heading("乙方（客户）");
  Band(sheet,label,data,["contract.contact_name","contract.contact_phone","contract.contact_email","contract.customer_address","contract.counterparty_signer","contract.counterparty_signer_title"]);
  sheet.Heading("合同信息");
  Band(sheet,label,data,["contract.title","contract.external_number","contract.order_number","contract.effective_from","contract.effective_to","contract.total"]);
  Band(sheet,label,data,["handler.name","handler.phone","handler.email"]);
  Note(sheet,label,data,"contract.tax_basis");
  Section(sheet,label,data,"contract.payments");
  Section(sheet,label,data,"contract.terms");
  var mine=Join(data,"party.signer","party.signer_title");var theirs=Join(data,"contract.counterparty_signer","contract.counterparty_signer_title");
  sheet.Heading("签署");
  sheet.Grid(["我方签署","对方签署"],[[mine,theirs]]);
 }
 void Items(PdfSheet sheet,IReadOnlyDictionary<string,string> label,OfficeRenderData data,IReadOnlyList<string> columns)
 {
  if(data.Items.Count==0)throw new RuleViolation("单据没有明细行，不能生成 PDF 载体。");
  sheet.Heading("明细");
  // A detail cell reads only its own row: falling back to the header would print one figure many times.
  sheet.Grid([..columns.Select(c=>Name(label,c))],[..data.Items.Select(row=>columns.Select(c=>row.TryGetValue(c,out var value)?value.Trim():"").ToArray())],Weights);
 }
 void Band(PdfSheet sheet,IReadOnlyDictionary<string,string> label,OfficeRenderData data,IReadOnlyList<string> codes)
 {
  // Optional fields that the document leaves empty are omitted rather than printed as blank cells.
  var present=codes.Where(c=>!Blank(data,c)).ToArray();
  foreach(var batch in present.Chunk(3))sheet.Grid([..batch.Select(c=>Name(label,c))],[..new[]{batch.Select(c=>Of(data,c)).ToArray()}]);
 }
 void Section(PdfSheet sheet,IReadOnlyDictionary<string,string> label,OfficeRenderData data,string code)
 {
  if(Blank(data,code))return;
  sheet.Heading(Name(label,code));
  sheet.Body(Of(data,code));
 }
 static void Note(PdfSheet sheet,IReadOnlyDictionary<string,string> label,OfficeRenderData data,string code)
 {
  if(Blank(data,code))return;
  sheet.Caption(Name(label,code)+"："+Of(data,code));
 }
 static bool Blank(OfficeRenderData data,string code)=>!data.Fields.TryGetValue(code,out var value)||string.IsNullOrWhiteSpace(value);
 static string Of(OfficeRenderData data,string code)=>data.Fields.TryGetValue(code,out var value)?value.Trim():"";
 static string Join(OfficeRenderData data,params string[] codes)=>string.Join(" ",codes.Select(c=>Of(data,c)).Where(v=>v.Length>0));
 static string Name(IReadOnlyDictionary<string,string> label,string code)=>label.TryGetValue(code,out var value)
  ?value:throw new RuleViolation("PDF 版式引用了该单据类型不存在的字段："+code+"。");
 public void Dispose()=>fonts.Dispose();
}
