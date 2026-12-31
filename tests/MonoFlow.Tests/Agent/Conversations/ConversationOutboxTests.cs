using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;

public sealed class ConversationOutboxTests
{
 [Fact]public async Task Multiple_messages_queue_immediately_and_deliver_in_order_without_blocking_another_conversation()
 {
  using var outbox=new ConversationOutbox();var chat=Guid.NewGuid();var user=Guid.NewGuid();var calls=new List<string>();var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var first=Add("first");outbox.Schedule(first,async(m,ct)=>{calls.Add(m.Submission.Text);started.SetResult();await release.Task.WaitAsync(ct);outbox.Accept(m);});await started.Task;
  var second=Add("second");var third=Add("third");outbox.Schedule(second,Send);outbox.Schedule(third,Send);
  Assert.True(second.Queued);Assert.True(third.Queued);Assert.Equal(new[]{"first"},calls);
  var other=outbox.Add(Guid.NewGuid(),user,"",false,new(Guid.NewGuid(),"other",true,user,[]),[]);outbox.Schedule(other,Send);await outbox.WhenIdleAsync(other.Conversation,user);Assert.True(other.Accepted);
  release.SetResult();await outbox.WhenIdleAsync(chat,user);Assert.Equal(new[]{"first","other","second","third"},calls);Assert.All(outbox.For(chat,user),m=>Assert.True(m.Accepted));
  ConversationOutbox.Message Add(string text)=>outbox.Add(chat,user,"",false,new(Guid.NewGuid(),text,true,user,[]),[]);
  Task Send(ConversationOutbox.Message message,CancellationToken token){calls.Add(message.Submission.Text);outbox.Accept(message);return Task.CompletedTask;}
 }
 [Theory][InlineData(false)][InlineData(true)]public async Task Failed_head_blocks_later_messages_until_retry_or_saved_acknowledgement(bool reconcile)
 {
  using var outbox=new ConversationOutbox();var chat=Guid.NewGuid();var user=Guid.NewGuid();var calls=new List<Guid>();var fail=true;
  var first=Add();var second=Add();outbox.Schedule(first,Send);outbox.Schedule(second,Send);await outbox.WhenIdleAsync(chat,user);
  Assert.Equal(new[]{first.Submission.Key},calls);Assert.True(second.Queued);Assert.True(outbox.CanRetry(first));Assert.False(outbox.CanRetry(second));outbox.Retry(second);Assert.Single(calls);
  fail=false;if(reconcile)outbox.Reconcile(chat,user,[first.Submission.Key]);else outbox.Retry(first);
  await outbox.WhenIdleAsync(chat,user);Assert.True(second.Accepted);Assert.Equal(reconcile?2:3,calls.Count);Assert.Equal(second.Submission.Key,calls[^1]);if(!reconcile)Assert.Equal(calls[0],calls[1]);
  ConversationOutbox.Message Add()=>outbox.Add(chat,user,"",false,new(Guid.NewGuid(),"补充",true,user,[]),[]);
  Task Send(ConversationOutbox.Message message,CancellationToken token){calls.Add(message.Submission.Key);if(fail)throw new InvalidOperationException();outbox.Accept(message);return Task.CompletedTask;}
 }
 [Fact]public async Task Stop_preserves_queued_attachments_and_requires_explicit_retry()
 {
  using var outbox=new ConversationOutbox();var chat=Guid.NewGuid();var user=Guid.NewGuid();var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var retry=false;var calls=0;
  var first=outbox.Add(chat,user,"",false,new(Guid.NewGuid(),"first",true,user,[]),[]);outbox.Schedule(first,async(m,ct)=>{calls++;if(!retry){started.TrySetResult();await Task.Delay(Timeout.Infinite,ct);}outbox.Accept(m);});await started.Task;
  using var source=new MemoryStream([1,2,3]);var file=await FileUploadStaging.StageAsync("queued.txt",3,source);
  var second=outbox.Add(chat,user,"",false,new(Guid.NewGuid(),"second",true,user,[]),[file]);outbox.Schedule(second,(m,ct)=>{calls++;Assert.True(File.Exists(file.Path));outbox.Accept(m);return Task.CompletedTask;});
  await outbox.PauseAsync(chat,user);Assert.Equal(1,calls);Assert.True(File.Exists(file.Path));Assert.False(first.Accepted);Assert.False(second.Accepted);
  retry=true;outbox.Retry(first);await outbox.WhenIdleAsync(chat,user);Assert.Equal(3,calls);Assert.True(second.Accepted);Assert.False(File.Exists(file.Path));
 }
 [Fact]public async Task Circuit_disposal_releases_queued_files_but_waits_for_the_active_reader()
 {
  using var outbox=new ConversationOutbox();var chat=Guid.NewGuid();var user=Guid.NewGuid();using var source=new MemoryStream([1]);using var another=new MemoryStream([2]);
  var active=await FileUploadStaging.StageAsync("active.txt",1,source);var queued=await FileUploadStaging.StageAsync("queued.txt",1,another);var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var first=outbox.Add(chat,user,"",false,new(Guid.NewGuid(),"first",true,user,[]),[active]);outbox.Schedule(first,async(m,ct)=>{started.SetResult();await release.Task;Assert.True(File.Exists(active.Path));ct.ThrowIfCancellationRequested();});await started.Task;
  var second=outbox.Add(chat,user,"",false,new(Guid.NewGuid(),"second",true,user,[]),[queued]);outbox.Schedule(second,(_,_)=>throw new InvalidOperationException("Queued send must not start"));var work=outbox.WhenIdleAsync(chat,user);
  outbox.Dispose();Assert.True(File.Exists(active.Path));Assert.False(File.Exists(queued.Path));release.SetResult();await work;Assert.False(File.Exists(active.Path));Assert.Equal(0,second.Attempts);
 }
 [Fact]public void Retry_keeps_original_identity_and_reconciliation_removes_only_matching_messages()
 {
  using var outbox=new ConversationOutbox();var conversation=Guid.NewGuid();var author=Guid.NewGuid();
  var submission=new ConversationComposerSubmission(Guid.NewGuid(),"补充说明",true,author,[]);
  var pending=outbox.Add(conversation,author,"作者",true,submission,[]);
  Assert.Same(pending,Assert.Single(outbox.For(conversation,author)));Assert.Empty(outbox.For(conversation,Guid.NewGuid()));Assert.Empty(outbox.For(Guid.NewGuid(),author));
  Assert.False(outbox.Retry(pending));outbox.Fail(pending,"网络中断");outbox.Finish(pending);
  Assert.True(outbox.Retry(pending));Assert.Same(submission,pending.Submission);Assert.Null(pending.Error);Assert.False(outbox.Retry(pending));
  outbox.Reconcile(conversation,Guid.NewGuid(),[submission.Key]);Assert.Single(outbox.For(conversation,author));
  outbox.Reconcile(conversation,author,[Guid.NewGuid()]);Assert.Single(outbox.For(conversation,author));
  outbox.Reconcile(conversation,author,[submission.Key]);Assert.Empty(outbox.For(conversation,author));Assert.True(pending.Accepted);
  // Polling can confirm persistence before a failed transport acknowledgement arrives.
  outbox.Fail(pending,"回执丢失");outbox.Finish(pending);Assert.Null(pending.Error);Assert.False(outbox.Retry(pending));
 }
 [Theory][InlineData(false)][InlineData(true)]
 public async Task Reconciliation_or_circuit_disposal_waits_for_inflight_attachment_readers(bool dispose)
 {
  using var outbox=new ConversationOutbox();using var source=new MemoryStream([1,2,3]);var file=await FileUploadStaging.StageAsync("pending.txt",3,source);
  try{
   var pending=outbox.Add(Guid.NewGuid(),Guid.NewGuid(),"作者",false,new(Guid.NewGuid(),"消息",true,Guid.NewGuid(),[]),[file]);
   if(dispose)outbox.Dispose();else outbox.Reconcile(pending.Conversation,pending.Author,[pending.Submission.Key]);
   Assert.True(File.Exists(file.Path));outbox.Finish(pending);Assert.False(File.Exists(file.Path));
  }finally{FileUploadStaging.Delete(file);}
 }
 [Fact]public async Task Failed_messages_keep_files_until_the_circuit_is_disposed()
 {
  using var outbox=new ConversationOutbox();using var source=new MemoryStream([1]);var file=await FileUploadStaging.StageAsync("failed.txt",1,source);
  try{
   var pending=outbox.Add(Guid.NewGuid(),Guid.NewGuid(),"作者",false,new(Guid.NewGuid(),"消息",true,Guid.NewGuid(),[]),[file]);
   outbox.Fail(pending,"未保存");outbox.Finish(pending);Assert.True(File.Exists(file.Path));
   outbox.Dispose();Assert.False(File.Exists(file.Path));
  }finally{FileUploadStaging.Delete(file);}
 }
}
