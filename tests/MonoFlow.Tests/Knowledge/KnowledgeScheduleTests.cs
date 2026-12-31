using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 sealed class PageSliceFake:IKnowledgeExtractor,IKnowledgeSlicedExtractor
 {
  public string PageProfile{get;set;}="page-test-v1";public int Total=5;public int? FailAt;public int? ReviewAt;public List<string> Trace=[];public TaskCompletionSource? Started;public bool Block;
  public bool CanSlice(string name)=>true;
  public KnowledgeExtraction Extract(string name,byte[] bytes)=>throw new InvalidOperationException("Must use slices");
  public async Task<KnowledgeSliceResult> ExtractSliceAsync(string name,byte[] bytes,int start,Action<KnowledgePageResult> page,CancellationToken token)
  {
   Started?.TrySetResult();if(Block)await Task.Delay(Timeout.Infinite,token);var last=start-1;var review=false;var total=name=="b1.pdf"?3:Total;
   for(var n=start;n<=Math.Min(start+1,total);n++){token.ThrowIfCancellationRequested();Trace.Add(name+":"+n);if(n==FailAt)throw new RuleViolation("pdf_timeout");review=n==ReviewAt;page(new(n,total,[new("PDF · page "+n,"文档页面正文 "+name+" "+n,Ocr:review?new("test",100,100,0,true,"low_confidence",[]):null)]));last=n;if(review)break;}
   return new(total,last,review);
  }
 }
 static async Task<Guid> ScheduleUpload(KnowledgeService service,string name){var id=Guid.NewGuid();await service.UploadAsync(new(id,0,Guid.NewGuid(),name),name,new MemoryStream(PdfFixture("scan")));return id;}
 static async Task SchedulePass(Fixture f,KnowledgeProcessor worker){Assert.True(await worker.ProcessOneAsync());await new KnowledgeIndexer(f.Db,new KnowledgeChunker()).ProcessOneAsync();}
 [PostgreSqlFact]public Task Knowledge_schedule_rotates_users_but_finishes_A1_before_A2()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var a=Knowledge(f);var b=await GroupUser(f,"scheduler-b",[new("knowledge.view",DataScope.All),new("knowledge.write",DataScope.All)]);var bs=Knowledge(f,b.Id);var a1=await ScheduleUpload(a,"a1.pdf");await ScheduleUpload(a,"a2.pdf");await ScheduleUpload(bs,"b1.pdf");var fake=new PageSliceFake();var worker=new KnowledgeProcessor(f.Db,fake);
  await SchedulePass(f,worker);Assert.Equal("queued",(await a.GetAsync(a1)).Status);Assert.Null((await a.GetAsync(a1)).ActiveVersionId);
  for(var n=0;n<5;n++)await SchedulePass(f,worker);
  Assert.Equal(new[]{"a1.pdf:1","a1.pdf:2","b1.pdf:1","b1.pdf:2","a1.pdf:3","a1.pdf:4","b1.pdf:3","a1.pdf:5","a2.pdf:1","a2.pdf:2"},fake.Trace);Assert.NotNull((await a.GetAsync(a1)).ActiveVersionId);
 });
 [PostgreSqlFact]public Task Knowledge_schedule_page_checkpoint_survives_failure_and_retry_does_not_jump_queue()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=Knowledge(f);var first=await ScheduleUpload(service,"a1.pdf");var second=await ScheduleUpload(service,"a2.pdf");var fake=new PageSliceFake{FailAt=2,Total=3};var worker=new KnowledgeProcessor(f.Db,fake);await worker.ProcessOneAsync();var failed=await service.GetAsync(first);Assert.Equal("pdf_timeout",failed.ErrorCode);Assert.Equal(1,failed.ProgressPage);
  await service.ActAsync(new(first,failed.Version,Guid.NewGuid()),"retry");fake.FailAt=null;await SchedulePass(f,worker);Assert.Equal("a2.pdf:1",fake.Trace[2]);await SchedulePass(f,worker);await SchedulePass(f,worker);Assert.Equal(new[]{"a1.pdf:1","a1.pdf:2","a2.pdf:1","a2.pdf:2","a2.pdf:3","a1.pdf:2","a1.pdf:3"},fake.Trace);Assert.NotNull((await service.GetAsync(first)).ActiveVersionId);
 });
 [PostgreSqlFact]public Task Knowledge_schedule_crash_resumes_committed_pages_and_stale_lease_cannot_write()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=Knowledge(f);await ScheduleUpload(service,"a1.pdf");var first=(await f.Db.RunBusinessAsync(db=>db.ClaimKnowledgeAsync()))!;await f.Db.RunBusinessAsync(db=>db.PrepareKnowledgePagesAsync(first,"page-test-v1"));await f.Db.RunBusinessAsync(db=>db.SaveKnowledgePageAsync(first,new(1,3,[new("PDF · page 1","已经保存的页面")])));await f.Sql.ExecuteAsync("UPDATE knowledge_jobs SET lease_until=now()-interval '1 second'");var next=(await f.Db.RunBusinessAsync(db=>db.ClaimKnowledgeAsync()))!;var state=await f.Db.RunBusinessAsync(db=>db.PrepareKnowledgePagesAsync(next,"page-test-v1"));Assert.Equal(1,state.Completed);Assert.False(await f.Db.RunBusinessAsync(db=>db.SaveKnowledgePageAsync(first,new(2,3,[new("page 2","旧任务")] ))));
  await f.Db.RunBusinessAsync(db=>db.SaveKnowledgePageAsync(next,new(2,3,[new("PDF · page 2","第二页")] )));await f.Db.RunBusinessAsync(db=>db.SaveKnowledgePageAsync(next,new(3,3,[new("PDF · page 3","第三页")] )));await f.Sql.ExecuteAsync("UPDATE knowledge_jobs SET lease_until=now()-interval '1 second'");var fake=new PageSliceFake{Total=3};await SchedulePass(f,new KnowledgeProcessor(f.Db,fake));Assert.Empty(fake.Trace);
 });
 [PostgreSqlFact]public Task Knowledge_schedule_profile_change_invalidates_cached_pages()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=Knowledge(f);var id=await ScheduleUpload(service,"a1.pdf");var fake=new PageSliceFake{Total=3};var worker=new KnowledgeProcessor(f.Db,fake);await worker.ProcessOneAsync();fake.PageProfile="changed-profile";await worker.ProcessOneAsync();Assert.Equal(new[]{"a1.pdf:1","a1.pdf:2","a1.pdf:1","a1.pdf:2"},fake.Trace);await SchedulePass(f,worker);Assert.Equal(3,(await service.GetAsync(id)).ProgressPage);
 });
 [PostgreSqlFact]public Task Knowledge_schedule_concurrent_claims_never_start_second_document_for_active_user()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=Knowledge(f);await ScheduleUpload(service,"a1.pdf");await ScheduleUpload(service,"a2.pdf");var b=await GroupUser(f,"schedule-second",[new("knowledge.view",DataScope.All),new("knowledge.write",DataScope.All)]);await ScheduleUpload(Knowledge(f,b.Id),"b1.pdf");var jobs=await Task.WhenAll(Enumerable.Range(0,3).Select(_=>f.Db.RunBusinessAsync(db=>db.ClaimKnowledgeAsync())));Assert.Equal(2,jobs.Count(j=>j is not null));Assert.Equal(2,jobs.Where(j=>j is not null).Select(j=>j!.RequestedBy).Distinct().Count());Assert.DoesNotContain(jobs,j=>j?.Name=="a2.pdf");
 });
 [PostgreSqlFact]public Task Knowledge_schedule_cancel_interrupts_inflight_slice_and_rejects_results()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=Knowledge(f);var id=await ScheduleUpload(service,"a1.pdf");var fake=new PageSliceFake{Block=true,Started=new(TaskCreationOptions.RunContinuationsAsynchronously)};var work=new KnowledgeProcessor(f.Db,fake).ProcessOneAsync();await fake.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));var d=await service.GetAsync(id);await service.ActAsync(new(id,d.Version,Guid.NewGuid()),"cancel");await work.WaitAsync(TimeSpan.FromSeconds(5));Assert.Equal("cancelled",(await service.GetAsync(id)).Status);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_extraction_pages"));
 });
 [PostgreSqlFact]public Task Knowledge_schedule_low_quality_does_not_block_later_document_or_replace_old_index()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=Knowledge(f);var id=await IndexedKnowledge(f,"既有资料","旧有效正文");var original=await service.GetAsync(id);await service.UploadAsync(new(id,original.Version,Guid.NewGuid(),original.Title),"a1.pdf",new MemoryStream(PdfFixture("scan")));await ScheduleUpload(service,"a2.pdf");var fake=new PageSliceFake{ReviewAt=2,Total=3};var worker=new KnowledgeProcessor(f.Db,fake);
  for(var n=0;n<10&&(await service.GetAsync(id)).Status is "queued" or "extracting";n++)await worker.ProcessOneAsync();
  var partial=await service.GetAsync(id);Assert.Equal("extracted",partial.Status);Assert.Equal("ocr_review",partial.ErrorCode);
  while(await new KnowledgeIndexer(f.Db,new KnowledgeChunker()).ProcessOneAsync()){}
  partial=await service.GetAsync(id);Assert.NotEqual(original.ActiveVersionId,partial.ActiveVersionId);
  var indexed=await service.SearchAsync("文档页面");Assert.NotEmpty(indexed);Assert.DoesNotContain(indexed,h=>h.Location.Contains("page 2"));Assert.Empty(await service.SearchAsync("旧有效"));
  fake.ReviewAt=null;await worker.ProcessOneAsync();Assert.Contains("a2.pdf:1",fake.Trace);
 });

 [Fact]public void Knowledge_schedule_real_pdf_slice_starts_at_requested_page_and_limits_batch()
 {
  var ocr=new PageOcrFake();var extractor=new KnowledgeVisualExtractor(ocr);var pages=new List<KnowledgePageResult>();var first=extractor.ExtractSlice("schedule.pdf",PdfFixture("schedule"),1,pages.Add);Assert.Equal(2,first.LastPage);Assert.Equal(4,first.Total);Assert.Equal(0,ocr.Calls);var second=extractor.ExtractSlice("schedule.pdf",PdfFixture("schedule"),3,pages.Add);Assert.Equal(4,second.LastPage);Assert.Equal(1,ocr.Calls);Assert.Equal(new[]{1,2,3,4},pages.Select(p=>p.Page));Assert.Contains("page 3",pages[2].Sections[0].Location);
 }
 [PostgreSqlFact]public Task Knowledge_schedule_pending_index_blocks_next_document_but_failure_releases_it()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=Knowledge(f);await ScheduleUpload(service,"a1.pdf");await ScheduleUpload(service,"a2.pdf");var fake=new PageSliceFake{Total=1};var worker=new KnowledgeProcessor(f.Db,fake);Assert.True(await worker.ProcessOneAsync());Assert.False(await worker.ProcessOneAsync());await f.Sql.ExecuteAsync("UPDATE knowledge_index_jobs SET status='failed'");Assert.True(await worker.ProcessOneAsync());Assert.Equal(new[]{"a1.pdf:1","a2.pdf:1"},fake.Trace);
 });
 [PostgreSqlFact]public Task Knowledge_schedule_new_version_interrupts_old_slice_and_never_reuses_other_version_pages()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=Knowledge(f);var id=await ScheduleUpload(service,"a1.pdf");var first=new PageSliceFake();await new KnowledgeProcessor(f.Db,first).ProcessOneAsync();var fake=new PageSliceFake{Block=true,Started=new(TaskCreationOptions.RunContinuationsAsynchronously)};var work=new KnowledgeProcessor(f.Db,fake).ProcessOneAsync();await fake.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));var d=await service.GetAsync(id);await service.UploadAsync(new(id,d.Version,Guid.NewGuid(),d.Title),"new.pdf",new MemoryStream(PdfFixture("scan")));await work.WaitAsync(TimeSpan.FromSeconds(5));fake.Block=false;await new KnowledgeProcessor(f.Db,fake).ProcessOneAsync();Assert.Equal(new[]{"new.pdf:1","new.pdf:2"},fake.Trace);Assert.Equal(2,(await service.GetAsync(id)).ProgressPage);
 });
}
