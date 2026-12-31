using MonoFlow.Domain;
namespace MonoFlow.Application;
public interface ITemplateInspector
{
    TemplateStructure Inspect(string filename,byte[] bytes);
    DocumentPageImage ReadImage(string filename,byte[] bytes,int index)=>throw new RuleViolation("当前服务不支持模板图片读取。");
}
public sealed record TemplateAnalysisSnapshot(Guid JobId,Guid TemplateId,Guid RevisionId,Guid CompanyId,ModelConnection Connection,AgentRuntimePolicy Policy,string Kind,TemplateStructure Structure);
public sealed record TemplateAnalysisResult(TemplateMapping? Mapping,string ErrorCode="");
public sealed record TemplateUsage(int OutputCount,bool Published);
public sealed record TemplateDeletion(Guid Id,long Version,string Name,int OutputCount);
public sealed record TemplatePatchBinding(string Key,string Field,string Prefix,string Suffix,string Text="");
public sealed record TemplatePatch(string? RepeatGroup,Dictionary<string,string>? RowRoles,IReadOnlyList<TemplatePatchBinding> Bindings,IReadOnlyList<string> ClearRows,string Reason,Guid? RevisionId=null,long? Version=null) { public Dictionary<string,string>? RepeatGroups{get;init;} public Dictionary<string,TemplateLoop>? RepeatRegions{get;init;} }
public sealed record TemplatePatchProposal(Guid Id,Guid CompanyId,Guid ConversationId,Guid TurnId,Guid TemplateId,string PatchJson,DateTime CreatedAt,DateTime? AppliedAt);
public sealed record TemplatePatchImpact(int Bound,int Kept,int Cleared,int ClearedRows,int Pending);
public static class TemplatePatchRules
{
    public static string? Invalid(TemplatePatch patch,TemplateStructure structure,string kind,string currentRepeat,TemplateMapping? current=null)
    {
        var nodes=structure.Nodes.ToDictionary(n=>n.Key);var groups=structure.Nodes.Where(n=>n.Group.Length>0).Select(n=>n.Group).ToHashSet();
        var fields=TemplateFields.For(kind,true).Select(f=>f.Code).Concat(["$review","$keep","$clear","$text"]).ToHashSet();
        var effective=current is null?new TemplateMapping{RepeatGroup=currentRepeat}:System.Text.Json.JsonSerializer.Deserialize<TemplateMapping>(System.Text.Json.JsonSerializer.Serialize(current))!;
        SetLoops(effective,patch);
        try{effective.ValidateLoops(structure);}catch(RuleViolation ex){return ex.Message;}
        if(patch.RepeatGroup is not null&&patch.RepeatGroup.Length>0&&!groups.Contains(patch.RepeatGroup))return "循环行不存在。";
        if(patch.RowRoles is not null)foreach(var (group,role) in patch.RowRoles)
        {
            if(!groups.Contains(group))return "行角色指向不存在的行。";
            if(role is not ("header" or "group" or "subtotal" or "sample"))return "行角色无效。";
        }
        if(patch.Bindings.Select(b=>b.Key).Distinct().Count()!=patch.Bindings.Count)return "字段位置重复。";
        foreach(var binding in patch.Bindings)
        {
            if(!nodes.TryGetValue(binding.Key,out var node))return "字段位置不存在。";
            if(!fields.Contains(binding.Field))return "业务字段无效。";
            if(effective.BindingProblem(node,binding.Field) is {} problem)return problem;
            if(binding.Text.Length>4000||binding.Field=="$text"&&string.IsNullOrWhiteSpace(binding.Text))return "自定义固定文字应为 1～4000 字。";
            if(binding.Prefix.Length>80||binding.Suffix.Length>80)return "前后缀过长。";
        }
        if(patch.ClearRows.Any(group=>!groups.Contains(group)))return "清除行不存在。";
        if(current is not null)
        {
            try{Merge(current,patch,structure).Validate(kind,structure,false);}
            catch(RuleViolation ex){return ex.Message;}
        }
        return null;
    }
    public static TemplateMapping Apply(TemplatePatch patch,TemplateStructure structure,string kind,TemplateMapping current)
    {
        if(Invalid(patch,structure,kind,current.RepeatGroup,current) is {} problem)throw new RuleViolation(problem);
        return Merge(current,patch,structure);
    }
    public static TemplatePatchImpact Impact(TemplatePatch patch,TemplateStructure structure,string kind,TemplateMapping current)
    {
        var after=Apply(patch,structure,kind,current);
        var changed=patch.Bindings.Select(b=>b.Key).Concat(structure.Nodes.Where(n=>patch.ClearRows.Contains(n.Group)).Select(n=>n.Key)).ToHashSet();
        var bindings=after.Bindings.Where(b=>changed.Contains(b.Key)).ToArray();
        return new(bindings.Count(b=>!b.Field.StartsWith('$')),bindings.Count(b=>b.Field is "$keep" or "$text"),bindings.Count(b=>b.Field=="$clear"),patch.ClearRows.Distinct().Count(),after.Pending(structure).Count);
    }
    static void SetLoops(TemplateMapping mapping,TemplatePatch patch)
    {
        if(patch.RepeatRegions is not null)mapping.SetLoops(patch.RepeatRegions);
        else if(patch.RepeatGroups is not null){mapping.RepeatRegions=[];mapping.RepeatGroups=new(patch.RepeatGroups);mapping.RepeatGroup="";}
        else if(patch.RepeatGroup is not null){mapping.RepeatGroup=patch.RepeatGroup;mapping.RepeatGroups=[];mapping.RepeatRegions=[];}
        mapping.NormalizeLoops();
    }
    static TemplateMapping Merge(TemplateMapping current,TemplatePatch patch,TemplateStructure structure)
    {
        var mapping=System.Text.Json.JsonSerializer.Deserialize<TemplateMapping>(System.Text.Json.JsonSerializer.Serialize(current))!;
        SetLoops(mapping,patch);
        if(patch.RowRoles is not null)foreach(var pair in patch.RowRoles)mapping.RowRoles[pair.Key]=pair.Value;
        foreach(var change in patch.Bindings)
        {
            var binding=mapping.Bindings.Single(b=>b.Key==change.Key);
            var text=change.Field=="$text"?change.Text:"";
            if(binding.Field==change.Field&&binding.Text==text&&binding.Prefix==change.Prefix&&binding.Suffix==change.Suffix)continue;
            binding.Text=text;binding.Field=change.Field;binding.Prefix=change.Prefix;binding.Suffix=change.Suffix;binding.Confidence=null;
        }
        var cleared=structure.Nodes.Where(n=>patch.ClearRows.Contains(n.Group)).Select(n=>n.Key).ToHashSet();
        foreach(var binding in mapping.Bindings.Where(b=>cleared.Contains(b.Key))){binding.Text="";binding.Field="$clear";binding.Prefix="";binding.Suffix="";}
        return mapping;
    }
}
public interface ITemplateAnalyzer
{
    Task<TemplateAnalysisResult> AnalyzeAsync(TemplateAnalysisSnapshot snapshot,CancellationToken cancellationToken);
}
public partial interface IWorkspace
{
    Task<IReadOnlyList<PrintTemplate>> TemplatesAsync(Guid company,string kind);
    Task<PageResult<PrintTemplate>> TemplatesPageAsync(Guid company,string kind,ListQuery query);
    Task<PrintTemplate?> TemplateAsync(Guid company,Guid id,Guid? revisionId=null);
    Task<IReadOnlyList<PrintTemplate>> TemplateRevisionsAsync(Guid company,Guid id);
    Task<TemplateFile?> TemplateFileAsync(Guid company,Guid revisionId,bool contents=true);
    Task RenameTemplateAsync(Actor actor,PrintTemplate template,string name);
    Task<TemplateUsage> TemplateUsageAsync(Guid company,Guid id);
    Task DeleteTemplateAsync(Actor actor,PrintTemplate template,bool preserveHistory);
    Task AddTemplateRevisionAsync(Actor actor,TemplateUpload command,Guid revisionId,string filename,byte[] bytes,string structure,string sha256);
    Task UpgradeTemplateStructureAsync(Actor actor,Guid revisionId,string structure);
    Task SaveTemplateMappingAsync(Actor actor,PrintTemplate template,string mapping,bool complete);
    Task<Guid> AddTemplatePatchAsync(Actor actor,Guid conversation,Guid turn,Guid template,string patch);
    Task<IReadOnlyList<TemplatePatchProposal>> TemplatePatchesAsync(Actor actor,Guid conversation);
    Task MarkTemplatePatchAppliedAsync(Actor actor,Guid id);
    Task StartTemplateAnalysisAsync(Actor actor,PrintTemplate template,TemplateAnalysisSnapshot snapshot);
    Task<bool> FinishTemplateAnalysisAsync(Actor actor,TemplateAnalysisSnapshot snapshot,TemplateAnalysisResult result);
    Task RecoverTemplateAnalysisAsync(Actor actor,Guid id);
}
