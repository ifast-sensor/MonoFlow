using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public Task AppendAgentToolResultAsync(Actor a,AgentToolResult result)=>Execute("INSERT INTO agent_tool_results(company_id,turn_id,round,tool,arguments,result,outline_json) VALUES(@CompanyId,@TurnId,@Round,@Tool,@Arguments,@Result,@OutlineJson)",new{a.CompanyId,result.TurnId,result.Round,result.Tool,result.Arguments,result.Result,result.OutlineJson});
 static readonly string[] TransientTools=AgentToolResult.TransientTools.ToArray();
 public Task<IReadOnlyList<AgentToolResult>> AgentToolResultsAsync(Actor a,Guid turn,bool includeResults=false,int? round=null)=>Query<AgentToolResult>($"""
  SELECT r.turn_id,r.round,r.tool,r.observed_at,r.outline_json{(includeResults?",r.arguments,r.result":"")}
  FROM agent_tool_results r JOIN agent_turns t ON t.company_id=r.company_id AND t.id=r.turn_id
  JOIN agent_conversations c ON c.company_id=t.company_id AND c.id=t.conversation_id
  WHERE {ConversationVisible} AND {TurnVisible} AND t.id=@turn AND r.tool<>ALL(@excluded)
    AND (@round::int IS NULL OR r.round=@round) ORDER BY r.round
  """,new{a.CompanyId,viewer=a.Id,turn,round,excluded=TransientTools});
 // 只搜已通过历史可见性检查的回合；全文和历史摘要都参与匹配，回执过大时只返回命中附近片段。
 public Task<IReadOnlyList<AgentToolResultMatch>> SearchAgentToolResultsAsync(Actor a,IReadOnlyList<Guid> turns,string query,int offset,int limit)
 {
  if(turns.Count==0||limit<=0)return Task.FromResult<IReadOnlyList<AgentToolResultMatch>>([]);
  return Query<AgentToolResultMatch>(
   """
   SELECT r.turn_id AS "TurnId",r.round AS "Round",r.tool AS "Tool",
    CASE
     WHEN strpos(lower(r.result),lower(@query))>0 THEN substring(r.result from greatest(1,strpos(lower(r.result),lower(@query))-80) for 400)
     WHEN strpos(lower(r.outline_json),lower(@query))>0 THEN substring(r.outline_json from greatest(1,strpos(lower(r.outline_json),lower(@query))-80) for 400)
     ELSE left(r.result,400)
    END AS "Excerpt"
   FROM agent_tool_results r
   WHERE r.company_id=@CompanyId AND r.turn_id=ANY(@turns)
    AND r.tool<>'search_tools' AND r.tool<>ALL(@excluded)
    AND (r.result ILIKE '%'||@query||'%' OR r.outline_json ILIKE '%'||@query||'%')
   ORDER BY r.observed_at DESC,r.round DESC
   LIMIT @limit OFFSET @offset
   """,new{a.CompanyId,turns=turns.ToArray(),query,limit,offset,excluded=TransientTools});
 }
}
