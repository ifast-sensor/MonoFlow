using MonoFlow.Domain;
namespace MonoFlow.Application;

// One factual contract for full analysis and conversational patches; no prescribed tool sequence.
public static class TemplateReadContext
{
    public const string RepeatGroupsDescription="完整的物理循环行 key 到明细来源的映射，每个区域一条循环行。source=all 全部明细；goods 实物；service 服务；group 按单据 groupName 精确匹配（groupName 仅此时填写）。类型与产品分类、模板标题独立，不需要为实物/服务分区填写同名分组。all 不可与其他来源并用；每条业务明细必须且只能匹配一条循环行，遗漏或重复会阻止生成。固定分组标题输出一次，后续内容随明细展开顺延。试打按来源构造虚构明细；不支持分组小计不限制分区循环。";
    public static object RepeatRegionsSchema()=>new{type="object",maxProperties=20,description=RepeatGroupsDescription,additionalProperties=new{type="object",additionalProperties=false,properties=new{source=new{type="string",@enum=new[]{"all","goods","service","group"}},groupName=new{type="string",maxLength=80}},required=new[]{"source","groupName"}}};
    public const string RowRolesDescription="物理行 key 到原件结构角色的映射：header 表头、group 分组标题、subtotal 小计、sample 旧样张行。角色不配置循环、不绑定字段，也不清除内容；分组标题与其明细循环行是不同的物理行，循环由 repeatRegions 单独配置。";
    public static object Create(string kind,TemplateStructure structure,TemplateMapping mapping)
    {
        var bindings=mapping.Bindings.ToDictionary(b=>b.Key);
        return new{
            kind,commercialConvention=kind=="quotation"?"默认含税报价：普通单价列建议绑定 item.gross_unit_price，表头明确含税单价；只有明确未税列使用 item.unit_price。合计标题用 quotation.total_label，金额用 quotation.total；不是金额大写。报价标题用 quotation.title，不沿用样张标题。旧模板修正须预览、保存、试打后发布。":null,repeatGroup=mapping.RepeatGroup,repeatRegions=mapping.Loops,
            renderingCapabilities=new{
                explicitFields="原件支持 {{字段代码}}，每个段落或单元格一个字段，可带短前后缀；导入时自动形成已有绑定和明细循环，无需重新猜测。已绑定位置直接复用，仍须完成校对、试打和发布。",
                maxRepeatGroups=20,groupedItems=true,groupSubtotals=false,
                rowRolesMeaning=RowRolesDescription,
                repeatMeaning=RepeatGroupsDescription,
                legacyRepeatGroup="repeatGroup 仅兼容旧的全部明细单循环；新配置使用 repeatRegions。"
            },
            fields=TemplateFields.For(kind).Select(f=>new{code=f.Code,label=f.Label,description=f.Description,required=f.Required,requiredAlternative=f.RequiredAlternative}),
            requiredGroups=TemplateFields.For(kind).Where(f=>f.Required).Select(RequiredGroup),
            bindingKinds=new{keep="$keep",literal="$text",literalContract="Explicit replacement text (1–4000 characters), not a field expression. Does not change the source file. Only use requested or verified wording.",clear="$clear",unresolved="$review"},
            nodeMeaning="text 是原件文字，group 是物理行 key（不是业务分组名称）；field、prefix、suffix、replacementText 是当前校对绑定。未设置的字段为 $review；当前绑定和行角色均可修正，原件文字不代表当前输出。",
            nodeDefaults=new{span=1,covered=false,bold=false,formula=(string?)null,formulaType="",formulaReference="",formulaGroup="",role="",prefix="",suffix="",replacementText=""},
            nodes=structure.Nodes.Select(n=>Node(n,bindings.GetValueOrDefault(n.Key),mapping.RowRoles.GetValueOrDefault(n.Group,""))),
            rowRoles=mapping.RowRoles,merges=structure.SheetMerges,images=structure.Images,
            unrepeatableRows=structure.UnrepeatableRows,blockers=structure.Blockers,notes=structure.Notes,
            diagnostics=TemplateReviewDiagnostics.Inspect(kind,structure,mapping),
            missingRequiredFields=TemplateFields.MissingRequired(kind,mapping.Bindings.Select(b=>b.Field)).Select(f=>f.Label),
            formulaPolicy="公式表达式用于理解用途；text 是文件已有缓存值，可能过期。用途不确定或无对应字段时可保持 $review；完成校对前需绑定业务字段或明确清除，缺少字段本身不授权清除。不保留或执行原公式。",
            imagePolicy="图片清单只描述位置，未识别图像内容，不能据此推断图片中的文字。固定图片保留，试打时核对是否含旧样张信息。",
            completionMeaning="完成字段校对确认当前预览；确定的固定内容和绑定无需逐项确认。待判断内容、缺少必需字段和无效循环仍须解决。"
        };
    }
    static object RequiredGroup(TemplateField f)=>new{label=f.Label,anyOf=f.RequiredAlternative is null?new[]{f.Code}:new[]{f.Code,f.RequiredAlternative}};
    public static object ReviewState(string kind,TemplateStructure structure,TemplateMapping mapping)=>new
    {
        hasRepeatGroup=mapping.Loops.Count>0,
        repeatRegions=mapping.Loops.Select(l=>new{row=l.Key,source=l.Value.Source,groupName=l.Value.GroupName,missingFields=mapping.MissingLoopFields(kind,structure,l.Key).Select(RequiredGroup)}),
        missingRequiredGroups=TemplateFields.MissingRequired(kind,mapping.Bindings.Select(b=>b.Field)).Select(RequiredGroup),
        unresolved=mapping.Pending(structure).Select(n=>new{key=n.Key,location=n.Location}),
        diagnostics=TemplateReviewDiagnostics.Inspect(kind,structure,mapping),
        fixedContentCount=mapping.Bindings.Count(b=>b.Field is "$keep" or "$text")
    };
    static Dictionary<string,object?> Node(TemplateNode n,TemplateBinding? binding,string role)
    {
        var result=new Dictionary<string,object?>{{"key",n.Key},{"location",n.Location},{"text",n.Text},{"region",n.Region},{"group",n.Group},{"column",n.Column},{"field",binding?.Field??"$review"}};
        if(binding is not null)
        {
            if(binding.Prefix.Length>0)result["prefix"]=binding.Prefix;
            if(binding.Suffix.Length>0)result["suffix"]=binding.Suffix;
            if(binding.Text.Length>0)result["replacementText"]=binding.Text;
        }
        if(n.Span!=1)result["span"]=n.Span;
        if(n.Covered)result["covered"]=true;
        if(n.Bold)result["bold"]=true;
        if(n.Formula is not null)result["formula"]=n.Formula;
        if(n.FormulaType.Length>0)result["formulaType"]=n.FormulaType;
        if(n.FormulaReference.Length>0)result["formulaReference"]=n.FormulaReference;
        if(n.FormulaGroup.Length>0)result["formulaGroup"]=n.FormulaGroup;
        if(role.Length>0)result["role"]=role;
        return result;
    }
}
