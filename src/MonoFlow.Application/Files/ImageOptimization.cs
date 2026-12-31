using MonoFlow.Domain;
namespace MonoFlow.Application;

public enum ImageUsage { Document, Product }
public sealed record OptimizedImage(byte[] Data,string ContentType,int Width,int Height,bool Changed);
public interface IImageOptimizer
{
 Task<OptimizedImage> OptimizeAsync(byte[] data,ImageUsage usage=ImageUsage.Document,CancellationToken token=default);
}
// 上传图片先优化，再计算哈希、幂等键和入库；只保存处理后的文件，各上传入口共用此顺序。
public static class ImageUploads
{
 public static async Task<byte[]> PrepareAsync(string name,byte[] data,IImageOptimizer? images,ImageUsage usage=ImageUsage.Document,CancellationToken token=default)
 {
  var extension=Path.GetExtension(name).ToLowerInvariant();
  if(extension is not(".png" or ".jpg" or ".jpeg")||images is null)return data;
  var result=await images.OptimizeAsync(data,usage,token);
  if(result.ContentType!=(extension==".png"?"image/png":"image/jpeg"))throw new RuleViolation("图片内容与扩展名不一致。");
  return result.Data;
 }
}
