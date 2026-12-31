using System.Security.Cryptography;
using MonoFlow.Domain;
using MonoFlow.Application;
namespace MonoFlow.Web;
public sealed record StagedUploadFile(string Path,string Name,long Size,string Sha256);
// The caller owns these temporary files. Original names are never used as paths.
public static class FileUploadStaging
{
 internal delegate ValueTask<int> ReadChunk(Memory<byte> buffer,CancellationToken token);
 public static Task<StagedUploadFile> StageAsync(string name,long declaredLength,Stream input,Func<long,Task>? progress=null,CancellationToken token=default,IImageOptimizer? images=null)
 {
  return CopyAsync(name,input.ReadAsync,declaredLength,FileUploadLimits.MaximumBytes,progress,token,images);
 }
 internal static Task<StagedUploadFile> StageBoundedAsync(string name,ReadChunk read,long maximum,CancellationToken token)
  =>CopyAsync(name,read,null,maximum,null,token,null);
 static async Task<StagedUploadFile> CopyAsync(string name,ReadChunk read,long? declaredLength,long maximum,Func<long,Task>? progress,CancellationToken token,IImageOptimizer? images)
 {
  if(declaredLength<=0||declaredLength>maximum)throw new RuleViolation("请选择非空且不超过 50 MB 的文件。");
  name=System.IO.Path.GetFileName(name.Replace('\\','/'));Rules.Required(name,"文件名",180);
  if(System.IO.Path.GetExtension(name).ToLowerInvariant() is not(".pdf" or ".png" or ".jpg" or ".jpeg" or ".txt" or ".md" or ".docx" or ".xlsx"))throw new RuleViolation("当前支持 PDF、PNG、JPG、UTF-8 TXT、MD、DOCX 和 XLSX。");
  var path=System.IO.Path.GetTempFileName();
  try
  {
   long total=0;using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
   await using(var output=new FileStream(path,FileMode.Open,FileAccess.Write,FileShare.None,65536,FileOptions.Asynchronous))
   {
    var buffer=new byte[65536];int count;
    while((count=await read(buffer,token))>0){
     total+=count;
     if(total>declaredLength)throw new RuleViolation("文件读取长度与声明大小不一致，请重新选择。");
     if(total>maximum)throw new RuleViolation("附件超过本次可用容量。","upload_size_limit");
     hash.AppendData(buffer,0,count);
     await output.WriteAsync(buffer.AsMemory(0,count),token);
     if(progress is not null)await progress(total);
    }
   }
   token.ThrowIfCancellationRequested();
   if(total==0)throw new RuleViolation("请选择非空文件。");
   if(declaredLength.HasValue&&total!=declaredLength)throw new RuleViolation("文件读取长度与声明大小不一致，请重新选择。");
   if(images is not null&&System.IO.Path.GetExtension(name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg"){
    var bytes=await ImageUploads.PrepareAsync(name,await File.ReadAllBytesAsync(path,token),images,token:token);await File.WriteAllBytesAsync(path,bytes,token);
    return new(path,name,bytes.LongLength,Convert.ToHexString(SHA256.HashData(bytes)));
   }
   return new(path,name,total,Convert.ToHexString(hash.GetHashAndReset()));
  }
  catch{File.Delete(path);throw;}
 }
 public static void Delete(StagedUploadFile? file){if(file is null)return;try{File.Delete(file.Path);}catch(IOException){}catch(UnauthorizedAccessException){}}
}
