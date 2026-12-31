using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed class OrderTitleTests
{
    [Fact] public void Fallback_prefers_goods_deduplicates_names_and_marks_multiple_products()
    {
        SalesLine[] lines=[new(){Position=1,Kind="service",ProductName="校准服务"},new(){Position=2,ProductName="超声主机"},new(){Position=3,ProductName="超声主机"}];
        Assert.Equal("客户甲 · 超声主机",SalesTitles.Create("客户甲",lines));
        Assert.Equal("合同项目名称",SalesTitles.Resolve("合同项目名称","客户甲",lines));
        Assert.Equal("客户甲 · 超声主机等",SalesTitles.Create("客户甲",lines.Append(new(){Position=4,ProductName="探头"})));
        Assert.Equal("客户甲 · 校准服务",SalesTitles.Create("客户甲",lines.Take(1)));
        Assert.Equal("客户甲",SalesTitles.Create("客户甲",[]));
    }

    [Fact] public void Fallback_is_short_single_line_and_never_changes_saved_title()
    {
        var document=new SalesDocument{CustomerName="客户\n甲",Lines=[new(){ProductName="超声\t主机"}]};
        Assert.Equal("客户 甲 · 超声 主机",document.DisplayTitle);Assert.Equal("",document.Title);
        var longName=string.Concat(Enumerable.Repeat("😀",100));
        var title=SalesTitles.Create(longName,[new(){ProductName=longName}]);
        Assert.True(title.Length<=120);Assert.DoesNotContain("�",System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(title)));
    }
}
