using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
 static readonly string[] SourceFields=["Files","Knowledge","Products","Documents","Customers","KnowledgeDocuments","Web"];
 // Keep the timestamp, delivered outputs and suggested actions on a historical reply.
 // Large diagnostic bodies and citation lists stay in PostgreSQL until their disclosure opens.
 const string EventOverview="""
  jsonb_build_object('TurnId',turn_id,'Sequence',sequence,'Round',0,'Kind',data->>'Kind',
     'Tool',CASE WHEN data->>'Tool' IN ('save_memory','update_memory','forget_memory') THEN data->>'Tool' ELSE '' END,'Text' ,'','Status','','CreatedAt',data->'CreatedAt',
    'HasDeferredSources',EXISTS(SELECT FROM unnest(@sourceFields) k WHERE data->k <> '[]'::jsonb))
    || CASE WHEN is_confirmation AND data->>'Kind'='tool_completed' AND data->>'Tool'='commit_proposal'
            THEN jsonb_build_object('Tool','commit_proposal','Status',data->>'Status','Summary',data->'Summary')
            ELSE '{}'::jsonb END
    || jsonb_strip_nulls(jsonb_build_object('Outputs',data->'Outputs','Artifacts',data->'Artifacts',
       'GeneratedFiles',data->'GeneratedFiles','Templates',data->'Templates','Suggestions',data->'Suggestions'))
  """;

 public async Task<IReadOnlyList<AgentProgressEvent>> AgentEventsAsync(Actor a,Guid conversation,IReadOnlyList<Guid>? turnIds=null,AgentEventPart part=AgentEventPart.Full)
 {
  var rowsSql=" FROM agent_turn_events e JOIN agent_turns t ON t.company_id=e.company_id AND t.id=e.turn_id JOIN agent_conversations c ON c.company_id=t.company_id AND c.id=t.conversation_id WHERE "+ConversationVisible+" AND "+TurnVisible+" AND c.id=@conversation AND (CAST(@turnIds AS uuid[]) IS NULL OR t.id=ANY(@turnIds))";
  var sql="SELECT e.data"+rowsSql+" ORDER BY t.sequence,t.created_at,t.id,e.sequence";
  if(part!=AgentEventPart.Full){
   var filter=part switch{
    AgentEventPart.Overview=>"data->>'Kind' NOT IN ('started','model')",
    AgentEventPart.Thoughts=>"data->>'Kind'='reasoning'",
    AgentEventPart.Progress=>"data->>'Kind' NOT IN ('reasoning','started','model')",
    AgentEventPart.Sources=>"EXISTS(SELECT FROM unnest(@sourceFields) k WHERE data->k <> '[]'::jsonb)",
    _=>throw new ArgumentOutOfRangeException(nameof(part))
   };
   var projection=part==AgentEventPart.Overview?EventOverview:"data";
   sql="WITH events AS MATERIALIZED (SELECT t.sequence AS turn_sequence,t.created_at,t.continuation_proposal_id IS NOT NULL AS is_confirmation,e.turn_id,e.sequence,e.data::jsonb AS data"+rowsSql+") SELECT ("+projection+")::text FROM events WHERE "+filter+" ORDER BY turn_sequence,created_at,turn_id,sequence";
  }
  var rows=await Query<string>(sql,new{a.CompanyId,viewer=a.Id,conversation,turnIds=turnIds?.ToArray(),sourceFields=SourceFields});
  return rows.Select(x=>JsonSerializer.Deserialize<AgentProgressEvent>(x)!).ToArray();
 }
}
