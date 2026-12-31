using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Web;

public sealed record AgentRunIdentity(Guid UserId,long SessionVersion)
{
 public DateTimeOffset ExpiresAt{get;init;}
 public Guid SessionId{get;init;}=Guid.NewGuid();
 internal Guid? WeixinGeneration{get;init;}
 internal MessageConfirmationTarget? WeixinConfirmation{get;init;}
 internal Guid? ScheduledRunId{get;init;}internal Guid Lease{get;init;}
}

// Background scopes carry a login identity, never a page or a cached set of grants.
public sealed class AgentRunUser(IServiceProvider services,IAuthenticationService sessions):ITransactionalCurrentUser
{
 AgentRunIdentity? identity;
 public MessageConfirmationTarget? ConfirmationTarget=>identity?.WeixinConfirmation;
 public bool ManualConfirmationOnly=>identity?.WeixinGeneration is not null;
 public bool IsAutomation=>identity?.ScheduledRunId is not null;
 public async Task ValidateWithinAsync(IWorkspace db){if(identity?.WeixinGeneration is Guid generation){if(!await db.ActiveWeixinAsync(generation,identity.UserId))throw SessionErrors.Revoked();}else if(identity?.ScheduledRunId is Guid id)await db.ScheduledRunUserAsync(id,identity.Lease);else if(identity is not null)await SessionLifetime.ValidateAsync(identity,sessions,db);else await services.GetRequiredService<CircuitUser>().IdentityAsync(db);}
 public void Bind(AgentRunIdentity value){if(identity is not null)throw new InvalidOperationException("Identity already bound.");identity=value;}
 public async Task<Guid> GetIdAsync()
 {
  if(identity is null)return await services.GetRequiredService<CircuitUser>().GetIdAsync();
  if(identity.WeixinGeneration is not null){await services.GetRequiredService<IUnitOfWork>().QueryAsync(async db=>{await ValidateWithinAsync(db);return true;});return identity.UserId;}
  if(identity.ScheduledRunId is Guid run)return await services.GetRequiredService<IUnitOfWork>().RunAsync(db=>db.ScheduledRunUserAsync(run,identity.Lease));
  await SessionLifetime.ValidateAsync(identity,sessions);
  return identity.UserId;
 }
}
