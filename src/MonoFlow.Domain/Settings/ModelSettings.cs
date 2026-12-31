using System.Text.Json;
namespace MonoFlow.Domain;

public static class ModelApi
{
    public const string Chat = "chat_completions", Responses = "responses", Messages = "messages";
    public static IReadOnlyList<string> ReasoningEfforts(string api) => api == Messages
        ? ["", "none", "low", "medium", "high", "xhigh", "max"]
        : ["", "none", "minimal", "low", "medium", "high", "xhigh", "max"];
    public static string DefaultWebTools(string api) => api == Messages
        ? "[{\"type\":\"web_search_20250305\",\"name\":\"web_search\",\"max_uses\":5}]"
        : "[{\"type\":\"web_search\"}]";
    public const string BailianWebTools = "[{\"type\":\"web_search\"},{\"type\":\"web_extractor\"}]";
    public static JsonElement WebTools(string api, string json)
    {
        if (string.IsNullOrWhiteSpace(json)) json = DefaultWebTools(api);
        if (json.Length > 8192) throw new RuleViolation("联网工具配置过长。");
        try
        {
            using var document = JsonDocument.Parse(json, new() { MaxDepth = 8 });
            var tools = document.RootElement;
            if (tools.ValueKind != JsonValueKind.Array || tools.GetArrayLength() is < 1 or > 4) throw new RuleViolation("联网工具配置须为包含 1–4 项的 JSON 数组。");
            var types = new HashSet<string>();
            foreach (var tool in tools.EnumerateArray())
            {
                if (tool.ValueKind != JsonValueKind.Object || !tool.TryGetProperty("type", out var value) || value.ValueKind != JsonValueKind.String) throw new RuleViolation("联网工具须填写 type。");
                var type = value.GetString()!;
                bool Versioned(string prefix) => type.StartsWith(prefix, StringComparison.Ordinal) && type.Length == prefix.Length + 8 && type[prefix.Length..].All(char.IsAsciiDigit);
                var valid = api == Responses ? type is "web_search" or "web_search_preview" or "web_extractor" : api == Messages && (Versioned("web_search_") || Versioned("web_fetch_"));
                if (!valid || !types.Add(type)) throw new RuleViolation("联网工具类型与接口不匹配或重复。");
                if (api == Messages && (!tool.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String || name.GetString() != (type.StartsWith("web_search_", StringComparison.Ordinal) ? "web_search" : "web_fetch"))) throw new RuleViolation("Messages 联网工具须填写对应的 name：web_search 或 web_fetch。");
            }
            if (types.Contains("web_extractor") && !types.Contains("web_search")) throw new RuleViolation("网页抓取须同时配置 web_search。");
            return tools.Clone();
        }
        catch (JsonException) { throw new RuleViolation("联网工具配置不是有效 JSON。"); }
    }
    public static bool HasWebRead(string api, string json) => api == Responses || api == Messages && WebTools(api,json).EnumerateArray().Any(t => t.GetProperty("name").GetString() == "web_fetch");
    public static void Validate(string api, bool web, string json)
    {
        if (api is not (Chat or Responses or Messages)) throw new RuleViolation("模型接口类型无效。");
        if (web && api == Chat) throw new RuleViolation("请先选择支持原生联网的接口类型。");
        if (web || !string.IsNullOrWhiteSpace(json)) _ = WebTools(api,json);
    }
}

