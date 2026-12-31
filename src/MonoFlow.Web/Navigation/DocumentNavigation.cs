namespace MonoFlow.Web;

// Return destinations are bookmarkable local business views, never arbitrary redirect URLs.
public static class DocumentNavigation
{
    public static string WithView(string path, Guid view)
    {
        var uri = new Uri(new Uri("https://workspace.local/"), path.TrimStart('/'));
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
        query["view"] = view.ToString("D");
        return uri.AbsolutePath.TrimStart('/') + Microsoft.AspNetCore.Http.QueryString.Create(query.Select(pair => new KeyValuePair<string,string?>(pair.Key,pair.Value.ToString())));
    }
    public static string? LocalReturn(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 4096 || value.Any(char.IsControl) || value.Contains('\\') || value.StartsWith("//")) return null;
        var path = value.TrimStart('/');
        if (!Uri.TryCreate(new Uri("https://workspace.local/"), path, out var uri) || uri.Host != "workspace.local" || uri.Scheme != "https" || uri.Port != 443 || uri.UserInfo.Length > 0) return null;
        var parts = uri.AbsolutePath.Trim('/').Split('/');
        if (parts.Length == 0 || !new[] { "customers", "orders", "quotations", "contracts", "shipments", "loans" }.Contains(parts[0])) return null;
        if (parts.Length > 1 && parts[1] != "new" && !Guid.TryParse(parts[1], out _)) return null;
        if (parts.Length > 3 || parts.Length == 3 && !(parts[0] == "customers" && parts[2] is "profile" or "activities" or "collaboration")) return null;
        return uri.PathAndQuery.TrimStart('/');
    }

    public static string Link(string destination, string? origin)
    {
        var local = LocalReturn(origin);
        return local is null ? destination : destination + (destination.Contains('?') ? "&" : "?") + "returnTo=" + Uri.EscapeDataString(local);
    }

    public static string FilterScope(string? status, string? delivery = null) =>
        (status is null ? "" : ":status:" + status) + (delivery is null ? "" : ":delivery:" + delivery);

    public static string ReturnLabel(string? origin, string fallback)
    {
        var local = LocalReturn(origin);
        if (local is null) return fallback;
        var parts = local.Split('?')[0].Split('/');
        if (parts[0] == "customers") return "返回客户";
        if (parts.Length == 1) return "返回列表";
        return parts[0] switch { "orders" => "返回订单", "quotations" => "返回报价", "contracts" => "返回合同", "shipments" => "返回发货单", "loans" => "返回租借", _ => "返回上页" };
    }
}
