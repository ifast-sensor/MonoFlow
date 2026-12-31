using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

// Keep provider-specific wire parameters shared by chat, streaming and capability probes.
internal static class ModelReasoning
{
    public static Dictionary<string, object?> Parameters(ModelConnection connection)
    {
        var effort = connection.ReasoningEffort;
        if (effort.Length == 0) return [];
        var deepseek = new Uri(connection.BaseUrl).Host.Equals("api.deepseek.com", StringComparison.OrdinalIgnoreCase)
            || connection.Model.StartsWith("deepseek-", StringComparison.OrdinalIgnoreCase);
        if (connection.ApiFormat == ModelApi.Responses) return new() { ["reasoning"] = new { effort } };
        if (connection.ApiFormat == ModelApi.Messages)
        {
            if (effort == "none") return new() { ["thinking"] = new { type = "disabled" } };
            return new() { ["thinking"] = new { type = deepseek ? "enabled" : "adaptive" }, ["output_config"] = new { effort } };
        }
        if (deepseek)
        {
            var parameters = new Dictionary<string, object?> { ["thinking"] = new { type = effort == "none" ? "disabled" : "enabled" } };
            if (effort != "none") parameters["reasoning_effort"] = effort;
            return parameters;
        }
        return new() { ["reasoning_effort"] = effort };
    }
}
