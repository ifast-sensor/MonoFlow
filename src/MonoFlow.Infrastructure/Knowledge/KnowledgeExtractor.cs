using System.Security.Cryptography;
using System.Text;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
public sealed class KnowledgeExtractor(IKnowledgePdfExtractor? pdf=null,DocumentResourceRuntime? resources=null) : IKnowledgeExtractor,IKnowledgeSlicedExtractor
{
 readonly DocumentResourceRuntime resourceLimits=resources??new();
 public Task<KnowledgeSliceResult> ExtractSliceAsync(KnowledgeJob job,int startPage,Action<KnowledgePageResult> page,CancellationToken token)=>((IKnowledgeSlicedExtractor)pdf!).ExtractSliceAsync(job,startPage,page,token);
 public Task<KnowledgeSliceResult> ExtractConversationSliceAsync(string name,byte[] bytes,int startPage,Action<KnowledgePageResult> page,CancellationToken token)=>((IKnowledgeSlicedExtractor)pdf!).ExtractConversationSliceAsync(name,bytes,startPage,page,token);
 public string PageProfile=>(pdf as IKnowledgeSlicedExtractor)?.PageProfile??"";
 public bool CanSlice(string name)=>pdf is IKnowledgeSlicedExtractor sliced&&sliced.CanSlice(name);
 public Task<KnowledgeSliceResult> ExtractSliceAsync(string name,byte[] bytes,int startPage,Action<KnowledgePageResult> page,CancellationToken token)=>((IKnowledgeSlicedExtractor)pdf!).ExtractSliceAsync(name,bytes,startPage,page,token);
 public KnowledgeExtraction Extract(string name,byte[] bytes)=>Extract(name,bytes,_=>{});
 public KnowledgeExtraction Extract(string name,byte[] bytes,Action<KnowledgeExtractionProgress> progress)
 {
  KnowledgeService.Validate(name,bytes);List<KnowledgeSection> sections=[];var ext=Path.GetExtension(name).ToLowerInvariant();
  if(ext is ".pdf" or ".png" or ".jpg" or ".jpeg")return (pdf??new PdfKnowledgeExtractor()).ExtractFile(name,bytes,progress);
  using var slot=resourceLimits.EnterOfficeAsync(DocumentWorkContext.Cancellation).GetAwaiter().GetResult();
  if(ext is ".txt" or ".md"){
   var text=new UTF8Encoding(false,true).GetString(bytes).TrimStart('\uFEFF');if(text.Length>200000)throw new RuleViolation("extraction_limit");var lines=text.Replace("\r\n","\n").Replace('\r','\n').Split('\n');var block=new StringBuilder();var start=1;
   for(var i=0;i<lines.Length;i++){if(block.Length==0)start=i+1;block.AppendLine(lines[i]);if(string.IsNullOrWhiteSpace(lines[i])||block.Length>=3000||i==lines.Length-1){if(!string.IsNullOrWhiteSpace(block.ToString()))sections.Add(new($"L{start}–L{i+1}",block.ToString().Trim()));block.Clear();}}
  }else return OfficeDocumentReader.Read(name,bytes);
  if(sections.Count==0)throw new RuleViolation("empty_text");if(sections.Count>2000||sections.Sum(s=>s.Text.Length)>200000||sections.Any(s=>s.Text.Contains('\0')))throw new RuleViolation("extraction_limit");return new("structural-v2",sections);
 }
}
public sealed class KnowledgeProcessor(IUnitOfWork database,IKnowledgeExtractor extractor)
{
 public async Task<bool> ProcessOneAsync(CancellationToken token=default)
 {
  token.ThrowIfCancellationRequested();var job=await database.RunBusinessAsync(db=>db.ClaimKnowledgeAsync());if(job is null)return false;
  await DocumentJobLease.RunAsync(workToken=>ProcessJobAsync(job,workToken),()=>database.RunBusinessAsync(db=>db.RenewKnowledgeProcessingAsync(job)),token);return true;
 }
 async Task ProcessJobAsync(KnowledgeJob job,CancellationToken token)
 {
  using var user=DocumentWorkContext.Use(job.CompanyId,job.RequestedBy,token,true);KnowledgeExtraction? result=null;var error="";
  try{if(Convert.ToHexString(SHA256.HashData(job.Data))!=job.Sha256)throw new RuleViolation("hash_mismatch");if(extractor is IKnowledgeSlicedExtractor sliced&&sliced.CanSlice(job.Name)){await ProcessSlice(job,sliced,token);return;}result=await Task.Run(()=>extractor.Extract(job.Name,job.Data,p=>{token.ThrowIfCancellationRequested();if(!database.RunBusinessAsync(db=>db.ProgressKnowledgeAsync(job,p)).GetAwaiter().GetResult())throw new RuleViolation("lease_expired");}),token);}
  catch(OperationCanceledException)when(token.IsCancellationRequested){throw;}
  catch(RuleViolation ex){error=new[]{"extraction_limit","unsupported_structure","empty_text","hash_mismatch","pdf_requires_ocr","pdf_visual_review","pdf_encrypted","pdf_invalid","pdf_timeout","pdf_worker_unavailable","pdf_text_encoding","ocr_unavailable","ocr_failed","ocr_review","image_invalid","image_too_large","image_bytes_limit","lease_expired"}.Contains(ex.Message)?ex.Message:"invalid_structure";}
  catch(Exception){error="extraction_failed";}
  if(result?.NeedsReview==true)error="ocr_review";token.ThrowIfCancellationRequested();await database.RunBusinessAsync(db=>db.FinishKnowledgeAsync(job,result,error));
 }

 async Task ProcessSlice(KnowledgeJob job,IKnowledgeSlicedExtractor sliced,CancellationToken token)
 {
  var checkpoint=await database.RunBusinessAsync(db=>db.PrepareKnowledgePagesAsync(job,sliced.PageProfile));
  // A completed page may have committed immediately before a process/service interruption.
  if(checkpoint.Total>0&&checkpoint.Completed==checkpoint.Total){await database.RunBusinessAsync(db=>db.FinishKnowledgeSliceAsync(job,new(checkpoint.Total,checkpoint.Completed,checkpoint.NeedsReview)));return;}
  using var stop=CancellationTokenSource.CreateLinkedTokenSource(token);var monitor=Monitor();
  try{
   var slice=await sliced.ExtractSliceAsync(job,checkpoint.Completed+1,p=>{stop.Token.ThrowIfCancellationRequested();if(!database.RunBusinessAsync(db=>db.SaveKnowledgePageAsync(job,p)).GetAwaiter().GetResult())throw new RuleViolation("lease_expired");},stop.Token);
   token.ThrowIfCancellationRequested();await database.RunBusinessAsync(db=>db.FinishKnowledgeSliceAsync(job,slice));
  }catch(OperationCanceledException)when(!token.IsCancellationRequested){if(await database.RunBusinessAsync(db=>db.KnowledgeLeaseCurrentAsync(job)))throw;}
  finally{stop.Cancel();try{await monitor;}catch(OperationCanceledException){}}
  async Task Monitor(){while(!stop.IsCancellationRequested){await Task.Delay(1000,stop.Token);if(!await database.RunBusinessAsync(db=>db.KnowledgeLeaseCurrentAsync(job))){stop.Cancel();return;}}}
 }

}
