using System.Globalization;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
// A bounded structural reader. It never launches Office, evaluates formulas or loads relationships.
public sealed class OfficeTemplateInspector : ITemplateInspector
{
    public const int MaximumBytes=20*1024*1024;
    static readonly XNamespace W="http://schemas.openxmlformats.org/wordprocessingml/2006/main",S="http://schemas.openxmlformats.org/spreadsheetml/2006/main",R="http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    public TemplateStructure Inspect(string filename,byte[] bytes)
        =>Inspect(filename,bytes,MaximumBytes);
    public TemplateStructure Inspect(string filename,byte[] bytes,int maximumBytes)
    {
        var ext=Path.GetExtension(filename).ToLowerInvariant();
        if(ext is not (".docx" or ".xlsx")||bytes.Length==0||bytes.Length>maximumBytes)throw new RuleViolation($"请上传不超过 {maximumBytes/1024/1024} MB 的 DOCX 或 XLSX 文件。");
        try
        {
            using var package=OfficePackage.Open(filename,bytes,maximumBytes);
            package.RequireTemplateSafeRelationships();
            var zip=package.Archive;
            var result=new TemplateStructure{Parser=TemplateStructure.CurrentParser};
            if(ext==".docx")Word(zip,result);else Excel(package,result);
            if(result.Nodes.Count==0||result.Nodes.Count>600||result.Nodes.Sum(n=>n.Text.Length)>60000||result.Nodes.Any(n=>n.Text.Length>4000))throw new RuleViolation("文档没有可识别位置或结构过大；最多 600 个位置、6 万字符，单位置最多 4000 字符。");
            if(zip.Entries.Any(e=>e.FullName.StartsWith("word/media/")||e.FullName.StartsWith("xl/media/")))result.Images=OfficeDocumentReader.Read(filename,bytes).Office?.Images.ToList()??[];
            result.UnrepeatableRows=result.UnrepeatableRows.Distinct().ToList();
            result.Blockers=result.Blockers.Distinct().ToList();return result;
        }
        catch(Exception ex)when(ex is InvalidOperationException or InvalidDataException or XmlException or IOException or FormatException or OverflowException or ArgumentException){throw new RuleViolation("Office 文件损坏、加密或结构无效，请另存为普通 DOCX / XLSX 后重试。");}
    }
    public DocumentPageImage ReadImage(string filename,byte[] bytes,int index)=>OfficeDocumentReader.ReadImage(filename,bytes,index);
    static XDocument Read(ZipArchiveEntry e)=>OfficePackage.ReadXml(e);
    static string PartLabel(string part)=>part switch
    {
        "word/document.xml"=>"正文",
        _ when part.StartsWith("word/header")=>"页眉 "+part[11..^4],
        _ when part.StartsWith("word/footer")=>"页脚 "+part[11..^4],
        _=>part
    };
    static int Int(XAttribute? value,int fallback=0)=>value is not null&&int.TryParse(value.Value,NumberStyles.Integer,CultureInfo.InvariantCulture,out var parsed)?parsed:fallback;
    static void Word(ZipArchive zip,TemplateStructure result)
    {
        if(zip.GetEntry("word/document.xml") is null)throw new RuleViolation("缺少 Word 正文。");
        result.MainPart="word/document.xml";
        Page(Read(zip.GetEntry("word/document.xml")!),result);
        foreach(var entry in zip.Entries.Where(e=>e.FullName=="word/document.xml"||e.FullName.StartsWith("word/header")&&e.FullName.EndsWith(".xml")||e.FullName.StartsWith("word/footer")&&e.FullName.EndsWith(".xml")))
        {
            var doc=Read(entry);var label=PartLabel(entry.FullName);var rows=doc.Descendants(W+"tr").ToList();var index=0;
            var grids=doc.Descendants(W+"tbl").ToDictionary(t=>t,t=>(t.Element(W+"tblGrid")?.Elements(W+"gridCol").Select(g=>Int(g.Attribute(W+"w"))).ToArray()??[]));
            for(var r=0;r<rows.Count;r++)
            {
                var tr=rows[r];
                if(tr.Descendants(W+"drawing").Any()||tr.Descendants(W+"tbl").Any()||tr.Descendants(W+"bookmarkStart").Any()||tr.Descendants(W+"vMerge").Any())result.UnrepeatableRows.Add(entry.FullName+"/row/"+(r+1));
                if(tr.Descendants(W+"drawing").Any())result.Notes.Add($"{label} 表格第 {r+1} 行含图片：仅保留为固定内容，需在试打中核对位置。");
            }
            foreach(var p in doc.Descendants(W+"p"))
            {
                var row=p.Ancestors(W+"tr").FirstOrDefault();var number=row is null?0:rows.IndexOf(row)+1;
                var group=row is null?"":entry.FullName+"/row/"+number;
                var cell=row is null?null:p.Ancestors(W+"tc").FirstOrDefault();
                var cells=row?.Elements(W+"tc").ToList()??[];
                var column=cell is null?0:cells.IndexOf(cell)+1;
                var within=cell is null?0:cell.Elements(W+"p").ToList().IndexOf(p)+1;
                var at=++index;
                var location=number==0?$"{label} · 第 {at} 段":$"{label} · 表格第 {number} 行 · 第 {column} 列"+(within>1?$" · 段 {within}":"");
                var span=cell is null?1:Math.Max(1,Int(cell.Element(W+"tcPr")?.Element(W+"gridSpan")?.Attribute(W+"val"),1));
                result.Nodes.Add(new(entry.FullName+"/p/"+at,location,string.Concat(p.Descendants(W+"t").Select(t=>t.Value)),group,
                    column,span,cell is null?0:CellWidth(cells,column-1,span,row,grids),
                    Horizontal(p),Bold(p),RowHeight(row),Vertical(cell),FontSize(p)));
            }
            foreach(var type in new[]{"ins","del","fldSimple","instrText","txbxContent","altChunk","sdt","vMerge","vanish","webHidden"})if(doc.Descendants(W+type).Any())result.Blockers.Add($"{label}：存在修订、域、文本框、控件或跨行合并（{type}），需整理后重新上传。");
        }
        // Word always saves footnote, endnote and comment parts; the empty ones carry only separators or no entry at all, so judge them by content instead of by part name.
        foreach(var (part,entryName) in new[]{("word/footnotes.xml","footnote"),("word/endnotes.xml","endnote")})
            if(zip.GetEntry(part) is {} notes&&Read(notes).Descendants().Any(x=>x.Name.LocalName==entryName&&((string?)x.Attribute(W+"id") is not ("-1" or "0"))&&((string?)x.Attribute(W+"type") is not ("separator" or "continuationSeparator"))))result.Blockers.Add($"原件的{(part=="word/footnotes.xml"?"脚注":"尾注")}含样张内容，请清理后重新上传。");
        foreach(var comments in zip.Entries.Where(e=>e.FullName.StartsWith("word/comments",StringComparison.OrdinalIgnoreCase)&&e.FullName.EndsWith(".xml",StringComparison.OrdinalIgnoreCase)))
            if(Read(comments).Descendants().Any(x=>x.Name.LocalName=="comment"&&x.Elements().Any()))result.Blockers.Add(comments.FullName+"：存在批注，请清理后重新上传。");
    }
    static void Page(XDocument doc,TemplateStructure result)
    {
        var section=doc.Descendants(W+"sectPr").LastOrDefault();
        var size=section?.Element(W+"pgSz");var margins=section?.Element(W+"pgMar");
        result.PageWidth=Int(size?.Attribute(W+"w"),11906);result.PageHeight=Int(size?.Attribute(W+"h"),16838);
        result.MarginTop=Int(margins?.Attribute(W+"top"),1440);result.MarginRight=Int(margins?.Attribute(W+"right"),1800);
        result.MarginBottom=Int(margins?.Attribute(W+"bottom"),1440);result.MarginLeft=Int(margins?.Attribute(W+"left"),1800);
        result.ContentWidth=Math.Max(0,result.PageWidth-result.MarginLeft-result.MarginRight);
    }
    static int CellWidth(List<XElement> cells,int cellIndex,int span,XElement? row,Dictionary<XElement,int[]> grids)
    {
        var table=row?.Ancestors(W+"tbl").FirstOrDefault();
        if(table is not null&&grids.TryGetValue(table,out var grid))
        {
            var start=0;for(var i=0;i<cellIndex&&i<cells.Count;i++)start+=Math.Max(1,Int(cells[i].Element(W+"tcPr")?.Element(W+"gridSpan")?.Attribute(W+"val"),1));
            var total=0;for(var i=start;i<Math.Min(grid.Length,start+span);i++)total+=grid[i];
            if(total>0)return total;
        }
        var width=cells.ElementAtOrDefault(cellIndex)?.Element(W+"tcPr")?.Element(W+"tcW");
        return (string?)width?.Attribute(W+"type")=="dxa"?Int(width?.Attribute(W+"w")):0;
    }
    static int RowHeight(XElement? row)=>row is null?0:Int(row.Element(W+"trPr")?.Element(W+"trHeight")?.Attribute(W+"val"));
    static string Vertical(XElement? cell)=>(string?)cell?.Element(W+"tcPr")?.Element(W+"vAlign")?.Attribute(W+"val")??"";
    static string Horizontal(XElement paragraph)=>(string?)paragraph.Element(W+"pPr")?.Element(W+"jc")?.Attribute(W+"val")??"";
    static XElement? RunProperties(XElement paragraph)=>paragraph.Descendants(W+"r").Select(r=>r.Element(W+"rPr")).FirstOrDefault(x=>x is not null)??paragraph.Element(W+"pPr")?.Element(W+"rPr");
    static bool Bold(XElement paragraph)
    {
        var bold=RunProperties(paragraph)?.Element(W+"b");
        return bold is not null&&(string?)bold.Attribute(W+"val") is not ("0" or "false" or "off");
    }
    static int FontSize(XElement paragraph)=>Int(RunProperties(paragraph)?.Element(W+"sz")?.Attribute(W+"val"));
    static void Excel(OfficePackage package,TemplateStructure result)
    {
        var zip=package.Archive;
        var workbook=Read(zip.GetEntry("xl/workbook.xml")??throw new RuleViolation("缺少 Excel 工作簿。"));
        var rels=Read(zip.GetEntry("xl/_rels/workbook.xml.rels")??throw new RuleViolation("缺少工作表关系。"));
        var shared=zip.GetEntry("xl/sharedStrings.xml") is { } strings?Read(strings).Descendants(S+"si").Select(x=>string.Concat(x.Descendants(S+"t").Select(t=>t.Value))).ToArray():[];
        var styles=zip.GetEntry("xl/styles.xml") is { } stylePart?Read(stylePart):null;
        var fonts=styles?.Descendants(S+"fonts").Elements(S+"font").ToList()??[];
        var formats=styles?.Descendants(S+"cellXfs").Elements(S+"xf").ToList()??[];
        var sheets=workbook.Descendants(S+"sheet").ToList();
        long mergedCells=0;var mergeCount=0;
        for(var sheetIndex=0;sheetIndex<sheets.Count;sheetIndex++)
        {
            var sheet=sheets[sheetIndex];
            var name=(string?)sheet.Attribute("name")??"工作表";if((string?)sheet.Attribute("state") is "hidden" or "veryHidden")result.Blockers.Add(name+"：存在隐藏工作表，须清理样张数据并取消隐藏。");
            var id=(string?)sheet.Attribute(R+"id");var target=(string?)rels.Descendants().SingleOrDefault(x=>(string?)x.Attribute("Id")==id)?.Attribute("Target")??throw new RuleViolation("工作表关系无效。");
            var part=new Uri(new Uri("https://package.invalid/xl/workbook.xml"),target).AbsolutePath.TrimStart('/');if(!part.StartsWith("xl/worksheets/"))throw new RuleViolation("工作表关系指向不支持的部件。");
            var xml=Read(zip.GetEntry(part)??throw new RuleViolation("缺少工作表部件。"));
            if(result.MainPart.Length==0)result.MainPart=part;
            if(xml.Descendants(S+"f").Any())result.Notes.Add(name+"：已读取公式与缓存值；绑定业务字段后输出系统计算值，不执行或沿用原公式缓存。");
            if(xml.Descendants().Any(x=>(string?)x.Attribute("hidden")=="1"))result.Blockers.Add(name+"：包含隐藏行或列，请取消隐藏并清理旧数据。");
            ExcelTemplateDrawings.Inspect(package,part,name,xml,result);
            result.SheetMerges[part]=xml.Descendants(S+"mergeCell").Select(m=>(string?)m.Attribute("ref")??"").ToArray();
            var columns=Columns(xml);
            var defaultWidth=double.TryParse((string?)xml.Element(S+"sheetFormatPr")?.Attribute("defaultColWidth"),NumberStyles.Number,CultureInfo.InvariantCulture,out var dw)?dw:8.43;
            var defaultHeight=double.TryParse((string?)xml.Element(S+"sheetFormatPr")?.Attribute("defaultRowHeight"),NumberStyles.Number,CultureInfo.InvariantCulture,out var dh)?dh:15;
            var spans=new Dictionary<(int Row,int Col),(int Columns,int Rows)>();
            var ranges=new List<(int Top,int Left,int Bottom,int Right)>();
            foreach(var merge in xml.Descendants(S+"mergeCell"))
            {
                var reference=(string?)merge.Attribute("ref")??"";var bits=reference.Split(':');
                if(bits.Length!=2)throw new RuleViolation("Excel 合并区域无效。");
                var first=Address(bits[0]);var last=Address(bits[1]);
                if(first is null||last is null)throw new RuleViolation("Excel 合并区域无效。");
                var area=ExcelArea(first.Value,last.Value);
                mergedCells+=area;
                if(++mergeCount>600||mergedCells>50000)throw new RuleViolation("Excel 合并区域过大，请缩小后重试。");
                var range=(first.Value.Row,first.Value.Col,last.Value.Row,last.Value.Col);
                if(ranges.Any(r=>range.Item1<=r.Bottom&&range.Item3>=r.Top&&range.Item2<=r.Right&&range.Item4>=r.Left))throw new RuleViolation("Excel 合并区域不能重叠。");
                ranges.Add(range);
                result.Merges.Add(reference.Replace("$",""));
                spans[(first.Value.Row,first.Value.Col)]=(last.Value.Col-first.Value.Col+1,last.Value.Row-first.Value.Row+1);
                // Only a merge that spans rows breaks repetition; a horizontal merge inside one row still fills correctly.
                if(first.Value.Row!=last.Value.Row)for(var r=first.Value.Row;r<=last.Value.Row;r++)result.UnrepeatableRows.Add(part+"/row/"+r);
            }
            if(xml.Descendants(S+"mergeCell").Any())result.Notes.Add(name+"：含合并单元格，选择明细行时需核对合并边界。");
            if(sheetIndex==0)SheetPage(xml,result);
            var printArea=PrintArea(workbook,sheetIndex);
            if(printArea.Length>0){var parts=printArea.Split(':');var first=Address(parts[0]);var last=parts.Length==1?first:parts.Length==2?Address(parts[1]):null;
                if(first is null||last is null)throw new RuleViolation("Excel 打印区域无效，请设置单个矩形区域。");ExcelArea(first.Value,last.Value);}
            if(sheetIndex==0)result.PrintArea=printArea;
            var cells=xml.Descendants(S+"c").ToArray();
            // Older accepted mappings keep their positions. Oversized sheets often contain whole-row
            // formatting; retain blank binding slots within content, merges and the explicit print area.
            var extent=cells.Where(c=>c.Element(S+"f") is not null||!string.IsNullOrEmpty(c.Element(S+"v")?.Value)||!string.IsNullOrEmpty(c.Element(S+"is")?.Value))
                .Select(c=>Address((string?)c.Attribute("r")??"")).Where(p=>p.HasValue).Select(p=>p!.Value)
                .Concat(xml.Descendants(S+"mergeCell").SelectMany(m=>((string?)m.Attribute("ref")??"").Split(':')).Select(Address).Where(p=>p.HasValue).Select(p=>p!.Value))
                .Concat(PrintArea(workbook,sheetIndex).Split(':').Select(Address).Where(p=>p.HasValue).Select(p=>p!.Value)).ToArray();
            var lastRow=extent.Select(p=>p.Row).DefaultIfEmpty(0).Max();var lastColumn=extent.Select(p=>p.Col).DefaultIfEmpty(0).Max();var ignored=0;
            if(lastRow>0&&lastColumn>0)ExcelArea((1,1),(lastRow,lastColumn));
            foreach(var cell in cells)
            {
                var address=(string?)cell.Attribute("r")??throw new RuleViolation("单元格缺少位置。");if(!System.Text.RegularExpressions.Regex.IsMatch(address,"^[A-Z]{1,3}[1-9][0-9]{0,6}$"))throw new RuleViolation("单元格位置无效。");
                var point=Address(address)!.Value;var value=cell.Element(S+"v")?.Value??"";var type=(string?)cell.Attribute("t");
                if(type=="s"){if(!int.TryParse(value,out var i)||i<0||i>=shared.Length)throw new RuleViolation("共享字符串引用无效。");value=shared[i];}else if(type=="inlineStr")value=string.Concat(cell.Descendants(S+"t").Select(t=>t.Value));
                if(cells.Length>600&&extent.Length>0&&value.Length==0&&cell.Element(S+"f") is null&&(point.Row>lastRow||point.Col>lastColumn)){ignored++;continue;}
                var row=(string?)cell.Parent?.Attribute("r")??throw new RuleViolation("单元格缺少行。");
                var span=spans.TryGetValue((point.Row,point.Col),out var merge)?merge.Columns:1;
                var style=Format(formats,cell,fonts);
                result.Nodes.Add(new(part+"/"+address,name+" · "+address,value,part+"/row/"+row,point.Col,span,
                    Width(columns,point.Col,span,defaultWidth),style.Align,style.Bold,RowHeight(cell.Parent,defaultHeight),style.VAlign,style.FontSize,ranges.Any(r=>point.Row>=r.Top&&point.Row<=r.Bottom&&point.Col>=r.Left&&point.Col<=r.Right&&(point.Row!=r.Top||point.Col!=r.Left)),cell.Element(S+"f")?.Value,
                    (string?)cell.Element(S+"f")?.Attribute("t")??"",(string?)cell.Element(S+"f")?.Attribute("ref")??"",(string?)cell.Element(S+"f")?.Attribute("si")??""));
            }
            if(ignored>0)result.Notes.Add($"{name}：已忽略 {ignored} 个内容和打印区域外的空白格式单元格，原件保持不变。");
        }
        if(zip.Entries.Any(e=>e.FullName.StartsWith("xl/comments")||e.FullName.Contains("threadedComments")))result.Blockers.Add("工作簿含批注，请清理后重新上传。");
        if(result.Nodes.Select(n=>n.Key).Distinct().Count()!=result.Nodes.Count)throw new RuleViolation("工作表包含重复位置。");
    }
    static Dictionary<int,double> Columns(XDocument sheet)
    {
        var widths=new Dictionary<int,double>();
        foreach(var column in sheet.Descendants(S+"col"))
        {
            var min=Int(column.Attribute("min"),1);var max=Int(column.Attribute("max"),min);
            if(!double.TryParse((string?)column.Attribute("width"),NumberStyles.Number,CultureInfo.InvariantCulture,out var width))continue;
            for(var index=min;index<=max&&index<=16384;index++)widths[index]=width;
        }
        return widths;
    }
    // Excel stores column widths in default-character units; the preview only needs a consistent twip weight.
    static int Width(Dictionary<int,double> widths,int column,int span,double defaultWidth)
    {
        var total=0.0;for(var index=column;index<column+span;index++)total+=widths.GetValueOrDefault(index,defaultWidth);
        return (int)Math.Round((total*7+5)*15);
    }
    static int RowHeight(XElement? row,double defaultHeight)
    {
        var value=double.TryParse((string?)row?.Attribute("ht"),NumberStyles.Number,CultureInfo.InvariantCulture,out var height)?height:defaultHeight;
        return (int)Math.Round(value*20);
    }
    static (string Align,bool Bold,int FontSize,string VAlign) Format(List<XElement> formats,XElement cell,List<XElement> fonts)
    {
        var index=Int(cell.Attribute("s"));var format=index>=0&&index<formats.Count?formats[index]:null;
        var font=fonts.ElementAtOrDefault(Int(format?.Attribute("fontId")))??fonts.FirstOrDefault();
        var alignment=format?.Element(S+"alignment");
        var size=double.TryParse((string?)font?.Element(S+"sz")?.Attribute("val"),NumberStyles.Number,CultureInfo.InvariantCulture,out var points)?points:11;
        var bold=font?.Element(S+"b") is { } mark&&(string?)mark.Attribute("val") is not ("0" or "false" or "off");
        return ((string?)alignment?.Attribute("horizontal")??"",bold,(int)Math.Round(size*2),(string?)alignment?.Attribute("vertical")??"");
    }
    static void SheetPage(XDocument sheet,TemplateStructure result)
    {
        var margins=sheet.Element(S+"pageMargins");
        double Inches(XAttribute? value,double fallback)=>double.TryParse(value?.Value,NumberStyles.Number,CultureInfo.InvariantCulture,out var parsed)?parsed:fallback;
        result.MarginLeft=(int)Math.Round(Inches(margins?.Attribute("left"),0.7)*1440);result.MarginRight=(int)Math.Round(Inches(margins?.Attribute("right"),0.7)*1440);
        result.MarginTop=(int)Math.Round(Inches(margins?.Attribute("top"),0.75)*1440);result.MarginBottom=(int)Math.Round(Inches(margins?.Attribute("bottom"),0.75)*1440);
        var setup=sheet.Element(S+"pageSetup");var paper=Int(setup?.Attribute("paperSize"),9);
        var (width,height)=paper switch{8=>(16838,11906),9=>(11906,16838),1=>(12240,15840),_=>(11906,16838)};
        if((string?)setup?.Attribute("orientation")=="landscape")(width,height)=(height,width);
        result.PageWidth=width;result.PageHeight=height;result.ContentWidth=Math.Max(0,width-result.MarginLeft-result.MarginRight);
    }
    static string PrintArea(XDocument workbook,int sheetIndex)
    {
        var name=workbook.Descendants(S+"definedName").FirstOrDefault(x=>(string?)x.Attribute("name")=="_xlnm.Print_Area"&&Int(x.Attribute("localSheetId"),-1)==sheetIndex);
        var value=name?.Value??"";var mark=value.LastIndexOf('!');var range=(mark>=0?value[(mark+1)..]:value).Replace("$","").Replace("'","");
        return range;
    }
    static long ExcelArea((int Row,int Col) first,(int Row,int Col) last)
    {
        var rows=(long)last.Row-first.Row+1;var columns=(long)last.Col-first.Col+1;
        if(first.Row<1||first.Col<1||last.Row>1048576||last.Col>16384||rows is <1 or >2000||columns is <1 or >256||rows*columns>50000)
            throw new RuleViolation("Excel 范围过大或无效；最多 2000 行、256 列、5 万个位置，请缩小合并区域和打印区域。");
        return rows*columns;
    }
    static (int Row,int Col)? Address(string value)
    {
        var match=System.Text.RegularExpressions.Regex.Match(value.ToUpperInvariant(),@"^\$?([A-Z]{1,3})\$?([1-9][0-9]{0,6})$");
        if(!match.Success)return null;
        var column=match.Groups[1].Value.Aggregate(0,(index,c)=>index*26+c-'A'+1);
        return (int.Parse(match.Groups[2].Value,CultureInfo.InvariantCulture),column);
    }
}
