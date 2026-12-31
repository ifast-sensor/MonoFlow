using System.Security.Cryptography;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using MonoFlow.Web;
using SkiaSharp;
using Xunit;
namespace MonoFlow.Tests;
public sealed class ImageOptimizationTests
{
 internal static byte[] DocumentPhoto(int width=4800,int height=3200)
 {
  using var bitmap=new SKBitmap(width,height);using var canvas=new SKCanvas(bitmap);canvas.Clear(SKColors.White);
  using var paint=new SKPaint{Color=SKColors.Black,IsAntialias=true};using var font=new SKFont(SKTypeface.Default,32);
  for(var y=90;y<height;y+=74){canvas.DrawText("Receipt 2026-11-04 | SO-2026-000028 | 13800000008 | 200.00 / 20.00",60,y,font,paint);canvas.DrawLine(45,y+12,width-45,y+12,paint);}
  using var jpeg=bitmap.Encode(SKEncodedImageFormat.Jpeg,100);return jpeg.ToArray();
 }
 [Fact]public async Task Image_optimization_bounds_photos_preserves_aspect_and_never_enlarges()
 {
  var images=new ImageOptimizer();var source=DocumentPhoto();var document=await images.OptimizeAsync(source);var product=await images.OptimizeAsync(source,ImageUsage.Product);
  Assert.True(document.Changed);Assert.Equal((3840,2560),(document.Width,document.Height));Assert.Equal((2560,1707),(product.Width,product.Height));Assert.True(document.Data.Length<source.Length);Assert.True(product.Data.Length<document.Data.Length);Assert.Equal("image/jpeg",ImageContent.Validate(document.Data,FileUploadLimits.MaximumBytes));
  var small=DocumentPhoto(600,400);var retained=await images.OptimizeAsync(small);Assert.Equal((600,400),(retained.Width,retained.Height));Assert.Equal(small,retained.Data);Assert.False(retained.Changed);
  if(Environment.GetEnvironmentVariable("MONOFLOW_IMAGE_QA_DIR") is {Length:>0} path){Directory.CreateDirectory(path);await File.WriteAllBytesAsync(Path.Combine(path,"document-before.jpg"),source);await File.WriteAllBytesAsync(Path.Combine(path,"document-after.jpg"),document.Data);await File.WriteAllTextAsync(Path.Combine(path,"sizes.txt"),$"before={source.Length}; document={document.Data.Length}; product={product.Data.Length}");}
 }
 static byte[] Oriented(byte[] jpeg,int orientation)
 {
  byte[] exif=[0xff,0xe1,0,34,69,120,105,102,0,0,73,73,42,0,8,0,0,0,1,0,18,1,3,0,1,0,0,0,(byte)orientation,0,0,0,0,0,0,0];return [..jpeg[..2],..exif,..jpeg[2..]];
 }
 [Theory][InlineData(1,0)][InlineData(2,1)][InlineData(3,3)][InlineData(4,2)][InlineData(5,0)][InlineData(6,2)][InlineData(7,3)][InlineData(8,1)]
 public async Task Image_optimization_handles_all_phone_orientations_before_removing_exif(int orientation,int corner)
 {
  using var bitmap=new SKBitmap(120,80);using(var canvas=new SKCanvas(bitmap)){using var paint=new SKPaint();SKColor[] colors=[SKColors.Red,SKColors.Lime,SKColors.Blue,SKColors.Yellow];for(var i=0;i<4;i++){paint.Color=colors[i];canvas.DrawRect(i%2*60,i/2*40,60,40,paint);}}
  using var encoded=bitmap.Encode(SKEncodedImageFormat.Jpeg,100);var source=Oriented(encoded.ToArray(),orientation);var result=await new ImageOptimizer().OptimizeAsync(source);
  Assert.Equal(orientation>=5?(80,120):(120,80),(result.Width,result.Height));using var decoded=SKBitmap.Decode(result.Data);var color=decoded.GetPixel(10,10);SKColor[] expected=[SKColors.Red,SKColors.Lime,SKColors.Blue,SKColors.Yellow];Assert.InRange(Math.Abs(color.Red-expected[corner].Red),0,10);Assert.InRange(Math.Abs(color.Green-expected[corner].Green),0,10);Assert.InRange(Math.Abs(color.Blue-expected[corner].Blue),0,10);
  using var stream=new SKMemoryStream(result.Data);using var codec=SKCodec.Create(stream);Assert.Equal(SKEncodedOrigin.TopLeft,codec.EncodedOrigin);
 }
 [Fact]public async Task Image_optimization_preserves_png_transparency_and_rejects_corruption_and_cancellation()
 {
  using var bitmap=new SKBitmap(3000,1500);using(var canvas=new SKCanvas(bitmap)){canvas.Clear(SKColors.Transparent);using var paint=new SKPaint{Color=SKColors.Red};canvas.DrawRect(600,300,600,300,paint);}using var png=bitmap.Encode(SKEncodedImageFormat.Png,100);var images=new ImageOptimizer();var output=await images.OptimizeAsync(png.ToArray(),ImageUsage.Product);Assert.Equal("image/png",output.ContentType);Assert.Equal((2560,1280),(output.Width,output.Height));using var decoded=SKBitmap.Decode(output.Data);Assert.Equal(0,decoded.GetPixel(0,0).Alpha);Assert.Equal(255,decoded.GetPixel(700,350).Alpha);
  await Assert.ThrowsAsync<RuleViolation>(()=>images.OptimizeAsync(new byte[100]));await Assert.ThrowsAsync<RuleViolation>(()=>ImageUploads.PrepareAsync("wrong.png",DocumentPhoto(200,100),images));
  var jpeg=DocumentPhoto(200,100);await Assert.ThrowsAsync<RuleViolation>(()=>images.OptimizeAsync(jpeg[..^40]));using var cancelled=new CancellationTokenSource();cancelled.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>images.OptimizeAsync(jpeg,token:cancelled.Token));
 }
 [Fact]public async Task Image_optimization_staging_hashes_only_processed_bytes_and_leaves_non_images_unchanged()
 {
  var bytes=DocumentPhoto();var staged=await FileUploadStaging.StageAsync("phone.jpg",bytes.Length,new MemoryStream(bytes),images:new ImageOptimizer());try{var stored=await File.ReadAllBytesAsync(staged.Path);Assert.True(stored.Length<bytes.Length);Assert.Equal(stored.Length,staged.Size);Assert.Equal(Convert.ToHexString(SHA256.HashData(stored)),staged.Sha256);}finally{FileUploadStaging.Delete(staged);}
  byte[] text=[65,66,67];Assert.Same(text,await ImageUploads.PrepareAsync("text.txt",text,new ImageOptimizer()));
 }
}
