using System.IO.Compression;
using System.Text;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed class AttachmentTests
{
 [Fact]public void Archive_upload_offers_only_categories_that_can_be_added()
 {
  Assert.Equal(new[]{"补充协议","其他"},AttachmentKinds.Uploadable("contract","archived"));
  Assert.Equal(AttachmentKinds.For("contract"),AttachmentKinds.Uploadable("contract","draft"));
  Assert.Equal(AttachmentKinds.For("shipment"),AttachmentKinds.Uploadable("shipment","received"));
 }
 public static byte[] Office(string extension,bool macro=false)
 {
  using var stream=new MemoryStream();using(var zip=new ZipArchive(stream,ZipArchiveMode.Create,true))
  {
   var part=extension=="docx"?"word/document.xml":"xl/workbook.xml";var type=extension=="docx"?"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml":"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml";
   using(var writer=new StreamWriter(zip.CreateEntry("[Content_Types].xml").Open()))writer.Write($"<Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'><Override PartName='/{part}' ContentType='{type}'/></Types>");
   using(var writer=new StreamWriter(zip.CreateEntry(part).Open()))writer.Write("<document/>");
   if(macro)zip.CreateEntry("word/vbaProject.bin");
  }return stream.ToArray();
 }
 [Fact]public void Files_require_matching_content_and_bounded_nonmacro_formats()
 {
  Assert.Contains("wordprocessingml",AttachmentService.ValidateContent("contract.docx",Office("docx")));Assert.Contains("spreadsheetml",AttachmentService.ValidateContent("receipt.xlsx",Office("xlsx")));
  foreach(var ext in new[]{"png","jpg"})Assert.StartsWith("image/",AttachmentService.ValidateContent("photo."+ext,File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"Fixtures/product."+ext))));
  Assert.Equal("application/pdf",AttachmentService.ValidateContent("signed.pdf",Encoding.ASCII.GetBytes("%PDF-1.7 test")));
  Assert.Throws<RuleViolation>(()=>AttachmentService.ValidateContent("evil.pdf",Encoding.UTF8.GetBytes("<script>alert(1)</script>")));
  Assert.Throws<RuleViolation>(()=>AttachmentService.ValidateContent("book.docx",Office("xlsx")));
  Assert.Throws<RuleViolation>(()=>AttachmentService.ValidateContent("macro.docx",Office("docx",true)));
  Assert.Throws<RuleViolation>(()=>AttachmentService.ValidateContent("empty.pdf",[]));Assert.Throws<RuleViolation>(()=>AttachmentService.ValidateContent("big.pdf",new byte[AttachmentService.MaximumBytes+1]));
  Assert.Throws<RuleViolation>(()=>AttachmentService.ValidateContent("bad.png",[137,80,78,71]));Assert.Throws<RuleViolation>(()=>AttachmentService.ValidateContent("old.doc",Office("docx")));
  Assert.Throws<RuleViolation>(()=>AttachmentService.ValidateContent("payload.svg",Encoding.UTF8.GetBytes("<svg/>")));
  PermissionCatalog.Validate([new("shipment.attachment.upload",DataScope.Delivery)]);Assert.Throws<RuleViolation>(()=>PermissionCatalog.Validate([new("contract.attachment.upload",DataScope.Delivery)]));
 }
}
