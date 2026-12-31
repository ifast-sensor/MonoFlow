using System.Text.Json;
using System.Text.Json.Serialization;
namespace MonoFlow.Domain;

public sealed record ConversationMention([property:JsonPropertyName("type")]string Type,[property:JsonPropertyName("id")]string Id)
{
 public static readonly ConversationMention Xiaoyi=new("assistant","xiaoyi");
 [JsonPropertyName("name"),JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public string? Name{get;init;}
 public static ConversationMention User(Guid id)=>new("user",id.ToString());
 public static IReadOnlyList<ConversationMention> Validate(IReadOnlyList<ConversationMention>? mentions)
 {
  if(mentions is null)return [];
  if(mentions.Count>11||mentions.Any(m=>m is null||!(m.Type=="assistant"&&m.Id=="xiaoyi"||m.Type=="user"&&Guid.TryParse(m.Id,out var id)&&id!=Guid.Empty)))throw new RuleViolation("提及对象无效，请重新选择。");
  // Only identities come from the client; display names are filled from current members.
  return mentions.Select(m=>m.Type=="user"?User(Guid.Parse(m.Id)):Xiaoyi).Distinct().ToArray();
 }
 public static bool SameTargets(IReadOnlyList<ConversationMention> left,IReadOnlyList<ConversationMention> right)=>Validate(left).SequenceEqual(Validate(right));
}

// Message metadata uses the existing policy JSON; display names never determine an assistant mention.
public static class ConversationTurnMetadata
{
 public static Guid? AppendedTo(AgentTurn turn)
 {
  using var json=JsonDocument.Parse(string.IsNullOrEmpty(turn.PolicyJson)?"{}":turn.PolicyJson);
  return json.RootElement.TryGetProperty("appendTo",out var value)&&value.TryGetGuid(out var id)?id:null;
 }
 // 接收关系不参与回复归组或删除归属。
 public static Guid? ReceivedByTurn(AgentTurn turn)
 {
  using var json=JsonDocument.Parse(string.IsNullOrEmpty(turn.PolicyJson)?"{}":turn.PolicyJson);
  return json.RootElement.TryGetProperty("receivedByTurn",out var value)&&value.TryGetGuid(out var id)?id:null;
 }
 public static bool InputReceived(AgentTurn turn)
 {
  using var json=JsonDocument.Parse(string.IsNullOrEmpty(turn.PolicyJson)?"{}":turn.PolicyJson);
  return json.RootElement.TryGetProperty("inputReceived",out var value)&&value.ValueKind==JsonValueKind.True;
 }
 public static IReadOnlyList<ConversationMention> Mentions(AgentTurn turn)
 {
  using var json=JsonDocument.Parse(string.IsNullOrEmpty(turn.PolicyJson)?"{}":turn.PolicyJson);
  return json.RootElement.TryGetProperty("mentions",out var value)?value.Deserialize<ConversationMention[]>()??[]:[];
 }
 public static IReadOnlyList<Guid> GroupMessageIds(AgentTurn turn)
 {
  using var json=JsonDocument.Parse(string.IsNullOrEmpty(turn.PolicyJson)?"{}":turn.PolicyJson);
  return json.RootElement.TryGetProperty("groupMessageIds",out var value)?value.Deserialize<Guid[]>()??[]:[];
 }
 public static bool IsSilentGroupReply(AgentTurn turn)=>turn.State=="ready"&&turn.Answer.Length==0&&IsGroupReply(turn);
 public static bool IsGroupReply(AgentTurn turn)=>GroupReplyMode(turn).Length>0;
 public static string GroupReplyMode(AgentTurn turn)
 {
  using var json=JsonDocument.Parse(string.IsNullOrEmpty(turn.PolicyJson)?"{}":turn.PolicyJson);
  return json.RootElement.TryGetProperty("groupReply",out var value)&&value.ValueKind==JsonValueKind.String?value.GetString()??"":"";
 }
}
