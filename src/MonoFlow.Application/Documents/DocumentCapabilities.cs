namespace MonoFlow.Application;

public sealed record DocumentCapabilities(string TextReading,string VisualReading)
{
 public static DocumentCapabilities For(string name)=>Path.GetExtension(name).ToLowerInvariant() switch
 {
  ".xlsx" or ".docx"=>new("structured_sections","embedded_images_by_index"),
  ".pdf"=>new("text_or_ocr","pages"),
  ".png" or ".jpg" or ".jpeg"=>new("ocr","image"),
  ".txt" or ".md"=>new("text_sections","unsupported"),
  _=>new("unsupported","unsupported")
 };
}
