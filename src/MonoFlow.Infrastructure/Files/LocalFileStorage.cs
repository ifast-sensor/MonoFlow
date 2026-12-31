using System.Security.Cryptography;
using MonoFlow.Application;
namespace MonoFlow.Infrastructure;
public sealed class LocalFileStorage(string root):IFileStorage
{
 public string Root{get;}=Path.GetFullPath(root);
 public string PathFor(Guid id)=>Path.Combine(Root,id.ToString("N")+".bin");
 public async Task<StoredFileContent> WriteAsync(Stream source,CancellationToken token=default)
 {
  Directory.CreateDirectory(Root);var id=Guid.NewGuid();var temporary=PathFor(id)+".upload";
  try
  {
   long size=0;using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
   await using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,81920,FileOptions.Asynchronous))
   {
    var buffer=new byte[81920];int count;
    while((count=await source.ReadAsync(buffer,token))>0){await output.WriteAsync(buffer.AsMemory(0,count),token);hash.AppendData(buffer,0,count);size+=count;}
    await output.FlushAsync(token);
   }
   token.ThrowIfCancellationRequested();File.Move(temporary,PathFor(id));return new(id,size,Convert.ToHexString(hash.GetHashAndReset()));
  }
  finally{if(File.Exists(temporary))File.Delete(temporary);}
 }
 public Task<Stream> OpenReadAsync(Guid id,CancellationToken token=default){token.ThrowIfCancellationRequested();return Task.FromResult<Stream>(new FileStream(PathFor(id),FileMode.Open,FileAccess.Read,FileShare.Read,81920,FileOptions.Asynchronous|FileOptions.SequentialScan));}
 public Task DeleteAsync(Guid id,CancellationToken token=default){token.ThrowIfCancellationRequested();File.Delete(PathFor(id));return Task.CompletedTask;}
 public async Task VerifyAsync(Guid id,string expected,CancellationToken token=default){await using var stream=await OpenReadAsync(id,token);if(Convert.ToHexString(await SHA256.HashDataAsync(stream,token))!=expected)throw new InvalidOperationException("File checksum mismatch: "+id);}
}
