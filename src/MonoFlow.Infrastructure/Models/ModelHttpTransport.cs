using System.Net;
using System.Net.Sockets;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

// Resolve and check at the connection boundary, then connect to that exact IP to prevent DNS rebinding.
public static class ModelHttpTransport
{
 public static SocketsHttpHandler Create()=>new()
 {
  AllowAutoRedirect=false,UseCookies=false,UseProxy=false,ConnectTimeout=TimeSpan.FromSeconds(10),
  ConnectCallback=async(context,token)=>await ConnectAsync(context.DnsEndPoint,token,Dns.GetHostAddressesAsync,ConnectSocket)
 };
 internal static async Task<Stream> ConnectAsync(DnsEndPoint endpoint,CancellationToken token,
  Func<string,CancellationToken,Task<IPAddress[]>> resolve,Func<IPEndPoint,CancellationToken,Task<Stream>> connect)
 {
  token.ThrowIfCancellationRequested();
  ModelEndpointGuard.AssertModelHost(new UriBuilder("http",endpoint.Host,endpoint.Port).Uri.AbsoluteUri);
  var addresses=IPAddress.TryParse(endpoint.Host,out var literal)?new[]{literal}:await resolve(endpoint.Host,token);
  // Reject a mixed answer before opening any socket; a retry must not reach a forbidden address.
  foreach(var address in addresses)ModelEndpointGuard.AssertAddress(address);
  SocketException? failure=null;
  foreach(var address in addresses)
  {
   token.ThrowIfCancellationRequested();
   try{return await connect(new IPEndPoint(address,endpoint.Port),token);}
   catch(SocketException error){failure=error;}
  }
  throw failure??new SocketException((int)SocketError.HostNotFound);
 }
 static async Task<Stream> ConnectSocket(IPEndPoint endpoint,CancellationToken token)
 {
  var socket=new Socket(endpoint.AddressFamily,SocketType.Stream,ProtocolType.Tcp){NoDelay=true};
  try{await socket.ConnectAsync(endpoint,token);return new NetworkStream(socket,ownsSocket:true);}
  catch{socket.Dispose();throw;}
 }
}
