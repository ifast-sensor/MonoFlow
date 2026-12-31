using System.Globalization;
namespace MonoFlow.Domain;

public static class QuotationPrint
{
    public static string Title(string business)=>business.EndsWith("报价单",StringComparison.Ordinal)?business:business.EndsWith("报价",StringComparison.Ordinal)?business+"单":business+"报价单";
    public static string TotalLabel(IEnumerable<SalesLine> lines)=>lines.Any(l=>l.DiscountPercent>0||l.AllocatedDiscount>0)?"优惠后含税合计":"含税合计";
    public static string TaxBasis(IEnumerable<SalesLine> lines)
    {
        var rates=lines.Select(l=>l.TaxRate).Distinct().ToArray();
        return rates.Length==1&&rates[0] is decimal rate
            ?"币种：人民币；金额含"+rate.ToString("0.##",CultureInfo.InvariantCulture)+"%增值税"
            :"币种：人民币；金额含税，各行税率以明细为准";
    }

    // An explicit, reviewable edit to the mapping, never a transformation of published files.
    // Only exact standalone labels are changed; arbitrary template prose remains for review.
    public static void ApplyInclusiveFormat(TemplateStructure structure,TemplateMapping mapping)
    {
        if(!mapping.Bindings.Any(b=>b.Field=="quotation.title")){
            var headings=structure.Nodes.TakeWhile(n=>!mapping.IsRepeat(n.Group)).Where(n=>n.Text.Trim().Length>6&&(n.Text.Trim().EndsWith("报价",StringComparison.Ordinal)||n.Text.Trim().EndsWith("报价单",StringComparison.Ordinal))&&mapping.Bindings.Any(b=>b.Key==n.Key&&b.Field=="$keep")).ToArray();
            if(headings.Length==1){var heading=mapping.Bindings.Single(b=>b.Key==headings[0].Key);heading.Field="quotation.title";heading.Prefix=heading.Suffix="";}
        }
        foreach(var binding in mapping.Bindings)
        {
            var node=structure.Nodes.Single(n=>n.Key==binding.Key);
            if(binding.Field=="item.unit_price")binding.Field="item.gross_unit_price";
            if(binding.Field=="quotation.total")
            {
                binding.Prefix="";binding.Suffix="";
            }
            if(binding.Field is not ("$keep" or "$text"))continue;
            var text=(binding.Field=="$text"?binding.Text:node.Text).Trim();
            var replacement=text switch{
                "单价" or "未税单价" or "单价（未税）" or "单价(未税)"=>"含税单价",
                "价格小计" or "价税合计" or "金额小计"=>"含税金额",
                _=>null
            };
            if(replacement is not null){binding.Field="$text";binding.Text=replacement;binding.Prefix=binding.Suffix="";}
            else if(text is "优惠后总价" or "优惠后总价：" or "含税合计" or "总价" or "合计"
                ||text.StartsWith("优惠后总价：",StringComparison.Ordinal)&&text.EndsWith("人民币：",StringComparison.Ordinal))
            {binding.Field="quotation.total_label";binding.Prefix="";binding.Suffix="：";}
        }
    }
}
