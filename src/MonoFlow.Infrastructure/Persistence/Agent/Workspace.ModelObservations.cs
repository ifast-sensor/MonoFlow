using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 // 同一供应商回执可能经摘要层和外层异常处理重复上报；按回执 ID 和主响应轮次幂等记账。
 public Task RecordModelObservationAsync(Actor a,Guid turn,int round,Guid modelVersion,ModelObservation o,string tool)=>Execute("INSERT INTO model_observations(id,company_id,user_id,turn_id,round,model_version_id,provider_model,response_id,input_bytes,duration_ms,prompt_tokens,completion_tokens,tool_name,finish_reason,tool_call_count,response_fields,phase,status,cached_tokens,cache_write_tokens,reasoning_tokens,first_output_ms,tool_error) VALUES(@Id,@CompanyId,@user,@turn,@round,@modelVersion,@ProviderModel,@ResponseId,@InputBytes,@DurationMs,@PromptTokens,@CompletionTokens,@tool,@FinishReason,@ToolCallCount,@ResponseFields,@Phase,@Status,@CachedTokens,@CacheWriteTokens,@ReasoningTokens,@FirstOutputMs,@toolError::jsonb) ON CONFLICT DO NOTHING",new{o.Id,a.CompanyId,user=a.Id,turn,round,modelVersion,o.ProviderModel,o.ResponseId,o.InputBytes,o.DurationMs,o.PromptTokens,o.CompletionTokens,tool,o.FinishReason,o.ToolCallCount,o.ResponseFields,o.Phase,o.Status,o.CachedTokens,o.CacheWriteTokens,o.ReasoningTokens,o.FirstOutputMs,toolError=o.ToolError is null?null:System.Text.Json.JsonSerializer.Serialize(o.ToolError)});
 // Interrupted and failed rounds still reached the provider, so they count toward the day's spend.
 // SUM over bigint returns numeric, so the aggregate is cast back before Dapper reads it.
 // Group chat and scheduled runs book tokens to the person who issued the request, so the window is per user:
 // it starts at the later of Beijing midnight and that account's manual reset, and 0 means unlimited.
 public async Task<ModelQuotaState> ModelQuotaAsync(Actor a,DateTime dayStartUtc)=>await One<ModelQuotaState>("""
  SELECT u.daily_token_budget AS budget,CAST(COALESCE(SUM(GREATEST(COALESCE(o.prompt_tokens,0),0)+GREATEST(COALESCE(o.completion_tokens,0),0)),0) AS bigint) AS used,u.quota_reset_at AS reset_at
  FROM users u LEFT JOIN model_observations o ON o.company_id=u.company_id AND o.user_id=u.id AND o.created_at>=GREATEST(@dayStartUtc,COALESCE(u.quota_reset_at,@dayStartUtc))
  WHERE u.company_id=@CompanyId AND u.id=@Id AND u.deleted_at IS NULL GROUP BY u.daily_token_budget,u.quota_reset_at
  """,new{a.CompanyId,a.Id,dayStartUtc})??throw new RuleViolation("账号不存在或已删除，请重新登录。");
 // usage_day is a stored Beijing-calendar day, so one range scan produces the whole chart.
 public Task<IReadOnlyList<ModelUsageDay>> ModelUsageDaysAsync(Actor a,DateTime sinceUtc)=>Query<ModelUsageDay>("SELECT usage_day AS day,CAST(COALESCE(SUM(GREATEST(COALESCE(prompt_tokens,0),0)+GREATEST(COALESCE(completion_tokens,0),0)),0) AS bigint) AS tokens,COUNT(*)::int AS requests FROM model_observations WHERE company_id=@CompanyId AND user_id=@Id AND created_at>=@sinceUtc GROUP BY usage_day ORDER BY usage_day",new{a.CompanyId,a.Id,sinceUtc});
 // 明细与耗时统计共享同一账号和筛选条件。工具名匹配实际执行记录，不读取业务参数或正文。
 const string UsageFrom="FROM model_observations o JOIN agent_turns t ON t.company_id=o.company_id AND t.id=o.turn_id JOIN agent_conversations c ON c.company_id=t.company_id AND c.id=t.conversation_id";
 // 老版本已清理的回合没有名称快照，从留存的工具完成事件按调用顺序恢复。
 const string ArchivedTools="""
  CASE WHEN t.deleted_at IS NOT NULL OR c.closed THEN COALESCE(t.policy_json::jsonb->'usageTools',
   (SELECT jsonb_agg(e.data::jsonb->>'Tool' ORDER BY (e.data::jsonb->>'Round')::int,e.sequence)
    FROM agent_turn_events e WHERE e.company_id=t.company_id AND e.turn_id=t.id AND e.data::jsonb->>'Kind'='tool_completed'))
  END
  """;
 const string UsageWhere=$"""
  o.company_id=@CompanyId AND o.user_id=@Id AND o.created_at>=@sinceUtc AND
  (@Search='' OR c.title ILIKE @pattern ESCAPE '!' OR o.tool_name ILIKE @pattern ESCAPE '!' OR o.provider_model ILIKE @pattern ESCAPE '!'
    OR EXISTS (SELECT 1 FROM agent_tool_results a WHERE a.company_id=t.company_id AND a.turn_id=t.id AND a.tool ILIKE @pattern ESCAPE '!')
    OR EXISTS (SELECT 1 FROM jsonb_array_elements_text({ArchivedTools}) tool WHERE tool ILIKE @pattern ESCAPE '!'))
  """;
 const string ResponseRounds="(SELECT count(*)::int FROM model_observations r WHERE r.turn_id=t.id AND r.company_id=t.company_id AND r.user_id=@Id AND r.phase='response')";
 const string TurnDuration="""
  (SELECT round(extract(epoch FROM (e.created_at-t.created_at))*1000)::bigint FROM agent_turn_events e
   WHERE e.company_id=t.company_id AND e.turn_id=t.id AND e.data::jsonb->>'Kind' IN ('completed','failed')
   ORDER BY e.sequence DESC LIMIT 1)
  """;
 static object UsageArgs(Actor a,DateTime sinceUtc,ModelUsageQuery q)=>new{a.CompanyId,a.Id,sinceUtc,q.Search,pattern=Pattern(q.Search)};
 public Task<PageResult<ModelUsageRow>> ModelUsagePageAsync(Actor a,DateTime sinceUtc,ModelUsageQuery q)=>PageAsync<ModelUsageRow>(
  $"""
  o.id,o.created_at,c.id conversation_id,c.title conversation_title,o.phase,o.provider_model,o.prompt_tokens,o.completion_tokens,o.cached_tokens,
  o.duration_ms,o.first_output_ms,o.round,o.status,o.tool_name,{ResponseRounds} response_rounds,{TurnDuration} turn_duration_ms
  """,UsageFrom,UsageWhere,"o.created_at DESC,o.id",UsageArgs(a,sinceUtc,q),q);

 // 先按回合去重，再统计。并行调用只取首个业务工具作分类，避免一次慢请求重复影响分位数。
 public Task<IReadOnlyList<ModelLatency>> ModelLatencyAsync(Actor a,DateTime sinceUtc,ModelUsageQuery q)=>Query<ModelLatency>($"""
  WITH matching AS (
    SELECT DISTINCT t.company_id,t.id,t.created_at,{ArchivedTools} archived_tools {UsageFrom}
    WHERE {UsageWhere} AND t.state='ready'
  ), samples AS MATERIALIZED (
    SELECT {TurnDuration} elapsed_ms,{ResponseRounds} rounds,
      COALESCE((SELECT tool FROM (
        SELECT tool,round FROM agent_tool_results WHERE company_id=t.company_id AND turn_id=t.id
        UNION ALL SELECT * FROM jsonb_array_elements_text(t.archived_tools) WITH ORDINALITY
       ) a WHERE tool NOT IN ('search_tools','set_conversation_presentation','skip_group_reply') ORDER BY round LIMIT 1),'') tool
    FROM matching t
  )
  SELECT tool,count(*)::int turns,avg(rounds) average_rounds,
    percentile_disc(0.5) WITHIN GROUP (ORDER BY elapsed_ms) p50_ms,
    percentile_disc(0.95) WITHIN GROUP (ORDER BY elapsed_ms) p95_ms
  FROM samples WHERE elapsed_ms>=0 AND rounds>0
  GROUP BY GROUPING SETS ((),(tool)) HAVING count(*)>0
  ORDER BY grouping(tool) DESC,turns DESC,tool LIMIT 6
  """,UsageArgs(a,sinceUtc,q));
}
