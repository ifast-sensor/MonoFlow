namespace MonoFlow.Domain;

public sealed record ArtifactTable(IReadOnlyList<string> Columns,IReadOnlyList<IReadOnlyList<string>> Rows);
// Business figures come from the server, never from the model: a document block names a target and the
// field codes taken verbatim from TemplateFields.For(kind), and the resolver fills them.
public sealed record ArtifactData(string Kind,Guid Id,int? Revision,IReadOnlyList<string> Fields);
public sealed record ArtifactBlock(string Kind,string Text,ArtifactTable? Table=null,ArtifactData? Data=null,string? Svg=null);
public sealed record ArtifactContent(string Title,IReadOnlyList<ArtifactBlock> Blocks)
{
    public const int MaximumBlocks=200,MaximumBlockCharacters=4000,MaximumCharacters=200_000,MaximumTableRows=500,MaximumTableColumns=20,MaximumSvgCharacters=60_000,MaximumImages=8;
    static void Plain(string value,string label)
    {
        // PostgreSQL rejects NUL inside text and the PDF text layer turns other control bytes into silent gaps.
        if(value.Any(c=>char.IsControl(c)&&c is not('\n' or '\r' or '\t')))throw new RuleViolation($"{label}含有不可保存的控制字符。");
    }
    public void Validate()
    {
        if(string.IsNullOrWhiteSpace(Title)||Title.Length>180)Rules.Fail(null,"产物标题须填写，且不超过 180 个字符。");
        Plain(Title,"产物标题");
        if(Blocks.Count is <1 or >MaximumBlocks)throw new RuleViolation("产物段落数须为 1–200。");
        var characters=Title.Length;
        var images=0;
        foreach(var block in Blocks)
        {
            if(block.Kind is not("paragraph" or "heading" or "table" or "document" or "image"))throw new RuleViolation("产物段落类型只支持标题、段落、表格、单据数据和图示。");
            if(block.Kind=="image")
            {
                if(++images>MaximumImages)throw new RuleViolation($"产物图示不能超过 {MaximumImages} 幅。");
                if(block.Svg is null||block.Svg.Length is <1 or >MaximumSvgCharacters)throw new RuleViolation($"图示源码须为 1–{MaximumSvgCharacters} 字。");
                Plain(block.Svg,"图示源码");
                if(block.Text.Length>MaximumBlockCharacters)throw new RuleViolation("产物正文每段须为 1–4000 字。");
                if(block.Text.Length>0)Plain(block.Text,"图示说明");
                characters+=block.Svg.Length+block.Text.Length;
                continue;
            }
            if(block.Kind=="document")
            {
                var data=block.Data??throw new RuleViolation("单据数据段落缺少来源单据。");
                if(data.Kind is not("quotation" or "contract" or "shipment"))throw new RuleViolation("单据数据段落只支持报价、合同或发货单。");
                if(data.Fields.Count is <1 or >40)throw new RuleViolation("单据数据段落的字段数须为 1–40。");
                if(data.Revision is <1)throw new RuleViolation("单据数据段落的版本号须为正整数。");
                if(data.Fields.Any(f=>string.IsNullOrWhiteSpace(f)||f.Any(char.IsControl)))throw new RuleViolation("单据字段编码无效。");
                if(block.Text.Length>MaximumBlockCharacters)throw new RuleViolation("产物正文每段须为 1–4000 字。");
                characters+=block.Text.Length+data.Fields.Sum(f=>f.Length);
                continue;
            }
            if(block.Kind=="table")
            {
                var table=block.Table??throw new RuleViolation("表格段落缺少表格内容。");
                if(table.Columns.Count is <1 or >MaximumTableColumns)throw new RuleViolation("表格列数须为 1–20。");
                if(table.Rows.Count>MaximumTableRows)throw new RuleViolation("表格行数不能超过 500。");
                if(table.Rows.Any(r=>r.Count!=table.Columns.Count))throw new RuleViolation("表格每行的单元格数须与列数一致。");
                if(table.Columns.Any(string.IsNullOrWhiteSpace)||table.Rows.Any(r=>r.Any(string.IsNullOrWhiteSpace)))throw new RuleViolation("表格单元格不能为空。");
                foreach(var cell in table.Columns.Concat(table.Rows.SelectMany(r=>r)))Plain(cell,"表格单元格");
                characters+=table.Columns.Sum(c=>c.Length)+table.Rows.Sum(r=>r.Sum(c=>c.Length));
                continue;
            }
            if(block.Text.Length is <1 or >MaximumBlockCharacters)throw new RuleViolation("产物正文每段须为 1–4000 字。");
            Plain(block.Text,"产物正文");
            characters+=block.Text.Length;
        }
        if(characters>MaximumCharacters)throw new RuleViolation("产物正文总长度不能超过 200000 字。");
    }
}

