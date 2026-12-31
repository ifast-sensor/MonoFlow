using System.Text.RegularExpressions;
namespace MonoFlow.Domain;

/// <summary>显式字段模板直接复用普通绑定；只识别字段，不执行文档里的指令或表达式。</summary>
public static class TemplatePlaceholders
{
    static readonly Regex Marker=new(@"\{\{([^{}]+)\}\}",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));
    public static TemplateMapping? Read(string kind,TemplateStructure structure)
    {
        if(!structure.Nodes.Any(n=>n.Text.Contains("{{",StringComparison.Ordinal)))return null;
        var allowed=TemplateFields.For(kind).Select(f=>f.Code).ToHashSet(StringComparer.Ordinal);
        var mapping=TemplateMapping.Empty(structure);
        var loops=new Dictionary<string,TemplateLoop>();
        foreach(var node in structure.Nodes)
        {
            var binding=mapping.Bindings.Single(b=>b.Key==node.Key);
            var matches=Marker.Matches(node.Text);
            if(matches.Count==0)
            {
                if(node.Text.Contains("{{",StringComparison.Ordinal)||node.Text.Contains("}}",StringComparison.Ordinal))throw new RuleViolation(node.Location+"：字段标记不完整。");
                binding.Field=node.Formula is null?"$keep":"$review";
                continue;
            }
            if(matches.Count!=1)throw new RuleViolation(node.Location+"：每个段落或单元格只放一个字段标记，请分段或分格。");
            var match=matches[0];var field=match.Groups[1].Value.Trim();
            if(!allowed.Contains(field))throw new RuleViolation(node.Location+"：此类单据没有字段 "+field+"，请核对模板字段表。");
            binding.Field=field;binding.Prefix=node.Text[..match.Index];binding.Suffix=node.Text[(match.Index+match.Length)..];binding.Confidence=1;
            if(binding.Prefix.Contains('{')||binding.Suffix.Contains('}'))throw new RuleViolation(node.Location+"：字段标记不完整。");
            if(field.StartsWith("item.",StringComparison.Ordinal))
            {
                if(node.Group.Length==0)throw new RuleViolation(node.Location+"：明细字段须放在普通表格行。");
                loops.TryAdd(node.Group,new());
            }
        }
        mapping.SetLoops(loops);
        // 明细前一行只有固定标题时，复用打印器已有的跨页表头重复能力。
        var rows=TemplateRows.Of(structure,mapping);
        foreach(var row in rows.Where(r=>mapping.IsRepeat(r.Group)))
        {
            var previous=rows.LastOrDefault(r=>r.Part==row.Part&&r.Index==row.Index-1);
            if(previous is not null&&previous.Cells.All(n=>mapping.Bindings.Single(b=>b.Key==n.Key).Field=="$keep"))mapping.RowRoles[previous.Group]=TemplateRoles.Header;
        }
        mapping.Validate(kind,structure,false);
        return mapping;
    }
}
