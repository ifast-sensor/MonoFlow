using System.Text.RegularExpressions;
namespace MonoFlow.Domain;

public sealed record TemplateReviewIssue(string Code,IReadOnlyList<string> Keys,string Message,params string[] Arguments);

// Factual review warnings, not semantic classification or mandatory workflow rules.
public static class TemplateReviewDiagnostics
{
    public static IReadOnlyList<TemplateReviewIssue> Inspect(string kind,TemplateStructure structure,TemplateMapping mapping)
    {
        var issues=new List<TemplateReviewIssue>();var fields=TemplateFields.For(kind,true).Select(f=>f.Code).ToHashSet(StringComparer.Ordinal);
        var bindings=mapping.Bindings.ToDictionary(b=>b.Key);var nodes=structure.Nodes.ToDictionary(n=>n.Key);
        foreach(var b in mapping.Bindings.Where(b=>b.Field!="$review"&&b.Field!="$clear"))
        {
            var literal=b.Field=="$text"?b.Text:b.Prefix+(b.Field=="$keep"?nodes.GetValueOrDefault(b.Key)?.Text:"")+b.Suffix;
            var references=Regex.Matches(literal,@"\{\{?\s*([a-z][a-z0-9_]*(?:\.[a-z][a-z0-9_]*)+)\s*\}\}?")
                .Select(m=>m.Groups[1].Value).Where(fields.Contains).Distinct().ToArray();
            if(references.Length>0)issues.Add(new("literal_field_reference",[b.Key],"固定文字中的 {0} 将原样打印，不会替换成业务值；如需动态值，请选择对应字段并用前后缀保留说明文字。",string.Join("、",references)));
        }
        var rows=TemplateRows.Of(structure,"",mapping.RowRoles);
        for(var i=0;i<rows.Count;i++)
        {
            var heading=rows[i];if(mapping.RowRoles.GetValueOrDefault(heading.Group)!=TemplateRoles.Group)continue;
            var section=rows.Skip(i+1).TakeWhile(r=>r.Part==heading.Part&&mapping.RowRoles.GetValueOrDefault(r.Group)!=TemplateRoles.Group).ToArray();
            var samples=section.Where(r=>mapping.RowRoles.GetValueOrDefault(r.Group)==TemplateRoles.Sample).ToArray();
            if(samples.Length==0||section.Any(r=>mapping.IsRepeat(r.Group)))continue;
            var cleared=samples.Count(r=>r.Cells.All(n=>bindings.GetValueOrDefault(n.Key)?.Field=="$clear"));
            issues.Add(new("group_without_repeat",[heading.Cells[0].Key,..samples.SelectMany(r=>r.Cells.Select(n=>n.Key))],"此分组下有 {0} 行标为旧样张，但未配置循环行，其中 {1} 行将清空；请核对是否遗漏独立的明细区域。",samples.Length.ToString(),cleared.ToString()));
        }
        return issues;
    }
}
