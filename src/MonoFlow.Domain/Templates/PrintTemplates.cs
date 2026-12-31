namespace MonoFlow.Domain;

public sealed record TemplateField(string Code,string Label,bool Required=false,string? RequiredAlternative=null)
{
    public string Description=>Code switch
    {
        "company.name"=>"单据上的我方公司名称，不是客户名称或产品品牌。",
        "customer.name"=>"客户公司名称，不是联系人姓名。",
        "shipment.title"=>"发货业务标题：订单发货使用订单标题，空时按客户和主要产品生成；租借发货按整张租借单的客户和主要产品生成并注明租借；直接发货按本单客户、主要产品和用途生成。通用发货模板建议绑定此字段。",
        "shipment.order_title"=>"仅订单发货填写来源订单标题，空标题按整张订单的客户和主要产品生成；租借和直接发货为空。仅用于明确标注订单标题的位置。",
        "item.brand"=>"产品明细的品牌快照，不是我方签约公司或客户；未填写时为空。",
        "item.manufacturer"=>"产品明细的制造商快照，不是采购供应商；未填写时为空。",
        "item.brand_manufacturer"=>"产品选择的厂商／品牌单据快照；未选择时为空，不用我方公司补空。兼容历史双字段快照，空项省略、相同值去重。",
        "quotation.title"=>"报价业务标题：客户与项目或主要产品；打印标题包含报价单，标题位置直接绑定本字段，不保留旧样张的固定业务名称。",
        "quotation.total_label"=>"无优惠为含税合计，有实际行减免或整单优惠为优惠后含税合计；与 quotation.total 配对，不写大写金额。",
        "item.unit_price"=>"折扣前未税单价，仅绑定明确写未税或不含税的位置；未注明税价口径的单价默认绑定 item.gross_unit_price。含税录入时由系统换算，行金额另按优惠后金额打印。",
        "item.gross_unit_price"=>"默认报价及未注明税价口径的单价字段。折扣前含税单价；优先保留录入的含税原价，未税录入时由税率换算；不等于整单优惠分摊后的成交均价。",
        "item.name"=>"产品名称与销售规格的组合文本；与独立的产品名称字段是替代关系。",
        _=>Label
    };
}
public static class TemplateFields
{
    // Codes the print source fills only for one family of documents, and the same codes as retired bindings for
    // the other family: an old template keeps generating, but nobody is offered a field that can never fill.
    static readonly TemplateField[] CommercialFields=[new("item.kind","明细 · 类型代码"),new("item.description","明细 · 交付说明"),new("item.gross_unit_price","明细 · 含税单价"),new("item.tax_rate","明细 · 税率 %"),new("item.net_amount","明细 · 未税金额"),new("item.tax_amount","明细 · 税额"),new("document.net_total","明细未税合计"),new("document.tax_total","明细税额合计")];
    static readonly TemplateField[] ShipmentFields=[new("document.note","备注"),new("shipment.title","业务标题"),new("shipment.order_title","来源订单标题（可选）")];
    static readonly TemplateField[] SupersededFields=[new("item.brand","明细 · 品牌（旧绑定）"),new("item.manufacturer","明细 · 制造商（旧绑定）")];
    static readonly TemplateField[] RetiredCommercialFields=[new("document.note","备注（旧绑定 · 报价与合同不保存整单备注）")];
    static readonly TemplateField[] RetiredShipmentFields=[new("item.kind","明细 · 类型代码（旧绑定 · 发货行不保存类型）"),new("item.description","明细 · 交付说明（旧绑定 · 发货行不保存说明）")];
    public static IReadOnlyList<TemplateField> For(string kind,bool includeLegacy=false)
    {
        if(kind is not ("quotation" or "shipment" or "contract"))throw new RuleViolation("模板只支持报价单、合同或发货单。");
        TemplateField[] common=[new("company.name","公司名称",true),new("customer.name","客户名称",true,kind=="shipment"?"shipment.title":null),new("document.number","单据编号",true),new("document.date","业务日期",true),new("item.brand_manufacturer","明细 · 厂商／品牌"),new("item.group_name","明细 · 分组"),new("item.index","明细 · 序号"),new("item.code","明细 · SKU 编码"),new("item.product_code","明细 · 内部产品编码"),new("item.name","明细 · 产品名称＋规格",true,"item.product_name"),new("item.sku","明细 · SKU 编码"),new("item.specification","明细 · 销售规格（编码、名称及参数）"),new("item.product_name","明细 · 产品名称（不含规格）"),new("item.quantity","明细 · 数量",true),new("item.unit","明细 · 单位")];
        // A field is offered only where the print source really carries it: a quotation or contract stores no
        // document-level note, and a shipment line snapshots neither the product kind nor the delivery description.
        // Retired codes stay acceptable as bindings, so a proofread template still generates the blank cell it always had.
        var commercial=kind is "quotation" or "contract";
        common=common.Concat(commercial?CommercialFields:ShipmentFields).ToArray();
        if(includeLegacy)common=common.Concat(SupersededFields).Concat(commercial?RetiredCommercialFields:RetiredShipmentFields).ToArray();
        if(kind is "quotation" or "contract")common=common.Concat(new TemplateField[]{new("customer.tax_number","客户税号（开票快照）"),new("customer.billing_phone","客户开票电话（单据快照）"),new("customer.account_name","客户账户名称（单据快照）"),new("customer.bank_name","客户开户银行（单据快照）"),new("customer.bank_account","客户银行账号（单据快照）"),new("customer.bank_code","客户银行行号（单据快照）")}).ToArray();
        if(kind=="contract")return common.Concat(new TemplateField[]{new("contract.title","合同标题",true),new("contract.total","合同约定总额",true),new("contract.payments","付款约定",true),new("contract.tax_basis","合同税价口径"),new("contract.terms","合同补充条款"),new("contract.order_number","来源订单号"),new("contract.external_number","对方合同号"),new("contract.effective_from","有效期开始"),new("contract.effective_to","有效期结束"),new("contract.customer_address","对方地址（开票快照）"),new("contract.contact_name","对方联系人"),new("contract.contact_phone","对方联系电话"),new("contract.contact_email","对方联系人邮箱"),new("contract.counterparty_signer","对方签署人"),new("contract.counterparty_signer_title","对方签署人职务"),new("item.unit_price","明细 · 未税单价"),new("item.line_total","明细 · 含税金额"),new("handler.name","我方经办人"),new("handler.phone","经办人电话"),new("handler.email","经办人邮箱"),new("party.name","我方公司全称"),new("party.english_name","我方英文名称"),new("party.tax_number","我方统一社会信用代码"),new("party.address","我方地址"),new("party.contact","我方联系人"),new("party.phone","我方电话"),new("party.email","我方邮箱"),new("party.legal_representative","我方法定代表人"),new("party.signer","我方签署人"),new("party.signer_title","我方签署人职务"),new("party.account_name","我方账户名称"),new("party.bank_name","我方开户银行"),new("party.bank_account","我方银行账号"),new("party.bank_code","我方银行行号")}).ToArray();
        return common.Concat(kind=="quotation"?[new TemplateField("quotation.title","报价标题"),new TemplateField("quotation.contact_name","对方联系人"),new("quotation.contact_phone","对方电话"),new("quotation.contact_email","对方邮箱"),new("handler.name","我方经办人"),new("handler.phone","经办人电话"),new("handler.email","经办人邮箱"),new TemplateField("quotation.tax_basis","税价口径",true),new("quotation.valid_until","有效期"),new("item.unit_price","明细 · 未税单价",true,"item.gross_unit_price"),new("item.line_total","明细 · 含税金额",true),new("quotation.total","含税合计",true),new("quotation.total_label","合计标题（有优惠时注明）"),new("quotation.terms","报价条款"),new("party.account_name","我方账户名称"),new("party.bank_name","我方开户银行"),new("party.bank_account","我方银行账号"),new("party.bank_code","我方银行行号")]:[new TemplateField("shipment.source_type","发货来源"),new("shipment.source_number","来源单号"),new("shipment.purpose","发货用途"),new("shipment.order_number","来源订单号（可选）"),new("item.order_number","明细 · 来源订单号"),new("shipment.loan_number","来源租借单号（可选）"),new("shipment.address","收货地址",true),new("shipment.recipient","收货人（仅姓名）",true),new("shipment.signature","签收栏",true),new("shipment.tracking","物流单号"),new("shipment.phone","收货电话"),new("item.serial_numbers","明细 · 产品序列号")]).ToArray();
    }
    // Required alternatives describe the field contract, shared by review UI, tools and validation.
    public static IReadOnlyList<TemplateField> MissingRequired(string kind,IEnumerable<string> boundFields)
    {
        var bound=boundFields.ToHashSet(StringComparer.Ordinal);
        return For(kind).Where(f=>f.Required&&!bound.Contains(f.Code)&&(f.RequiredAlternative is null||!bound.Contains(f.RequiredAlternative))).ToArray();
    }
    public static string KindLabel(string kind)=>kind switch{"quotation"=>"报价单","contract"=>"合同","shipment"=>"发货单",_=>throw new RuleViolation("不支持的模板类型。")};
}
// Column, Span and Width only exist for structures parsed from v4 onwards; older stored revisions deserialize
// with zeros, which is how the review page tells "no layout captured" apart from a genuinely narrow column.
// Width/Height are twentieths of a point; FontSize is half-points, matching Word's sz and Excel's points * 2.
public sealed record TemplateNode(string Key,string Location,string Text,string Group,int Column=0,int Span=1,int Width=0,string Align="",bool Bold=false,int Height=0,string VAlign="",int FontSize=0,bool Covered=false,string? Formula=null,string FormulaType="",string FormulaReference="",string FormulaGroup="")
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Region=>Key.StartsWith("word/header",StringComparison.Ordinal)?"header":Key.StartsWith("word/footer",StringComparison.Ordinal)?"footer":Key.StartsWith("xl/",StringComparison.Ordinal)?"worksheet":"body";
}
public static class TemplateRoles
{
    public const string Header="header",Loop="loop",Group="group",Subtotal="subtotal",Sample="sample";
    public static string Label(string role)=>role switch{Header=>"表头",Loop=>"明细循环行",Group=>"分组标题",Subtotal=>"小计行",Sample=>"旧样张行",_=>role};
    // A 合计 row usually has one filled cell too, so the subtotal test must run before the group-title test.
    public static string Suggest(IReadOnlyList<TemplateNode> cells,bool firstOfPart)
    {
        if(cells.Any(c=>c.Text.Contains("合计")||c.Text.Contains("小计")||c.Text.Contains("总计")||c.Text.Contains("Total",StringComparison.OrdinalIgnoreCase)))return Subtotal;
        if(cells.Count(c=>c.Text.Trim().Length>0)<=1&&cells.Count>1)return Group;
        if(firstOfPart)return Header;
        return Sample;
    }
}
public sealed record TemplateRow(string Group,string Part,int Index,string Role,IReadOnlyList<TemplateNode> Cells)
{
    public int Filled=>Cells.Count(c=>c.Text.Trim().Length>0);
    public string Summary=>string.Join(" / ",Cells.Select(c=>c.Text.Trim()).Where(t=>t.Length>0).Select(t=>t.Length>18?t[..18]+"…":t));
}
public static class TemplateRows
{
    // Explicitly cleared plain rows only. Empty, unresolved and structural rows retain their geometry.
    public static IReadOnlySet<string> Removed(TemplateStructure structure,TemplateMapping mapping)
    {
        var fields=mapping.Bindings.ToDictionary(b=>b.Key,b=>b.Field);
        return structure.Nodes.Where(n=>n.Group.Length>0).GroupBy(n=>n.Group)
            .Where(g=>!mapping.IsRepeat(g.Key)&&!structure.UnrepeatableRows.Contains(g.Key)&&g.All(n=>fields.GetValueOrDefault(n.Key)=="$clear"))
            .Select(g=>g.Key).ToHashSet();
    }
    public static IReadOnlyList<TemplateRow> Of(TemplateStructure structure,TemplateMapping mapping)
        =>Of(structure,"",mapping.RowRoles).Select(r=>mapping.IsRepeat(r.Group)?r with{Role=TemplateRoles.Loop}:r).ToArray();
    public static IReadOnlyList<TemplateRow> Of(TemplateStructure structure,string repeatGroup,IReadOnlyDictionary<string,string>? roles=null)
    {
        var rows=new List<TemplateRow>();var firstOf=new HashSet<string>();
        foreach(var group in structure.Nodes.Where(n=>n.Group.Length>0).GroupBy(n=>n.Group))
        {
            var at=group.Key.LastIndexOf("/row/",StringComparison.Ordinal);
            var head=at<0?group.Key:group.Key[..at];
            var number=at<0||!int.TryParse(group.Key[(at+5)..],System.Globalization.CultureInfo.InvariantCulture,out var n)?0:n;
            var isFirst=firstOf.Add(head);
            var named=roles is not null&&roles.TryGetValue(group.Key,out var chosen)?chosen:"";
            rows.Add(new TemplateRow(group.Key,head,number,group.Key==repeatGroup?TemplateRoles.Loop:named.Length>0?named:TemplateRoles.Suggest(group.ToList(),isFirst),group.ToList()));
        }
        return rows;
    }
    public static int ColumnOf(this IReadOnlyList<TemplateRow> rows,string key)=>rows.FirstOrDefault(r=>r.Cells.Any(c=>c.Key==key))?.Cells.ToList().FindIndex(c=>c.Key==key)+1??0;
}
public sealed class TemplateStructure
{
    // Grammar revision. Any change to node keys, covered parts or location text must raise CurrentParserRevision:
    // a mapping saved under another grammar can no longer address the same positions.
    public const int CurrentParserRevision=4;
    public const string ParserPrefix="openxml-structure-v";
    public static string CurrentParser=>ParserPrefix+CurrentParserRevision;
    public List<OfficeImageReference> Images {get;set;}=[];
    public Dictionary<string,string[]> SheetMerges {get;set;}=[];
    public List<TemplateNode> Nodes {get;set;}=[];
    public List<string> Blockers {get;set;}=[];
    public List<string> Notes {get;set;}=[];
    // Row groups holding drawings, nested tables, bookmarks or vertical merges: the fill engine cannot repeat those, so they must never become the detail row.
    public List<string> UnrepeatableRows {get;set;}=[];
    // Printable text column in twentieths of a point, so the wireframe can scale the stream instead of stretching it full width.
    public int ContentWidth {get;set;}
    // Page box and margins in twentieths of a point. Spreadsheets use the sheet's pageSetup/pageMargins.
    public int PageWidth {get;set;}
    public int PageHeight {get;set;}
    public int MarginTop {get;set;}
    public int MarginRight {get;set;}
    public int MarginBottom {get;set;}
    public int MarginLeft {get;set;}
    // The body part (word/document.xml or the first worksheet) and the spreadsheet print area when one is declared.
    public string MainPart {get;set;}="";
    public string PrintArea {get;set;}="";
    // Horizontal spreadsheet merges ("B2:F2"). Word merges arrive as Span on the top-left cell instead.
    public List<string> Merges {get;set;}=[];
    public string Parser {get;set;}=CurrentParser;
    public int ParserRevision=>Parser.StartsWith(ParserPrefix,StringComparison.Ordinal)&&int.TryParse(Parser.AsSpan(ParserPrefix.Length),out var revision)?revision:0;
    public bool HasLayout=>ParserRevision>=CurrentParserRevision&&(PageWidth>0||Nodes.Any(n=>n.Width>0||n.Height>0));
    public bool Spreadsheet=>MainPart.StartsWith("xl/",StringComparison.Ordinal);
}
public sealed class TemplateBinding
{
    public string Key {get;set;}="";
    public string Field {get;set;}="$review";
    public string Prefix {get;set;}="";
    public string Suffix {get;set;}="";
    public string Text {get;set;}="";
    public string Resolve(string original,IReadOnlyDictionary<string,string> values)=>Field switch
    {
        "$clear" or "$review"=>"", "$text"=>Text,
        _=>Prefix+(Field=="$keep"?original:values.GetValueOrDefault(Field,""))+Suffix
    };
    public decimal? Confidence {get;set;}
}
public sealed record TemplateLoop(string Source="all",string GroupName="")
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Label=>Source switch{"all"=>"全部明细","goods"=>"实物明细","service"=>"服务明细","group"=>GroupName.Length==0?"未分组":GroupName,_=>Source};
    public bool Matches(IReadOnlyDictionary<string,string> item)=>Source switch{"all"=>true,"goods" or "service"=>item.GetValueOrDefault("item.kind",ProductKinds.Goods)==Source,"group"=>item.GetValueOrDefault("item.group_name","")==GroupName,_=>false};
    public void Validate(){if(Source is not ("all" or "goods" or "service" or "group"))throw new RuleViolation("循环明细来源无效。");Rules.Length(GroupName,80);if(GroupName!=GroupName.Trim()||Source!="group"&&GroupName.Length>0)throw new RuleViolation("仅自定义分组来源可填写分组名称。");}
}
public sealed class TemplateMapping
{
    public List<TemplateBinding> Bindings {get;set;}=[];
    // Grammar the positions were proofread under. Generation re-parses the source, so a newer grammar must fail with a re-upload instruction instead of "reload".
    public string Parser {get;set;}="";
    // Legacy snapshots are resolved here; current edits persist RepeatRegions through SetLoops.
    public string RepeatGroup {get;set;}="";
    public Dictionary<string,string> RepeatGroups {get;set;}=[];
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<string,TemplateLoop> Loops=>RepeatRegions.Count>0?RepeatRegions:RepeatGroups.Count>0?RepeatGroups.ToDictionary(p=>p.Key,p=>new TemplateLoop(RepeatGroups.Count==1&&p.Value.Length==0?"all":"group",p.Value)):RepeatGroup.Length>0?new Dictionary<string,TemplateLoop>{{RepeatGroup,new()}}:new Dictionary<string,TemplateLoop>();
    public Dictionary<string,TemplateLoop> RepeatRegions {get;set;}=[];
    public void SetLoops(IReadOnlyDictionary<string,TemplateLoop> loops){RepeatRegions=new(loops);RepeatGroup="";RepeatGroups=[];}
    public void NormalizeLoops()=>SetLoops(Loops);
    public bool IsRepeat(string group)=>Loops.ContainsKey(group);
    public string? BindingProblem(TemplateNode node,string field)=>BindingProblem(node,field,IsRepeat(node.Group)?node.Group:"");
    public void ValidateLoops(TemplateStructure structure)
    {
        if(Loops.Count>20)throw new RuleViolation("模板最多支持 20 个明细分组。");
        foreach(var (row,name) in Loops)
        {
            if(row.Length==0||!structure.Nodes.Any(n=>n.Group==row))throw new RuleViolation("明细循环行不属于当前文档。");
            name.Validate();
        }
        if(Loops.Count>1&&Loops.Values.Any(l=>l.Source=="all"))throw new RuleViolation("全部明细不能与其他循环来源并用，会重复输出。");
        if(Loops.Values.Distinct().Count()!=Loops.Count)throw new RuleViolation("每个明细分组只能配置一条循环行。");
    }
    public Dictionary<string,string> RowRoles {get;set;}=[];
    public IReadOnlyList<TemplateField> MissingLoopFields(string kind,TemplateStructure structure,string row)
    {
        var keys=structure.Nodes.Where(n=>n.Group==row).Select(n=>n.Key).ToHashSet();
        return TemplateFields.MissingRequired(kind,Bindings.Where(b=>keys.Contains(b.Key)).Select(b=>b.Field)).Where(f=>f.Code.StartsWith("item.")).ToArray();
    }
    public static TemplateMapping Empty(TemplateStructure s)=>new(){Parser=s.Parser,Bindings=s.Nodes.Select(n=>new TemplateBinding{Key=n.Key}).ToList()};
    public IReadOnlyList<TemplateNode> Pending(TemplateStructure s)
    {
        var pending=Bindings.Where(b=>b.Field=="$review").Select(b=>b.Key).ToHashSet();
        return s.Nodes.Where(n=>pending.Contains(n.Key)&&(!string.IsNullOrWhiteSpace(n.Text)||n.Formula is not null)).ToList();
    }
    public static string? BindingProblem(TemplateNode node,string field,string repeat)
    {
        if(node.Formula is not null&&field=="$keep")return node.Location+"：公式不能作为固定样张值保留，请绑定业务字段或明确清除。";
        if(field.StartsWith("item.",StringComparison.Ordinal)&&(repeat.Length==0||node.Group!=repeat))return "明细字段须位于已配置的明细循环行。";
        if(repeat.Length>0&&node.Group==repeat&&!field.StartsWith('$')&&!field.StartsWith("item.",StringComparison.Ordinal))return "循环行不能包含单据表头或总额字段。";
        return null;
    }
    public static string Text(TemplateStructure structure,string key)=>structure.Nodes.Single(n=>n.Key==key).Text;
    public void Validate(string kind,TemplateStructure structure,bool complete)
    {
        var fields=TemplateFields.For(kind,true);var keys=structure.Nodes.Select(n=>n.Key).ToHashSet();
        if(Bindings.Count!=keys.Count||Bindings.Select(x=>x.Key).Distinct().Count()!=keys.Count||Bindings.Any(x=>!keys.Contains(x.Key)))throw new RuleViolation($"校对位置与当前原件不一致（校对时解析器 {(Parser.Length>0?Parser:"旧版")}，当前 {structure.Parser}）。请重新上传原件为新修订并重新校对；这不是刷新页面能解决的问题。");
        foreach(var b in Bindings)
        {
            if(b.Field is not ("$review" or "$keep" or "$clear" or "$text")&&!fields.Any(f=>f.Code==b.Field))throw new RuleViolation("包含此类单据不允许使用的字段。");
            Rules.Length(b.Prefix,80);Rules.Length(b.Suffix,80);Rules.Length(b.Text,4000);
            if(b.Field=="$text"&&string.IsNullOrWhiteSpace(b.Text))throw new RuleViolation("自定义固定文字不能为空，请填写文字或选择清除。");
            if(b.Confidence is <0 or >1)throw new RuleViolation("建议置信度无效。");
        }
        ValidateLoops(structure);
        var nodes=structure.Nodes.ToDictionary(n=>n.Key);
        foreach(var b in Bindings)if(BindingProblem(nodes[b.Key],b.Field) is {} problem)throw new RuleViolation(problem);
        foreach(var (group,role) in RowRoles)
            if(group.Length==0||!structure.Nodes.Any(n=>n.Group==group)||role is not (TemplateRoles.Header or TemplateRoles.Group or TemplateRoles.Subtotal or TemplateRoles.Sample))throw new RuleViolation("行角色或位置无效。");
        if(!complete)return;
        var problems=new List<string>();
        if(structure.Blockers.Count>0)problems.Add("原件包含暂不支持的结构："+string.Join("、",structure.Blockers)+"。");
        if(Loops.Keys.Any(structure.UnrepeatableRows.Contains))problems.Add("明细循环行含图片、嵌套表格、书签或纵向合并，请改用普通产品明细行。");
        var pending=Pending(structure).Count;
        if(pending>0)problems.Add($"有 {pending} 处内容待判断，请选择保留、业务字段或清除后再完成校对。");
        var missing=TemplateFields.MissingRequired(kind,Bindings.Select(b=>b.Field)).Select(f=>f.Label).ToArray();
        if(missing.Length>0)problems.Add("缺少必需字段："+string.Join("、",missing)+"。");
        if(Loops.Count==0)problems.Add("请选择产品明细所在的循环行。");
        foreach(var row in Loops.Keys)
        {
            var required=MissingLoopFields(kind,structure,row).Select(f=>f.Label).ToArray();
            if(required.Length>0)problems.Add($"循环行 {row} 缺少必需明细字段："+string.Join("、",required)+"。");
        }
        if(problems.Count>0)throw new RuleViolation(string.Join("",problems));
    }
}
public sealed class PrintTemplate
{
    public Guid Id {get;set;}
    public Guid CompanyId {get;set;}
    public string Name {get;set;}="";
    public string Kind {get;set;}="";
    public long Version {get;set;}
    public Guid RevisionId {get;set;}
    public int Revision {get;set;}
    public string State {get;set;}="uploaded";
    public string Filename {get;set;}="";
    public string Format {get;set;}="";
    public long Size {get;set;}
    public string Sha256 {get;set;}="";
    public string StructureJson {get;set;}="";
    public string MappingJson {get;set;}="";
    public Guid? MappingId {get;set;}
    public Guid? PublishedId {get;set;}
    public Guid? JobId {get;set;}
    public DateTime? Deadline {get;set;}
    public string ErrorCode {get;set;}="";
    public string ModelName {get;set;}="";
    public int? ModelRevision {get;set;}
    public int? PolicyRevision {get;set;}
}
public sealed record TemplateUpload(Guid Id,long Version,Guid Key,string Kind,string Name);
public sealed record TemplateFile(string Filename,string ContentType,byte[] Data,Guid FileId=default);
public static class TemplateStatus
{
    public static string Label(string value)=>value switch{"uploaded"=>"待整理","analyzing"=>"Agent 处理中","needs_review"=>"待校对","reviewed"=>"已校对 · 待试打","failed"=>"处理未完成",_=>"待整理"};
    public static string Error(string code)=>code switch{""=>"","cancelled"=>"已取消处理，可以重试。","timeout"=>"处理超时或服务重启中断，请重试。","credentials"=>"模型凭据无效，请联系模型管理员。","network"=>"暂时无法连接模型服务。","context"=>"文档结构超过当前模型的上下文预算，请简化原件或配置更大的模型窗口。","protocol"=>"模型未返回有效的字段建议，可重试或手工整理。","invalid_mapping"=>"字段建议未通过模板结构校验，未应用。可让小易协助或手动校对。","key_unavailable"=>"模型密钥无法解密，请联系管理员。",_=>"模型服务暂不可用，请稍后重试。"};
}
