using System.Net;
using System.Net.Sockets;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class ModelHttpTransportTests
{
 sealed class BrokenEventStream:HttpContent
 {
  protected override bool TryComputeLength(out long length){length=0;return false;}
  protected override Task SerializeToStreamAsync(Stream stream,TransportContext? context)=>throw new IOException("stream unavailable");
 }
 sealed class TrackedResponse:HttpResponseMessage
 {
  public bool Closed{get;private set;}
  protected override void Dispose(bool disposing){Closed=true;base.Dispose(disposing);}
 }
 sealed class Reply(HttpResponseMessage response):HttpMessageHandler
 {
  protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)=>Task.FromResult(response);
 }

 [Theory]
 [InlineData(true)]
 [InlineData(false)]
 public async Task Model_stream_is_released_on_open_error_or_owned_by_the_caller(bool fail)
 {
  using var response=new TrackedResponse{Content=fail?new BrokenEventStream():new StringContent("data: ok")};
  response.Content.Headers.ContentType=new("text/event-stream");
  using var inner=new HttpClient(new Reply(response));
  var connection=new ModelConnection{CompanyId=default,VersionId=default,BaseUrl="",Model="",Ciphertext=""};
  using var client=new HttpClient(new ChatTransportMetrics(inner,connection,false));
  Task<HttpResponseMessage> Open()=>client.GetAsync("https://model.example/",HttpCompletionOption.ResponseHeadersRead);
  if(fail)await Assert.ThrowsAsync<HttpRequestException>(Open);
  else{
   using var result=await Open();
   Assert.False(response.Closed);
   Assert.Equal("data: ok",await result.Content.ReadAsStringAsync());
  }
  Assert.True(response.Closed);
 }

 [Theory]
 [InlineData("169.254.169.254")][InlineData("100.100.100.200")]
 [InlineData("::ffff:169.254.169.254")][InlineData("::ffff:100.100.100.200")]
 [InlineData("fd00:ec2::2024")]
 public async Task Dns_aliases_and_mixed_answers_are_rejected_before_any_connection(string forbidden)
 {
  var connections=0;
  await Assert.ThrowsAsync<RuleViolation>(()=>ModelHttpTransport.ConnectAsync(new("model.example",443),default,
   (_,_)=>Task.FromResult(new[]{IPAddress.Parse("10.0.0.5"),IPAddress.Parse(forbidden)}),
   (_,_)=>{connections++;return Task.FromResult<Stream>(new MemoryStream());}));
  Assert.Equal(0,connections);
 }
 [Fact]public async Task Connection_uses_only_checked_numeric_endpoints_and_can_fall_back()
 {
  var lookups=0;var targets=new List<IPEndPoint>();using var stream=new MemoryStream();
  var addresses=new[]{IPAddress.IPv6Loopback,IPAddress.Parse("192.168.1.20")};
  var connected=await ModelHttpTransport.ConnectAsync(new("model.example",11434),default,
   (_,_)=>{lookups++;return Task.FromResult(addresses);},
   (endpoint,_)=>{targets.Add(endpoint);if(targets.Count==1)throw new SocketException((int)SocketError.ConnectionRefused);return Task.FromResult<Stream>(stream);});
  Assert.Same(stream,connected);Assert.Equal(1,lookups);Assert.Equal(addresses,targets.Select(e=>e.Address));Assert.All(targets,e=>Assert.Equal(11434,e.Port));
 }
 [Fact]public async Task Local_literal_does_not_require_dns_and_cancellation_stops_before_network()
 {
  using var stream=new MemoryStream();
  var connected=await ModelHttpTransport.ConnectAsync(new("127.0.0.1",1234),default,
   (_,_)=>throw new Exception("Unexpected DNS lookup"),(ep,_)=>{Assert.Equal(IPAddress.Loopback,ep.Address);return Task.FromResult<Stream>(stream);});
  Assert.Same(stream,connected);
  await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>ModelHttpTransport.ConnectAsync(new("model.example",443),new CancellationToken(true),
   (_,_)=>throw new Exception("Unexpected DNS lookup"),(_,_)=>throw new Exception("Unexpected connection")));
 }
 [Fact]public void All_model_clients_share_a_handler_that_cannot_redirect_or_delegate_dns_to_a_proxy()
 {
  using var handler=ModelHttpTransport.Create();
  Assert.False(handler.AllowAutoRedirect);Assert.False(handler.UseProxy);Assert.False(handler.UseCookies);Assert.NotNull(handler.ConnectCallback);
 }
}
