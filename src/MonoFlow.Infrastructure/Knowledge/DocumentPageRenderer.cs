using MonoFlow.Application;
using MonoFlow.Domain;
using PDFtoImage;
using SkiaSharp;
namespace MonoFlow.Infrastructure;

// Shared raster and image validation for OCR and visual reading inside the isolated worker.
public static class DocumentPageRenderer
{
 const int NormalizedPixels=12_000_000;
 const int VisionLongEdge=3072;
 const int VisionMaximumBytes=5_000_000;
 static readonly SKSamplingOptions Sampling=new(SKFilterMode.Linear,SKMipmapMode.None);
 public static DocumentPageImage Render(string name,byte[] data,int page)
 {
  try{return RenderCore(name,data,page);}
  catch(RuleViolation){throw;}
  catch(Exception ex)when(ex.GetType().Name.Contains("Encrypted")||ex.GetType().Name.Contains("Password")){throw new RuleViolation("pdf_encrypted");}
  catch(Exception){throw new RuleViolation("pdf_invalid");}
 }
 public static DocumentPageImage RenderVision(string name,byte[] data,int page)
 {
  try{return RenderVisionCore(name,data,page);}
  catch(RuleViolation){throw;}
  catch(Exception ex)when(ex.GetType().Name.Contains("Encrypted")||ex.GetType().Name.Contains("Password")){throw new RuleViolation("pdf_encrypted");}
  catch(Exception){throw new RuleViolation("pdf_invalid");}
 }
 static DocumentPageImage RenderCore(string name,byte[] data,int page)
 {
  KnowledgeService.Validate(name,data);if(page is <1 or >100)throw new RuleViolation("invalid_structure");
  if(Path.GetExtension(name).ToLowerInvariant() is ".xlsx" or ".docx")return OfficeDocumentReader.ReadImage(name,data,page);
  if(Path.GetExtension(name).Equals(".pdf",StringComparison.OrdinalIgnoreCase))return RenderPdfPage(data,page);
  if(Path.GetExtension(name).ToLowerInvariant() is not(".png" or ".jpg" or ".jpeg")||page!=1)throw new RuleViolation("visual_format_unsupported");
  using var image=DecodeImage(data);return Encode(image,1,1);
 }
 static DocumentPageImage RenderVisionCore(string name,byte[] data,int page)
 {
  KnowledgeService.Validate(name,data);if(page is <1 or >100)throw new RuleViolation("invalid_structure");
  if(Path.GetExtension(name).ToLowerInvariant() is ".xlsx" or ".docx")return NormalizeVision(OfficeDocumentReader.ReadImage(name,data,page));
  if(Path.GetExtension(name).Equals(".pdf",StringComparison.OrdinalIgnoreCase))return NormalizeVision(RenderPdfPage(data,page));
  if(Path.GetExtension(name).ToLowerInvariant() is not(".png" or ".jpg" or ".jpeg")||page!=1)throw new RuleViolation("visual_format_unsupported");
  using var image=DecodeImage(data);return EncodeVision(image,1,1);
 }
 static DocumentPageImage RenderPdfPage(byte[] data,int page)
 {
  using var doc=PdfReadDocument.Open(data,out var readBytes);
  if(doc.IsEncrypted)throw new RuleViolation("pdf_encrypted");if(doc.NumberOfPages is <1 or >100)throw new RuleViolation("extraction_limit");
  if(page>doc.NumberOfPages)throw new RuleViolation("invalid_structure");
  var source=doc.GetPage(page);
  return RenderPdfPage(readBytes,page,doc.NumberOfPages,(double)source.Width,(double)source.Height,true);
 }
 public static DocumentPageImage RenderPdfPage(byte[] data,int page,int totalPages,double widthPoints,double heightPoints,bool annotations)
 {
  if(page<1||totalPages is <1 or >100||page>totalPages)throw new RuleViolation("invalid_structure");ValidatePdfDimensions(widthPoints,heightPoints);
#pragma warning disable CA1416
  using var bitmap=Conversion.ToImage(data,page-1,options:new RenderOptions(Dpi:200,WithAnnotations:annotations,BackgroundColor:SKColors.White));
#pragma warning restore CA1416
  return Encode(bitmap,page,totalPages);
 }
 public static SKBitmap DecodeImage(byte[] data)
 {
  using var stream=new SKMemoryStream(data);using var codec=SKCodec.Create(stream);if(codec is null)throw new RuleViolation("image_invalid");
  CheckSourceSize(codec.Info.Width,codec.Info.Height);
  var decoded=SKBitmap.Decode(codec)??throw new RuleViolation("image_invalid");
  var normalized=Downscale(decoded,NormalizedPixels);
  if(!ReferenceEquals(decoded,normalized))decoded.Dispose();
  return normalized;
 }
 public static void ValidatePdfDimensions(double widthPoints,double heightPoints)=>CheckSourceSize(widthPoints*200/72,heightPoints*200/72);
 static void CheckSourceSize(double width,double height)
 {
  if(!double.IsFinite(width)||!double.IsFinite(height)||width<=0||height<=0||width>ImageContent.MaximumEdge||height>ImageContent.MaximumEdge||width*height>ImageContent.MaximumPixels)throw new RuleViolation("image_too_large");
 }
 static SKBitmap Downscale(SKBitmap source,int maxPixels)
 {
  var scale=Math.Min(1d,Math.Sqrt((double)maxPixels/((double)source.Width*source.Height)));if(scale>=1)return source;
  var width=Math.Max(1,(int)Math.Round(source.Width*scale));var height=Math.Max(1,(int)Math.Round(source.Height*scale));
  return source.Resize(new SKImageInfo(width,height,SKColorType.Bgra8888,SKAlphaType.Premul),Sampling)??throw new RuleViolation("image_too_large");
 }
 static DocumentPageImage Encode(SKBitmap bitmap,int page,int total)
 {
  var normalized=Downscale(bitmap,NormalizedPixels);
  try{
   using var encoded=normalized.Encode(SKEncodedImageFormat.Png,100);var bytes=encoded.ToArray();
   if(bytes.Length is <1 or >FileUploadLimits.MaximumBytes)throw new RuleViolation("image_bytes_limit");
   return new(page,total,normalized.Width,normalized.Height,bytes){MediaType="image/png"};
  }finally{if(!ReferenceEquals(normalized,bitmap))normalized.Dispose();}
 }
 static DocumentPageImage NormalizeVision(DocumentPageImage source)
 {
  using var stream=new SKMemoryStream(source.Data);using var codec=SKCodec.Create(stream);if(codec is null)throw new RuleViolation("image_invalid");
  CheckSourceSize(codec.Info.Width,codec.Info.Height);using var bitmap=SKBitmap.Decode(codec)??throw new RuleViolation("image_invalid");
  return EncodeVision(bitmap,source.Page,source.TotalPages) with{Kind=source.Kind,Location=source.Location};
 }
 static DocumentPageImage EncodeVision(SKBitmap bitmap,int page,int total)
 {
  for(var edge=VisionLongEdge;edge>=1024;edge=edge*4/5)
  {
   var scale=Math.Min(1d,(double)edge/Math.Max(bitmap.Width,bitmap.Height));
   var width=Math.Max(1,(int)Math.Round(bitmap.Width*scale));var height=Math.Max(1,(int)Math.Round(bitmap.Height*scale));
   var normalized=scale<1?bitmap.Resize(new SKImageInfo(width,height,SKColorType.Bgra8888,SKAlphaType.Premul),Sampling)??throw new RuleViolation("image_too_large"):bitmap;
   try{
    foreach(var quality in new[]{85,75,65,55})
    {
     using var encoded=normalized.Encode(SKEncodedImageFormat.Jpeg,quality);var bytes=encoded.ToArray();
     if(bytes.Length is >0 and <=VisionMaximumBytes)return new(page,total,normalized.Width,normalized.Height,bytes){MediaType="image/jpeg"};
    }
   }finally{if(!ReferenceEquals(normalized,bitmap))normalized.Dispose();}
  }
  throw new RuleViolation("image_bytes_limit");
 }
}
