using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
 // Finalize only the calling worker's own unfinished turn, even if its session has expired.
 public async Task FailOwnedAgentTurnAsync(Guid userId,Guid conversation,Guid turn,string error)
 {
  var company=await One<Guid?>("UPDATE agent_turns SET state='failed',answer='',error=@error WHERE id=@turn AND conversation_id=@conversation AND author_id=@userId AND state='running' RETURNING company_id",new{turn,conversation,userId,error});
  if(company is null)return;
  await Execute("UPDATE agent_proposals SET state='superseded' WHERE company_id=@company AND conversation_id=@conversation AND turn_id=@turn AND state='pending'; UPDATE agent_conversations SET maf_state_json='',maf_state_scope='' WHERE company_id=@company AND id=@conversation",new{company,conversation,turn});
  var sequence=await One<int>("SELECT COALESCE(MAX(sequence),0)+1 FROM agent_turn_events WHERE company_id=@company AND turn_id=@turn",new{company,turn});
  var data=JsonSerializer.Serialize(new AgentProgressEvent(turn,sequence,0,"failed","",error,"failed"));
  await Execute("INSERT INTO agent_turn_events(company_id,turn_id,sequence,data) VALUES(@company,@turn,@sequence,@data)",new{company,turn,sequence,data});
 }
}
