using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Web;

public static class AgentCollaborationPresentation
{
 public static string Url(AgentProposal proposal)
 {
  if(proposal.Kind=="delivery")
  {
   var input=JsonSerializer.Deserialize<AgentDeliveryInput>(proposal.PayloadJson)!;
   return $"/orders/{input.OrderId}?section=activity";
  }
  if(proposal.Kind=="workitem")
  {
   var input=JsonSerializer.Deserialize<AgentWorkItemInput>(proposal.PayloadJson)!;
   return input.Action=="create"?new BusinessTarget(input.Kind,input.DocumentId).Url+"?section=activity":"/tasks";
  }
  var sharing=JsonSerializer.Deserialize<AgentSharingInput>(proposal.PayloadJson)!;
  return sharing.TargetType=="customer"?$"/customers/{sharing.Id}/collaboration"
   :new BusinessTarget(sharing.TargetType,sharing.Id).Url+"?section=activity";
 }
}
