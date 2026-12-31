using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using MonoFlow.Web.Components;
using Xunit;
namespace MonoFlow.Tests;

public sealed class SessionLifetimeTests
{
 sealed class State(ClaimsPrincipal principal):AuthenticationStateProvider
 {public override Task<AuthenticationState> GetAuthenticationStateAsync()=>Task.FromResult(new AuthenticationState(principal));}
 sealed class Sessions(bool active=true):IAuthenticationService
 {
  public int Calls;public DateTimeOffset Expires=DateTimeOffset.UtcNow.AddHours(1);
  public Task CreateSessionAsync(Guid id,Guid userId,long version,DateTimeOffset expires)=>throw new NotSupportedException();
  public Task RevokeSessionAsync(Guid id,Guid userId)=>throw new NotSupportedException();
  public Task<DateTimeOffset?> RenewSessionAsync(Guid id,Guid userId,long version,DateTimeOffset expires)=>throw new NotSupportedException();
  public Task<DateTimeOffset?> SessionExpiryAsync(Guid id,Guid userId,long version){Calls++;return Task.FromResult<DateTimeOffset?>(active?Expires:null);}
  public Task<(Guid Id,string Name,long Version)?> LoginAsync(string login,string password)=>throw new NotSupportedException();
  public Task<bool> IsActiveAsync(Guid id,long version){Calls++;return Task.FromResult(active);}
 }
 static ClaimsPrincipal Principal(Guid id,string? expiry)=>new(new ClaimsIdentity(new[]{new Claim(ClaimTypes.NameIdentifier,id.ToString()),new Claim("session_version","1"),new Claim(SessionLifetime.IdClaim,Guid.NewGuid().ToString())}.Concat(expiry is null?[]:new[]{new Claim(SessionLifetime.ExpiryClaim,expiry)}),"test"));
 [Theory]
 [InlineData(null)][InlineData("")][InlineData("not-a-date")][InlineData("999999999999999999")]
 public async Task Circuit_rejects_expired_missing_or_invalid_lifetime_before_using_account(string? expiry)
 {
  var sessions=new Sessions();var user=new CircuitUser(new State(Principal(Guid.NewGuid(),expiry)),sessions);
  await Assert.ThrowsAsync<RuleViolation>(user.GetIdAsync);Assert.Equal(0,sessions.Calls);
 }
 [Fact]
 public async Task Circuit_carries_absolute_expiry_and_still_checks_revocation()
 {
  var id=Guid.NewGuid();var expires=DateTimeOffset.UtcNow.AddHours(1);var claim=SessionLifetime.Claim(expires);
  var state=new State(Principal(id,claim.Value));var user=new CircuitUser(state,new Sessions{Expires=expires});var identity=await user.IdentityAsync();
  Assert.Equal(id,identity.UserId);Assert.Equal(expires.ToUnixTimeSeconds(),identity.ExpiresAt.ToUnixTimeSeconds());
  await Assert.ThrowsAsync<RuleViolation>(()=>new CircuitUser(state,new Sessions(false)).GetIdAsync());
 }
 [Fact]
 public async Task Background_identity_uses_renewed_server_expiry_and_rechecks_inside_transaction()
 {
  using var services=new ServiceCollection().BuildServiceProvider();var sessions=new Sessions{Expires=DateTimeOffset.UtcNow.AddSeconds(-1)};var user=new AgentRunUser(services,sessions);
  user.Bind(new(Guid.NewGuid(),1){ExpiresAt=DateTimeOffset.UtcNow.AddHours(1)});
  Assert.Equal("session_expired",(await Assert.ThrowsAsync<RuleViolation>(user.GetIdAsync)).Code);
  sessions.Expires=DateTimeOffset.UtcNow.AddHours(1);Assert.NotEqual(Guid.Empty,await user.GetIdAsync());
  var workspace=System.Reflection.DispatchProxy.Create<IWorkspace,SessionWorkspace>();var proxy=(SessionWorkspace)workspace;
  proxy.Expires=null;Assert.Equal("session_revoked",(await Assert.ThrowsAsync<RuleViolation>(()=>user.ValidateWithinAsync(workspace))).Code);
  proxy.Expires=sessions.Expires;await user.ValidateWithinAsync(workspace);Assert.Equal(2,proxy.Calls);
 }
 public class SessionWorkspace:System.Reflection.DispatchProxy
 {
  public DateTimeOffset? Expires;public int Calls;
  protected override object? Invoke(System.Reflection.MethodInfo? method,object?[]? args){Assert.Equal(nameof(IWorkspace.LoginSessionExpiryAsync),method!.Name);Calls++;return Task.FromResult(Expires);}
 }
 [Fact]
 public async Task Old_circuit_claim_uses_live_session_expiry_without_reloading()
 {
  var user=new CircuitUser(new State(Principal(Guid.NewGuid(),SessionLifetime.Claim(DateTimeOffset.UtcNow.AddMinutes(-1)).Value)),new Sessions());
  Assert.True((await user.IdentityAsync()).ExpiresAt>DateTimeOffset.UtcNow);
 }
 [Theory][InlineData("https://evil.example")][InlineData("//evil.example")][InlineData("/\\evil.example")][InlineData("/auth/logout")][InlineData("/login")]
 public void Login_return_target_cannot_leave_app_or_reenter_auth(string path)=>Assert.Equal("/",SessionLifetime.LocalReturnUrl(path));
 [Fact]
 public async Task Renewable_blazor_connections_do_not_close_at_the_original_cookie_expiry()
 {
  var builder=WebApplication.CreateBuilder();builder.Services.AddRazorComponents().AddInteractiveServerComponents();
  await using var app=builder.Build();app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
  var connections=((IEndpointRouteBuilder)app).DataSources.SelectMany(s=>s.Endpoints).SelectMany(e=>e.Metadata.OfType<HttpConnectionDispatcherOptions>()).ToArray();
  Assert.NotEmpty(connections);Assert.All(connections,c=>Assert.False(c.CloseOnAuthenticationExpiration));
 }
}
