using System.Text.Json;
namespace MonoFlow.Application;

// 小易工具、提案和维护预览共用的 JSON/哈希口径；各 partial 只保留委托，避免序列化选项漂移。
internal static class AgentJson
{
    public static JsonElement Snapshot(object value) => JsonSerializer.SerializeToElement(value, value.GetType(), AgentService.ContextJson);
    public static JsonElement NullSnapshot => JsonSerializer.SerializeToElement<object?>(null, AgentService.ContextJson);
    public static string Hash(object value) => BusinessExecutor.Fingerprint(value);
}