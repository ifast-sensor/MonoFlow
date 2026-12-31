using System.Security.Cryptography;
using Microsoft.Extensions.Caching.Memory;
namespace MonoFlow.Web;
public sealed class WebAssetVersions(IWebHostEnvironment host,IMemoryCache cache)
{
 public string For(string path)=>cache.GetOrCreate("web-asset:"+path,entry=>
 {
  var file=host.WebRootFileProvider.GetFileInfo(path);if(!file.Exists){entry.AbsoluteExpirationRelativeToNow=TimeSpan.FromSeconds(10);return path;}
  entry.AddExpirationToken(host.WebRootFileProvider.Watch(path));
  using var stream=file.CreateReadStream();return path+"?v="+Convert.ToHexString(SHA256.HashData(stream));
 })!;
}
