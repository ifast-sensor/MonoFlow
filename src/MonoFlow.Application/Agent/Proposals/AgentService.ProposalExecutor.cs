using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class AgentService
{
 // 群成员确认时仅绑定办理人；业务内容、已有负责人和来源版本仍逐项精确复核。
 static void BindProposalExecutor(AgentProposal p,Actor actor)
 {
  if(p.ExecutorUserId==actor.Id)return;
  if(p.Kind!="operations"){
   var preview=JsonSerializer.Deserialize(p.PreviewJson,Handler(p).PreviewType)!;
   preview=preview switch{
    SalesCustomerPreview value=>value with{OwnerId=actor.Id},
    AgentQuotePreview value=>value with{ExecutorId=actor.Id,ExecutorName=actor.Name},
    AgentContractPreview value=>value with{ExecutorId=actor.Id,ExecutorName=actor.Name},
    AgentContractUpdatePreview value=>value with{ExecutorId=actor.Id,ExecutorName=actor.Name},
    AgentShipmentPreview value=>value with{ExecutorId=actor.Id,ExecutorName=actor.Name},
    AgentShipmentUpdatePreview value=>value with{ExecutorId=actor.Id,ExecutorName=actor.Name},
    CommercialUpdatePreview value=>value with{ExecutorId=actor.Id,ExecutorName=actor.Name},
    AgentLoanPreview value=>value with{ExecutorId=actor.Id,ExecutorName=actor.Name},
    _=>preview
   };
   p.PreviewJson=JsonSerializer.Serialize(preview,preview.GetType());
   p.Hash=p.Operation=="create"?Hash(new{p.Kind,Payload=p.PayloadJson,Preview=p.PreviewJson}):Hash(new{p.Kind,p.Operation,Payload=p.PayloadJson,Preview=p.PreviewJson});
  }
  p.ExecutorUserId=actor.Id;
 }

 // 保存权限来自实际确认人；结果在同一事务中重新检查群内可见性，失败整组回滚。
 static async Task<Guid> SaveConfirmedProposal(IWorkspace db,Actor actor,AgentConversation conversation,AgentProposal proposal)
 {
  if(conversation.Kind=="group")BindProposalExecutor(proposal,actor);
  var id=await SaveProposalWithin(db,actor,proposal);
  if(id==Guid.Empty)return id;
  proposal.State="confirmed";proposal.ResultId=id;
  if(conversation.Kind=="group")foreach(var member in await Audience(db,actor,conversation))await CheckProposalRead(db,member,proposal);
  return id;
 }
}
