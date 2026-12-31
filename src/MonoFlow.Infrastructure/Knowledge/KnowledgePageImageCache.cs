using System.Security.Cryptography;
using MonoFlow.Application;
using MonoFlow.Domain;
using SkiaSharp;
namespace MonoFlow.Infrastructure;
public sealed class KnowledgePageImageCache(IUnitOfWork database,KnowledgePageCachePolicy policy)
{
 public const string Renderer="pdfium-pdftoimage-5.2.1-dpi200-white-noannotations-png-v1";
 public bool Enabled=>policy.Enabled;
 public async Task<byte[]?> ReadAsync(KnowledgeJob job,int page)
 {
  if(!Enabled)return null;var image=await database.RunBusinessAsync(db=>db.ReadKnowledgePageImageAsync(job,page,Renderer,policy.RetentionDays));if(image is null)return null;
  if(Convert.ToHexString(SHA256.HashData(image.Data))==image.Sha256&&ValidPng(image.Data))return image.Data;
  await database.RunBusinessAsync(db=>db.RemoveKnowledgePageImageAsync(job,page,Renderer));return null;
 }
 public Task<bool> StoreAsync(KnowledgeJob job,int page,byte[] bytes)
 {
  if(!Enabled||!ValidPng(bytes))return Task.FromResult(false);
  return database.RunBusinessAsync(db=>db.StoreKnowledgePageImageAsync(job,page,Renderer,new(){Data=bytes,Sha256=Convert.ToHexString(SHA256.HashData(bytes))},policy));
 }
 public Task<int> CleanAsync()=>database.RunBusinessAsync(db=>db.CleanKnowledgePageImagesAsync(policy));
 public static bool ValidPng(byte[] bytes)
 {
  if(bytes.Length is <8 or >33554432||!bytes.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}))return false;
  try{using var stream=new SKMemoryStream(bytes);using var codec=SKCodec.Create(stream);return codec is not null&&codec.FrameCount<=1&&codec.Info.Width is >0 and <=6000&&codec.Info.Height is >0 and <=6000&&(long)codec.Info.Width*codec.Info.Height<=12000000;}catch{return false;}
 }
}
