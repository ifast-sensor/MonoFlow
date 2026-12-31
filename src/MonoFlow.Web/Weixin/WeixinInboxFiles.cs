using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using MonoFlow.Application;
namespace MonoFlow.Web;

internal sealed record WeixinInput(string Context,string Text,WeixinUpload[] Files,MessageConfirmationTarget? Confirmation=null,Guid? ConfirmationGeneration=null);
internal sealed record WeixinUpload(Guid Id,string Name,long Size,string Sha256);

public sealed partial class WeixinClient
{
 const int ChunkBytes=512*1024;
 internal static bool HasFiles(JsonElement msg)=>Items(msg).Any(i=>i.TryGetProperty("image_item",out _)||i.TryGetProperty("file_item",out _));
 internal string PackInput(JsonElement raw,WeixinUpload[] files,MessageConfirmationTarget? confirmation=null,Guid? generation=null)
  =>Seal(JsonSerializer.Serialize(new WeixinInput(Field(raw,"context_token"),MessageText(raw),files,confirmation,confirmation is null?null:generation)));
 IDataProtector ChunkKey(Guid message,Guid upload,int part)=>secrets.CreateProtector($"media/{message:N}/{upload:N}/{part}");

 internal async Task<WeixinUpload[]> StoreFilesAsync(IWorkspace w,Guid message,List<ConversationUpload> uploads,CancellationToken ct){
  if(uploads.Count==0)return [];
  var buffer=new byte[ChunkBytes];
  foreach(var upload in uploads){
   await using var stream=upload.OpenRead();
   for(int part=0;stream.Position<stream.Length;part++){
    var count=await stream.ReadAtLeastAsync(buffer,buffer.Length,false,ct);
    var data=ChunkKey(message,upload.Id,part).Protect(count==buffer.Length?buffer:buffer[..count]);
    await w.SaveWeixinChunkAsync(message,upload.Id,part,data);
   }
  }
  return uploads.Select(f=>new WeixinUpload(f.Id,f.Name,f.Size,f.Sha256)).ToArray();
 }

 internal async Task<IncomingFiles> RestoreFilesAsync(IWorkspace w,Guid message,WeixinUpload[] uploads,CancellationToken ct){
  var files=new IncomingFiles();
  try{
   foreach(var f in uploads){
    var temp=new StagedUploadFile(Path.GetTempFileName(),f.Name,f.Size,f.Sha256);
    files.Add(f.Id,temp,false);
    await using var output=File.OpenWrite(temp.Path);
    for(int part=0;output.Position<f.Size;part++){
     var bytes=ChunkKey(message,f.Id,part).Unprotect(await w.WeixinChunkAsync(message,f.Id,part));
     if(bytes.Length!=Math.Min(ChunkBytes,f.Size-output.Position))throw new InvalidDataException("微信暂存附件长度不一致。");
     await output.WriteAsync(bytes,ct);
    }
   }
   return files;
  }catch{files.Dispose();throw;}
 }
}
