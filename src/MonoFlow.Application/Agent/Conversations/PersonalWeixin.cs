using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed record WeixinBinding(Guid Id,Guid UserId,Guid ConversationId,string Peer,string Bot,Guid Generation,string Credential,string Endpoint,string Site,string Cursor,string State,string Challenge,DateTime Deadline,int Attempts,bool HasFailures=false,bool NotificationsEnabled=false,long LastNotificationAt=0);
public sealed record PendingConfirmationNotice(Guid TurnId,Guid ProposalId,string Hash)
{
 public static PendingConfirmationNotice[] For(AgentTurn turn){
  using var policy=System.Text.Json.JsonDocument.Parse(string.IsNullOrEmpty(turn.PolicyJson)?"{}":turn.PolicyJson);
  return policy.RootElement.TryGetProperty("pendingConfirmationNotices",out var value)
   ?System.Text.Json.JsonSerializer.Deserialize<PendingConfirmationNotice[]>(value)??[]:[];
 }
}
public sealed record WeixinMessage(Guid Id,Guid BindingId,string ExternalId,string Payload,string Phase,Guid? ProposalId,int Failures=0,DateTime? ReceivedAt=null,bool WebConfirmationOnly=false);
public partial interface IWorkspace
{
 Task<WeixinBinding?> WeixinForUserAsync(Guid user);
 Task<IReadOnlyList<WeixinBinding>> WeixinConnectionsAsync();
 Task SaveWeixinBindingAsync(Actor actor,WeixinBinding binding);
 Task RemoveWeixinAsync(Actor actor,Guid generation);
 Task<bool> ActiveWeixinAsync(Guid generation,Guid user);
 Task<WeixinBinding?> LockWeixinForReceiveAsync(WeixinBinding expected);
 Task AdvanceWeixinCursorAsync(Guid generation,string cursor);
 Task<int> PruneWeixinMessagesAsync();
 Task<bool> AddWeixinMessageAsync(WeixinMessage message);
 Task<bool> UpsertWeixinReceiptAsync(WeixinMessage message);
 Task RememberWeixinContextAsync(Guid generation,string context);
 Task<string?> WeixinContextAsync(Guid generation);
 Task DelayWeixinMessageAsync(Guid id,int seconds);
 Task<bool> LockWeixinMessageAsync(Guid generation,Guid id,string phase);
 Task RecordWeixinFailureAsync(Guid id,string phase,string reason,string payload,int failures,int delay);
 Task SaveWeixinChunkAsync(Guid message,Guid upload,int part,byte[] data);
 Task<byte[]> WeixinChunkAsync(Guid message,Guid upload,int part);
 Task SetWeixinPairingAsync(Guid generation,bool matched);
 Task PauseWeixinAsync(Guid generation);
 Task<IReadOnlyList<WeixinMessage>> WeixinPendingConfirmationNoticesAsync(Guid binding,bool requireIdle=false);
 Task RefreshWeixinReceiptAsync(Guid id,string payload);
 Task CompleteWeixinReceiptAsync(Guid binding,Guid proposal);
 Task<WeixinMessage?> NextWeixinInputAsync(Guid binding,Guid after);
 Task<IReadOnlyList<WeixinMessage>> PendingWeixinAsync(Guid binding,bool media=false);
 Task FinishWeixinMessageAsync(Guid id,string phase,string payload);
}

public sealed partial class AgentService
{
 public Task<WeixinBinding?> MyWeixinAsync()=>run.Query((db,a)=>db.WeixinForUserAsync(a.Id));
 public Task SetWeixinNotificationsAsync(Guid generation,bool enabled)=>run.Write(async(db,a)=>{await db.SetWeixinNotificationsAsync(a,generation,enabled);return true;});
 public Task DisconnectWeixinAsync(Guid generation)=>run.Write(async(db,a)=>{await db.RemoveWeixinAsync(a,generation);return true;});
 public Task ConnectWeixinAsync(Guid? expectedGeneration,string peer,string bot,string credential,string endpoint,string site,string challenge)=>run.Write(async(db,a)=>{
  var old=await db.WeixinForUserAsync(a.Id);
  if(old?.Generation!=expectedGeneration||old is not null&&(old.Peer!=peer||old.State=="active"))throw new RuleViolation("绑定已变化，请刷新；更换微信请先解除绑定。");
  var conversation=old?.ConversationId??Guid.NewGuid();
  if(old is null)await db.CreateAgentConversationAsync(a,conversation,Stamp(a),title:"微信-小易",keepTitle:true);
  await db.SaveWeixinBindingAsync(a,new(old?.Id??Guid.NewGuid(),a.Id,conversation,peer,bot,Guid.NewGuid(),credential,endpoint,site,old?.Bot==bot?old.Cursor:"","pairing",challenge,DateTime.UtcNow.AddMinutes(5),0));
  return true;
 });
}
