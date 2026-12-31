using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class BackupManagementTests
{
 static string ScheduledBundle(string archive,string suffix)
 {
  var path=Path.Combine(archive,"monoflow-20261104T010000-"+suffix);Directory.CreateDirectory(Path.Combine(path,"files"));
  File.WriteAllText(Path.Combine(path,"manifest.json"),"{\"schemaVersion\":2,\"files\":[]}");File.WriteAllText(Path.Combine(path,"database.dump"),"test database");
  File.WriteAllText(Path.Combine(path,"monoflow.env"),"SECRET_NOT_FOR_WEB");File.WriteAllText(Path.Combine(path,".complete"),"");return path;
 }
 static (BackupManagementService Service,ScheduledBackupCatalog Catalog,RecoveryStateStore Store,List<string[]> Calls) ScheduledManagement(Fixture f)
 {
  var archive=Directory.CreateDirectory(Path.Combine(f.Root,"scheduled")).FullName;
  var store=new RecoveryStateStore(Directory.CreateDirectory(Path.Combine(f.Root,"control")).FullName);
  var catalog=new ScheduledBackupCatalog(archive,Path.Combine(f.Root,"backup.lock"));var calls=new List<string[]>();
  var host=new ServerRecoveryHost(store,args=>{calls.Add(args);return Task.FromResult("inactive");},()=>Task.FromResult(true),()=>Task.FromResult(new ScheduledBackupStatus(true,""){CanManage=true,Records=catalog.List()})){ScheduledBackups=catalog};
  var client=new ServerRecoveryClient(f.Root,true,async request=>{
   object reply;try{reply=await host.HandleControlAsync(request);}catch(InvalidDataException e){reply=new{error=e.Message};}
   var json=JsonSerializer.Serialize(reply,new JsonSerializerOptions(JsonSerializerDefaults.Web));Assert.DoesNotContain("SECRET_NOT_FOR_WEB",json);return json;
  });
  return(new(new User(f.UserId),f.Db,f.Images,f.Root,recovery:client),catalog,store,calls);
 }
 [PostgreSqlFact]public Task Scheduled_archives_join_manual_list_and_cleanup_rechecks_versions_without_exposing_secrets()=>WithFixture(async f=>{
  var setup=ScheduledManagement(f);var archive=Path.Combine(f.Root,"scheduled");var path=ScheduledBundle(archive,"11111111");var keep=ScheduledBundle(archive,"22222222");
  var manual=Guid.NewGuid();await f.Sql.ExecuteAsync("INSERT INTO backup_sets(id,company_id,created_by,state,bundle,completed_at) VALUES(@manual,@CompanyId,@UserId,'ready','/retained',now())",new{manual,f.CompanyId,f.UserId});
  var rows=await setup.Service.ListAsync();Assert.Equal(3,rows.Count);Assert.Equal(2,rows.Count(x=>x.Source=="scheduled"));Assert.All(rows,x=>Assert.Empty(x.Bundle));
  var id=BackupBundle.ScheduledId(Path.GetFileName(path));var row=rows.Single(x=>x.Id==id);var item=new DeleteItem(id,row.CleanupVersion);
  var detail=await setup.Service.DetailsAsync(id);Assert.Equal("scheduled",detail.Source);Assert.Equal(path,detail.Directory);Assert.Equal(0,detail.FileCount);Assert.Empty(detail.Notice);
  Assert.All(await setup.Service.PreviewCleanupAsync([item,new(manual,rows.Single(x=>x.Id==manual).CleanupVersion)]),p=>Assert.False(p.Allowed));
  var preview=Assert.Single(await setup.Service.PreviewCleanupAsync([item]));Assert.True(preview.Allowed);Assert.Equal("delete_scheduled_bundle",preview.Action);Assert.Contains("密钥",preview.Explanation);
  await Assert.ThrowsAsync<RuleViolation>(()=>setup.Service.CleanupAsync([item with{Version=item.Version-1}],new Dictionary<Guid,string>{{id,preview.Action}}));Assert.True(Directory.Exists(path));
  Assert.Equal(1,await setup.Service.CleanupAsync([item],new Dictionary<Guid,string>{{id,preview.Action}}));Assert.False(Directory.Exists(path));Assert.True(Directory.Exists(keep));
  Assert.Equal(2,(await setup.Service.ListAsync()).Count);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='backup.archive.delete'"));
  Assert.Single(Directory.GetFiles(setup.Store.Root,"backup-cleanup-*.json"));
 });
 [PostgreSqlFact]public Task Scheduled_recovery_reuses_controller_idempotency_and_blocks_cleanup_while_queued()=>WithFixture(async f=>{
  var setup=ScheduledManagement(f);var path=ScheduledBundle(Path.Combine(f.Root,"scheduled"),"33333333");var row=Assert.Single(await setup.Service.ListAsync());
  var key=Guid.NewGuid();var result=await setup.Service.SubmitRecoveryAsync(row.Id,key,"覆盖线上数据");Assert.Equal("queued",result.Job!.State);
  var job=setup.Store.Current()!;Assert.Equal("scheduled",job.Source);Assert.Equal(Path.GetFileName(path),job.Bundle);Assert.Equal(row.CleanupVersion,job.BackupVersion);
  Assert.Equal(result,await setup.Service.SubmitRecoveryAsync(row.Id,key,"覆盖线上数据"));Assert.Single(setup.Calls,x=>x[0]=="start");
  Assert.False(Assert.Single(await setup.Service.PreviewCleanupAsync([new(row.Id,row.CleanupVersion)])).Allowed);
  await Assert.ThrowsAsync<RuleViolation>(()=>setup.Service.CleanupAsync([new(row.Id,row.CleanupVersion)],new Dictionary<Guid,string>{{row.Id,"delete_scheduled_bundle"}}));Assert.True(Directory.Exists(path));
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='system.backup'");
  await Assert.ThrowsAsync<RuleViolation>(()=>setup.Service.ListAsync());await Assert.ThrowsAsync<RuleViolation>(()=>setup.Service.DetailsAsync(row.Id));await Assert.ThrowsAsync<RuleViolation>(()=>setup.Service.SubmitRecoveryAsync(row.Id,key,"覆盖线上数据"));
 });
 [Fact]public async Task Scheduled_catalog_rejects_incomplete_changed_and_linked_inputs_and_preflights_whole_cleanup()
 {
  var root=Directory.CreateTempSubdirectory("scheduled-catalog-");
  try
  {
   var archive=Directory.CreateDirectory(Path.Combine(root.FullName,"archive")).FullName;var catalog=new ScheduledBackupCatalog(archive,Path.Combine(root.FullName,"backup.lock"));
   var first=ScheduledBundle(archive,"44444444");var second=ScheduledBundle(archive,"55555555");var records=catalog.List();var a=records.Single(x=>x.Name==Path.GetFileName(first));var b=records.Single(x=>x.Name==Path.GetFileName(second));
   var store=new RecoveryStateStore(Directory.CreateDirectory(Path.Combine(root.FullName,"control")).FullName);
   Assert.Throws<InvalidDataException>(()=>catalog.Resolve("../escape",a.Version));
   Assert.Throws<InvalidDataException>(()=>catalog.Cleanup([new(a.Id,a.Version),new(b.Id,b.Version-1)],Guid.NewGuid(),store));Assert.True(Directory.Exists(first));Assert.True(Directory.Exists(second));
   using(catalog.Lock())Assert.Equal("backup_busy",(await Assert.ThrowsAsync<InvalidDataException>(()=>catalog.DetailsAsync(a.Id))).Message);
   File.Delete(Path.Combine(second,"database.dump"));File.CreateSymbolicLink(Path.Combine(second,"database.dump"),Path.Combine(first,"monoflow.env"));
   Assert.Equal("incomplete",catalog.Find(b.Id).State);Assert.Throws<InvalidDataException>(()=>catalog.Resolve(b.Name,b.Version));Assert.NotEmpty((await catalog.DetailsAsync(b.Id)).Notice);
   var host=new ServerRecoveryHost(store,_=>Task.FromResult("inactive"),()=>Task.FromResult(true)){ScheduledBackups=catalog};
   await Assert.ThrowsAsync<InvalidDataException>(()=>host.HandleControlAsync(JsonSerializer.Serialize(new{operation="backup_details",id=a.Id,path="/etc/shadow"})));
   await Assert.ThrowsAsync<InvalidDataException>(()=>host.HandleControlAsync(JsonSerializer.Serialize(new{operation="submit",id=Guid.NewGuid(),backupId=b.Id,actorId=Guid.NewGuid(),bundle=b.Name,source="scheduled",version=b.Version})));
   Assert.Null(store.Current());
  }
  finally{root.Delete(true);}
 }
 [Fact]public async Task Scheduled_cleanup_reports_busy_locks_without_deleting_and_succeeds_after_release()
 {
  var root=Directory.CreateTempSubdirectory("scheduled-lock-");
  try
  {
   var catalog=new ScheduledBackupCatalog(Directory.CreateDirectory(Path.Combine(root.FullName,"archive")).FullName,Path.Combine(root.FullName,"backup.lock"));
   var path=ScheduledBundle(Path.Combine(root.FullName,"archive"),"66666666");var row=Assert.Single(catalog.List());
   var store=new RecoveryStateStore(Directory.CreateDirectory(Path.Combine(root.FullName,"control")).FullName);
   var host=new ServerRecoveryHost(store,_=>Task.FromResult("inactive"),()=>Task.FromResult(true)){ScheduledBackups=catalog};
   var client=new ServerRecoveryClient(root.FullName,true,async request=>{
    object result;try{result=await host.HandleControlAsync(request);}catch(Exception e){result=new{error=ServerRecoveryHost.ControlError(e)};}
    return JsonSerializer.Serialize(result,new JsonSerializerOptions(JsonSerializerDefaults.Web));
   });
   var items=new[]{new DeleteItem(row.Id,row.Version)};var actor=Guid.NewGuid();
   using(catalog.Lock())Assert.Contains("正在运行",(await Assert.ThrowsAsync<RuleViolation>(()=>client.CleanupScheduledAsync(items,actor))).Message);
   using(store.Lock("control"))Assert.Contains("其他备份或恢复操作",(await Assert.ThrowsAsync<RuleViolation>(()=>client.CleanupScheduledAsync(items,actor))).Message);
   Assert.True(Directory.Exists(path));Assert.Empty(Directory.GetFiles(store.Root,"backup-cleanup-*.json"));
   Assert.Equal(1,await client.CleanupScheduledAsync(items,actor));Assert.False(Directory.Exists(path));
  }
  finally{root.Delete(true);}
 }
}
