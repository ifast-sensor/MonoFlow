using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.DataProtection;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Npgsql;
using Xunit;
namespace MonoFlow.Tests;

public sealed class ModelSettingsTests
{
    [Theory]
    [InlineData("https://model.example/v1/chat/completions/", "https://model.example/v1")]
    [InlineData("http://localhost:1234/v1/", "http://localhost:1234/v1")]
    public void Normalizes_compatible_endpoint(string input,string expected) => Assert.Equal(expected,ModelEndpointEdit.NormalizeUrl(input));
    [Theory]
    [InlineData("ftp://model.example/v1")]
    [InlineData("https://user:key@model.example/v1")]
    [InlineData("https://model.example/v1?api_key=secret")]
    public void Rejects_credential_bearing_or_invalid_urls(string input) => Assert.Throws<RuleViolation>(()=>ModelEndpointEdit.NormalizeUrl(input));
    [Fact]
    public void Policy_bounds_framework_iterations_and_request_duration()
    {
        new AgentRuntimePolicy().Validate();
        new AgentRuntimePolicy{MaximumRounds=50}.Validate();
        Assert.Throws<RuleViolation>(()=>new AgentRuntimePolicy{MaximumRounds=61}.Validate());
        Assert.Throws<RuleViolation>(()=>new AgentRuntimePolicy{MaximumRounds=1}.Validate());
        Assert.Throws<RuleViolation>(()=>new AgentRuntimePolicy{TimeoutSeconds=601}.Validate());
    }
    [Fact]
    public void Protected_keys_survive_restart_and_are_company_bound()
    {
        var path=Path.Combine(Path.GetTempPath(),"monoflow-key-test-"+Guid.NewGuid());Directory.CreateDirectory(path);
        try
        {
            ModelSecretProtector Create()=>new(DataProtectionProvider.Create(new DirectoryInfo(path),x=>x.SetApplicationName("MonoFlow.ModelSecrets")));
            var company=Guid.NewGuid();var cipher=Create().Protect(company,"private-test-key");
            Assert.DoesNotContain("private-test-key",cipher);Assert.Equal("private-test-key",Create().Unprotect(company,cipher));
            Assert.Throws<CryptographicException>(()=>Create().Unprotect(Guid.NewGuid(),cipher));
        }
        finally{Directory.Delete(path,true);}
    }
    [Fact]
    public async Task Probe_requires_real_declared_capabilities_and_sanitizes_provider_errors()
    {
        var company=Guid.NewGuid();var secrets=Protector();var c=Connection(company,secrets);
        var full=new ProbeHandler();var probe=new ModelCapabilityProbe(new HttpClient(full),secrets);
        var result=await probe.TestAsync(c,default);Assert.True(result.Passed);Assert.True(result.ToolsPassed);Assert.True(result.ImagesPassed);Assert.Equal(4,full.Count);
        full=new ProbeHandler{Mode="text-only"};result=await new ModelCapabilityProbe(new HttpClient(full),secrets).TestAsync(c,default);Assert.False(result.Passed);Assert.Equal("tools",result.ErrorCode);Assert.Equal(2,full.Count);Assert.Null(result.ImagesPassed);
        result=await new ModelCapabilityProbe(new HttpClient(new ProbeHandler{Mode="null-arguments"}),secrets).TestAsync(c,default);Assert.Equal("protocol",result.ErrorCode);
        full=new ProbeHandler{Mode="wrong-image"};result=await new ModelCapabilityProbe(new HttpClient(full),secrets).TestAsync(c,default);Assert.Equal("images",result.ErrorCode);
        foreach(var mode in new[]{"credentials","oversized","malformed","empty"})
        {
            result=await new ModelCapabilityProbe(new HttpClient(new ProbeHandler{Mode=mode}),secrets).TestAsync(c,default);
            Assert.False(result.Passed);Assert.Equal(mode=="credentials"?"credentials":"protocol",result.ErrorCode);Assert.DoesNotContain("PRIVATE_PROVIDER_ERROR",JsonSerializer.Serialize(result));
        }
        full=new ProbeHandler{Mode="bad-parameters"};result=await new ModelCapabilityProbe(new HttpClient(full),secrets).TestAsync(c,default);Assert.Equal("parameters",result.ErrorCode);Assert.True(result.TextPassed);Assert.False(result.ToolsPassed);Assert.Null(result.ImagesPassed);Assert.Equal(2,full.Count);Assert.DoesNotContain("PRIVATE_PROVIDER_ERROR",JsonSerializer.Serialize(result));
        using var cancel=new CancellationTokenSource();cancel.Cancel();result=await probe.TestAsync(c,cancel.Token);Assert.Equal("cancelled",result.ErrorCode);
    }
    [PostgreSqlFact]
    public Task Versioned_settings_activation_policy_and_authorization() => DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");
        await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();var id=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users WHERE login='admin'");
        var user=new FixedUser(id);var ws=new WorkspaceService(user,db);var secrets=Protector();var probe=new StubProbe();var service=new ModelEndpointService(user,db,secrets,probe);
        var input=new ModelEndpointEdit{Name="模型一",BaseUrl="https://model.example/v1/chat/completions",Model="first",ContextWindow=400000,ReasoningEffort="high",ApiKey="PRIVATE_MODEL_KEY",Tools=true,Images=true};
        await service.SaveAsync(input);var one=await service.GetAsync(input.Id);Assert.Null(one.ActiveVersionId);Assert.Equal(1,one.Revision);Assert.True(one.HasKey);
        var cipher=await sql.ExecuteScalarAsync<string>("SELECT ciphertext FROM model_endpoint_versions WHERE id=@id",new{id=one.VersionId});Assert.DoesNotContain(input.ApiKey,cipher);Assert.DoesNotContain(input.ApiKey,JsonSerializer.Serialize(one));
        await Assert.ThrowsAsync<RuleViolation>(()=>service.ActivateAsync(one.Id,one.Version,null));
        probe.Complete=false;await service.TestAsync(one.Id,one.Version);await Assert.ThrowsAsync<RuleViolation>(()=>service.ActivateAsync(one.Id,one.Version,null));
        probe.Complete=true;await service.TestAsync(one.Id,one.Version);await service.ActivateAsync(one.Id,one.Version,null);one=await service.GetAsync(one.Id);Assert.Equal(400000,probe.Last!.ContextWindow);Assert.Equal("high",probe.Last.ReasoningEffort);var oldActive=one.VersionId;
        input.Version=one.Version;input.ApiKey="";input.Model="second";input.ContextWindow=64000;input.ReasoningEffort="low";await service.SaveAsync(input);one=await service.GetAsync(one.Id);
        Assert.Equal(oldActive,one.ActiveVersionId);Assert.Equal("first",one.ActiveModel);Assert.Equal(400000,one.ActiveContextWindow);Assert.Equal("high",one.ActiveReasoningEffort);Assert.Equal(64000,one.ContextWindow);Assert.Equal("low",one.ReasoningEffort);Assert.Equal(2,one.Revision);Assert.Null(one.LastTest);
        Assert.Equal(cipher,await sql.ExecuteScalarAsync<string>("SELECT ciphertext FROM model_endpoint_versions WHERE id=@id",new{id=one.VersionId}));
        await Assert.ThrowsAsync<RuleViolation>(()=>service.ActivateAsync(one.Id,one.Version,oldActive));
        input.Version=one.Version;input.BaseUrl="https://different.example/v1";await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(input));input.BaseUrl=one.BaseUrl;
        input.ApiKey="NEW_PRIVATE_KEY";await service.SaveAsync(input);one=await service.GetAsync(one.Id);
        Assert.Equal(cipher,await sql.ExecuteScalarAsync<string>("SELECT ciphertext FROM model_endpoint_versions WHERE id=@oldActive",new{oldActive}));
        await service.TestAsync(one.Id,one.Version);await service.ActivateAsync(one.Id,one.Version,oldActive);one=await service.GetAsync(one.Id);Assert.Equal(one.VersionId,one.ActiveVersionId);Assert.Equal(64000,one.ActiveContextWindow);Assert.Equal("low",one.ActiveReasoningEffort);Assert.Equal("low",probe.Last!.ReasoningEffort);
        var second=new ModelEndpointEdit{Name="模型二",BaseUrl="http://localhost:1234/v1",Model="third",ApiKey="another",Tools=false};await service.SaveAsync(second);var two=await service.GetAsync(second.Id);await service.TestAsync(two.Id,two.Version);
        await Assert.ThrowsAsync<RuleViolation>(()=>service.ActivateAsync(two.Id,two.Version,oldActive)); // stale global selection
        await service.ActivateAsync(two.Id,two.Version,one.VersionId);Assert.Single(await service.ListAsync(),x=>x.ActiveVersionId.HasValue);
        await Assert.ThrowsAsync<RuleViolation>(()=>service.DeactivateAsync(one.Id,one.Version));
        two=await service.GetAsync(two.Id);await service.DeactivateAsync(two.Id,two.Version);Assert.DoesNotContain(await service.ListAsync(),x=>x.ActiveVersionId.HasValue);
        var policy=await service.PolicyAsync();await service.SavePolicyAsync(policy);await Assert.ThrowsAsync<RuleViolation>(()=>service.SavePolicyAsync(policy));policy=await service.PolicyAsync();Assert.Equal(1,policy.Revision);policy.MaximumRounds=26;await service.SavePolicyAsync(policy);Assert.Equal(2,(await service.PolicyAsync()).Revision);
        var reader=new UserEdit{Login="reader",Name="无权限",Password="long-test-password"};await ws.SaveUserAsync(reader);var denied=new ModelEndpointService(new FixedUser(reader.Id),db,secrets,probe);
        await Assert.ThrowsAsync<RuleViolation>(denied.ListAsync);await Assert.ThrowsAsync<RuleViolation>(()=>denied.SaveAsync(new()));await Assert.ThrowsAsync<RuleViolation>(()=>denied.TestAsync(one.Id,one.Version));await Assert.ThrowsAsync<RuleViolation>(denied.PolicyAsync);
        Assert.All(await ws.AuditAsync(),x=>{Assert.DoesNotContain("PRIVATE",x.Details);Assert.DoesNotContain(cipher!,x.Details);});
    });
    [PostgreSqlFact]
    public Task In_flight_test_uses_immutable_revision_and_rechecks_permission() => DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();var id=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users LIMIT 1");
        var probe=new StubProbe();var service=new ModelEndpointService(new FixedUser(id),db,Protector(),probe);var input=new ModelEndpointEdit{Name="测试",BaseUrl="https://model.example/v1",Model="first",ApiKey="private"};await service.SaveAsync(input);var e=await service.GetAsync(input.Id);
        probe.During=async()=>{await Assert.ThrowsAsync<RuleViolation>(()=>service.DeleteAsync(e.Id,e.Version));input.Version=e.Version;input.ApiKey="";input.Model="second";await service.SaveAsync(input);};
        await service.TestAsync(e.Id,e.Version);var latest=await service.GetAsync(e.Id);Assert.Null(latest.LastTest);Assert.Equal(1,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM model_capability_tests WHERE version_id=@id",new{id=e.VersionId}));await Assert.ThrowsAsync<RuleViolation>(()=>service.ActivateAsync(latest.Id,latest.Version,null));
        probe.During=async()=>{await sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='system.model'");};
        await Assert.ThrowsAsync<RuleViolation>(()=>service.TestAsync(latest.Id,latest.Version));Assert.Equal(1,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM model_capability_tests"));
    });
    static ModelSecretProtector Protector()=>new(new EphemeralDataProtectionProvider());
    static ModelConnection Connection(Guid company,IModelSecretProtector secrets)=>new(){CompanyId=company,VersionId=Guid.NewGuid(),BaseUrl="https://model.example/v1",Model="test",Ciphertext=secrets.Protect(company,"private-key"),Tools=true,Images=true};
    sealed class StubProbe:IModelCapabilityProbe
    {
        public bool Complete=true; public Func<Task>? During;public ModelConnection? Last;
        public async Task<ModelCapabilityTest> TestAsync(ModelConnection c,CancellationToken token){Last=c;if(During is not null)await During();return new(){VersionId=c.VersionId,TextPassed=true,ToolsPassed=c.Tools?(Complete?true:null):null,ImagesPassed=c.Images?(Complete?true:null):null};}
    }
    sealed class ProbeHandler:HttpMessageHandler
    {
        public string Mode="";public int Count;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();Count++;Assert.Equal("/v1/chat/completions",request.RequestUri!.AbsolutePath);Assert.Equal("private-key",request.Headers.Authorization?.Parameter);
            if(Mode=="credentials")return new(HttpStatusCode.Unauthorized){Content=new StringContent("PRIVATE_PROVIDER_ERROR")};
            if(Mode=="oversized")return new(HttpStatusCode.OK){Content=new StringContent(new string('x',1048577))};
            if(Mode=="malformed")return new(HttpStatusCode.OK){Content=new StringContent("invalid")};
            if(Mode=="empty")return new(HttpStatusCode.OK){Content=new StringContent("{\"choices\":[]}")};
            using var json=JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));var root=json.RootElement;var content=root.GetProperty("messages")[0].GetProperty("content");object message;
            if(root.TryGetProperty("tools",out _)){Assert.Equal("auto",root.GetProperty("tool_choice").GetString());Assert.True(root.GetProperty("parallel_tool_calls").GetBoolean());if(Mode=="bad-parameters")return new(HttpStatusCode.BadRequest){Content=new StringContent("PRIVATE_PROVIDER_ERROR")};}
            Assert.False(root.TryGetProperty("enable_thinking",out _));Assert.False(root.TryGetProperty("max_tokens",out _));
            if(root.TryGetProperty("tools",out _) && Mode!="text-only")
            {
                var nonce=content.GetString()!.Split("nonce ")[1].Split('.')[0];message=new{tool_calls=new[]{new{id="probe_1",type="function",function=new{name="monoflow_probe",arguments=Mode=="null-arguments"?null:JsonSerializer.Serialize(new{nonce})}}}};
            }
            else if(root.GetProperty("messages").EnumerateArray().Last().GetProperty("role").GetString()=="tool"){using var receipt=JsonDocument.Parse(root.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString()!);message=new{content=receipt.RootElement.GetProperty("nonce").GetString()};}
            else if(content.ValueKind==JsonValueKind.Array){Assert.StartsWith("data:image/png;base64,",content[1].GetProperty("image_url").GetProperty("url").GetString());message=new{content=Mode=="wrong-image"?"blue":"red"};}
            else message=new{content=content.GetString()!.Split("exactly: ").Last()};
            return new(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(new{choices=new[]{new{message,finish_reason="stop"}}}))};
        }
    }
}

