using MonoFlow.Domain;
namespace MonoFlow.Application;

public interface IModelSecretProtector { string Protect(Guid company, string secret); string Unprotect(Guid company, string ciphertext); }
// Server-only transport snapshot. Neither ciphertext nor cleartext is part of any page DTO.
public sealed class ModelConnection
{
    public required Guid CompanyId { get; init; }
    public required Guid VersionId { get; init; }
    public required string BaseUrl { get; init; }
    public required string Model { get; init; }
    public required string Ciphertext { get; init; }
    public int ContextWindow { get; init; } = 128000;
    public string ReasoningEffort { get; init; } = "";
    public bool Tools { get; init; }
    public bool Images { get; init; }
    public string ApiFormat { get; init; } = ModelApi.Chat;
    public bool WebEnabled { get; init; }
    public string WebToolsJson { get; init; } = "";
}
public interface IModelCapabilityProbe { Task<ModelCapabilityTest> TestAsync(ModelConnection connection, CancellationToken cancellationToken); }
public partial interface IWorkspace
{
    Task<IReadOnlyList<ModelEndpoint>> ModelEndpointsAsync(Guid company);
    Task<ModelEndpoint?> ModelEndpointAsync(Guid company, Guid id);
    Task<ModelConnection?> ModelConnectionAsync(Guid company, Guid versionId);
    Task<Guid> SaveModelEndpointAsync(Actor actor, ModelEndpointEdit input, string cipher, int revision);
    Task BeginModelCallAsync(Guid company, Guid version, Guid lease);
    Task EndModelCallAsync(Guid company, Guid lease);
    Task DeleteModelEndpointAsync(Actor actor, ModelEndpoint endpoint);
    Task SaveModelTestAsync(Actor actor, ModelCapabilityTest result);
    Task ActivateModelAsync(Actor actor, ModelEndpoint endpoint, bool active, Guid? expectedActiveVersionId);
    Task<Guid?> ActiveModelVersionAsync(Guid company);
    Task<AgentRuntimePolicy> AgentPolicyAsync(Guid company);
    Task SaveAgentPolicyAsync(Actor actor, AgentRuntimePolicy policy);
}

public sealed class ModelEndpointService(ICurrentUser current, IUnitOfWork database, IModelSecretProtector secrets, IModelCapabilityProbe probe)
{
    private readonly BusinessExecutor run = new(current, database);
    public Task<IReadOnlyList<ModelEndpoint>> ListAsync() => run.Read((db, a) => { a.Require("system.model"); return db.ModelEndpointsAsync(a.CompanyId); });
    public Task<ModelEndpoint> GetAsync(Guid id) => run.Read(async (db, a) => { a.Require("system.model"); return await db.ModelEndpointAsync(a.CompanyId, id) ?? throw new RuleViolation("端点不存在或不可访问。"); });
    public Task<Guid> SaveAsync(ModelEndpointEdit input) => run.Write(async (db, a) =>
    {
        a.Require("system.model"); input.Validate();
        var old = await db.ModelEndpointAsync(a.CompanyId, input.Id);
        if (old is null && input.Version != 0) throw new RuleViolation("端点不存在。");
        if (old is not null) BusinessExecutor.Version(old.Version, input.Version);
        var cipher = input.ApiKey.Length > 0 ? secrets.Protect(a.CompanyId, input.ApiKey) : old is null ? "" : (await db.ModelConnectionAsync(a.CompanyId, old.VersionId))!.Ciphertext;
        // Never reuse a credential implicitly for a different destination.
        if (old is not null && old.BaseUrl != input.BaseUrl && input.ApiKey.Length == 0) throw new RuleViolation("基础地址已变化，请重新填写该地址使用的密钥。");
        if (cipher.Length == 0) throw new RuleViolation("请填写 API Key。");
        return await db.SaveModelEndpointAsync(a, input, cipher, (old?.Revision ?? 0) + 1);
    });
    static async Task<ModelEndpoint> RequireEndpoint(IWorkspace db, Actor a, Guid id, long version)
    {
        a.Require("system.model");
        var endpoint = await db.ModelEndpointAsync(a.CompanyId, id) ?? throw new RuleViolation("端点不存在。");
        BusinessExecutor.Version(endpoint.Version, version);
        return endpoint;
    }
    public Task DeleteAsync(Guid id, long version) => run.Write(async (db, a) =>
    {
        var endpoint = await RequireEndpoint(db, a, id, version);
        if (endpoint.ActiveVersionId.HasValue) throw new RuleViolation("请先切换或停用该模型，再删除端点。");
        await db.DeleteModelEndpointAsync(a, endpoint);
        return true;
    });
    public async Task<ModelCapabilityTest> TestAsync(Guid id, long version, CancellationToken token = default)
    {
        var snapshot = await run.Read(async (db, a) =>
        {
            var endpoint = await RequireEndpoint(db, a, id, version);
            return (await db.ModelConnectionAsync(a.CompanyId, endpoint.VersionId))!;
        });
        var result = await run.WithModelLease(snapshot, () => probe.TestAsync(snapshot, token));
        return await run.Write(async (db, a) =>
        {
            a.Require("system.model");
            if (a.CompanyId != snapshot.CompanyId || await db.ModelEndpointAsync(a.CompanyId, id) is null)
                throw new RuleViolation("端点不可访问。");
            result.VersionId = snapshot.VersionId;
            await db.SaveModelTestAsync(a, result);
            return result;
        });
    }
    public Task ActivateAsync(Guid id, long version, Guid? expectedActiveVersionId) => run.Write(async (db, a) =>
    {
        var endpoint = await RequireEndpoint(db, a, id, version);
        if (endpoint.LastTest?.Passed != true || endpoint.LastTest.VersionId != endpoint.VersionId || (endpoint.Tools && endpoint.LastTest.ToolsPassed != true) || (endpoint.Images && endpoint.LastTest.ImagesPassed != true) || (endpoint.WebEnabled && (endpoint.LastTest.WebSearchPassed != true || ModelApi.HasWebRead(endpoint.ApiFormat,endpoint.WebToolsJson) && endpoint.LastTest.WebReadPassed != true))) throw new RuleViolation("请先完成当前配置版本的能力测试。");
        await db.ActivateModelAsync(a, endpoint, true, expectedActiveVersionId); return true;
    });
    public Task DeactivateAsync(Guid id, long version) => run.Write(async (db, a) =>
    {
        var endpoint = await RequireEndpoint(db, a, id, version); await db.ActivateModelAsync(a, endpoint, false, endpoint.ActiveVersionId); return true;
    });
    public Task<AgentRuntimePolicy> PolicyAsync() => run.Read((db, a) => { a.Require("system.model"); return db.AgentPolicyAsync(a.CompanyId); });
    public Task SavePolicyAsync(AgentRuntimePolicy policy) => run.Write(async (db, a) =>
    {
        a.Require("system.model"); policy.Validate(); var old = await db.AgentPolicyAsync(a.CompanyId);
        if (old.Revision != policy.Revision) throw new RuleViolation("策略已变化，请刷新后重新核对。");
        await db.SaveAgentPolicyAsync(a, policy); return true;
    });
}
