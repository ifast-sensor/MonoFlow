using System.Security.Cryptography;
using System.Text;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;
public sealed class KnowledgeUploadQueueTests
{
 [Fact]public async Task Knowledge_staging_reports_received_bytes_preserves_content_and_cleans_up()
 {
  var bytes=Encoding.UTF8.GetBytes(new string('a',140000));var seen=new List<long>();using var input=new MemoryStream(bytes);
  var file=await FileUploadStaging.StageAsync("manual.txt",bytes.Length,input,n=>{seen.Add(n);return Task.CompletedTask;});
  try{Assert.Equal(bytes.Length,file.Size);Assert.Equal(bytes,await File.ReadAllBytesAsync(file.Path));Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)),file.Sha256);Assert.Equal(bytes.Length,seen.Last());Assert.Equal(seen.OrderBy(x=>x),seen);Assert.True(seen.Count>1);}
  finally{FileUploadStaging.Delete(file);}
  Assert.False(File.Exists(file.Path));
  await Assert.ThrowsAsync<RuleViolation>(()=>FileUploadStaging.StageAsync("manual.txt",bytes.Length-1,new MemoryStream(bytes)));
  await Assert.ThrowsAsync<RuleViolation>(()=>FileUploadStaging.StageAsync("manual.txt",bytes.Length+1,new MemoryStream(bytes)));
  await Assert.ThrowsAsync<RuleViolation>(()=>FileUploadStaging.StageAsync("manual.txt",FileUploadLimits.MaximumBytes+1L,Stream.Null));
  using var cancel=new CancellationTokenSource();cancel.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>FileUploadStaging.StageAsync("manual.txt",bytes.Length,new MemoryStream(bytes),token:cancel.Token));
 }
 [Fact]public void knowledge_accepts_50_mb_originals_and_rejects_over_limit_while_document_attachments_keep_their_limit()
 {
  var bytes=new byte[FileUploadLimits.MaximumBytes];"%PDF-1.7"u8.CopyTo(bytes);Assert.Equal("application/pdf",KnowledgeService.Validate("large.pdf",bytes));
  Assert.Equal("application/pdf",AttachmentService.ValidateContent("large.pdf",bytes));
  Array.Resize(ref bytes,FileUploadLimits.MaximumBytes+1);Assert.Throws<RuleViolation>(()=>KnowledgeService.Validate("large.pdf",bytes));
 }
}
