using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Web;

public static class AgentAliasPresentation
{
 public static string Url(AgentProposal proposal)
 {
  var preview=JsonSerializer.Deserialize<AgentMaintenancePreview>(proposal.PreviewJson)!;
  return preview.After.TryGetProperty("product",out var product)&&product.ValueKind==JsonValueKind.Object
   ?$"/products/{product.GetProperty("id").GetGuid()}/aliases":"/products/aliases";
 }
}
