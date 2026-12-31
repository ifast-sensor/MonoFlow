using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed class TemplateLayoutTests
{
    [Fact]
    public void Word_paragraphs_and_cells_keep_page_grid_row_and_run_geometry()
    {
        var entries=new List<(string Name,string Text)>
        {
            ("[Content_Types].xml","<Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'><Default Extension='rels' ContentType='application/vnd.openxmlformats-package.relationships+xml'/><Default Extension='xml' ContentType='application/xml'/><Override PartName='/word/document.xml' ContentType='application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml'/></Types>"),
            ("_rels/.rels","<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument' Target='word/document.xml'/></Relationships>"),
            ("word/document.xml","<w:document xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'><w:body><w:p><w:pPr><w:jc w:val='center'/><w:rPr><w:b/><w:sz w:val='36'/></w:rPr></w:pPr><w:r><w:t>发货清单</w:t></w:r></w:p><w:tbl><w:tblGrid><w:gridCol w:w='1000'/><w:gridCol w:w='2000'/></w:tblGrid><w:tr><w:trPr><w:trHeight w:val='400'/></w:trPr><w:tc><w:tcPr><w:tcW w:w='1000' w:type='dxa'/></w:tcPr><w:p><w:pPr><w:jc w:val='center'/></w:pPr><w:r><w:rPr><w:sz w:val='18'/></w:rPr><w:t>名称</w:t></w:r></w:p></w:tc><w:tc><w:tcPr><w:tcW w:w='2000' w:type='dxa'/><w:gridSpan w:val='1'/><w:vAlign w:val='center'/></w:tcPr><w:p><w:r><w:t>规格</w:t></w:r></w:p></w:tc></w:tr></w:tbl><w:p/><w:sectPr><w:pgSz w:w='11906' w:h='16838'/><w:pgMar w:top='1440' w:right='1800' w:bottom='1440' w:left='1800'/></w:sectPr></w:body></w:document>")
        };
        var structure=new OfficeTemplateInspector().Inspect("layout.docx",TemplateIntakeTests.Zip(entries));
        Assert.Empty(structure.Blockers);Assert.True(structure.HasLayout);Assert.False(structure.Spreadsheet);
        Assert.Equal(11906,structure.PageWidth);Assert.Equal(16838,structure.PageHeight);Assert.Equal(8306,structure.ContentWidth);
        var title=structure.Nodes.Single(n=>n.Text=="发货清单");
        Assert.Equal("center",title.Align);Assert.True(title.Bold);Assert.Equal(36,title.FontSize);
        var name=structure.Nodes.Single(n=>n.Text=="名称");
        Assert.Equal(1,name.Column);Assert.Equal(1000,name.Width);Assert.Equal(400,name.Height);Assert.Equal(18,name.FontSize);Assert.Equal("center",name.Align);
        var spec=structure.Nodes.Single(n=>n.Text=="规格");
        Assert.Equal(2,spec.Column);Assert.Equal(2000,spec.Width);Assert.Equal("center",spec.VAlign);
    }
    [Fact]
    public void Excel_cells_keep_column_width_row_height_merge_print_area_and_style()
    {
        var entries=new List<(string Name,string Text)>
        {
            ("[Content_Types].xml","<Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'><Default Extension='rels' ContentType='application/vnd.openxmlformats-package.relationships+xml'/><Default Extension='xml' ContentType='application/xml'/><Override PartName='/xl/workbook.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml'/><Override PartName='/xl/worksheets/sheet1.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml'/><Override PartName='/xl/styles.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml'/></Types>"),
            ("_rels/.rels","<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument' Target='xl/workbook.xml'/></Relationships>"),
            ("xl/workbook.xml","<workbook xmlns='http://schemas.openxmlformats.org/spreadsheetml/2006/main' xmlns:r='http://schemas.openxmlformats.org/officeDocument/2006/relationships'><sheets><sheet name='Main' sheetId='1' r:id='rId1'/></sheets><definedNames><definedName name='_xlnm.Print_Area' localSheetId='0'>'Main'!$A$1:$F$18</definedName></definedNames></workbook>"),
            ("xl/_rels/workbook.xml.rels","<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='rId1' Target='worksheets/sheet1.xml' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet'/><Relationship Id='rId2' Target='styles.xml' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles'/></Relationships>"),
            ("xl/styles.xml","<styleSheet xmlns='http://schemas.openxmlformats.org/spreadsheetml/2006/main'><fonts count='2'><font><sz val='11'/></font><font><b/><sz val='14'/></font></fonts><cellXfs count='2'><xf fontId='0'/><xf fontId='1' applyFont='1'><alignment horizontal='center' vertical='center'/></xf></cellXfs></styleSheet>"),
            ("xl/worksheets/sheet1.xml","<worksheet xmlns='http://schemas.openxmlformats.org/spreadsheetml/2006/main'><sheetFormatPr defaultRowHeight='15' defaultColWidth='8.43'/><cols><col min='1' max='1' width='6' customWidth='1'/><col min='2' max='3' width='20' customWidth='1'/></cols><sheetData><row r='1' ht='30' customHeight='1'><c r='A1' s='1' t='inlineStr'><is><t>发货清单</t></is></c></row><row r='2'><c r='A2'><v>1</v></c><c r='B2' s='1'><v>2</v></c></row></sheetData><mergeCells count='1'><mergeCell ref='B2:C2'/></mergeCells><pageMargins left='0.7' right='0.7' top='0.75' bottom='0.75' header='0.3' footer='0.3'/><pageSetup paperSize='9' orientation='portrait'/></worksheet>")
        };
        var structure=new OfficeTemplateInspector().Inspect("layout.xlsx",TemplateIntakeTests.Zip(entries));
        Assert.Empty(structure.Blockers);Assert.True(structure.HasLayout);Assert.True(structure.Spreadsheet);
        Assert.Equal("xl/worksheets/sheet1.xml",structure.MainPart);Assert.Equal("A1:F18",structure.PrintArea);
        Assert.Equal(11906,structure.PageWidth);Assert.Equal(1008,structure.MarginLeft);
        Assert.Contains("B2:C2",structure.Merges);
        var title=structure.Nodes.Single(n=>n.Text=="发货清单");
        Assert.Equal(1,title.Column);Assert.Equal(600,title.Height);Assert.Equal(28,title.FontSize);Assert.True(title.Bold);Assert.Equal("center",title.Align);Assert.Equal("center",title.VAlign);Assert.True(title.Width>0);
        var merged=structure.Nodes.Single(n=>n.Key.EndsWith("/B2"));
        Assert.Equal(2,merged.Span);Assert.Equal(2,merged.Column);Assert.True(merged.Width>structure.Nodes.Single(n=>n.Key.EndsWith("/A2")).Width);
    }
    [Fact]
    public void Shipment_offers_product_serial_numbers_and_trials_use_generic_serials()
    {
        Assert.Contains(TemplateFields.For("shipment"),f=>f.Code=="item.serial_numbers");
        Assert.DoesNotContain(TemplateFields.For("quotation"),f=>f.Code=="item.serial_numbers");
        Assert.All(TemplateTrialData.Samples("shipment"),sample=>Assert.All(sample.Items,item=>Assert.False(string.IsNullOrWhiteSpace(item.GetValueOrDefault("item.serial_numbers")))));
    }
    [Fact]
    public void Structures_saved_before_layout_capture_are_not_mistaken_for_layout()
    {
        var old=new TemplateStructure{Parser="openxml-structure-v3",Nodes=[new("word/document.xml/p/1","正文 · 第 1 段","标题","")]};
        Assert.False(old.HasLayout);Assert.False(old.Spreadsheet);
    }
}
