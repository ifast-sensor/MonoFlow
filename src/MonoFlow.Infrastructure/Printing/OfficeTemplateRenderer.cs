using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

// Deterministic substitution only. Uploaded formulas, fields and executable parts never reach Office.
public sealed class OfficeTemplateRenderer : IOfficeTemplateRenderer
{
    public string Engine=>TemplateTrialService.EngineVersion;
    public bool Supports(string engine)=>engine is "openxml-fill-v3" or "openxml-fill-v4" or TemplateTrialService.EngineVersion;
    const string BannerColor="64748B";
    static readonly XNamespace W="http://schemas.openxmlformats.org/wordprocessingml/2006/main",S="http://schemas.openxmlformats.org/spreadsheetml/2006/main",R="http://schemas.openxmlformats.org/officeDocument/2006/relationships",P="http://schemas.openxmlformats.org/package/2006/relationships",C="http://schemas.openxmlformats.org/package/2006/content-types";
    public byte[] Render(string format,string kind,byte[] source,TemplateMapping mapping,OfficeRenderData sample)
    {
        try{return RenderCore(format,kind,source,mapping,sample);}
        catch(Exception ex)when(ex is InvalidOperationException or InvalidDataException or XmlException or IOException or FormatException or OverflowException or ArgumentException){throw new RuleViolation("Office 结构不适合当前填充方式，请简化原件后重试。");}
    }
    static byte[] RenderCore(string format,string kind,byte[] source,TemplateMapping mapping,OfficeRenderData sample)
    {
        if(sample.Items.Count is <1 or >200)throw new RuleViolation("试打明细须为 1 至 200 行。");
        var structure=new OfficeTemplateInspector().Inspect("source."+format,source);mapping.Validate(kind,structure,true);sample.Rows(mapping);
        using var input=new ZipArchive(new MemoryStream(source),ZipArchiveMode.Read);
        var parts=new Dictionary<string,byte[]>();var xml=new Dictionary<string,XDocument>();
        foreach(var entry in input.Entries)
        {
            var name=entry.FullName;if(name.EndsWith('/'))continue;
            if(!Allowed(name,format)&&!(format=="xlsx"&&PrinterSettings(name)))throw new RuleViolation("原件包含当前试打暂不支持的部件："+name+"。请另存为简洁模板。");
            using var stream=entry.Open();using var ms=new MemoryStream();stream.CopyTo(ms);parts[name]=ms.ToArray();
            if(name.EndsWith(".xml")||name.EndsWith(".rels"))
            {using var reader=XmlReader.Create(new MemoryStream(parts[name]),new(){DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=16*1024*1024});xml[name]=XDocument.Load(reader);}
        }
        var removed=parts.Keys.Where(n=>n.StartsWith("docProps/")||n is "xl/sharedStrings.xml" or "xl/calcChain.xml"||format=="xlsx"&&PrinterSettings(n)).ToHashSet();
        // Printer-driver binaries belong to the source computer; keep portable page setup attributes.
        if(format=="xlsx")foreach(var sheet in xml.Where(p=>Regex.IsMatch(p.Key,@"^xl/worksheets/sheet[0-9]+\.xml$")))
            sheet.Value.Descendants(S+"pageSetup").Attributes(R+"id").Remove();
        foreach(var pair in xml.Where(x=>x.Key.EndsWith(".rels")))
        {
            var parent=pair.Key=="_rels/.rels"?"":pair.Key[..pair.Key.IndexOf("_rels/",StringComparison.Ordinal)];
            foreach(var rel in pair.Value.Root!.Elements().ToList())
            {
                // External targets stay in the package as written; only package-local removals are resolved here.
                if(string.Equals((string?)rel.Attribute("TargetMode"),"External",StringComparison.OrdinalIgnoreCase))continue;
                var target=new Uri(new Uri("https://package.invalid/"+parent),(string?)rel.Attribute("Target")??"").AbsolutePath.TrimStart('/');
                if(removed.Contains(target))rel.Remove();
                else if(!parts.ContainsKey(target))throw new RuleViolation("原件包含无法解析的资源关系，请重新另存为普通 Office 文件。");
            }
        }
        foreach(var el in xml["[Content_Types].xml"].Root!.Elements().Where(x=>removed.Contains(((string?)x.Attribute("PartName")??"").TrimStart('/'))).ToList())el.Remove();
        if(format=="docx")Word(xml,structure,mapping,sample);else Excel(xml,structure,mapping,sample);
        // Clear author and alternative-text metadata; visible static logos still require human review.
        foreach(var doc in xml.Values)
        {
            foreach(var a in doc.Descendants().Attributes().Where(a=>a.Name.LocalName is "author" or "initials" or "descr" or "title").ToList())a.Remove();
        }
        var output=OfficePackage.Write(parts,xml,removed);
        if(output.Length>OfficeTemplateInspector.MaximumBytes)throw new RuleViolation("填充后的文件超过 20 MB。");return output;
    }
    static bool PrinterSettings(string name)=>Regex.IsMatch(name,@"^xl/printerSettings/printerSettings[0-9]+\.bin$",RegexOptions.IgnoreCase);
    static bool Allowed(string n,string format)
    {
        if(n is "[Content_Types].xml" or "_rels/.rels"||Regex.IsMatch(n,@"^docProps/(core|app|custom)\.xml$"))return true;
        return format=="docx"?Regex.IsMatch(n,@"^word/(document|styles|numbering|settings|fontTable|webSettings|header[0-9]+|footer[0-9]+|footnotes|endnotes)\.xml$|^word/theme/theme[0-9]+\.xml$|^word/media/[^/]+\.(png|jpe?g)$|^word/_rels/(document|header[0-9]+|footer[0-9]+|numbering|styles|settings|footnotes|endnotes)\.xml\.rels$",RegexOptions.IgnoreCase):Regex.IsMatch(n,@"^xl/(workbook|styles|sharedStrings|calcChain)\.xml$|^xl/_rels/workbook\.xml\.rels$|^xl/worksheets/sheet[0-9]+\.xml$|^xl/theme/theme[0-9]+\.xml$|^xl/worksheets/_rels/sheet[0-9]+\.xml\.rels$|^xl/drawings/drawing[0-9]+\.xml$|^xl/drawings/_rels/drawing[0-9]+\.xml\.rels$|^xl/media/[^/]+\.(png|jpe?g)$",RegexOptions.IgnoreCase);
    }
    static string Value(TemplateBinding b,TemplateNode node,OfficeRenderData data,Dictionary<string,string>? item=null)
    =>b.Resolve(node.Text,item??data.Fields);
    static void Word(Dictionary<string,XDocument> xml,TemplateStructure structure,TemplateMapping mapping,OfficeRenderData sample)
    {
        foreach(var doc in xml.Values)
        {
            if(doc.Descendants().Any(e=>e.Name.Namespace==W&&new[]{"vanish","webHidden","object","pict","delText","subDoc"}.Contains(e.Name.LocalName)||e.Name.LocalName=="AlternateContent"))throw new RuleViolation("Word 含隐藏样式、旧图形或兼容内容，请清理后重新上传。");
        }
        if(mapping.Loops.Keys.Any(row=>!row.StartsWith("word/document.xml/row/")))throw new RuleViolation("明细循环行必须位于 Word 正文。");
        var itemsByRow=sample.Rows(mapping);var removedRows=TemplateRows.Removed(structure,mapping);
        var documents=xml.Where(x=>structure.Nodes.Any(n=>n.Key.StartsWith(x.Key+"/p/"))).ToArray();
        foreach(var pair in documents)
        {
            var paragraphs=pair.Value.Descendants(W+"p").ToArray();var rows=pair.Value.Descendants(W+"tr").ToArray();
            var repeats=pair.Key=="word/document.xml"?mapping.Loops.Keys.ToDictionary(key=>rows[int.Parse(key.Split('/').Last(),CultureInfo.InvariantCulture)-1],key=>key):new Dictionary<XElement,string>();
            foreach(var repeat in repeats.Keys)
            if((repeat.Descendants(W+"tbl").Any()||repeat.Ancestors(W+"tr").Any()||repeat.Descendants(W+"drawing").Any()||repeat.Descendants(W+"bookmarkStart").Any()))throw new RuleViolation("循环行暂不支持嵌套表格、图片或书签，请使用普通产品明细行。");
            for(var i=0;i<paragraphs.Length;i++)
            {
                var p=paragraphs[i];if(p.Ancestors().Any(repeats.ContainsKey))continue;var node=structure.Nodes.Single(n=>n.Key==pair.Key+"/p/"+(i+1));var b=mapping.Bindings.Single(x=>x.Key==node.Key);
                if(b.Field=="$keep"&&b.Prefix.Length==0&&b.Suffix.Length==0)continue;
                // A cleared body paragraph should not leave a blank line. Preserve structural anchors and section boundaries.
                if(b.Field=="$clear"&&p.Parent?.Name==W+"body"&&!p.Descendants().Any(e=>e.Name==W+"drawing"||e.Name==W+"bookmarkStart"||e.Name==W+"bookmarkEnd"||e.Name==W+"sectPr")){p.Remove();continue;}
                ReplaceParagraph(p,Value(b,node,sample));
            }
            for(var i=0;i<rows.Length;i++)
            {
                var row=rows[i];var group=pair.Key+"/row/"+(i+1);
                // Remove only explicitly cleared, structurally plain rows. Empty or unresolved rows stay intact.
                if(removedRows.Contains(group)){row.Remove();continue;}
                if(mapping.RowRoles.GetValueOrDefault(group)==TemplateRoles.Header)
                {
                    var properties=row.Element(W+"trPr");if(properties is null){properties=new(W+"trPr");row.AddFirst(properties);}
                    if(properties.Element(W+"tblHeader") is null)properties.Add(new XElement(W+"tblHeader"));
                }
            }
            foreach(var (repeat,key) in repeats)
            {
                var originals=repeat.Descendants(W+"p").ToArray();foreach(var item in itemsByRow[key])
                {
                    var clone=new XElement(repeat);
                    foreach(var height in clone.Elements(W+"trPr").Elements(W+"trHeight").Where(h=>(string?)h.Attribute(W+"hRule")=="exact"))height.SetAttributeValue(W+"hRule","atLeast");
                    var ps=clone.Descendants(W+"p").ToArray();for(var i=0;i<ps.Length;i++)
                    {var node=structure.Nodes.Single(n=>n.Key==pair.Key+"/p/"+(Array.IndexOf(paragraphs,originals[i])+1));var b=mapping.Bindings.Single(x=>x.Key==node.Key);ReplaceParagraph(ps[i],Value(b,node,sample,item));}repeat.AddBeforeSelf(clone);
                }repeat.Remove();
            }
        }
        if(string.IsNullOrWhiteSpace(sample.Banner))return;
        var headerNames=xml.Keys.Where(n=>Regex.IsMatch(n,@"^word/header[0-9]+\.xml$")).ToArray();foreach(var name in headerNames)xml[name].Root!.AddFirst(WatermarkParagraph(sample.Banner));
        var main=xml["word/document.xml"];var header="word/header999999.xml";while(xml.ContainsKey(header))header=header.Replace(".xml","9.xml");
        xml[header]=new(new XElement(W+"hdr",WatermarkParagraph(sample.Banner)));xml["[Content_Types].xml"].Root!.Add(new XElement(C+"Override",new XAttribute("PartName","/"+header),new XAttribute("ContentType","application/vnd.openxmlformats-officedocument.wordprocessingml.header+xml")));
        var relname="word/_rels/document.xml.rels";if(!xml.ContainsKey(relname))xml[relname]=new(new XElement(P+"Relationships"));
        var rid="rIdMonoFlowTrial";while(xml[relname].Root!.Elements().Any(x=>(string?)x.Attribute("Id")==rid))rid+="X";
        xml[relname].Root!.Add(new XElement(P+"Relationship",new XAttribute("Id",rid),new XAttribute("Type",R.NamespaceName+"/header"),new XAttribute("Target",header[5..])));
        if(!main.Descendants(W+"sectPr").Any())main.Root!.Element(W+"body")!.Add(new XElement(W+"sectPr"));
        foreach(var section in main.Descendants(W+"sectPr"))foreach(var type in new[]{"default","first","even"})if(!section.Elements(W+"headerReference").Any(e=>(string?)e.Attribute(W+"type")==type))section.AddFirst(new XElement(W+"headerReference",new XAttribute(W+"type",type),new XAttribute(R+"id",rid)));
    }
    static XElement WatermarkParagraph(string banner)=>new(W+"p",new XElement(W+"pPr",new XElement(W+"jc",new XAttribute(W+"val","center"))),new XElement(W+"r",new XElement(W+"rPr",new XElement(W+"color",new XAttribute(W+"val",BannerColor)),new XElement(W+"sz",new XAttribute(W+"val","18"))),new XElement(W+"t",banner)));
    static void ReplaceParagraph(XElement p,string text)
    {
        var drawings=p.Descendants(W+"drawing").Select(d=>new XElement(d)).ToArray();
        var bookmarks=p.Elements().Where(e=>e.Name==W+"bookmarkStart"||e.Name==W+"bookmarkEnd").Select(e=>new XElement(e)).ToArray();
        var style=p.Descendants(W+"rPr").FirstOrDefault();var run=new XElement(W+"r",style is null?null:new XElement(style));
        OfficeWordText.AppendLines(run,text);
        p.Elements().Where(x=>x.Name!=W+"pPr").Remove();p.Add(bookmarks);
        if(drawings.Length>0)p.Add(new XElement(W+"r",drawings));
        p.Add(run);
    }
    static void Excel(Dictionary<string,XDocument> xml,TemplateStructure structure,TemplateMapping mapping,OfficeRenderData sample)
    {
        var nodes=structure.Nodes.ToDictionary(n=>n.Key);
        var rowChanges=sample.Rows(mapping).ToDictionary(l=>l.Key,l=>l.Value);
        foreach(var group in TemplateRows.Removed(structure,mapping))rowChanges[group]=[];
        var loops=rowChanges.Select(l=>new{Part=l.Key[..l.Key.LastIndexOf("/row/",StringComparison.Ordinal)],Row=int.Parse(l.Key.Split('/').Last(),CultureInfo.InvariantCulture),Items=l.Value}).OrderByDescending(l=>l.Row).ToArray();
        foreach(var pair in xml.Where(x=>Regex.IsMatch(x.Key,@"^xl/worksheets/sheet[0-9]+\.xml$")))
        {
            var doc=pair.Value;var root=doc.Root!;
            foreach(var type in new[]{"conditionalFormatting","dataValidations","autoFilter","tableParts","legacyDrawing","oleObjects","controls","hyperlinks","rowBreaks","colBreaks","sheetProtection"})if(doc.Descendants(S+type).Any())throw new RuleViolation("Excel 暂不支持此试打结构："+type+"，请简化模板。");
            if(doc.Descendants(S+"headerFooter").Any(x=>x.Elements().Any(e=>!string.IsNullOrEmpty(e.Value))))throw new RuleViolation("Excel 页眉页脚包含样张文字，请先清除；试打会添加测试标记。");
            var rows=doc.Descendants(S+"row").ToArray();var sheetLoops=loops.Where(l=>l.Part==pair.Key).ToArray();
            foreach(var row in rows)
            {
                if(sheetLoops.Any(l=>l.Row==(int)row.Attribute("r")!))continue;foreach(var cell in row.Elements(S+"c")){if(!nodes.TryGetValue(pair.Key+"/"+(string?)cell.Attribute("r"),out var node))continue;var b=mapping.Bindings.Single(b=>b.Key==node.Key);ReplaceCell(cell,Value(b,node,sample),b);}

            }
            foreach(var loop in sheetLoops)
            {
                var rowNumber=loop.Row;var delta=loop.Items.Count-1;
                var repeat=doc.Descendants(S+"row").Single(r=>(int)r.Attribute("r")! ==rowNumber);
                foreach(var row in doc.Descendants(S+"row").Where(r=>(int)r.Attribute("r")!>rowNumber))ShiftRow(row,delta);
                for(var i=0;i<loop.Items.Count;i++){var clone=new XElement(repeat);foreach(var cell in clone.Elements(S+"c")){if(!nodes.TryGetValue(pair.Key+"/"+(string?)cell.Attribute("r"),out var node))continue;var b=mapping.Bindings.Single(b=>b.Key==node.Key);ReplaceCell(cell,Value(b,node,sample,loop.Items[i]),b);}ShiftRow(clone,i);repeat.AddBeforeSelf(clone);}repeat.Remove();
                foreach(var merge in doc.Descendants(S+"mergeCell").ToArray())
                {
                    var range=Range(merge.Attribute("ref")!.Value);if(range.First<rowNumber&&range.Last>=rowNumber||range.First==rowNumber&&range.Last>rowNumber)throw new RuleViolation("合并单元格跨越了明细循环行，请先取消跨行合并。");
                    if(range.First==rowNumber){if(delta==-1){merge.Remove();continue;}for(var i=1;i<=delta;i++){var clone=new XElement(merge);clone.SetAttributeValue("ref",ShiftRange(merge.Attribute("ref")!.Value,i,i));merge.AddAfterSelf(clone);}}
                    else if(range.First>rowNumber)merge.SetAttributeValue("ref",ShiftRange(merge.Attribute("ref")!.Value,delta,delta));
                }
                root.Element(S+"mergeCells")?.SetAttributeValue("count",doc.Descendants(S+"mergeCell").Count());root.Element(S+"dimension")?.Remove();
                ExcelTemplateDrawings.Shift(xml,pair.Key,doc,rowNumber,delta);
            }
            GrowWrappedRows(root,xml.GetValueOrDefault("xl/styles.xml"));
            if(!string.IsNullOrWhiteSpace(sample.Banner)){
            root.Element(S+"headerFooter")?.Remove();var header=new XElement(S+"headerFooter");foreach(var type in new[]{"oddHeader","evenHeader","firstHeader"})header.Add(new XElement(S+type,"&C&K"+BannerColor+sample.Banner));
            // headerFooter follows pageSetup in the OOXML worksheet sequence.
            var before=root.Elements().FirstOrDefault(e=>new[]{"rowBreaks","colBreaks","customProperties","cellWatches","ignoredErrors","smartTags","drawing","legacyDrawing","picture","oleObjects","controls","webPublishItems","tableParts","extLst"}.Contains(e.Name.LocalName));if(before is null)root.Add(header);else before.AddBeforeSelf(header);
            }
        }
        var wb=xml["xl/workbook.xml"];var rels=xml["xl/_rels/workbook.xml.rels"];var sheets=wb.Descendants(S+"sheet").ToArray();
        foreach(var name in wb.Descendants(S+"definedName").ToArray())
        {
            var type=(string?)name.Attribute("name");if(type is not ("_xlnm.Print_Area" or "_xlnm.Print_Titles"))throw new RuleViolation("Excel 含自定义名称，请移除后重新上传。");
            if(!int.TryParse((string?)name.Attribute("localSheetId"),out var sheetId)||sheetId<0||sheetId>=sheets.Length)throw new RuleViolation("Excel 打印范围无效。");
            var target=(string?)rels.Root!.Elements().Single(r=>(string?)r.Attribute("Id")== (string?)sheets[sheetId].Attribute(R+"id")).Attribute("Target");var part=new Uri(new Uri("https://package.invalid/xl/workbook.xml"),target!).AbsolutePath.TrimStart('/');
            var mark=name.Value.LastIndexOf('!');if(mark<0)throw new RuleViolation("Excel 打印范围无效。");var range=name.Value[(mark+1)..];
            if(type=="_xlnm.Print_Titles"){if(!Regex.IsMatch(range,@"^\$[1-9][0-9]*:\$[1-9][0-9]*$")||loops.Any(l=>l.Part==part&&int.Parse(range.Split(':')[1].TrimStart('$'),CultureInfo.InvariantCulture)>=l.Row))throw new RuleViolation("重复打印标题只能包含明细行之前的整行。");continue;}
            var parsed=Range(range);var start=Cell(range.Split(':')[0]);var end=Cell(range.Split(':').Last());
            if(structure.Nodes.Where(n=>n.Key.StartsWith(part+"/")&&mapping.Bindings.Single(b=>b.Key==n.Key).Field!="$clear").Any(n=>{var c=Cell(n.Key[(part.Length+1)..]);return c.Row<start.Row||c.Row>end.Row||c.Col<start.Col||c.Col>end.Col;}))throw new RuleViolation("打印区域未覆盖全部保留内容或业务字段，请扩展打印区域。");
            foreach(var loop in loops.Where(l=>l.Part==part))
            {parsed=Range(range);var delta=loop.Items.Count-1;range=ShiftRange(range,parsed.First>loop.Row?delta:0,parsed.Last>=loop.Row?delta:0);}
            name.Value=name.Value[..(mark+1)]+range;
        }
        foreach(var n in wb.Descendants().Where(e=>e.Name.LocalName is "fileSharing" or "fileVersion" or "calcPr").ToList())n.Remove();
    }
    // Office does not reliably auto-fit merged cells. Preserve template minimum heights,
    // but reserve enough space for wrapped Chinese/Latin text after substitution.
    static void GrowWrappedRows(XElement sheet,XDocument? styles)
    {
        var formats=styles?.Root?.Element(S+"cellXfs")?.Elements(S+"xf").ToArray()??[];
        var fonts=styles?.Root?.Element(S+"fonts")?.Elements(S+"font").ToArray()??[];
        var columns=sheet.Element(S+"cols")?.Elements(S+"col").ToArray()??[];
        var merges=sheet.Descendants(S+"mergeCell").Select(m=>OfficeSpreadsheet.Range((string)m.Attribute("ref")!)).ToArray();
        foreach(var row in sheet.Descendants(S+"row"))
        {
            var height=(double?)row.Attribute("ht")??(double?)sheet.Element(S+"sheetFormatPr")?.Attribute("defaultRowHeight")??15;
            var minimum=height;
            foreach(var cell in row.Elements(S+"c"))
            {
                var style=(int?)cell.Attribute("s")??0;if(style<0||style>=formats.Length)continue;
                var alignment=formats[style].Element(S+"alignment");
                if((string?)alignment?.Attribute("wrapText") is not ("1" or "true")||(int?)alignment.Attribute("textRotation")>0)continue;
                var text=OfficeSpreadsheet.ReadValue(cell,[]);if(text.Type!="text"||text.Value.Length==0)continue;
                var pos=Cell((string)cell.Attribute("r")!);var merge=merges.FirstOrDefault(m=>pos.Col>=m.Left&&pos.Col<=m.Right&&pos.Row>=m.Top&&pos.Row<=m.Bottom);
                if(merge.Bottom>merge.Top)continue; // Do not disturb multi-row form layouts.
                var last=merge.Right>0?merge.Right:pos.Col;double width=0;
                for(var col=pos.Col;col<=last;col++)
                {
                    var definition=columns.LastOrDefault(c=>col>=(int?)c.Attribute("min")&&col<=(int?)c.Attribute("max"));
                    width+=((double?)definition?.Attribute("width")??(double?)sheet.Element(S+"sheetFormatPr")?.Attribute("defaultColWidth")??8.43)*5.25;
                }
                var font=(int?)formats[style].Attribute("fontId")??0;
                var size=font>=0&&font<fonts.Length?(double?)fonts[font].Element(S+"sz")?.Attribute("val")??11:11;
                var capacity=Math.Max(1,(width-8)/size);double lines=0;
                foreach(var line in text.Value.Replace("\r","").Split('\n'))
                    lines+=Math.Max(1,Math.Ceiling(line.Sum(c=>c<128?0.6:1.05)/capacity));
                height=Math.Max(height,Math.Min(409,lines*size*1.3+6));
            }
            if(height>minimum){row.SetAttributeValue("ht",Math.Ceiling(height));row.SetAttributeValue("customHeight","1");}
        }
    }
    static void ReplaceCell(XElement cell,string text,TemplateBinding binding)
    {
        if(binding.Prefix.Length==0&&binding.Suffix.Length==0&&binding.Field is "item.quantity" or "item.unit_price" or "item.gross_unit_price" or "item.line_total" or "quotation.total"&&decimal.TryParse(text,NumberStyles.Number,CultureInfo.InvariantCulture,out var number))
        {OfficeSpreadsheet.WriteValue(cell,"number",number.ToString(CultureInfo.InvariantCulture));}
        else OfficeSpreadsheet.WriteValue(cell,"text",text);
    }
    static (int Col,int Row) Cell(string value)
    {var m=Regex.Match(value,@"^\$?([A-Z]{1,3})\$?([1-9][0-9]{0,6})$");if(!m.Success)throw new RuleViolation("暂不支持此 Excel 区域表达式。");var col=m.Groups[1].Value.Aggregate(0,(n,c)=>n*26+c-'A'+1);var row=int.Parse(m.Groups[2].Value,CultureInfo.InvariantCulture);if(col>16384||row>1048576)throw new RuleViolation("Excel 区域超出边界。");return(col,row);}
    static (int First,int Last) Range(string value){var bits=value.Split(':');if(bits.Length!=2)throw new RuleViolation("Excel 打印或合并区域须为一个连续矩形。");var a=Cell(bits[0]);var b=Cell(bits[1]);if(a.Row>b.Row||a.Col>b.Col)throw new RuleViolation("Excel 区域顺序无效。");return(a.Row,b.Row);}
    static string Shift(string address,int delta){var c=Cell(address);if(c.Row+delta>1048576)throw new RuleViolation("明细展开超出 Excel 行数上限。");return Regex.Replace(address,"[0-9]+$",(c.Row+delta).ToString(CultureInfo.InvariantCulture));}
    static string ShiftRange(string value,int first,int last){var bits=value.Split(':');return Shift(bits[0],first)+":"+Shift(bits[1],last);}
    static void ShiftRow(XElement row,int delta){row.SetAttributeValue("r",int.Parse(row.Attribute("r")!.Value,CultureInfo.InvariantCulture)+delta);foreach(var cell in row.Elements(S+"c"))cell.SetAttributeValue("r",Shift(cell.Attribute("r")!.Value,delta));}
}
