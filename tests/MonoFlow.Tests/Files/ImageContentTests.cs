using System.Security.Cryptography;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class ImageContentTests
{
 static byte[] Original()=>File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"Fixtures/product.jpg"));
 static byte[] WithTrailer()=>[..Original(),..Convert.FromHexString("3a61631000000000b6b96b6f856aabff0d27636b66dfd8ca")];

 [Fact]public void Only_raster_conversation_images_are_inlined()
 {
  Assert.True(ImageContent.IsInline("image/png"));Assert.True(ImageContent.IsInline("image/jpeg"));
  Assert.False(ImageContent.IsInline("image/svg+xml"));Assert.False(ImageContent.IsInline("application/pdf"));Assert.False(ImageContent.IsInline(""));
 }
 [Fact]public async Task Jpeg_exporter_trailer_is_accepted_by_shared_upload_validation_without_rewriting_original()
 {
  var bytes=WithTrailer();Assert.Equal("image/jpeg",ImageContent.Validate(bytes,ImageContent.ProductMaximumBytes));
  Assert.Equal("image/jpeg",AttachmentService.ValidateContent("quote.jpg",bytes));
  Assert.Equal("image/jpeg",KnowledgeService.Validate("quote.jpeg",bytes));
  var prepared=await ConversationAttachmentService.PrepareUploadAsync("quote.jpg",new MemoryStream(bytes));
  Assert.Equal(bytes,prepared.Data);Assert.Equal(bytes.Length,prepared.Size);
  Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)),prepared.Sha256);
  var expected=DocumentPageRenderer.Render("quote.jpg",Original(),1);var actual=DocumentPageRenderer.Render("quote.jpg",bytes,1);
  Assert.Equal(expected.Width,actual.Width);Assert.Equal(expected.Height,actual.Height);Assert.Equal(expected.Data,actual.Data);
 }

 [Fact]public void Trailer_does_not_bypass_size_or_extension_checks()
 {
  var bytes=WithTrailer();Assert.Throws<RuleViolation>(()=>ImageContent.Validate(bytes,bytes.Length-1));
  Assert.Throws<RuleViolation>(()=>AttachmentService.ValidateContent("quote.png",bytes));
 }

 [Fact]public void Missing_end_marker_and_invalid_segment_remain_rejected_with_trailing_data()
 {
  var original=Original();Assert.Equal(0xff,original[^2]);Assert.Equal(0xd9,original[^1]);
  var noEnd=original[..^2];Assert.Throws<RuleViolation>(()=>ImageContent.Validate([..noEnd,..new byte[24]]));
  // An apparent EOI at the end must not rescue a malformed marker segment.
  var corrupt=WithTrailer();corrupt[4]=0xff;corrupt[5]=0xff;
  Assert.Throws<RuleViolation>(()=>ImageContent.Validate([..corrupt,0xff,0xd9]));
 }
}
