using System.Security.Cryptography;
using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed class TemplateService(ICurrentUser current,IUnitOfWork database,ITemplateInspector inspector,ITemplateAnalyzer analyzer)
{
    internal const int MaximumBytes=20*1024*1024;
    readonly BusinessExecutor run=new(current,database);
    static void Access(Actor a)=>a.Require("template.manage");
    static TemplateStructure Structure(PrintTemplate t)=>JsonSerializer.Deserialize<TemplateStructure>(t.StructureJson)!;
    internal TemplateStructure InspectFile(TemplateFile file)=>inspector.Inspect(file.Filename,file.Data);
    public Task<PageResult<PrintTemplate>> PageAsync(string kind,ListQuery query)=>run.Read((db,a)=>{Access(a);_=TemplateFields.For(kind);query.Validate();return db.TemplatesPageAsync(a.CompanyId,kind,query);});
    public Task<IReadOnlyList<PrintTemplate>> ListAsync(string kind)=>run.Read((db,a)=>{Access(a);_=TemplateFields.For(kind);return db.TemplatesAsync(a.CompanyId,kind);});
    public Task<PrintTemplate> GetAsync(Guid id,Guid? revisionId=null)=>run.Write(async(db,a)=>{Access(a);var t=await db.TemplateAsync(a.CompanyId,id,revisionId)??throw new RuleViolation("模板不存在或不可访问。");await EnsureStructureAsync(db,a,t);return t;});
    public Task<IReadOnlyList<PrintTemplate>> RevisionsAsync(Guid id)=>run.Read((db,a)=>{Access(a);return db.TemplateRevisionsAsync(a.CompanyId,id);});
    public Task<TemplateDeletion> PreviewDeleteAsync(Guid id)=>run.Read(async(db,a)=>
    {
        Access(a);var t=await db.TemplateAsync(a.CompanyId,id)??throw new RuleViolation("模板不存在或已删除。");
        var usage=await db.TemplateUsageAsync(a.CompanyId,id);if(usage.Published)a.Require("template.publish");
        return new TemplateDeletion(t.Id,t.Version,t.Name,usage.OutputCount);
    });
    public Task DeleteAsync(Guid id,long version)=>run.Write(async(db,a)=>
    {
        Access(a);var t=await db.TemplateAsync(a.CompanyId,id)??throw new RuleViolation("模板不存在或已删除。");BusinessExecutor.Version(t.Version,version);
        var usage=await db.TemplateUsageAsync(a.CompanyId,id);if(usage.Published)a.Require("template.publish");
        await db.DeleteTemplateAsync(a,t,usage.OutputCount>0);return true;
    });
    public Task<TemplateFile> DownloadAsync(Guid revisionId,bool contents=true)=>run.Read(async(db,a)=>{Access(a);return await db.TemplateFileAsync(a.CompanyId,revisionId,contents)??throw new RuleViolation("原件不存在或不可访问。");});
    // Re-read layout for revisions saved before the wireframe existed; keys are the same, only geometry is new.
    public Task<TemplateStructure> InspectAsync(Guid revisionId)=>run.Read(async(db,a)=>{Access(a);var file=await db.TemplateFileAsync(a.CompanyId,revisionId)??throw new RuleViolation("原件不存在或不可访问。");return inspector.Inspect(file.Filename,file.Data);});
    // Enrich existing revisions in place without changing mapping keys, user decisions or publication snapshots.
    internal async Task<TemplateStructure> EnsureStructureAsync(IWorkspace db,Actor a,PrintTemplate t)
    {
        var stored=Structure(t);
        if(stored.ParserRevision==TemplateStructure.CurrentParserRevision)return stored;
        var file=await db.TemplateFileAsync(a.CompanyId,t.RevisionId)??throw new RuleViolation("原件不存在或不可访问。");
        var enriched=inspector.Inspect(file.Filename,file.Data);
        if(!stored.Nodes.Select(n=>n.Key).ToHashSet().SetEquals(enriched.Nodes.Select(n=>n.Key)))throw new RuleViolation($"原件解析位置已变化（{stored.Parser} → {enriched.Parser}），请上传新修订并重新校对。");
        t.StructureJson=JsonSerializer.Serialize(enriched);
        await db.UpgradeTemplateStructureAsync(a,t.RevisionId,t.StructureJson);
        return enriched;
    }
    public async Task<DocumentPageImage> ReadImageAsync(Guid revisionId,int index)
    {
        var file=await DownloadAsync(revisionId);
        return inspector.ReadImage(file.Filename,file.Data,index);
    }
    public async Task<Guid> UploadAsync(TemplateUpload cmd,string filename,Stream input,CancellationToken token=default)
    {
        await run.Read((db,a)=>{Access(a);return Task.FromResult(true);});
        _=TemplateFields.For(cmd.Kind);cmd=cmd with{Name=Rules.Required(cmd.Name,"模板名称",80)};
        if(cmd.Id==Guid.Empty)throw new RuleViolation("缺少模板标识。");filename=Rules.Required(Path.GetFileName(filename.Replace('\\','/')).Trim(),"文件名",180);if(filename.Any(char.IsControl))throw new RuleViolation("文件名无效。");
        using var data=new MemoryStream();var buffer=new byte[81920];int read;
        while((read=await input.ReadAsync(buffer,token))>0){if(data.Length+read>MaximumBytes)throw new RuleViolation("模板文件不能超过 20 MB。");data.Write(buffer,0,read);}
        var bytes=data.ToArray();var structure=inspector.Inspect(filename,bytes);var hash=Convert.ToHexString(SHA256.HashData(bytes));
        return await run.Write((db,a)=>SaveUpload(db,a,cmd,filename,bytes,structure,hash));
    }
    internal static Task<Guid> SaveUpload(IWorkspace db,Actor a,TemplateUpload cmd,string filename,byte[] bytes,TemplateStructure structure,string hash)
    {
        Access(a);return BusinessExecutor.Once(db,a,"template.upload",cmd.Key,new{cmd,filename,hash},async()=>
        {
            var old=await db.TemplateAsync(a.CompanyId,cmd.Id);
            if(cmd.Version==0){if(old is not null)throw new RuleViolation("模板已存在。");if((await db.TemplatesAsync(a.CompanyId,cmd.Kind)).Count>=200)throw new RuleViolation("此类模板已达 200 个，请整理已有模板。");}
            else{if(old is null)throw new RuleViolation("模板不存在。");BusinessExecutor.Version(old.Version,cmd.Version);if(old.Kind!=cmd.Kind)throw new RuleViolation("修订不能更改单据类型。");}
            if(old is not null&&old.Sha256==hash){if(old.Name!=cmd.Name)await db.RenameTemplateAsync(a,old,cmd.Name);return old.Id;}
            var explicitMapping=TemplatePlaceholders.Read(cmd.Kind,structure);
            await db.AddTemplateRevisionAsync(a,cmd,Guid.NewGuid(),filename,bytes,JsonSerializer.Serialize(structure),hash);
            if(explicitMapping is not null)
            {
                var added=(await db.TemplateAsync(a.CompanyId,cmd.Id))!;
                await SaveMappingWithinAsync(db,a,added,explicitMapping,false);
            }
            return cmd.Id;
        });
    }
    // Import a copy; the conversation original and any reviewed/published template stay intact.
    public async Task<Guid> ImportConversationAsync(Guid conversation,Guid fileId,string kind,string name,CancellationToken token=default,Guid? templateId=null,long version=0)
    {
        _=TemplateFields.For(kind);name=Rules.Required(name,"模板名称",80);
        var file=await run.Read(async(db,a)=>{Access(a);return await ConversationDocumentAccess.ReadAsync(db,a,conversation,fileId,[]);});
        token.ThrowIfCancellationRequested();if(file.Data.Length>MaximumBytes)throw new RuleViolation("模板文件不能超过 20 MB。");
        var hash=file.Sha256;
        var structure=inspector.Inspect(file.Name,file.Data);
        // Retry across turns returns the same draft, without resetting mappings or revisions.
        var key=new Guid(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"template-import/{conversation}/{fileId}/{kind}/{name}"+(templateId is null?"":$"/{templateId}/{version}"))).AsSpan(0,16));
        var cmd=new TemplateUpload(templateId??key,templateId is null?0:version,key,kind,name);
        return await run.Write(async(db,a)=>
        {
            Access(a);await ConversationDocumentAccess.ReadAsync(db,a,conversation,fileId,[],data:false,expected:file);token.ThrowIfCancellationRequested();
            if(templateId is null&&await db.TemplateAsync(a.CompanyId,key) is PrintTemplate existing)
            {
                var first=(await db.TemplateRevisionsAsync(a.CompanyId,key)).MinBy(t=>t.Revision)!;
                if(existing.Kind!=kind||first.Sha256!=hash)throw new RuleViolation("模板来源不一致，请重新核对。");
                return existing.Id;
            }
            var id=await SaveUpload(db,a,cmd,file.Name,file.Data,structure,hash);token.ThrowIfCancellationRequested();return id;
        });
    }
    public Task SaveMappingAsync(Guid id,long version,TemplateMapping mapping,bool complete)=>run.Write(async(db,a)=>
    {
        Access(a);var t=await db.TemplateAsync(a.CompanyId,id)??throw new RuleViolation("模板不存在。");BusinessExecutor.Version(t.Version,version);
        if(t.State=="analyzing")throw new RuleViolation("分析尚未完成，请取消或等待完成后再校对。");
        await EnsureStructureAsync(db,a,t);
        await SaveMappingWithinAsync(db,a,t,mapping,complete);return true;
    });
    internal static async Task SaveMappingWithinAsync(IWorkspace db,Actor a,PrintTemplate t,TemplateMapping mapping,bool complete)
    {
        Access(a);if(t.State=="analyzing")throw new RuleViolation("分析尚未完成，请取消或等待完成后再校对。");
        var structure=Structure(t);mapping.NormalizeLoops();mapping.Parser=structure.Parser;mapping.Validate(t.Kind,structure,complete);
        await db.SaveTemplateMappingAsync(a,t,JsonSerializer.Serialize(mapping),complete);
    }
    public Task RecoverAsync(Guid id)=>run.Write(async(db,a)=>{Access(a);await db.RecoverTemplateAnalysisAsync(a,id);return true;});
    public async Task<bool> AnalyzeAsync(Guid id,long version,CancellationToken token=default)
    {
        var snapshot=await run.Write(async(db,a)=>
        {
            Access(a);var t=await db.TemplateAsync(a.CompanyId,id)??throw new RuleViolation("模板不存在。");BusinessExecutor.Version(t.Version,version);
            if(t.State=="analyzing")throw new RuleViolation("已有分析正在执行，请刷新查看结果。");
            await EnsureStructureAsync(db,a,t);
            if(TemplatePlaceholders.Read(t.Kind,Structure(t)) is {} explicitMapping)
            {
                await SaveMappingWithinAsync(db,a,t,explicitMapping,false);
                return (TemplateAnalysisSnapshot?)null;
            }
            var active=await db.ActiveModelVersionAsync(a.CompanyId)??throw new RuleViolation("尚未启用模型，请联系管理员在 Agent 设置中配置。");
            var connection=(await db.ModelConnectionAsync(a.CompanyId,active))!;
            if(!connection.Tools)throw new RuleViolation("模板分析当前不可用，请联系管理员检查模型设置。");
            var policy=await db.AgentPolicyAsync(a.CompanyId);var s=new TemplateAnalysisSnapshot(Guid.NewGuid(),id,t.RevisionId,a.CompanyId,connection,policy,t.Kind,Structure(t));
            await db.StartTemplateAnalysisAsync(a,t,s);return s;
        });
        if(snapshot is null)return true;
        TemplateAnalysisResult result;
        try{result=await analyzer.AnalyzeAsync(snapshot,token);if(result.Mapping is not null)result.Mapping.Validate(snapshot.Kind,snapshot.Structure,false);}
        catch(OperationCanceledException){result=new(null,"cancelled");}
        catch(RuleViolation){result=new(null,"protocol");}
        // Reauthorize after the external request; a revoked user cannot write a late result.
        return await run.Write(async(db,a)=>{Access(a);if(a.CompanyId!=snapshot.CompanyId)throw new RuleViolation("模板不可访问。");return await db.FinishTemplateAnalysisAsync(a,snapshot,result);});
    }
}
