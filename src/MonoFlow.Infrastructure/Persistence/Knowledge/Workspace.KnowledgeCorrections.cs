using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public Task<KnowledgeCorrection?> KnowledgeCorrectionAsync(Guid company,Guid document,Guid source)=>One<KnowledgeCorrection>("SELECT id,document_id,source_version_id,revision,sections_json::text,reason,submitted_version_id FROM knowledge_corrections WHERE company_id=@company AND document_id=@document AND source_version_id=@source",new{company,document,source});
 public async Task SaveKnowledgeCorrectionAsync(Actor a,CorrectKnowledge input,Guid id)
 {
  var args=new{id,a.CompanyId,input.DocumentId,input.SourceVersionId,input.Revision,json=JsonSerializer.Serialize(input.Sections),input.Reason,author=a.Id};
  if(input.Revision==0)await Execute("INSERT INTO knowledge_corrections(id,company_id,document_id,source_version_id,sections_json,reason,created_by) VALUES(@id,@CompanyId,@DocumentId,@SourceVersionId,@json::jsonb,@Reason,@author)",args);
  else Changed(await Execute("UPDATE knowledge_corrections SET sections_json=@json::jsonb,reason=@Reason,revision=revision+1,updated_at=now() WHERE company_id=@CompanyId AND id=@id AND revision=@Revision AND submitted_version_id IS NULL",args));
  await Execute("INSERT INTO knowledge_correction_revisions(correction_id,revision,sections_json,reason,author_id) VALUES(@id,@revision,@json::jsonb,@Reason,@author)",new{id,revision=input.Revision+1,args.json,input.Reason,args.author});await Audit(a,"knowledge.correction.save",input.DocumentId,"人工校对修订已保存，原始证据未改写");
 }
 public async Task<Guid> SubmitKnowledgeCorrectionAsync(Actor a,KnowledgeDocument d,KnowledgeCorrection correction,KnowledgeVersion source)
 {
  var id=Guid.NewGuid();var revision=await One<int>("SELECT max(revision)+1 FROM knowledge_versions_read WHERE company_id=@CompanyId AND document_id=@Id",new{a.CompanyId,d.Id});if(await One<int>("SELECT count(*) FROM knowledge_versions WHERE company_id=@CompanyId AND document_id=@Id AND cleaned_at IS NULL",new{a.CompanyId,d.Id})>=50)throw new RuleViolation("每份资料最多保留 50 个版本。");
  await CancelKnowledgeJobs(a.CompanyId,d.Id);await Execute("INSERT INTO knowledge_versions(id,company_id,document_id,revision,file_id,status,sections_json,extractor,origin_json) VALUES(@id,@CompanyId,@document,@revision,@FileId,'extracted',@json::jsonb,'manual-correction-v1',@OriginJson::jsonb);INSERT INTO knowledge_jobs(id,company_id,version_id,requested_by,status) VALUES(@job,@CompanyId,@id,@actor,'extracted');INSERT INTO knowledge_index_jobs(id,company_id,version_id,status) VALUES(@index,@CompanyId,@id,'queued')",new{id,a.CompanyId,document=d.Id,revision,source.FileId,source.OriginJson,json=correction.SectionsJson,job=Guid.NewGuid(),actor=a.Id,index=Guid.NewGuid()});
  Changed(await Execute("UPDATE knowledge_documents SET latest_version_id=@id,version=version+1,updated_at=now() WHERE company_id=@CompanyId AND id=@document AND version=@Version",new{id,a.CompanyId,document=d.Id,d.Version,correction=correction.Id}));await Execute("UPDATE knowledge_corrections SET submitted_version_id=@id WHERE company_id=@CompanyId AND id=@correction",new{id,a.CompanyId,correction=correction.Id});await Audit(a,"knowledge.correction.submit",d.Id,"提交校对重新索引，原有效检索版本保留至成功切换");return id;
 }
}
