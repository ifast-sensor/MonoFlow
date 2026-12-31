using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
    private const string ModelSelect = "e.id,e.version,v.id AS version_id,v.revision,v.name,v.base_url,v.model,v.context_window,v.reasoning_effort,v.tools,v.images,v.api_format,v.web_enabled,v.web_tools_json,(v.ciphertext<>'') AS has_key,e.active_version_id,av.revision AS active_revision,av.name AS active_name,av.model AS active_model,av.base_url AS active_base_url,av.api_format AS active_api_format,av.web_enabled AS active_web_enabled,av.context_window AS active_context_window,av.reasoning_effort AS active_reasoning_effort";
    private const string ModelFrom = "FROM model_endpoints e JOIN model_endpoint_versions v ON v.company_id=e.company_id AND v.endpoint_id=e.id AND v.revision=e.current_revision LEFT JOIN model_endpoint_versions av ON av.company_id=e.company_id AND av.id=e.active_version_id";
    public async Task<IReadOnlyList<ModelEndpoint>> ModelEndpointsAsync(Guid company)
    {
        var items = await Query<ModelEndpoint>($"SELECT {ModelSelect} {ModelFrom} WHERE e.deleted_at IS NULL AND e.company_id=@company ORDER BY e.active_version_id IS NOT NULL DESC,v.created_at DESC,e.id", new { company });
        foreach (var item in items) item.LastTest = await LastModelTest(company, item.VersionId);
        return items;
    }
    public async Task<ModelEndpoint?> ModelEndpointAsync(Guid company, Guid id)
    {
        var item = await One<ModelEndpoint>($"SELECT {ModelSelect} {ModelFrom} WHERE e.deleted_at IS NULL AND e.company_id=@company AND e.id=@id", new { company, id });
        if (item is not null) item.LastTest = await LastModelTest(company, item.VersionId);
        return item;
    }
    private Task<ModelCapabilityTest?> LastModelTest(Guid company, Guid versionId) => One<ModelCapabilityTest>("SELECT id,version_id,text_passed,tools_passed,images_passed,web_search_passed,web_read_passed,error_code,duration_ms,tested_at FROM model_capability_tests WHERE company_id=@company AND version_id=@versionId ORDER BY tested_at DESC,id DESC LIMIT 1", new { company, versionId });
    public Task<ModelConnection?> ModelConnectionAsync(Guid company, Guid versionId) => One<ModelConnection>("SELECT company_id,id AS version_id,base_url,model,ciphertext,context_window,reasoning_effort,tools,images,api_format,web_enabled,web_tools_json FROM model_endpoint_versions v WHERE company_id=@company AND id=@versionId AND EXISTS (SELECT 1 FROM model_endpoints e WHERE e.company_id=v.company_id AND e.id=v.endpoint_id AND e.deleted_at IS NULL)", new { company, versionId });
    public async Task<Guid> SaveModelEndpointAsync(Actor a, ModelEndpointEdit input, string cipher, int revision)
    {
        if (input.Version == 0)
            Changed(await Execute("INSERT INTO model_endpoints(id,company_id,current_revision,created_by) VALUES(@Id,@CompanyId,@revision,@by) ON CONFLICT DO NOTHING", new { input.Id, a.CompanyId, revision, by = a.Id }));
        else Changed(await Execute("UPDATE model_endpoints SET current_revision=@revision,version=version+1 WHERE id=@Id AND company_id=@CompanyId AND version=@Version AND deleted_at IS NULL", new { input.Id, input.Version, a.CompanyId, revision }));
        await Execute("""
            INSERT INTO model_endpoint_versions(id,company_id,endpoint_id,revision,name,base_url,model,context_window,reasoning_effort,tools,images,api_format,web_enabled,web_tools_json,ciphertext,created_by)
            VALUES(@vid,@CompanyId,@Id,@revision,@Name,@BaseUrl,@Model,@ContextWindow,@ReasoningEffort,@Tools,@Images,@ApiFormat,@WebEnabled,@WebToolsJson,@cipher,@by)
            """, new { vid = Guid.NewGuid(), a.CompanyId, input.Id, revision, input.Name, input.BaseUrl, input.Model, input.ContextWindow, input.ReasoningEffort, input.Tools, input.Images, input.ApiFormat, input.WebEnabled, input.WebToolsJson, cipher, by = a.Id });
        await Audit(a, "model.save", input.Id, "保存模型配置修订"); return input.Id;
    }
    public async Task BeginModelCallAsync(Guid company, Guid version, Guid lease)
    {
        // 这些请求最长 120 秒。顺便清理进程异常退出后留下的登记。
        await Execute("DELETE FROM model_call_leases WHERE company_id=@company AND deadline<=clock_timestamp()", new { company });
        Changed(await Execute("""
            INSERT INTO model_call_leases(id,company_id,model_version_id,deadline)
            SELECT @lease,v.company_id,v.id,clock_timestamp()+interval '3 minutes'
            FROM model_endpoint_versions v JOIN model_endpoints e ON e.company_id=v.company_id AND e.id=v.endpoint_id
            WHERE v.company_id=@company AND v.id=@version AND e.deleted_at IS NULL
            """, new { company, version, lease }));
    }
    public Task EndModelCallAsync(Guid company, Guid lease) =>
        Execute("DELETE FROM model_call_leases WHERE company_id=@company AND id=@lease", new { company, lease });
    public async Task DeleteModelEndpointAsync(Actor a, ModelEndpoint endpoint)
    {
        var args = new { a.CompanyId, endpoint.Id, endpoint.Version };
        var busy = await One<bool>("""
            SELECT EXISTS (
              SELECT 1 FROM model_endpoint_versions v WHERE v.company_id=@CompanyId AND v.endpoint_id=@Id AND (
                EXISTS (SELECT 1 FROM agent_turns t WHERE t.company_id=v.company_id AND t.model_version_id=v.id AND t.state='running' AND t.deadline>clock_timestamp())
                OR EXISTS (SELECT 1 FROM model_call_leases l WHERE l.company_id=v.company_id AND l.model_version_id=v.id AND l.deadline>clock_timestamp())
                OR EXISTS (SELECT 1 FROM print_template_analysis_jobs j WHERE j.company_id=v.company_id AND j.model_version_id=v.id AND j.status='running' AND j.deadline>clock_timestamp())
              )
            )
            """, args);
        if (busy) throw new RuleViolation("该模型仍有任务在运行，请稍后再删除。");
        Changed(await Execute("""
            UPDATE model_endpoints SET deleted_at=clock_timestamp(),version=version+1
            WHERE company_id=@CompanyId AND id=@Id AND version=@Version AND active_version_id IS NULL AND deleted_at IS NULL
            """, args));
        await Execute("UPDATE model_endpoint_versions SET ciphertext='' WHERE company_id=@CompanyId AND endpoint_id=@Id", args);
        await Audit(a, "model.delete", endpoint.Id, "删除模型端点并清除各版本密钥");
    }
    public async Task SaveModelTestAsync(Actor a, ModelCapabilityTest t)
    {
        await Execute("""
            INSERT INTO model_capability_tests(id,company_id,version_id,text_passed,tools_passed,images_passed,web_search_passed,web_read_passed,error_code,duration_ms,tested_by)
            VALUES(@Id,@CompanyId,@VersionId,@TextPassed,@ToolsPassed,@ImagesPassed,@WebSearchPassed,@WebReadPassed,@ErrorCode,@DurationMs,@by)
            """, new { t.Id, a.CompanyId, t.VersionId, t.TextPassed, t.ToolsPassed, t.ImagesPassed, t.WebSearchPassed, t.WebReadPassed, t.ErrorCode, t.DurationMs, by = a.Id });
        await Audit(a, "model.test", t.VersionId, "完成模型能力探测");
    }
    public Task<Guid?> ActiveModelVersionAsync(Guid company) => One<Guid?>("SELECT active_version_id FROM model_endpoints WHERE company_id=@company AND active_version_id IS NOT NULL", new { company });
    public async Task ActivateModelAsync(Actor a, ModelEndpoint endpoint, bool active, Guid? expectedActiveVersionId)
    {
        var current = await ActiveModelVersionAsync(a.CompanyId);
        if (active && current != expectedActiveVersionId) throw new RuleViolation("当前启用模型已变化，请刷新后重新确认切换。");
        if (active)
            await Execute("UPDATE model_endpoints SET active_version_id=NULL,version=version+1 WHERE company_id=@CompanyId AND id<>@Id AND active_version_id IS NOT NULL", new { a.CompanyId, endpoint.Id });
        Changed(await Execute("UPDATE model_endpoints SET active_version_id=@selected,version=version+1 WHERE company_id=@CompanyId AND id=@Id AND version=@Version AND deleted_at IS NULL", new { a.CompanyId, endpoint.Id, endpoint.Version, selected = active ? (Guid?)endpoint.VersionId : null }));
        await Audit(a, active ? "model.activate" : "model.deactivate", endpoint.Id, active ? "切换启用模型版本" : "停用模型端点");
    }
    public async Task<AgentRuntimePolicy> AgentPolicyAsync(Guid company) => await One<AgentRuntimePolicy>("SELECT revision,maximum_rounds,timeout_seconds,instructions,enable_state_actions,enable_artifacts FROM agent_runtime_policies WHERE company_id=@company ORDER BY revision DESC LIMIT 1", new { company }) ?? new();
    public async Task SaveAgentPolicyAsync(Actor a, AgentRuntimePolicy p)
    {
        await Execute("INSERT INTO agent_runtime_policies(company_id,revision,maximum_rounds,timeout_seconds,instructions,created_by,created_at,enable_state_actions,enable_artifacts) VALUES(@CompanyId,@revision,@MaximumRounds,@TimeoutSeconds,@Instructions,@by,now(),@EnableStateActions,@EnableArtifacts)", new { a.CompanyId, revision = p.Revision + 1, p.MaximumRounds, p.TimeoutSeconds, p.Instructions,p.EnableStateActions,p.EnableArtifacts, by = a.Id });
        await Audit(a, "model.policy", a.CompanyId, "保存 Agent 运行策略版本");
    }
}
