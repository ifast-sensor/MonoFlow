using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using MonoFlow.Application;
using MonoFlow.Domain;
using static MonoFlow.Infrastructure.OfficeSpreadsheet;
namespace MonoFlow.Infrastructure;

// 局部值编辑不移动行列；保留样式和资源，公式缓存统一失效后交给 Office 重算。
public sealed class XlsxEditor(DocumentResourceRuntime? resources=null):IExcelEditor
{
 readonly DocumentResourceRuntime limits=resources??new();
 const int MaximumBytes=20*1024*1024;
 const string Limitation="仅编辑 XLSX 现有工作表的单元格值和常用公式；可向末尾空白区域追加数据，不插入、删除或移动整行列，不扩展 Excel 表格或打印区域。已有单元格样式保留，新单元格使用默认样式。保护、表格、数组公式、校验规则、合并非首格及复杂单元格只读。公式在 Excel/WPS 打开后重算，缓存值可能过期。";
 sealed record Area(int Left,int Top,int Right,int Bottom)
 {
  public bool Contains(int col,int row)=>col>=Left&&col<=Right&&row>=Top&&row<=Bottom;
  public static Area Read(string text){var r=Range(text);return new(r.Left,r.Top,r.Right,r.Bottom);}
 }
 sealed record Sheet(string Name,string Part,XDocument Xml,Dictionary<string,XElement> Cells,bool Hidden,string Restriction,List<Area> Merges,List<Area> ReadOnly)
 {
  public ExcelSheetInfo Info(){var used=Cells.Where(x=>x.Value.Elements().Any(e=>e.Name==S+"v"||e.Name==S+"is"||e.Name==S+"f")).Select(x=>Parse(x.Key)).ToArray();return new(Name,used.Length==0?"":Address(used.Min(x=>x.Col),used.Min(x=>x.Row))+":"+Address(used.Max(x=>x.Col),used.Max(x=>x.Row)),used.Select(x=>x.Row).DefaultIfEmpty().Max(),Hidden,Restriction);}
  public string CellRestriction(string address){var point=Parse(address);if(Restriction.Length>0)return Restriction;
   if(Merges.Any(m=>m.Contains(point.Col,point.Row)&&(m.Left!=point.Col||m.Top!=point.Row)))return "合并区域只能修改左上角单元格。";
   if(ReadOnly.Any(m=>m.Contains(point.Col,point.Row)))return "该单元格属于表格、数组公式或数据校验区域，暂为只读。";
   if(Cells.TryGetValue(address,out var c)&&(c.Attributes().Any(a=>a.Name.LocalName is "cm" or "vm")||c.Elements().Any(e=>e.Name!=S+"v"&&e.Name!=S+"is"&&e.Name!=S+"f")||c.Element(S+"is")?.Elements(S+"r").Any()==true||c.Element(S+"f")?.Attributes().Any()==true))return "该单元格含共享公式、富文本或扩展内容，暂为只读。";
   return "";
  }
 }
 sealed record Book(XDocument Xml,List<Sheet> Sheets,string[] Shared,string[] Formats,string Restriction);
 sealed record Change(Sheet Sheet,string Address,string Type,string Value,string Before);
 public async Task<ExcelInspection> InspectAsync(byte[] source,string sheet,string range,CancellationToken token)
 {
  using var slot=await limits.EnterOfficeAsync(token);
  return await Task.Run(()=>Guard(()=>{
   using var package=OfficePackage.Open("source.xlsx",source,MaximumBytes);var book=Read(package,token);var infos=book.Sheets.Select(s=>s.Info() with{Limitation=book.Restriction.Length>0?book.Restriction:s.Restriction}).ToArray();
   if(string.IsNullOrEmpty(sheet)){if(!string.IsNullOrEmpty(range))throw Error("excel_parameters","读取区域时须指定工作表名称。");return new ExcelInspection(infos,Date1904(book),"","",[],Limitation,ExcelFormula.Functions.Split(' '));}
   var target=Find(book,sheet);range=string.IsNullOrEmpty(range)?"A1:H8":range;var area=Area.Read(range);
   if((long)(area.Right-area.Left+1)*(area.Bottom-area.Top+1)>64)throw Error("excel_limit","每次最多读取 64 个单元格，请缩小区域后继续读取。");
   var cells=new List<ExcelCellInfo>();
   for(var row=area.Top;row<=area.Bottom;row++)for(var col=area.Left;col<=area.Right;col++){
    var address=Address(col,row);target.Cells.TryGetValue(address,out var c);var (type,value)=ReadValue(c,book.Shared);var cached="";
    if(c?.Element(S+"f") is{} formula){cached=value;type="formula";value=formula.Value.Length>0?"="+formula.Value:"[共享公式]";}
    var style=(int?)c?.Attribute("s")??0;
    cells.Add(new(address,type,Clip(value),Clip(cached),style,style>=0&&style<book.Formats.Length?book.Formats[style]:"",value.Length>200||cached.Length>200,book.Restriction.Length>0?book.Restriction:target.CellRestriction(address)));
   }
   return new ExcelInspection(infos,Date1904(book),target.Name,range,cells,Limitation,ExcelFormula.Functions.Split(' '));
  }),token);
 }
 public async Task<OfficeEditResult> EditAsync(byte[] source,IReadOnlyList<ExcelEdit> edits,CancellationToken token)
 {
  using var slot=await limits.EnterOfficeAsync(token);return await Task.Run(()=>Guard(()=>Edit(source,edits,token)),token);
 }
 static OfficeEditResult Edit(byte[] source,IReadOnlyList<ExcelEdit> edits,CancellationToken token)
 {
  if(edits is null||edits.Count is <1 or >20)throw Error("excel_parameters","单次须提供 1～20 个修改区域。");
  using var package=OfficePackage.Open("source.xlsx",source,MaximumBytes);var book=Read(package,token);if(book.Restriction.Length>0)throw Error("excel_unsupported",book.Restriction);
  var planned=new List<Change>();var seen=new HashSet<(string,string)>();var characters=0;
  // 先校验整批修改，范围重叠或受保护时不产生任何输出。
  foreach(var edit in edits){
   token.ThrowIfCancellationRequested();if(edit is null||edit.Operation is not("set_values" or "set_formulas"))throw Error("excel_parameters","仅支持 set_values 或 set_formulas。");
   var sheet=Find(book,edit.Sheet);var start=Parse(edit.StartCell);var rows=edit.Rows;
   if(rows is null||rows.Length==0||rows[0] is null||rows[0].Length==0||rows.Any(r=>r is null||r.Length!=rows[0].Length))throw Error("excel_parameters","rows 须为非空、每行列数相同的二维数组。");
   if((long)rows.Length*rows[0].Length+planned.Count>200)throw Error("excel_limit","单次最多修改 200 个单元格。");
   for(var r=0;r<rows.Length;r++)for(var c=0;c<rows[r].Length;c++){
    var address=Address(start.Col+c,start.Row+r);if(!seen.Add((sheet.Part,address)))throw Error("excel_conflict","修改区域存在重叠，请合并后提交。");
    var reason=sheet.CellRestriction(address);if(reason.Length>0)throw Error("excel_unsupported",reason);
    var (type,value)=Value(rows[r][c],edit.Operation,book);characters+=value.Length;if(characters>50000)throw Error("excel_limit","修改文字总量超过 50000 字，请分批处理。");
    sheet.Cells.TryGetValue(address,out var original);var before=Display(original,book.Shared);if(before.Length>8000)throw Error("excel_limit","原单元格文字过长，暂不支持修改。");
    planned.Add(new(sheet,address,type,value,before));
   }
  }
  var errors=OfficeEditValidation.Errors(source,true,token);var originals=package.Archive.Entries.Where(e=>!e.FullName.EndsWith('/')).ToDictionary(e=>e.FullName,e=>package.Bytes(e.FullName));
  var changed=new Dictionary<string,XDocument>();
  foreach(var change in planned){token.ThrowIfCancellationRequested();WriteValue(EnsureCell(change.Sheet,change.Address),change.Type,change.Value);changed[change.Sheet.Part]=change.Sheet.Xml;}
  foreach(var sheet in planned.Select(c=>c.Sheet).Distinct())UpdateDimension(sheet);
  var removed=InvalidateCalculation(package,book,changed,token);var output=OfficePackage.Write(originals,changed,removed,SaveOptions.DisableFormatting);
  if(output.Length>MaximumBytes)throw Error("excel_limit","修改后的 Excel 超过 20 MB。");
  using(var after=OfficePackage.Open("result.xlsx",output,MaximumBytes)){
   if(!originals.Keys.Except(removed).ToHashSet().SetEquals(after.Archive.Entries.Select(e=>e.FullName)))throw Error("excel_verification_failed","文件部件校验未通过。");
   foreach(var part in originals.Where(p=>!removed.Contains(p.Key))){token.ThrowIfCancellationRequested();if(changed.TryGetValue(part.Key,out var xml)){if(!XNode.DeepEquals(xml.Root,after.Xml(part.Key).Root))throw Error("excel_verification_failed","保存后的结构不一致。");}else if(!part.Value.AsSpan().SequenceEqual(after.Bytes(part.Key)))throw Error("excel_verification_failed","未修改的部件发生变化。");}
  }
  if(OfficeEditValidation.Errors(output,true,token).Except(errors).Any())throw Error("excel_verification_failed","修改引入新的结构错误，未保存结果。");
  return new(output,planned.Select(c=>new OfficeEditChange(c.Type=="blank"?"clear_cell":c.Type=="formula"?"set_formula":"set_cell",c.Sheet.Name+"!"+c.Address,c.Before,c.Type=="formula"?"="+c.Value:c.Type=="boolean"?(c.Value=="1"?"TRUE":"FALSE"):c.Value)).ToArray());
 }
 static Book Read(OfficePackage package,CancellationToken token)
 {
  var workbook=package.Xml("xl/workbook.xml");if(workbook.Root?.Name!=S+"workbook")throw Error("excel_unsupported","请另存为普通 XLSX 文件后重试。");
  var restriction="";try{package.RequireTemplateSafeRelationships();}catch(RuleViolation){restriction="工作簿含外部资源，暂不支持编辑。";}
  if(package.Archive.Entries.Any(e=>e.FullName.StartsWith("_xmlsignatures/",StringComparison.OrdinalIgnoreCase)||e.FullName.StartsWith("xl/revisions/",StringComparison.Ordinal)||e.FullName.StartsWith("xl/pivot",StringComparison.Ordinal)||e.FullName=="xl/metadata.xml")||workbook.Descendants(S+"workbookProtection").Any())restriction="工作簿含保护、签名、修订、数据透视表或动态数组，暂不支持编辑。";
  var sheets=new List<Sheet>();var count=0;
  foreach(var item in workbook.Root.Element(S+"sheets")?.Elements(S+"sheet")??[]){
   token.ThrowIfCancellationRequested();if(sheets.Count>=100)throw Error("excel_limit","工作表过多。");var name=(string?)item.Attribute("name")??throw Error("excel_invalid","工作表缺少名称。");
   var part=package.Resolve("xl/workbook.xml",(string?)item.Attribute(R+"id")??"");if(part is null||!part.StartsWith("xl/worksheets/",StringComparison.Ordinal))throw Error("excel_unsupported","仅支持普通工作表。");
   if(sheets.Any(s=>s.Part==part||s.Name.Equals(name,StringComparison.OrdinalIgnoreCase)))throw Error("excel_invalid","工作表标识重复。");
   var xml=package.Xml(part);if(xml.Root?.Name!=S+"worksheet"||xml.Root.Element(S+"sheetData") is null)throw Error("excel_invalid","工作表结构无效。");
   var cells=new Dictionary<string,XElement>();var rowIds=new HashSet<int>();
   foreach(var row in xml.Root.Element(S+"sheetData")!.Elements(S+"row")){
    var rowId=(int?)row.Attribute("r")??0;if(rowId is <1 or >1048576||!rowIds.Add(rowId))throw Error("excel_invalid","工作表行坐标无效。");
    foreach(var cell in row.Elements(S+"c")){token.ThrowIfCancellationRequested();if(++count>50000)throw Error("excel_limit","工作簿超过 50000 个单元格，请拆分后处理。");var address=(string?)cell.Attribute("r")??"";var point=Parse(address);if(point.Row!=rowId||address!=Address(point.Col,point.Row)||!cells.TryAdd(address,cell))throw Error("excel_invalid","单元格坐标无效或重复。");}
   }
   var merges=xml.Descendants(S+"mergeCell").Select(x=>Area.Read((string?)x.Attribute("ref")??"")).ToList();var readOnly=new List<Area>();
   foreach(var formula in cells.Values.Select(c=>c.Element(S+"f")).OfType<XElement>())if((string?)formula.Attribute("ref") is{} area)readOnly.Add(Area.Read(area));
   foreach(var validation in xml.Descendants(S+"dataValidation"))foreach(var area in ((string?)validation.Attribute("sqref")??"").Split(' ',StringSplitOptions.RemoveEmptyEntries))readOnly.Add(Area.Read(area));
   foreach(var table in xml.Descendants(S+"tablePart")){var path=package.Resolve(part,(string?)table.Attribute(R+"id")??"");if(path is null)throw Error("excel_invalid","表格引用无效。");readOnly.Add(Area.Read((string?)package.Xml(path).Root?.Attribute("ref")??""));}
   var reason=xml.Descendants(S+"sheetProtection").Any()?"工作表受保护，暂不支持编辑。":xml.Descendants(S+"extLst").Any()?"工作表含扩展规则，暂不支持编辑。":"";
   sheets.Add(new(name,part,xml,cells,(string?)item.Attribute("state") is "hidden" or "veryHidden",reason,merges,readOnly));
  }
  if(sheets.Count==0)throw Error("excel_invalid","缺少工作表。");
  // 修改后需要重算，先排除现有公式中会访问外部或执行扩展功能的表达式。
  if(restriction.Length==0)foreach(var formula in sheets.SelectMany(s=>s.Cells.Values).Select(c=>c.Element(S+"f")).OfType<XElement>().Where(f=>f.Value.Length>0)){
   token.ThrowIfCancellationRequested();try{ExcelFormula.Validate(formula.Value,sheets.Select(s=>s.Name));}catch(RuleViolation){restriction="工作簿包含当前不支持的公式，无法可靠触发重算，请简化公式后重试。";break;}
  }
  return new(workbook,sheets,SharedStrings(package),NumberFormats(package),restriction);
 }
 static (string Type,string Value) Value(JsonElement value,string operation,Book book)
 {
  if(value.ValueKind==JsonValueKind.Null)return("blank","");
  if(operation=="set_formulas"){if(value.ValueKind!=JsonValueKind.String)throw Error("excel_parameters","公式区域只接受公式字符串或 null。");return("formula",ExcelFormula.Validate(value.GetString()!,book.Sheets.Select(s=>s.Name)));}
  if(value.ValueKind is JsonValueKind.True or JsonValueKind.False)return("boolean",value.GetBoolean()?"1":"0");
  if(value.ValueKind==JsonValueKind.Number){
   if(!value.TryGetDouble(out var number)||!double.IsFinite(number)||Math.Abs(number)>9.99999999999999e307||number!=0&&Math.Abs(number)<2.2250738585072e-308)throw Error("excel_parameters","数字超出 Excel 可表示范围。");
   var raw=value.GetRawText();var digits=raw.Split('e','E')[0].Replace("-","").Replace(".","").Trim('0');if(digits.Length>15)throw Error("excel_parameters","数字超过 Excel 的 15 位有效精度；长编号请作为文字传入。");return("number",raw);
  }
  if(value.ValueKind!=JsonValueKind.String)throw Error("excel_parameters","单元格值仅接受文字、数字、布尔值或 null。");
  var text=value.GetString()!;if(text.Length>8000)throw Error("excel_limit","每格最多 8000 字。");XmlConvert.VerifyXmlChars(text);return("text",text);
 }
 static XElement EnsureCell(Sheet sheet,string address)
 {
  if(sheet.Cells.TryGetValue(address,out var cell))return cell;var point=Parse(address);var data=sheet.Xml.Root!.Element(S+"sheetData")!;var row=data.Elements(S+"row").SingleOrDefault(r=>(int?)r.Attribute("r")==point.Row);
  if(row is null){row=new(S+"row",new XAttribute("r",point.Row));var next=data.Elements(S+"row").FirstOrDefault(r=>(int)r.Attribute("r")!>point.Row);if(next is null)data.Add(row);else next.AddBeforeSelf(row);}
  row.Attribute("spans")?.Remove();cell=new(S+"c",new XAttribute("r",address));var nextCell=row.Elements(S+"c").FirstOrDefault(c=>Parse((string)c.Attribute("r")!).Col>point.Col);if(nextCell is null)row.Add(cell);else nextCell.AddBeforeSelf(cell);sheet.Cells.Add(address,cell);return cell;
 }
 static void UpdateDimension(Sheet sheet)
 {
  var points=sheet.Cells.Keys.Select(Parse).ToArray();var range=points.Length==0?"A1":Address(points.Min(p=>p.Col),points.Min(p=>p.Row))+":"+Address(points.Max(p=>p.Col),points.Max(p=>p.Row));
  var root=sheet.Xml.Root!;var dimension=root.Element(S+"dimension");if(dimension is null){dimension=new(S+"dimension");if(root.Element(S+"sheetPr") is{} properties)properties.AddAfterSelf(dimension);else root.AddFirst(dimension);}dimension.SetAttributeValue("ref",range);
 }
 static HashSet<string> InvalidateCalculation(OfficePackage package,Book book,Dictionary<string,XDocument> changed,CancellationToken token)
 {
  foreach(var sheet in book.Sheets){
   var arrays=sheet.Cells.Values.Select(c=>c.Element(S+"f")).OfType<XElement>().Where(f=>(string?)f.Attribute("t") is "array" or "dataTable").Select(f=>Area.Read((string?)f.Attribute("ref")??throw Error("excel_invalid","数组公式缺少范围。"))).ToArray();
   if(arrays.Length>200)throw Error("excel_limit","数组公式区域过多，请简化后重试。");
   foreach(var cell in sheet.Cells.Values){token.ThrowIfCancellationRequested();var point=Parse((string)cell.Attribute("r")!);if(cell.Element(S+"f") is null&&!arrays.Any(a=>a.Contains(point.Col,point.Row)))continue;cell.Element(S+"v")?.Remove();cell.Attribute("t")?.Remove();changed[sheet.Part]=sheet.Xml;}
  }
  var root=book.Xml.Root!;var calculation=root.Element(S+"calcPr");if(calculation is null){calculation=new(S+"calcPr");var next=root.Elements().FirstOrDefault(e=>e.Name.LocalName is "oleSize" or "customWorkbookViews" or "pivotCaches" or "smartTagPr" or "smartTagTypes" or "webPublishing" or "fileRecoveryPr" or "webPublishObjects" or "extLst");if(next is null)root.Add(calculation);else next.AddBeforeSelf(calculation);}
  calculation.SetAttributeValue("calcMode","auto");calculation.SetAttributeValue("fullCalcOnLoad","1");calculation.SetAttributeValue("forceFullCalc","1");changed["xl/workbook.xml"]=book.Xml;
  var removed=new HashSet<string>();var relationships=package.Xml("xl/_rels/workbook.xml.rels");
  foreach(var rel in relationships.Root!.Elements().Where(e=>((string?)e.Attribute("Type"))?.EndsWith("/calcChain",StringComparison.Ordinal)==true).ToArray()){var part=package.Resolve("xl/workbook.xml",(string)rel.Attribute("Id")!);if(part is not null)removed.Add(part);rel.Remove();}
  if(removed.Count>0){changed["xl/_rels/workbook.xml.rels"]=relationships;var types=package.Xml("[Content_Types].xml");types.Root!.Elements().Where(e=>removed.Contains(((string?)e.Attribute("PartName")??"").TrimStart('/'))).Remove();changed["[Content_Types].xml"]=types;}
  return removed;
 }
 static Sheet Find(Book book,string name)=>book.Sheets.SingleOrDefault(s=>s.Name.Equals(name,StringComparison.Ordinal))??throw Error("excel_parameters","工作表不存在，请使用检查结果中的完整名称。");
 static bool Date1904(Book book)=>(string?)book.Xml.Root?.Element(S+"workbookPr")?.Attribute("date1904") is "1" or "true";
 static string Display(XElement? cell,string[] shared)=>cell?.Element(S+"f") is{} f?"="+f.Value:ReadValue(cell,shared).Value;
 static string Clip(string value)=>value.Length<=200?value:value[..200]+"…";
 static RuleViolation Error(string code,string message)=>new(message,code);
 static T Guard<T>(Func<T> action){try{return action();}catch(RuleViolation){throw;}catch(OperationCanceledException){throw;}catch(Exception ex)when(ex is InvalidDataException or IOException or XmlException or InvalidOperationException or ArgumentException or FormatException or OverflowException or OpenXmlPackageException){throw Error("excel_invalid","无法处理此 XLSX，请检查文件结构或另存后重试。");}}
}
