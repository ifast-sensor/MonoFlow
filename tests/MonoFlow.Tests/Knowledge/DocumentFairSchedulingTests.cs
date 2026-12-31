using System.Reflection;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class DocumentFairSchedulingTests
{
 static DocumentWorkUser User()=>new(Guid.NewGuid(),Guid.NewGuid());
 static Task<IDisposable> Enter(UserFairWorkGate gate,DocumentWorkUser user,bool priority=false,CancellationToken token=default)=>gate.EnterAsync(user,token,priority);
 [Fact]
 public async Task Bulk_user_yields_to_another_user_and_preserves_own_fifo()
 {
  var gate=new UserFairWorkGate(1);var a=User();var b=User();var active=await Enter(gate,a);
  var a2=Enter(gate,a);var a3=Enter(gate,a);var b1=Enter(gate,b);active.Dispose();
  using(await b1.WaitAsync(TimeSpan.FromSeconds(2))){Assert.False(a2.IsCompleted);Assert.False(a3.IsCompleted);}
  using(await a2.WaitAsync(TimeSpan.FromSeconds(2))){Assert.False(a3.IsCompleted);}
  using var last=await a3.WaitAsync(TimeSpan.FromSeconds(2));
 }
 [Fact]
 public async Task New_arrivals_do_not_overtake_a_waiting_user()
 {
  var gate=new UserFairWorkGate(1);var a=User();var b=User();var active=await Enter(gate,a);
  var b1=Enter(gate,b);var a2=Enter(gate,a);active.Dispose();var runningB=await b1;
  var newcomer=Enter(gate,User());runningB.Dispose();
  using(await a2.WaitAsync(TimeSpan.FromSeconds(2))){Assert.False(newcomer.IsCompleted);}
  using var last=await newcomer;
 }
 [Fact]
 public async Task Extra_capacity_serves_other_users_instead_of_parallel_work_for_one_user()
 {
  var gate=new UserFairWorkGate(2);var a=User();using var one=await Enter(gate,a);
  using var cancel=new CancellationTokenSource();var same=Enter(gate,a,token:cancel.Token);Assert.False(same.IsCompleted);
  using var two=await Enter(gate,User()).WaitAsync(TimeSpan.FromSeconds(2));cancel.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>same);
 }
 [Fact]
 public async Task Same_user_id_in_different_companies_does_not_share_a_slot()
 {
  var gate=new UserFairWorkGate(2);var a=User();using var one=await Enter(gate,a);using var two=await Enter(gate,new(Guid.NewGuid(),a.UserId)).WaitAsync(TimeSpan.FromSeconds(2));
 }
 [Fact]
 public async Task One_user_cannot_fill_the_global_queue_and_cancellation_returns_capacity()
 {
  var gate=new UserFairWorkGate(1);var a=User();using var active=await Enter(gate,a);using var cancel=new CancellationTokenSource();
  var queued=Enumerable.Range(0,4).Select(_=>Enter(gate,a,token:cancel.Token)).ToArray();
  await Assert.ThrowsAsync<RuleViolation>(()=>Enter(gate,a));var other=Enter(gate,User(),token:cancel.Token);Assert.False(other.IsCompleted);
  cancel.Cancel();foreach(var task in queued.Append(other))await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>task);
  using var again=new CancellationTokenSource();var accepted=Enter(gate,a,token:again.Token);again.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>accepted);
 }
 [Fact]
 public async Task Query_priority_has_a_bounded_burst_so_background_makes_progress()
 {
  var gate=new UserFairWorkGate(1);var active=await Enter(gate,User());var background=Enter(gate,User());
  var queries=Enumerable.Range(0,6).Select(_=>Enter(gate,User(),true)).ToArray();active.Dispose();
  for(var i=0;i<4;i++){using var q=await queries[i].WaitAsync(TimeSpan.FromSeconds(2));Assert.False(background.IsCompleted);}
  using(await background.WaitAsync(TimeSpan.FromSeconds(2))){Assert.False(queries[4].IsCompleted);}
  for(var i=4;i<6;i++){using var q=await queries[i].WaitAsync(TimeSpan.FromSeconds(2));}
 }
 [Fact]
 public async Task Canceled_head_does_not_block_another_user_or_release_an_active_slot()
 {
  var gate=new UserFairWorkGate(1);var active=await Enter(gate,User());using var cancel=new CancellationTokenSource();
  var canceled=Enter(gate,User(),token:cancel.Token);var next=Enter(gate,User());cancel.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>canceled);Assert.False(next.IsCompleted);
  active.Dispose();active.Dispose();using var last=await next.WaitAsync(TimeSpan.FromSeconds(2));
 }
 [Fact]
 public async Task Context_flows_to_cpu_work_but_is_restored_between_users()
 {
  var prior=DocumentWorkContext.Current;var a=User();using var cancel=new CancellationTokenSource();
  using(DocumentWorkContext.Use(a.CompanyId,a.UserId,cancel.Token))
  {
   Assert.Equal(a,await Task.Run(()=>DocumentWorkContext.Current));Assert.Equal(cancel.Token,DocumentWorkContext.Cancellation);
   var b=User();using(DocumentWorkContext.Use(b.CompanyId,b.UserId)){Assert.Equal(b,DocumentWorkContext.Current);}Assert.Equal(a,DocumentWorkContext.Current);
  }
  Assert.Equal(prior,DocumentWorkContext.Current);
 }
 [Fact]
 public async Task Queued_office_read_observes_cancellation_before_parsing()
 {
  var resources=new DocumentResourceRuntime();using var active=await resources.EnterOfficeAsync(default);using var cancel=new CancellationTokenSource();
  Task<KnowledgeExtraction> work;using(DocumentWorkContext.Use(Guid.NewGuid(),Guid.NewGuid(),cancel.Token))work=Task.Run(()=>new KnowledgeExtractor(resources:resources).Extract("test.txt",System.Text.Encoding.UTF8.GetBytes("valid text")));
  cancel.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>work);
 }
 [Fact]
 public async Task Heartbeat_keeps_waiting_work_alive_and_stops_it_when_revision_changes()
 {
  var renewals=0;var canceled=false;var writes=0;
  await DocumentJobLease.RunAsync(async token=>{try{await Task.Delay(Timeout.Infinite,token);}catch(OperationCanceledException){canceled=true;throw;}writes++;},()=>Task.FromResult(++renewals<2),default,TimeSpan.FromMilliseconds(10)).WaitAsync(TimeSpan.FromSeconds(2));
  Assert.Equal(2,renewals);Assert.True(canceled);Assert.Equal(0,writes);
 }
 [Fact]
 public async Task Shutdown_cancellation_is_not_hidden_as_a_lost_lease()
 {
  using var cancel=new CancellationTokenSource();var started=new TaskCompletionSource();
  var work=DocumentJobLease.RunAsync(async token=>{started.SetResult();await Task.Delay(Timeout.Infinite,token);},()=>Task.FromResult(true),cancel.Token);
  await started.Task;cancel.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>work);
 }
 [Fact]
 public async Task Business_index_yields_after_one_chunk_and_uses_the_persisted_user()
 {
  var job=new BusinessSearchJob{CompanyId=Guid.NewGuid(),RequestedBy=Guid.NewGuid(),Kind="product",EntityId=Guid.NewGuid()};
  var embedding=new Embedding();var finished=0;var db=Proxy((name,args)=>name switch
  {
   "ClaimBusinessSearchAsync"=>Task.FromResult<BusinessSearchJob?>(job),
   "ReadBusinessSearchSliceAsync"=>Task.FromResult(new BusinessSearchSlice(false,null)),
   "BusinessSearchSourceAsync"=>Task.FromResult<IReadOnlyList<BusinessSearchSection>>([new("first section"),new("second section")]),
   "PrepareBusinessSearchSliceAsync"=>Task.FromResult<BusinessSearchChunk?>(new(2,"second section",false,null)),
   "FinishBusinessSearchSliceAsync"=>Finished(args),
   _=>throw new InvalidOperationException(name)
  });
  Task<bool> Finished(object?[] args){Assert.Equal(2,((BusinessSearchChunk)args[1]!).Ordinal);Assert.NotNull(((BusinessSearchChunk)args[1]!).Vector);finished++;return Task.FromResult(true);}
  Assert.True(await new BusinessSearchIndexWorker(new Unit(db),embedding,new(new KnowledgeChunker())).ProcessOneAsync());
  Assert.Equal(1,embedding.Calls);Assert.Equal(new DocumentWorkUser(job.CompanyId,job.RequestedBy),embedding.User);Assert.Equal(1,finished);
 }
 [Fact]
 public async Task Knowledge_vector_uses_uploader_identity_and_persists_one_result()
 {
  var job=new KnowledgeEmbeddingJob{CompanyId=Guid.NewGuid(),RequestedBy=Guid.NewGuid(),Body="body"};var embedding=new Embedding();var finished=0;
  var db=Proxy((name,args)=>name switch{"ClaimKnowledgeEmbeddingAsync"=>Task.FromResult<KnowledgeEmbeddingJob?>(job),"FinishKnowledgeEmbeddingAsync"=>Finish(),_=>throw new InvalidOperationException(name)});
  Task<bool> Finish(){finished++;return Task.FromResult(true);}
  Assert.True(await new KnowledgeVectorWorker(new Unit(db),embedding).ProcessOneAsync());Assert.Equal(1,embedding.Calls);Assert.Equal(new DocumentWorkUser(job.CompanyId,job.RequestedBy),embedding.User);Assert.Equal(1,finished);
 }
 [Fact]
 public async Task Business_slice_resume_does_not_reload_or_rechunk_the_document()
 {
  var job=new BusinessSearchJob{CompanyId=Guid.NewGuid(),RequestedBy=Guid.NewGuid()};var embedding=new Embedding();var finished=0;
  var db=Proxy((name,args)=>name switch
  {
   "ClaimBusinessSearchAsync"=>Task.FromResult<BusinessSearchJob?>(job),
   "ReadBusinessSearchSliceAsync"=>Task.FromResult(new BusinessSearchSlice(true,new(7,"saved chunk",true,null))),
   "FinishBusinessSearchSliceAsync"=>Finish(args),
   _=>throw new InvalidOperationException("Unexpected reload: "+name)
  });
  Task<bool> Finish(object?[] args){var chunk=(BusinessSearchChunk)args[1]!;Assert.Equal(7,chunk.Ordinal);Assert.True(chunk.Commercial);Assert.NotNull(chunk.Vector);Assert.Equal("",args[2]);finished++;return Task.FromResult(true);}
  Assert.True(await new BusinessSearchIndexWorker(new Unit(db),embedding,new(new KnowledgeChunker())).ProcessOneAsync());Assert.Equal(1,embedding.Calls);Assert.Equal(1,finished);
 }
 [Fact]
 public async Task Completed_business_slices_finish_without_an_extra_model_call()
 {
  var job=new BusinessSearchJob();var embedding=new Embedding();var finished=0;
  var db=Proxy((name,args)=>name switch
  {
   "ClaimBusinessSearchAsync"=>Task.FromResult<BusinessSearchJob?>(job),
   "ReadBusinessSearchSliceAsync"=>Task.FromResult(new BusinessSearchSlice(true,null)),
   "FinishBusinessSearchSliceAsync"=>Finish(args),_=>throw new InvalidOperationException(name)
  });
  Task<bool> Finish(object?[] args){Assert.Null(args[1]);Assert.Equal("",args[2]);finished++;return Task.FromResult(true);}
  Assert.True(await new BusinessSearchIndexWorker(new Unit(db),embedding,new(new KnowledgeChunker())).ProcessOneAsync());Assert.Equal(0,embedding.Calls);Assert.Equal(1,finished);
 }
 [Fact]
 public async Task Queue_pressure_defers_a_persisted_worker_instead_of_failing_its_document()
 {
  var runtime=new DocumentResourceRuntime(new(1));var a=User();using var scope=DocumentWorkContext.Use(a.CompanyId,a.UserId);var active=await runtime.EnterPdfAsync(default);
  using var cancel=new CancellationTokenSource();var pending=Enumerable.Range(0,4).Select(_=>runtime.EnterPdfAsync(cancel.Token)).ToArray();
  Task<IDisposable> background;using(DocumentWorkContext.Use(a.CompanyId,a.UserId,cancel.Token,true))background=runtime.EnterPdfAsync(cancel.Token);
  Assert.False(background.IsCompleted);cancel.Cancel();foreach(var task in pending.Append(background))await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>task);active.Dispose();
 }
 [Fact]
 public async Task Renewal_failure_cancels_work_and_never_reaches_publication()
 {
  var writes=0;
  await DocumentJobLease.RunAsync(async token=>{await Task.Delay(Timeout.Infinite,token);writes++;},()=>throw new InvalidOperationException("database unavailable"),default,TimeSpan.FromMilliseconds(10)).WaitAsync(TimeSpan.FromSeconds(2));
  Assert.Equal(0,writes);
 }
 sealed class Embedding:IKnowledgeEmbedding
 {
  public int Calls;public DocumentWorkUser User;public EmbeddingProfile Profile{get;}=new("test","test","test","test");public EmbeddingRuntimeState State=>new("ready",Profile.Id,512,"");
  public Task<float[]> EncodeAsync(string text,bool query,CancellationToken token=default){Calls++;User=DocumentWorkContext.Current;var vector=new float[512];vector[0]=1;return Task.FromResult(vector);}
 }
 static IWorkspace Proxy(Func<string,object?[],object?> read){var db=DispatchProxy.Create<IWorkspace,AgentOptionalReadToolTests.ReadWorkspace>();((AgentOptionalReadToolTests.ReadWorkspace)db).Read=read;return db;}
 sealed class Unit(IWorkspace db):IUnitOfWork
 {
  public Task<T> RunAsync<T>(Func<IWorkspace,Task<T>> work)=>work(db);
  public Task<T> RunBusinessAsync<T>(Func<IWorkspace,Task<T>> work)=>work(db);
 }
}