public sealed class ModelEndpoint
{
    public Guid Id { get; set; }
    public long Version { get; set; }
    public Guid VersionId { get; set; }
    public int Revision { get; set; }
    public string Name { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string Model { get; set; } = "";
    public int ContextWindow { get; set; } = 128000;
    public string ReasoningEffort { get; set; } = "";
    public bool Tools { get; set; } = true;
    public bool Images { get; set; }
    public string ApiFormat { get; set; } = ModelApi.Chat;
    public bool WebEnabled { get; set; }
    public string WebToolsJson { get; set; } = "";
    public bool HasKey { get; set; }
    public Guid? ActiveVersionId { get; set; }
    public int? ActiveRevision { get; set; }
    public string? ActiveName { get; set; }
    public string? ActiveModel { get; set; }
    public string? ActiveBaseUrl { get; set; }
    public string? ActiveApiFormat { get; set; }
    public bool? ActiveWebEnabled { get; set; }
    public int? ActiveContextWindow { get; set; }
    public string? ActiveReasoningEffort { get; set; }
    public ModelCapabilityTest? LastTest { get; set; }
}
public sealed class ModelEndpointEdit
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public long Version { get; set; }
    public string Name { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string Model { get; set; } = "";
    public int ContextWindow { get; set; } = 128000;
    public string ReasoningEffort { get; set; } = "";
    public bool Tools { get; set; } = true;
    public bool Images { get; set; }
    public string ApiFormat { get; set; } = ModelApi.Chat;
    public bool WebEnabled { get; set; }
    public string WebToolsJson { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public void Validate()
    {
        ApiKey = ApiKey.Trim();
        Name = Rules.Required(Name, "端点名称", 80); Model = Rules.Required(Model, "模型标识", 200);
        BaseUrl = NormalizeUrl(BaseUrl);
        WebToolsJson = WebToolsJson.Trim();
        ModelApi.Validate(ApiFormat, WebEnabled, WebToolsJson);
        ReasoningEffort = ReasoningEffort.Trim().ToLowerInvariant();
        if (!ModelApi.ReasoningEfforts(ApiFormat).Contains(ReasoningEffort)) throw new RuleViolation("思考强度无效，请重新选择。");
        if (Id == Guid.Empty || ContextWindow is < 1024 or > 2000000) throw new RuleViolation("上下文窗口须为 1024–2000000 Token。");
        if (ApiKey.Length > 4096 || ApiKey.Any(char.IsControl) || Model.Any(char.IsControl)) throw new RuleViolation("密钥或模型标识格式无效。");
    }
    public static string NormalizeUrl(string input)
    {
        if (!Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.HostNameType == UriHostNameType.Unknown)
            throw new RuleViolation("请输入 HTTP / HTTPS 基础地址，不含账号、查询参数或片段，例如 https://llm.example.com/v1。");
        foreach (var suffix in new[] { "/chat/completions", "/responses", "/messages" })
            if (uri.AbsolutePath.TrimEnd('/').EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) { uri = new UriBuilder(uri) { Path = uri.AbsolutePath.TrimEnd('/')[..^suffix.Length] }.Uri; break; }
        if (uri.AbsoluteUri.Length > 500) throw new RuleViolation("基础地址过长。");
        return uri.AbsoluteUri.TrimEnd('/');
    }
}
public sealed class ModelCapabilityTest
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid VersionId { get; set; }
    public bool TextPassed { get; set; }
    public bool? ToolsPassed { get; set; }
    public bool? ImagesPassed { get; set; }
    public bool? WebSearchPassed { get; set; }
    public bool? WebReadPassed { get; set; }
    public string ErrorCode { get; set; } = "";
    public long DurationMs { get; set; }
    public DateTime TestedAt { get; set; }
    public bool Passed => TextPassed && ToolsPassed != false && ImagesPassed != false && WebSearchPassed != false && WebReadPassed != false && ErrorCode.Length == 0;
    public string Summary => ErrorCode switch
    {
        "" => "所声明能力测试通过", "credentials" => "凭据无效或无权调用模型", "rate_limit" => "提供方限流，请稍后重试",
        "timeout" => "测试超时，请检查服务后重试", "cancelled" => "测试已取消", "network" => "无法连接模型服务",
        "key_unavailable" => "无法解密密钥，请检查密钥目录或重新填写", "protocol" => "响应格式不符合兼容协议",
        "tools" => "未返回有效的只读工具调用", "images" => "图片能力探测未通过", "text" => "文本响应探测未通过",
        "parameters" => "模型服务不接受当前请求参数，请检查模型兼容性。",
        "web_search" => "未取得实际联网搜索记录和来源，请检查模型或端点是否支持原生联网。",
        "web_read" => "未取得实际网页读取记录和来源，请检查模型是否支持网页读取。",
        _ => "模型服务拒绝请求或暂时不可用"
    };
}
public sealed class AgentRuntimePolicy
{
    public bool EnableStateActions{get;set;}
    public bool EnableArtifacts{get;set;}
    public int Revision { get; set; }
    public int MaximumRounds { get; set; } = 50;
    // Bounds each model request or tool operation; total turn duration is not capped.
    public int TimeoutSeconds { get; set; } = 300;
    public string Instructions { get; set; } = "你是易单的小易，帮助用户理解业务、澄清信息并准备提案。引用资料需说明来源；确认方式遵循当前会话设置。";
    public void Validate()
    {
        if (!(2 <= MaximumRounds && MaximumRounds <= 60))
            throw new RuleViolation("最大模型轮数须为 2–60。");
        if (TimeoutSeconds is < 10 or > 600) throw new RuleViolation("单次处理时限须为 10–600 秒。");
        Instructions = Rules.Required(Instructions, "Agent 指令", 4000);
    }
}
