using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public Task AppendAgentNativeToolResultAsync(Actor a,AgentNativeToolResult result)=>Execute("INSERT INTO agent_native_tool_results(company_id,turn_id,round,provider_item_id,tool,status,evidence,sources_json) VALUES(@CompanyId,@TurnId,@Round,@ProviderItemId,@Tool,@Status,@Evidence,@SourcesJson) ON CONFLICT DO NOTHING",new{a.CompanyId,result.TurnId,result.Round,result.ProviderItemId,result.Tool,result.Status,result.Evidence,result.SourcesJson});
 public Task<IReadOnlyList<AgentNativeToolResult>> AgentNativeToolResultsAsync(Actor a,Guid turn)=>Query<AgentNativeToolResult>("SELECT r.turn_id,r.round,r.provider_item_id,r.tool,r.status,r.evidence,r.sources_json,r.observed_at FROM agent_native_tool_results r JOIN agent_turns t ON t.company_id=r.company_id AND t.id=r.turn_id JOIN agent_conversations c ON c.company_id=t.company_id AND c.id=t.conversation_id WHERE "+ConversationVisible+" AND "+TurnVisible+" AND t.id=@turn ORDER BY r.round,r.observed_at,r.provider_item_id",new{a.CompanyId,viewer=a.Id,turn});
}