public sealed partial class AgentConversationTests
{
    [PostgreSqlFact]
    public Task Model_endpoint_deletion_protects_running_revisions_and_preserves_usage() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f=await Setup(cs);
        var service=new ModelEndpointService(new FixedUser(f.User),f.Db,new Secrets(),new Probe());
        var old=Assert.Single(await service.ListAsync());
        var chat=await f.Agent.CreateAsync();var turn=Guid.NewGuid();
        var actor=await f.Db.RunAsync(db=>db.ActorAsync(f.User));
        await f.Db.RunBusinessAsync(async db=>{
            await db.StartAgentTurnAsync(actor,new(){Id=turn,ConversationId=chat,AuthorId=f.User,ExecutorUserId=f.User,Input="查询",PolicyJson="{}",ModelVersionId=old.VersionId},120);
            for(var round=1;round<=2;round++)
                await db.RecordModelObservationAsync(actor,turn,round,old.VersionId,new ModelObservation(Guid.NewGuid(),"test","response-"+round,0,120,50,10){FirstOutputMs=42},round==1?"search_orders":"");
            return true;
        });
        var edit=new ModelEndpointEdit{Id=old.Id,Version=old.Version,Name=old.Name,BaseUrl=old.BaseUrl,Model="updated",ApiKey="new-key"};
        await service.SaveAsync(edit);
        var latest=await service.GetAsync(old.Id);
        Assert.Equal(old.VersionId,latest.ActiveVersionId);
        Assert.Contains("停用",(await Assert.ThrowsAsync<RuleViolation>(()=>service.DeleteAsync(old.Id,latest.Version))).Message);
        await service.DeactivateAsync(old.Id,latest.Version);
        var inactive=await service.GetAsync(old.Id);
        Assert.Contains("运行",(await Assert.ThrowsAsync<RuleViolation>(()=>service.DeleteAsync(old.Id,inactive.Version))).Message);
        await f.Db.RunBusinessAsync(async db=>{
            await db.FinishAgentTurnAsync(actor,turn,"ready","完成","");
            await db.AppendAgentEventAsync(actor,new(turn,1,2,"completed","","已完成","completed"));
            return true;
        });
        var peer=await GroupUser(f,"no-model-delete",[]);
        var denied=new ModelEndpointService(new FixedUser(peer.Id),f.Db,new Secrets(),new Probe());
        await Assert.ThrowsAsync<RuleViolation>(()=>denied.DeleteAsync(old.Id,inactive.Version));
        await Assert.ThrowsAsync<RuleViolation>(()=>service.DeleteAsync(old.Id,latest.Version));
        using var http=new HttpClient();
        var templates=new TemplateService(new FixedUser(f.User),f.Db,new OfficeTemplateInspector(),new TemplateModelAnalyzer(http,new Secrets()));
        var template=await templates.UploadAsync(new(Guid.NewGuid(),0,Guid.NewGuid(),"quotation","测试模板"),"sample.docx",new MemoryStream(TemplateIntakeTests.Sample("quotation","docx")));
        var args=new{actor.CompanyId,version=old.VersionId,by=f.User,template,(await templates.GetAsync(template)).RevisionId};
        await f.Sql.ExecuteAsync("""
            INSERT INTO print_template_analysis_jobs(id,company_id,template_id,revision_id,model_version_id,policy_revision,policy_json,status,deadline,created_by)
            VALUES(gen_random_uuid(),@CompanyId,@template,@RevisionId,@version,1,'{}','running',now()+interval '1 minute',@by)
            """,args);
        await Assert.ThrowsAsync<RuleViolation>(()=>service.DeleteAsync(old.Id,inactive.Version));
        await f.Sql.ExecuteAsync("UPDATE print_template_analysis_jobs SET status='succeeded' WHERE model_version_id=@version",args);
        var lease=Guid.NewGuid();var other=Guid.NewGuid();
        await f.Db.RunBusinessAsync(async db=>{
            await db.BeginModelCallAsync(actor.CompanyId,old.VersionId,lease);
            await db.BeginModelCallAsync(actor.CompanyId,inactive.VersionId,other);
            await db.EndModelCallAsync(actor.CompanyId,other);
            return true;
        });
        await Assert.ThrowsAsync<RuleViolation>(()=>service.DeleteAsync(old.Id,inactive.Version));
        await f.Sql.ExecuteAsync("UPDATE model_call_leases SET deadline=now()-interval '1 minute' WHERE id=@lease",new{lease});
        await service.DeleteAsync(old.Id,inactive.Version);
        Assert.Empty(await service.ListAsync());
        await Assert.ThrowsAsync<RuleViolation>(()=>service.GetAsync(old.Id));
        await Assert.ThrowsAsync<RuleViolation>(()=>service.TestAsync(old.Id,inactive.Version));
        await Assert.ThrowsAsync<RuleViolation>(()=>service.ActivateAsync(old.Id,inactive.Version,null));
        await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(edit));
        foreach(var version in new[]{old.VersionId,inactive.VersionId})
            Assert.Null(await f.Db.RunAsync(db=>db.ModelConnectionAsync(actor.CompanyId,version)));
        Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM model_endpoint_versions WHERE endpoint_id=@Id AND ciphertext=''",new{old.Id}));
        var row=Assert.Single((await f.Workspace.ModelUsagePageAsync(new(){Search="search_orders"})).Items);
        Assert.Equal(1,row.Round);Assert.Equal(2,row.ResponseRounds);Assert.Equal(42,row.FirstOutputMs);Assert.Equal(120,row.DurationMs);
        Assert.True(row.TurnDurationMs>=0);Assert.Equal(120,(await f.Workspace.MyModelQuotaAsync()).Used);
        Assert.Contains(await f.Workspace.AuditAsync(),x=>x.Action=="model.delete"&&!x.Details.Contains("new-key"));
    });
}
