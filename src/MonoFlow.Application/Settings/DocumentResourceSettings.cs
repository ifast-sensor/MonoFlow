using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed record DocumentResourceHardware(int CpuCores,long MemoryBytes)
{
 public double MemoryGiB=>MemoryBytes/1073741824d;
}
public sealed record DocumentResourcePolicy(int PdfProcesses=1,int OcrThreads=1,int EmbeddingThreads=1,int BackgroundPercent=50,long Revision=0)
{
 public void Validate()
 {
  if(PdfProcesses is <1 or >4)throw new RuleViolation("PDF/OCR 并行任务数须为 1～4。");
  if(OcrThreads is <1 or >4)throw new RuleViolation("每个 OCR 任务的线程数须为 1～4。");
  if(EmbeddingThreads is <1 or >8)throw new RuleViolation("向量计算线程数须为 1～8。");
  if(BackgroundPercent is <20 or >100)throw new RuleViolation("后台向量工作比例须为 20～100%。");
  if(Revision<0)throw new RuleViolation("配置版本无效，请刷新页面。");
 }
 // Conservative starting points, not capacity guarantees. Memory is the runtime-visible budget.
 public static DocumentResourcePolicy Recommend(DocumentResourceHardware hardware)=>hardware switch
 {
  {CpuCores:>=8,MemoryGiB:>=16}=>new(2,1,2,50),
  {CpuCores:>=4,MemoryGiB:>=8}=>new(1,1,2,50),
  _=>new(1,1,1,50)
 };
 public DocumentResourcePolicy Effective(DocumentResourceHardware hardware)=>this with
 {
  PdfProcesses=Math.Min(PdfProcesses,Math.Max(1,hardware.CpuCores)),
  OcrThreads=Math.Min(OcrThreads,Math.Max(1,hardware.CpuCores)),
  EmbeddingThreads=Math.Min(EmbeddingThreads,Math.Max(1,hardware.CpuCores))
 };
 public bool SameValues(DocumentResourcePolicy other)=>this with{Revision=0}==other with{Revision=0};
}
public interface IDocumentResourceRuntime
{
 DocumentResourceHardware Hardware{get;}
 DocumentResourcePolicy Configured{get;}
 DocumentResourcePolicy Effective{get;}
}
public partial interface IWorkspace
{
 Task<StoredSetting?> DocumentResourceSettingAsync(Guid company);
}
public sealed class DocumentResourceSettingsService(ICurrentUser current,IUnitOfWork database)
{
 public const string Key="processing.resources";
 readonly BusinessExecutor run=new(current,database);
 public Task<DocumentResourcePolicy> GetAsync(DocumentResourceHardware hardware)=>run.Read(async(db,a)=>
 {
  await AuthorizeAsync(db,a);return await ReadAsync(db,a.CompanyId,hardware);
 });
 public Task<Guid> SaveAsync(DocumentResourcePolicy input,Guid key)=>run.Write(async(db,a)=>
 {
  await AuthorizeAsync(db,a);input.Validate();
  return await BusinessExecutor.Once(db,a,Key,key,input,async()=>{await db.SaveSettingAsync(a,Key,JsonSerializer.Serialize(input),input.Revision);return a.CompanyId;});
 });
 static async Task AuthorizeAsync(IWorkspace db,Actor actor)
 {
  actor.Require("system.setting");
  // These limits govern the whole server, not a tenant's own workload.
  if(await db.InstallationCompanyAsync()!=actor.CompanyId)throw new RuleViolation("文档处理资源配置仅支持单公司部署。");
 }
 public static async Task<DocumentResourcePolicy> ReadAsync(IWorkspace db,Guid company,DocumentResourceHardware hardware)
 {
  var row=await db.DocumentResourceSettingAsync(company);
  var policy=row is null?DocumentResourcePolicy.Recommend(hardware):(JsonSerializer.Deserialize<DocumentResourcePolicy>(row.Payload)??throw new RuleViolation("文档处理配置无效。")) with{Revision=row.Revision};
  policy.Validate();return policy;
 }
}
