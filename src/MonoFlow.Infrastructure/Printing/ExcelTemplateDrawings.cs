using System.Globalization;
using System.Xml.Linq;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

// Static raster images retain their drawing parts. Only anchors below expanded detail rows move.
internal static class ExcelTemplateDrawings
{
    static readonly XNamespace S="http://schemas.openxmlformats.org/spreadsheetml/2006/main",R="http://schemas.openxmlformats.org/officeDocument/2006/relationships",D="http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing",A="http://schemas.openxmlformats.org/drawingml/2006/main";
    public static void Inspect(OfficePackage package,string part,string name,XDocument sheet,TemplateStructure result)
    {
        foreach(var drawing in sheet.Descendants(S+"drawing"))
        {
            var path=package.Resolve(part,(string?)drawing.Attribute(R+"id")??"");
            if(path is null)throw new RuleViolation("模板图片必须位于原件中。");
            var doc=package.Xml(path);var index=0;
            foreach(var anchor in doc.Root!.Elements())
            {
                var location=$"{name} · 图形 {++index}";
                try
                {
                    if(anchor.Name!=D+"oneCellAnchor"&&anchor.Name!=D+"twoCellAnchor")throw new RuleViolation("仅支持按单元格定位的固定图片。");
                    var from=anchor.Element(D+"from")??throw new RuleViolation("缺少图片起点。");
                    var start=Number(from,"row");var col=Number(from,"col");
                    if(start>1048575||col>16383)throw new RuleViolation("图片位置超出工作表范围。");
                    location+=$"（第 {start+1} 行，第 {col+1} 列）";
                    var picture=anchor.Element(D+"pic");
                    if(picture is null||anchor.Elements().Any(e=>e.Name!=D+"from"&&e.Name!=D+"to"&&e.Name!=D+"ext"&&e.Name!=D+"pic"&&e.Name!=D+"clientData"))throw new RuleViolation("图表、文本框或组合图形暂不支持输出，请转换为固定图片。");
                    var blips=picture.Descendants(A+"blip").ToArray();if(blips.Length!=1)throw new RuleViolation("图片资源不明确。");
                    var media=package.Resolve(path,(string?)blips[0].Attribute(R+"embed")??"");
                    if(media is null||!media.StartsWith("xl/media/")||Path.GetExtension(media).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg"))throw new RuleViolation("仅支持原件内嵌的 PNG / JPEG 图片。");
                    var end=start;
                    if(anchor.Name==D+"twoCellAnchor")
                    {
                        end=Number(anchor.Element(D+"to")??throw new RuleViolation("缺少图片终点。"),"row");
                        if(end<start||end>1048575)throw new RuleViolation("图片范围无效。");
                    }
                    else
                    {
                        var height=(long?)anchor.Element(D+"ext")?.Attribute("cy")??0;
                        if(height<=0||height>1000000000)throw new RuleViolation("图片高度无效。");
                        height+=Number(from,"rowOff");
                        var defaultHeight=(double?)sheet.Root?.Element(S+"sheetFormatPr")?.Attribute("defaultRowHeight")??15;
                        var heights=sheet.Descendants(S+"row").Where(r=>r.Attribute("ht") is not null).ToDictionary(r=>(int)r.Attribute("r")!-1,r=>(double)r.Attribute("ht")!);
                        while(height>0&&end-start<10000){height-=(long)(Math.Max(1,heights.GetValueOrDefault(end,defaultHeight))*12700);if(height>0)end++;}
                        if(height>0)throw new RuleViolation("图片跨越行数过多。");
                    }
                    // Store only existing groups: large image rectangles must not inflate context.
                    foreach(var row in sheet.Descendants(S+"row"))
                        if(int.TryParse((string?)row.Attribute("r"),out var n)&&n>=start+1&&n<=end+1)result.UnrepeatableRows.Add(part+"/row/"+n);
                    result.Notes.Add(location+"：固定图片保留，明细展开后随所在行移动；请核对图片中是否含旧样张信息。");
                }
                catch(RuleViolation ex){result.Blockers.Add(location+"："+ex.Message);}
            }
        }
    }
    static int Number(XElement marker,string name)
        =>int.TryParse(marker.Element(D+name)?.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var number)&&number>=0?number:throw new RuleViolation("图片锚点无效。");
    public static void Shift(Dictionary<string,XDocument> xml,string sheetPart,XDocument sheet,int rowNumber,int delta)
    {
        var slash=sheetPart.LastIndexOf('/');var relPart=sheetPart[..(slash+1)]+"_rels/"+sheetPart[(slash+1)..]+".rels";
        foreach(var drawing in sheet.Descendants(S+"drawing"))
        {
            var rel=xml[relPart].Root!.Elements().Single(r=>(string?)r.Attribute("Id")== (string?)drawing.Attribute(R+"id"));
            var part=new Uri(new Uri("https://package.invalid/"+sheetPart),(string)rel.Attribute("Target")!).AbsolutePath.TrimStart('/');
            foreach(var anchor in xml[part].Root!.Elements())
                foreach(var marker in anchor.Elements().Where(e=>e.Name==D+"from"||e.Name==D+"to"))
                {
                    var row=marker.Element(D+"row")!;var value=int.Parse(row.Value,CultureInfo.InvariantCulture);
                    if(value>=rowNumber){if(value+delta>1048575)throw new RuleViolation("明细展开后图片超出工作表范围。");row.Value=(value+delta).ToString(CultureInfo.InvariantCulture);}
                }
        }
    }
}
