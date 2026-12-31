using System.Text;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;
public sealed class FilePreviewTests
{
 sealed class Pages:IDocumentPageRenderer{
  public int Calls;public byte[] Bytes=[1,2,3];public List<int> Requested=[];public TaskCompletionSource? Started,Continue;
  public async Task<DocumentPageImage> RenderAsync(string name,byte[] data,int page,CancellationToken token){Interlocked.Increment(ref Calls);Requested.Add(page);Started?.TrySetResult();if(Continue is not null)await Continue.Task.WaitAsync(token);return new(page,48,10,10,Bytes);}
 }
 [Fact]public async Task Pdf_first_page_returns_total_without_rendering_other_pages_and_cached_reads_need_no_bytes()
 {
  var pages=new Pages();using var preview=new FilePreviewService(pages);var file=Guid.NewGuid();
  var first=await preview.PdfAsync(file,"contract.pdf",new MemoryStream([1]),1,default);Assert.Equal(48,first.TotalPages);Assert.Equal([1],pages.Requested);
  using var closed=new MemoryStream();closed.Dispose();
  Assert.Same(first,await preview.PdfAsync(file,"contract.pdf",closed,1,default));Assert.Equal(1,pages.Calls);
  await preview.PdfAsync(file,"contract.pdf",new MemoryStream([1]),2,default);Assert.Equal([1,2],pages.Requested);
  await preview.PdfAsync(Guid.NewGuid(),"contract.pdf",new MemoryStream([2]),1,default);Assert.Equal(3,pages.Calls);
 }
 [Fact]public async Task Concurrent_viewers_share_render_and_cancelling_one_waiter_does_not_cancel_the_owner()
 {
  var pages=new Pages{Started=new(),Continue=new(),Bytes=new byte[9*1024*1024]};using var preview=new FilePreviewService(pages);var file=Guid.NewGuid();
  var owner=preview.PdfAsync(file,"contract.pdf",new MemoryStream([1]),1,default);await pages.Started.Task;
  using var cancel=new CancellationTokenSource();var waiter=preview.PdfAsync(file,"contract.pdf",new MemoryStream([1]),1,cancel.Token);cancel.Cancel();
  await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>waiter);
  var other=preview.PdfAsync(file,"contract.pdf",new MemoryStream([1]),1,default);pages.Continue.SetResult();
  Assert.Same(await owner,await other);Assert.Equal(1,pages.Calls);
  await preview.PdfAsync(file,"contract.pdf",new MemoryStream([1]),1,default);Assert.Equal(2,pages.Calls);
 }
 [Fact]public async Task Cancelled_render_is_not_cached_and_a_later_view_can_retry()
 {
  var pages=new Pages{Started=new(),Continue=new()};using var preview=new FilePreviewService(pages);var file=Guid.NewGuid();using var cancel=new CancellationTokenSource();
  var failed=preview.PdfAsync(file,"contract.pdf",new MemoryStream([1]),1,cancel.Token);await pages.Started.Task;
  var next=preview.PdfAsync(file,"contract.pdf",new MemoryStream([1]),1,default);cancel.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>failed);
  pages.Continue.SetResult();await next;Assert.Equal(2,pages.Calls);
 }
 [Fact]public async Task Text_segments_preserve_all_characters_and_are_reused_across_page_changes()
 {
  using var preview=new FilePreviewService(new Pages());var file=Guid.NewGuid();var text=string.Concat(Enumerable.Repeat("原文 😀 内容\n",2600));
  var first=await preview.ContentAsync(file,"notes.txt",new MemoryStream(Encoding.UTF8.GetBytes(text)),1,default);Assert.True(first.Total>1);Assert.True(first.Text.Length<=6000);
  var result=first.Text;using var closed=new MemoryStream();closed.Dispose();
  for(var p=2;p<=first.Total;p++)result+=(await preview.ContentAsync(file,"notes.txt",closed,p,default)).Text;
  Assert.Equal(text,result);await Assert.ThrowsAsync<RuleViolation>(()=>preview.ContentAsync(file,"notes.txt",closed,first.Total+1,default));
 }
 [Fact]public async Task Markdown_reuses_sanitized_rendering_and_rejects_invalid_utf8()
 {
  using var preview=new FilePreviewService(new Pages());
  var part=await preview.ContentAsync(Guid.NewGuid(),"notes.md",new MemoryStream(Encoding.UTF8.GetBytes("# 标题\n<script>alert(1)</script>\n[链接](https://invalid.example)")),1,default);
  Assert.Contains("<h1>",part.Html);Assert.DoesNotContain("<script>",part.Html);Assert.DoesNotContain("href=",part.Html);
  await Assert.ThrowsAsync<RuleViolation>(()=>preview.ContentAsync(Guid.NewGuid(),"notes.txt",new MemoryStream([0xff]),1,default));
 }
 [Theory][InlineData("docx")][InlineData("xlsx")]
 public async Task Office_content_preview_does_not_return_original_zip_or_depend_on_pdf_conversion(string format)
 {
  using var preview=new FilePreviewService(new Pages());var part=await preview.ContentAsync(Guid.NewGuid(),"quote."+format,new MemoryStream(TemplateIntakeTests.Sample("quotation",format)),1,default);
  Assert.Equal(format,part.Kind);Assert.NotEmpty(part.Text);Assert.True(part.Text.Length<=6000);Assert.Null(part.Html);
 }
}
