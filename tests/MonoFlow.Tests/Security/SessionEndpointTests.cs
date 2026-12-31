using System.Net;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MonoFlow.Application;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;

public sealed class SessionEndpointTests
{
 [Theory][InlineData(false)][InlineData(true)]
 public async Task Remembered_login_persists_for_30_days_and_logout_rejects_replayed_cookie(bool remember)
 {
  await using var host=await Host.Start();var token=await host.Client.GetStringAsync("/token");var before=DateTimeOffset.UtcNow;
  var fields=new List<(string,string)>{("__RequestVerificationToken",token),("login","test"),("password","test")};
  if(remember)fields.Add(("remember","true"));
  var login=await host.Post("/auth/login",fields.ToArray());Assert.Equal(HttpStatusCode.Redirect,login.StatusCode);
  var cookie=Assert.Single(login.Headers.GetValues("Set-Cookie"));
  Assert.Equal(remember,cookie.Contains("expires=",StringComparison.OrdinalIgnoreCase));Assert.Contains("httponly",cookie.ToLowerInvariant());
  var session=Assert.Single(host.Sessions.Values);var duration=remember?TimeSpan.FromDays(30):TimeSpan.FromHours(8);
  Assert.InRange(session.Value,before.Add(duration).AddSeconds(-1),DateTimeOffset.UtcNow.Add(duration));
  // A new client with only the saved cookie can resume; replaying it after logout must fail.
  using var resumed=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false}){BaseAddress=host.Client.BaseAddress};
  resumed.DefaultRequestHeaders.Add("Cookie",cookie.Split(';')[0]);
  Assert.Equal(HttpStatusCode.OK,(await resumed.GetAsync("/files/test")).StatusCode);
  token=await host.Client.GetStringAsync("/token");
  Assert.Equal(HttpStatusCode.Redirect,(await host.Post("/auth/logout",("__RequestVerificationToken",token))).StatusCode);
  Assert.Empty(host.Sessions.Values);Assert.Equal(HttpStatusCode.Unauthorized,(await resumed.GetAsync("/files/test")).StatusCode);
 }
 [Fact]public async Task Remembered_session_near_expiry_is_not_extended_by_activity_and_expired_session_is_rejected()
 {
  await using var host=await Host.Start();var token=await host.Client.GetStringAsync("/token");
  await host.Post("/auth/login",("__RequestVerificationToken",token),("login","test"),("password","test"),("remember","true"));
  token=await host.Client.GetStringAsync("/token");var id=Assert.Single(host.Sessions.Values).Key;
  var expires=DateTimeOffset.UtcNow.AddHours(1);host.Sessions.Values[id]=expires;
  var response=await host.Post("/auth/session",("__RequestVerificationToken",token),("sessionId",id.ToString()),("active","true"));
  Assert.Equal(HttpStatusCode.OK,response.StatusCode);Assert.Equal(0,host.Sessions.Renewals);Assert.Equal(expires,host.Sessions.Values[id]);
  Assert.False(response.Headers.Contains("Set-Cookie"));
  host.Sessions.Values[id]=DateTimeOffset.UtcNow.AddSeconds(-1);
  Assert.Equal(HttpStatusCode.Unauthorized,(await host.Client.GetAsync("/files/test")).StatusCode);
 }
 [Fact]public async Task Cookie_renewal_requires_bound_session_and_antiforgery_and_logout_revokes_it()
 {
  await using var host=await Host.Start();var token=await host.Client.GetStringAsync("/token");
  var login=await host.Post("/auth/login",("__RequestVerificationToken",token),("login","test"),("password","test"),("returnUrl","/xiaoyi"));
  Assert.Equal(HttpStatusCode.Redirect,login.StatusCode);Assert.Equal("/xiaoyi",login.Headers.Location!.OriginalString);
  token=await host.Client.GetStringAsync("/token");var id=Assert.Single(host.Sessions.Values).Key;
  host.Sessions.Values[id]=DateTimeOffset.UtcNow.AddHours(3);
  Assert.Equal(HttpStatusCode.OK,(await host.Post("/auth/session",("__RequestVerificationToken",token),("sessionId",id.ToString()),("active","false"))).StatusCode);Assert.Equal(0,host.Sessions.Renewals);
  Assert.Equal(HttpStatusCode.BadRequest,(await host.Post("/auth/session",("sessionId",id.ToString()),("active","true"))).StatusCode);Assert.Equal(0,host.Sessions.Renewals);
  Assert.Equal(HttpStatusCode.Unauthorized,(await host.Post("/auth/session",("__RequestVerificationToken",token),("sessionId",Guid.NewGuid().ToString()),("active","true"))).StatusCode);
  Assert.Equal(HttpStatusCode.OK,(await host.Post("/auth/session",("__RequestVerificationToken",token),("sessionId",id.ToString()),("active","true"))).StatusCode);Assert.Equal(1,host.Sessions.Renewals);Assert.True(host.Sessions.Values[id]>DateTimeOffset.UtcNow.AddHours(7));
  Assert.Equal(HttpStatusCode.Redirect,(await host.Post("/auth/logout",("__RequestVerificationToken",token))).StatusCode);Assert.Empty(host.Sessions.Values);
  Assert.Equal(HttpStatusCode.Unauthorized,(await host.Client.GetAsync("/files/test")).StatusCode);
 }
 [Fact]public async Task Revoked_session_returns_401_for_data_and_safe_login_redirect_for_pages()
 {
  await using var host=await Host.Start();var token=await host.Client.GetStringAsync("/token");await host.Post("/auth/login",("__RequestVerificationToken",token),("login","test"),("password","test"));
  host.Sessions.Values.Clear();Assert.Equal(HttpStatusCode.Unauthorized,(await host.Client.GetAsync("/files/test")).StatusCode);
  var page=await host.Client.GetAsync("/protected?tab=1");Assert.Equal(HttpStatusCode.Redirect,page.StatusCode);Assert.Equal("/login?returnUrl=%2Fprotected%3Ftab%3D1",page.Headers.Location!.OriginalString);
 }
 sealed class Host(WebApplication app,HttpClient client,Sessions sessions):IAsyncDisposable
 {
  public HttpClient Client=>client;public Sessions Sessions=>sessions;
  public Task<HttpResponseMessage> Post(string path,params (string Key,string Value)[] values)=>client.PostAsync(path,new FormUrlEncodedContent(values.Select(v=>new KeyValuePair<string,string>(v.Key,v.Value))));
  public static async Task<Host> Start(){
   var builder=WebApplication.CreateBuilder();builder.WebHost.UseUrls("http://127.0.0.1:0");builder.Logging.ClearProviders();var sessions=new Sessions();
   builder.Services.AddSingleton<IAuthenticationService>(sessions);builder.Services.AddSingleton<AgentRunService>();builder.Services.AddAntiforgery();builder.Services.AddAuthorization();builder.Services.AddRateLimiter(o=>o.AddFixedWindowLimiter("login",l=>{l.PermitLimit=100;l.Window=TimeSpan.FromMinutes(1);}));
   builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(SessionEndpoints.ConfigureCookie);
   var app=builder.Build();app.UseAuthentication();app.UseAuthorization();app.UseRateLimiter();app.UseAntiforgery();app.MapSessions();
   app.MapGet("/token",(HttpContext context,IAntiforgery csrf)=>csrf.GetAndStoreTokens(context).RequestToken!);app.MapGet("/files/test",()=>"file").RequireAuthorization();app.MapGet("/protected",()=>"page").RequireAuthorization();await app.StartAsync();
   return new(app,new HttpClient(new HttpClientHandler{AllowAutoRedirect=false,UseCookies=true}){BaseAddress=new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single())},sessions);
  }
  public async ValueTask DisposeAsync(){client.Dispose();await app.DisposeAsync();}
 }
 sealed class Sessions:IAuthenticationService
 {
  readonly Guid user=Guid.NewGuid();public Dictionary<Guid,DateTimeOffset> Values=[];public int Renewals;
  public Task<(Guid Id,string Name,long Version)?> LoginAsync(string login,string password)=>Task.FromResult<(Guid,string,long)?>((user,"Test",1));
  public Task<bool> IsActiveAsync(Guid userId,long version)=>Task.FromResult(userId==user&&version==1);
  public Task CreateSessionAsync(Guid id,Guid userId,long version,DateTimeOffset expires){Values.Add(id,expires);return Task.CompletedTask;}
  public Task<DateTimeOffset?> SessionExpiryAsync(Guid id,Guid userId,long version)=>Task.FromResult<DateTimeOffset?>(userId==user&&version==1&&Values.TryGetValue(id,out var expiry)?expiry:null);
  public Task<DateTimeOffset?> RenewSessionAsync(Guid id,Guid userId,long version,DateTimeOffset expires){Renewals++;Values[id]=expires;return Task.FromResult<DateTimeOffset?>(expires);}
  public Task RevokeSessionAsync(Guid id,Guid userId){Values.Remove(id);return Task.CompletedTask;}
 }
}
