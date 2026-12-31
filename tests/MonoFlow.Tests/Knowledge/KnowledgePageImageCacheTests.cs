using Dapper;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 static async Task<KnowledgeJob> CacheJob(Fixture f,string name="cache.pdf"){await ScheduleUpload(Knowledge(f),name);return (await f.Db.RunBusinessAsync(db=>db.ClaimKnowledgeAsync()))!;}
 [PostgreSqlFact]public Task Knowledge_raster_survives_retry_and_checks_source_renderer_lease_and_hash()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var job=await CacheJob(f);var cache=new KnowledgePageImageCache(f.Db,new());var png=OcrImage();Assert.True(await cache.StoreAsync(job,1,png));Assert.Equal(png,await cache.ReadAsync(job,1));
  Assert.Null(await f.Db.RunBusinessAsync(db=>db.ReadKnowledgePageImageAsync(job,1,"changed-renderer",7)));var source=job.Sha256;job.Sha256="wrong";Assert.Null(await cache.ReadAsync(job,1));job.Sha256=source;
  await f.Db.RunBusinessAsync(db=>db.FinishKnowledgeAsync(job,null,"pdf_timeout"));Assert.Null(await cache.ReadAsync(job,1));var doc=(await Knowledge(f).PageAsync(new())).Items.Single();await Knowledge(f).ActAsync(new(doc.Id,doc.Version,Guid.NewGuid()),"retry");var retry=(await f.Db.RunBusinessAsync(db=>db.ClaimKnowledgeAsync()))!;Assert.Equal(png,await cache.ReadAsync(retry,1));
  await f.Sql.ExecuteAsync("UPDATE knowledge_page_images SET sha256='damaged'");Assert.Null(await cache.ReadAsync(retry,1));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_page_images"));Assert.True(await cache.StoreAsync(retry,1,png));
 });
 [PostgreSqlFact]public Task Knowledge_raster_capacity_skips_active_pages_and_falls_back_without_data_loss()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var job=await CacheJob(f);var png=OcrImage();var cache=new KnowledgePageImageCache(f.Db,new(MaximumBytes:png.Length,MaximumPages:1));Assert.True(await cache.StoreAsync(job,1,png));Assert.False(await cache.StoreAsync(job,2,png));Assert.Equal(0,await cache.CleanAsync());Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_versions"));Assert.Equal(png,await cache.ReadAsync(job,1));
  Assert.False(await new KnowledgePageImageCache(f.Db,new(MaximumBytes:1)).StoreAsync(job,2,png));Assert.False(await cache.StoreAsync(job,3,new byte[]{1,2,3}));
 });
 [PostgreSqlFact]public Task Knowledge_raster_expiry_and_disabled_policy_respect_active_reference()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var job=await CacheJob(f);var cache=new KnowledgePageImageCache(f.Db,new());await cache.StoreAsync(job,1,OcrImage());await f.Sql.ExecuteAsync("UPDATE knowledge_page_images SET last_used_at=now()-interval '8 days'");Assert.Equal(0,await cache.CleanAsync());Assert.Null(await cache.ReadAsync(job,1));await cache.StoreAsync(job,1,OcrImage());var disabled=new KnowledgePageImageCache(f.Db,new(Enabled:false));Assert.Null(await disabled.ReadAsync(job,1));Assert.False(await disabled.StoreAsync(job,2,OcrImage()));Assert.Equal(0,await disabled.CleanAsync());
  await f.Sql.ExecuteAsync("UPDATE knowledge_jobs SET lease_until=now()-interval '1 second'");Assert.Equal(1,await disabled.CleanAsync());Assert.NotEmpty((await Knowledge(f).VersionAsync(job.VersionId,true)).Data);
 });
 [PostgreSqlFact]public Task Knowledge_raster_lru_evicts_idle_pages_before_admitting_new_entries()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var job=await CacheJob(f);var cache=new KnowledgePageImageCache(f.Db,new(MaximumPages:1));await cache.StoreAsync(job,1,OcrImage());await f.Db.RunBusinessAsync(db=>db.FinishKnowledgeAsync(job,null,"pdf_timeout"));var next=await CacheJob(f,"next.pdf");Assert.True(await cache.StoreAsync(next,1,OcrImage()));Assert.Equal(next.VersionId,await f.Sql.ExecuteScalarAsync<Guid>("SELECT version_id FROM knowledge_page_images"));Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_versions"));
 });
 [PostgreSqlFact]public Task Knowledge_raster_superseded_and_removed_versions_are_cleaned_without_erasing_originals()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var job=await CacheJob(f);var cache=new KnowledgePageImageCache(f.Db,new());await cache.StoreAsync(job,1,OcrImage());var svc=Knowledge(f);var doc=(await svc.PageAsync(new())).Items.Single();await svc.UploadAsync(new(doc.Id,doc.Version,Guid.NewGuid(),doc.Title),"new.pdf",new MemoryStream(PdfFixture("scan")));Assert.False(await cache.StoreAsync(job,2,OcrImage()));Assert.Equal(1,await cache.CleanAsync());var next=(await f.Db.RunBusinessAsync(db=>db.ClaimKnowledgeAsync()))!;await cache.StoreAsync(next,1,OcrImage());doc=await svc.GetAsync(doc.Id);await svc.ActAsync(new(doc.Id,doc.Version,Guid.NewGuid(),"expired"),"remove");Assert.Equal(1,await cache.CleanAsync());Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_versions_read WHERE size>0"));
 });
 [PostgreSqlFact]public Task Knowledge_raster_concurrent_admission_stays_within_global_quota()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var a=await CacheJob(f);var b=await GroupUser(f,"cache-b",[new("knowledge.view",DataScope.All),new("knowledge.write",DataScope.All)]);await ScheduleUpload(Knowledge(f,b.Id),"b.pdf");var bj=(await f.Db.RunBusinessAsync(db=>db.ClaimKnowledgeAsync()))!;var cache=new KnowledgePageImageCache(f.Db,new(MaximumPages:1));var stored=await Task.WhenAll(cache.StoreAsync(a,1,OcrImage()),cache.StoreAsync(bj,1,OcrImage()));Assert.Single(stored,x=>x);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_page_images"));
 });
 [PostgreSqlFact]public Task Knowledge_raster_status_requires_model_permission_and_never_crosses_companies()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var job=await CacheJob(f);var cache=new KnowledgePageImageCache(f.Db,new());await cache.StoreAsync(job,1,OcrImage());Assert.Equal(1,(await Knowledge(f).PageCacheStatusAsync()).Pages);var reader=await GroupUser(f,"cache-reader",[new("knowledge.view",DataScope.All)]);await Assert.ThrowsAsync<RuleViolation>(()=>Knowledge(f,reader.Id).PageCacheStatusAsync());var other=new Actor(Guid.NewGuid(),Guid.NewGuid(),"other",true,[]);Assert.Equal(0,(await f.Db.RunBusinessAsync(db=>db.KnowledgePageCacheStatusAsync(other))).Pages);var company=job.CompanyId;job.CompanyId=other.CompanyId;Assert.Null(await cache.ReadAsync(job,1));job.CompanyId=company;
 });
 [Fact]public void Knowledge_raster_visual_extractor_reuses_image_but_rechecks_ocr_quality()
 {
  byte[]? raster=null;var writes=0;var first=new KnowledgeVisualExtractor(new PageOcrFake(),_=>raster,(_,bytes)=>{raster=bytes;writes++;});first.ExtractSlice("scan.pdf",PdfFixture("scan"),1,_=>{});Assert.Equal(1,writes);Assert.True(KnowledgePageImageCache.ValidPng(raster!));
  var second=new KnowledgeVisualExtractor(new PageOcrFake{Low=true},_=>raster,(_,_)=>writes++);Assert.True(second.ExtractSlice("scan.pdf",PdfFixture("scan"),1,_=>{}).NeedsReview);Assert.Equal(1,writes);
 }
}
