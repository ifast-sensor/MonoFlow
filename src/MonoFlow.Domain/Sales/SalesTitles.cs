namespace MonoFlow.Domain;

public static class SalesTitles
{
    public static string Resolve(string? title,string customer,IEnumerable<SalesLine> lines)
        =>string.IsNullOrWhiteSpace(title)?Create(customer,lines):title.Trim();

    public static string Create(string customer,IEnumerable<SalesLine> lines)
    {
        var named=lines.Where(l=>!string.IsNullOrWhiteSpace(l.ProductName)).OrderBy(l=>l.Position).ToArray();
        var main=named.Any(l=>l.Kind==ProductKinds.Goods)?named.Where(l=>l.Kind==ProductKinds.Goods):named;
        var names=main.Select(l=>l.ProductName.Trim()).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        var product=names.Length==0?"":Shorten(names[0],40)+(names.Length>1?"等":"");
        return string.Join(" · ",new[]{Shorten(customer,40),product}.Where(s=>s.Length>0));
    }

    static string Shorten(string value,int length)
    {
        var text=string.Join(" ",value.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries));
        if(text.Length<=length)return text;
        var end=length-1;
        if(char.IsHighSurrogate(text[end-1]))end--;
        return text[..end]+"…";
    }
}
