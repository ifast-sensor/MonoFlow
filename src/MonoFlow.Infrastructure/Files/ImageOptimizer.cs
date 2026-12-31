using MonoFlow.Application;
using MonoFlow.Domain;
using SkiaSharp;
namespace MonoFlow.Infrastructure;

// Shared by uploads and the image tool. Bounded work, never inside a business transaction.
public sealed class ImageOptimizer:IImageOptimizer
{
 static readonly SemaphoreSlim Slots=new(2);
 static readonly SKSamplingOptions Sampling=new(SKFilterMode.Linear,SKMipmapMode.None);
 public async Task<OptimizedImage> OptimizeAsync(byte[] data,ImageUsage usage=ImageUsage.Document,CancellationToken token=default)
 {
  if(data.Length is <24 or >FileUploadLimits.MaximumBytes)throw new RuleViolation("请选择非空且不超过 50 MB 的图片。");
  await Slots.WaitAsync(token);
  try{return await Task.Run(()=>Optimize(data,usage,token),token);}finally{Slots.Release();}
 }
 static OptimizedImage Optimize(byte[] data,ImageUsage usage,CancellationToken token)
 {
  token.ThrowIfCancellationRequested();using var stream=new SKMemoryStream(data);using var codec=SKCodec.Create(stream);
  if(codec is null||codec.EncodedFormat is not(SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png))throw new RuleViolation("图片内容无效或格式不支持。请上传 JPEG 或 PNG。");
  var info=codec.Info;var png=codec.EncodedFormat==SKEncodedImageFormat.Png;
  if(info.Width<=0||info.Height<=0||info.Width>16000||info.Height>16000||(long)info.Width*info.Height>(png?20_000_000:64_000_000))throw new RuleViolation("图片像素过大，请使用普通拍照模式后重试。");
  if(codec.FrameCount>1)throw new RuleViolation("暂不支持压缩动态图，请上传静态 JPEG 或 PNG。");
  var edge=usage==ImageUsage.Product?2560:3840;var mime=png?"image/png":"image/jpeg";
  // Small JPEGs need no lossy re-encoding. Strip EXIF/XMP without touching pixels.
  if(!png&&codec.EncodedOrigin==SKEncodedOrigin.TopLeft&&Math.Max(info.Width,info.Height)<=edge&&data.Length<=512*1024){var clean=StripJpegMetadata(data);ImageContent.Validate(clean,FileUploadLimits.MaximumBytes);return new(clean,mime,info.Width,info.Height,!data.AsSpan().SequenceEqual(clean));}
  var scale=Math.Min(1f,(float)edge/Math.Max(info.Width,info.Height));var size=codec.GetScaledDimensions(png?scale:(float)(Math.Ceiling(scale*8)/8));
  if((long)size.Width*size.Height>20_000_000)throw new RuleViolation("图片像素过大，请使用普通拍照模式后重试。");
  using var srgb=SKColorSpace.CreateSrgb();using var decoded=new SKBitmap(new SKImageInfo(size.Width,size.Height,SKColorType.Bgra8888,SKAlphaType.Premul,srgb));
  if(codec.GetPixels(decoded.Info,decoded.GetPixels())!=SKCodecResult.Success)throw new RuleViolation("图片内容不完整或损坏，请重新上传。");
  token.ThrowIfCancellationRequested();var swap=codec.EncodedOrigin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
  var w=decoded.Width;var h=decoded.Height;var orientedW=swap?h:w;var orientedH=swap?w:h;var factor=Math.Min(1d,(double)edge/Math.Max(orientedW,orientedH));
  var width=Math.Max(1,(int)Math.Round(orientedW*factor));var height=Math.Max(1,(int)Math.Round(orientedH*factor));
  using var output=new SKBitmap(new SKImageInfo(width,height,SKColorType.Bgra8888,SKAlphaType.Premul,srgb));
  using(var canvas=new SKCanvas(output)){
   canvas.Clear(png?SKColors.Transparent:SKColors.White);canvas.Scale((float)width/orientedW,(float)height/orientedH);
   var matrix=codec.EncodedOrigin switch{
    SKEncodedOrigin.TopRight=>new SKMatrix(-1,0,w,0,1,0,0,0,1),
    SKEncodedOrigin.BottomRight=>new SKMatrix(-1,0,w,0,-1,h,0,0,1),
    SKEncodedOrigin.BottomLeft=>new SKMatrix(1,0,0,0,-1,h,0,0,1),
    SKEncodedOrigin.LeftTop=>new SKMatrix(0,1,0,1,0,0,0,0,1),
    SKEncodedOrigin.RightTop=>new SKMatrix(0,-1,h,1,0,0,0,0,1),
    SKEncodedOrigin.RightBottom=>new SKMatrix(0,-1,h,-1,0,w,0,0,1),
    SKEncodedOrigin.LeftBottom=>new SKMatrix(0,1,0,-1,0,w,0,0,1),_=>SKMatrix.Identity};
   canvas.Concat(matrix);using var image=SKImage.FromBitmap(decoded);canvas.DrawImage(image,0,0,Sampling);
  }
  token.ThrowIfCancellationRequested();using var encoded=output.Encode(png?SKEncodedImageFormat.Png:SKEncodedImageFormat.Jpeg,usage==ImageUsage.Product?85:90);var bytes=encoded.ToArray();
  // Do not replace an already small image with a larger encoding, unless orientation/size needs correction.
  if(width==info.Width&&height==info.Height&&codec.EncodedOrigin==SKEncodedOrigin.TopLeft&&bytes.Length>=data.Length*(png?1:.9)){var original=png?data:StripJpegMetadata(data);try{ImageContent.Validate(original,FileUploadLimits.MaximumBytes);return new(original,mime,width,height,!data.AsSpan().SequenceEqual(original));}catch(RuleViolation){/* Normalize valid PNG variants to the stored format. */}}
  ImageContent.Validate(bytes,FileUploadLimits.MaximumBytes);return new(bytes,mime,width,height,true);
 }
 static byte[] StripJpegMetadata(byte[] data)
 {
  using var output=new MemoryStream();output.Write(data,0,2);var at=2;
  while(at+4<=data.Length){var start=at;if(data[at++]!=255)throw new RuleViolation("JPEG 内容无效。");while(at<data.Length&&data[at]==255)at++;if(at>=data.Length)break;var marker=data[at++];
   if(marker==0xda){output.Write(data,start,data.Length-start);return output.ToArray();}
   var count=(data[at]<<8)|data[at+1];if(count<2||at+count>data.Length)throw new RuleViolation("JPEG 内容无效。");at+=count;
   if(marker is not(0xe1 or 0xed or 0xfe))output.Write(data,start,at-start);
  }
  throw new RuleViolation("JPEG 内容无效。");
 }
}