public static class ArtifactLayouts
{
    public static readonly IReadOnlyList<string> All=["report","checklist","summary"];
    public static string Label(string layout)=>layout switch
    {
        "report"=>"报告","checklist"=>"清单","summary"=>"摘要",
        _=>throw new RuleViolation("不支持的产物版式。")
    };
}

// Every rendered format carries the same two lines: they are the difference between an artifact and a
// file the print lane produced, so no renderer is allowed to drop or reword them.
public static class ArtifactNotice
{
    public const string Banner="由小易整理生成 · 仅供查看 · 不是业务单据，不产生凭证效力";
    public const string Footer="业务事实以系统内单据为准";
}

public static class ArtifactFormats
{
    // Formats offered to the model. Each entry needs a renderer branch reporting the same value;
    // the composite renderer refuses a declared format this build cannot actually produce.
    public static readonly IReadOnlyList<string> Declared=["html","pdf","docx","xlsx"];
    public static string FileName(string title,string format)
    {
        var safe=new string(title.Where(c=>!char.IsControl(c)&&c!='/'&&c!='\\'&&c!=':').ToArray()).Trim();
        if(safe.Length==0)safe="artifact";if(safe.Length>120)safe=safe[..120];
        return safe+"."+format;
    }
    public static string ContentType(string format)=>format switch
    {
        "html"=>"text/html; charset=utf-8",
        "docx"=>"application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        "xlsx"=>"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        "pdf"=>"application/pdf",
        _=>throw new RuleViolation("不支持的产物格式。")
    };
}

// Snapshot = the declared draft plus the figures the server read for it. The rendered file is keyed on
// this hash, so a change in the underlying document forces a new render instead of serving a stale file.
public sealed record ArtifactField(string Caption,string Value);
public sealed record ResolvedDocument(ArtifactData Data,string Number,string Caption,IReadOnlyList<ArtifactField> Fields,IReadOnlyList<ArtifactTable> Tables);
public sealed record ArtifactSnapshot(ArtifactContent Content,IReadOnlyList<ResolvedDocument> Documents);

public sealed class AgentArtifact
{
    public Guid Id{get;set;}public Guid ConversationId{get;set;}public Guid TurnId{get;set;}
    public string Title{get;set;}="";public string ContentJson{get;set;}="";public string ContentHash{get;set;}="";
    public string Layout{get;set;}="report";public string SourceJson{get;set;}="[]";
    public Guid CreatedBy{get;set;}public DateTime CreatedAt{get;set;}
    ArtifactContent? content;
    public ArtifactContent Content=>content??=System.Text.Json.JsonSerializer.Deserialize<ArtifactContent>(ContentJson)??throw new RuleViolation("产物正文不可读取。");
}

public sealed class AgentArtifactFile:IStoredFileContent
{
    public Guid Id{get;set;}public Guid ArtifactId{get;set;}public string Format{get;set;}="";
    public string ContentHash{get;set;}="";public long Size{get;set;}public Guid FileId{get;set;}public byte[] Data{get;set;}=[];
    // Joined from the artifact row for display only; never stored twice.
    public string Title{get;set;}="";public string Layout{get;set;}="report";
}

public sealed record ArtifactSource(string Kind,Guid Id);
public sealed record AgentArtifactDraft(Guid ArtifactId,Guid ConversationId,Guid TurnId,string Layout,ArtifactContent Content,IReadOnlyList<ArtifactSource> Sources);
public sealed record RenderArtifact(Guid Id,string Format);
public sealed record AgentArtifactPreview(Guid ArtifactId,string Title,string Layout,string ContentHash,IReadOnlyList<ArtifactBlock> Blocks,IReadOnlyList<ResolvedDocument> Documents,IReadOnlyList<ArtifactSource> Sources,string Note);
