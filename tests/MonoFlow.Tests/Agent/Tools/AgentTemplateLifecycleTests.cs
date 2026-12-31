using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
    [PostgreSqlFact]public Task Template_lifecycle_uses_shared_approval_versions_and_existing_publish_validation()=>DbUpMigrationTests.InAgentDatabase(async cs=>
    {
        await using var f=await Setup(cs);var user=new FixedUser(f.User);var templates=new TemplateService(user,f.Db,new OfficeTemplateInspector(),new ChatTemplateAnalyzer());var trials=new TemplateTrialService(user,f.Db,new OfficeTemplateRenderer());
        var id=Guid.NewGuid();await templates.UploadAsync(new(id,0,Guid.NewGuid(),"quotation","生命周期"),"fixture.xlsx",new MemoryStream(TemplateIntakeTests.Sample("quotation","xlsx")));
        var t=await templates.GetAsync(id);await templates.SaveMappingAsync(id,t.Version,TemplateIntakeTests.GoodMapping(t.Kind,JsonSerializer.Deserialize<TemplateStructure>(t.StructureJson)!),false);
        var chat=await new TemplateConversationService(user,f.Db).CreateAsync(id);
        async Task<(AgentService Agent,AgentProposal Proposal)> Prepare(object args)
        {
            var brain=new OperationSequenceBrain([("read_template_status",new{id}),("prepare_template_action",args)]);
            var agent=new AgentService(user,f.Db,new ProposalRequestModel(brain),templates:templates,templateTrials:trials);
            await agent.SendAsync(chat,Guid.NewGuid(),"按要求办理模板");var view=await agent.GetAsync(chat);
            var pending=view.Proposals.Where(p=>p.State=="pending").ToArray();Assert.True(pending.Length==1,brain.Feedback+" / "+view.Turns.Last().Error);
            return(agent,pending.Single());
        }
        var prepared=await Prepare(new{id,action="complete"});Assert.Equal("needs_review",(await templates.GetAsync(id)).State);
        await prepared.Agent.ConfirmAsync(chat,prepared.Proposal.Id,prepared.Proposal.Hash);Assert.Equal("reviewed",(await templates.GetAsync(id)).State);
        // Successful generation alone is not sufficient evidence for publication.
        var generate=new ReplyCheckBrain([TemplateCall("read_template_status",new{id}),TemplateCall("generate_template_trials",new{id}),Final("样张已生成。")]);
        var generator=new AgentService(user,f.Db,new ProposalRequestModel(generate),templates:templates,templateTrials:trials);await generator.SendAsync(chat,Guid.NewGuid(),"生成试打样张");
        var trial=Assert.Single(await trials.ListAsync(id));Assert.Equal("ready",trial.Status);Assert.Equal(3,trial.Artifacts.Count);
        var read=new ReplyCheckBrain([TemplateCall("read_template_trial",new{artifactId=trial.Artifacts[0].Id}),Final("已读取样张内容。")]);
        await new AgentService(user,f.Db,new ProposalRequestModel(read),templates:templates,templateTrials:trials).SendAsync(chat,Guid.NewGuid(),"检查样张");
        Assert.Contains("TEST-000001",JsonSerializer.Serialize(read.Requests));
        var denied=new OperationSequenceBrain([("read_template_status",new{id}),("prepare_template_action",new{id,action="publish",trialId=trial.Id,layoutChecked=false,fieldsChecked=true,samplesCleared=true})]);
        await new AgentService(user,f.Db,new ProposalRequestModel(denied),templates:templates,templateTrials:trials).SendAsync(chat,Guid.NewGuid(),"发布");Assert.Null((await templates.GetAsync(id)).PublishedId);Assert.True(JsonDocument.Parse(denied.Feedback).RootElement.GetProperty("content").GetString()!.Contains("发布核对"),denied.Feedback);
        prepared=await Prepare(new{id,action="publish",trialId=trial.Id,layoutChecked=true,fieldsChecked=true,samplesCleared=true});await prepared.Agent.ConfirmAsync(chat,prepared.Proposal.Id,prepared.Proposal.Hash);
        var published=(await templates.GetAsync(id)).PublishedId;Assert.NotNull(published);
        prepared=await Prepare(new{id,action="set_default",language="zh-CN"});await prepared.Agent.ConfirmAsync(chat,prepared.Proposal.Id,prepared.Proposal.Hash);
        Assert.Equal(published,(await new TemplateDefaultService(user,f.Db).OptionsAsync("quotation")).Chinese!.PublicationId);
        prepared=await Prepare(new{id,action="disable"});await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='template.publish'");
        await Assert.ThrowsAsync<RuleViolation>(()=>prepared.Agent.ConfirmAsync(chat,prepared.Proposal.Id,prepared.Proposal.Hash));Assert.Equal(published,(await templates.GetAsync(id)).PublishedId);
    });
    [PostgreSqlFact]public Task Template_patch_application_is_atomic_and_rejects_other_templates_and_stale_versions()=>DbUpMigrationTests.InAgentDatabase(async cs=>
    {
        await using var f=await Setup(cs);var user=new FixedUser(f.User);var templates=new TemplateService(user,f.Db,new OfficeTemplateInspector(),new ChatTemplateAnalyzer());
        var id=Guid.NewGuid();await templates.UploadAsync(new(id,0,Guid.NewGuid(),"shipment","补丁"),"fixture.docx",new MemoryStream(TemplateIntakeTests.Sample("shipment","docx")));
        var t=await templates.GetAsync(id);var structure=JsonSerializer.Deserialize<TemplateStructure>(t.StructureJson)!;var node=structure.Nodes.First();var chat=await new TemplateConversationService(user,f.Db).CreateAsync(id);
        var brain=new ReplyCheckBrain([TemplateCall("read_print_template_mapping",new{}),TemplateCall("propose_template_patch",new{reason="用户指定文字",bindings=new[]{new{key=node.Key,field="$text",text="已修改固定内容",prefix="",suffix=""}}}),Final("补丁准备好。")]);
        await new AgentService(user,f.Db,new ProposalRequestModel(brain),templates:templates).SendAsync(chat,Guid.NewGuid(),"修改固定内容");var patch=Assert.Single(await new TemplateConversationService(user,f.Db).PatchesAsync(chat));
        var apply=new OperationSequenceBrain([("read_print_template_mapping",new{}),("prepare_template_action",new{id,action="apply_patch",patchId=patch.Id})]);
        var agent=new AgentService(user,f.Db,new ProposalRequestModel(apply),templates:templates);await agent.SendAsync(chat,Guid.NewGuid(),"应用补丁");var p=Assert.Single((await agent.GetAsync(chat)).Proposals);Assert.Null((await new TemplateConversationService(user,f.Db).PatchesAsync(chat)).Single().AppliedAt);
        await agent.ConfirmAsync(chat,p.Id,p.Hash);Assert.NotNull((await new TemplateConversationService(user,f.Db).PatchesAsync(chat)).Single().AppliedAt);
        Assert.Contains("已修改固定内容",JsonSerializer.Deserialize<TemplateMapping>((await templates.GetAsync(id)).MappingJson)!.Bindings.Select(b=>b.Text));
        // A real edit after preparing invalidates confirmation instead of overwriting it.
        var complete=new OperationSequenceBrain([("read_print_template_mapping",new{}),("prepare_template_action",new{id,action="cleanup_trials"})]);
        agent=new AgentService(user,f.Db,new ProposalRequestModel(complete),templates:templates);await agent.SendAsync(chat,Guid.NewGuid(),"清理样张");p=(await agent.GetAsync(chat)).Proposals.Single(p=>p.State=="pending");
        t=await templates.GetAsync(id);await templates.SaveMappingAsync(id,t.Version,JsonSerializer.Deserialize<TemplateMapping>(t.MappingJson)!,false);
        await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(chat,p.Id,p.Hash));
        var foreign=new OperationSequenceBrain([("prepare_template_action",new{id=Guid.NewGuid(),action="complete"})]);
        await new AgentService(user,f.Db,new ProposalRequestModel(foreign),templates:templates).SendAsync(chat,Guid.NewGuid(),"完成另一个模板");Assert.True(JsonDocument.Parse(foreign.Feedback).RootElement.GetProperty("content").GetString()!.Contains("绑定的模板"),foreign.Feedback);
    });
    [PostgreSqlFact]public Task Template_automatic_confirmation_and_model_requested_confirmation_use_the_same_MAF_path()=>DbUpMigrationTests.InAgentDatabase(async cs=>
    {
        await using var f=await Setup(cs);var user=new FixedUser(f.User);var templates=new TemplateService(user,f.Db,new OfficeTemplateInspector(),new ChatTemplateAnalyzer());
        foreach(var ask in new[]{false,true}){
            var id=Guid.NewGuid();await templates.UploadAsync(new(id,0,Guid.NewGuid(),"shipment","自动确认"),"fixture.docx",new MemoryStream(TemplateIntakeTests.Sample("shipment","docx")));
            var t=await templates.GetAsync(id);await templates.SaveMappingAsync(id,t.Version,TemplateIntakeTests.GoodMapping(t.Kind,JsonSerializer.Deserialize<TemplateStructure>(t.StructureJson)!),false);
            var chat=await new TemplateConversationService(user,f.Db).CreateAsync(id);
            var brain=new OperationSequenceBrain([("read_print_template_mapping",new{}),("prepare_template_action",new{id,action="complete"})]);
            var agent=new AgentService(user,f.Db,new ProposalRequestModel(brain,requireConfirmation:ask,confirmationReason:ask?"请确认保留文字。":""),templates:templates);
            await agent.SetConfirmationModeAsync(chat,"automatic");await agent.SendAsync(chat,Guid.NewGuid(),"完成模板校对");
            var p=Assert.Single((await agent.GetAsync(chat)).Proposals);Assert.Equal(ask?"pending":"confirmed",p.State);Assert.Equal(ask,p.ApprovalReady);
            Assert.Equal(ask?"needs_review":"reviewed",(await templates.GetAsync(id)).State);
            if(ask)await agent.ConfirmAsync(chat,p.Id,p.Hash);
            Assert.Equal("reviewed",(await templates.GetAsync(id)).State);
        }
    });
    [PostgreSqlFact]public Task Template_revision_tool_reuses_importer_and_preserves_prior_source()=>DbUpMigrationTests.InAgentDatabase(async cs=>
    {
        await using var f=await Setup(cs);var user=new FixedUser(f.User);var templates=new TemplateService(user,f.Db,new OfficeTemplateInspector(),new ChatTemplateAnalyzer());var trials=new TemplateTrialService(user,f.Db,new OfficeTemplateRenderer());
        var original=TemplateIntakeTests.Sample("shipment","docx");var id=Guid.NewGuid();await templates.UploadAsync(new(id,0,Guid.NewGuid(),"shipment","新修订"),"fixture.docx",new MemoryStream(original));var before=await templates.GetAsync(id);
        var revised=TemplateIntakeTests.Zip(TemplateIntakeTests.Entries("shipment","docx").Select(e=>(e.Name,e.Text.Replace("SAMPLE_PRIVATE","REVISED_SAMPLE"))).ToList());
        var chat=await f.Agent.CreateAsync();var file=await new ConversationAttachmentService(user,f.Db).UploadAsync(chat,Guid.NewGuid(),"revised.docx",new MemoryStream(revised));
        var brain=new ReplyCheckBrain([TemplateCall("read_print_template_mapping",new{id}),TemplateCall("revise_print_template",new{id,fileId=file}),TemplateCall("revise_print_template",new{id,fileId=file}),Final("原件修订已导入。")]);
        var agent=new AgentService(user,f.Db,new ProposalRequestModel(brain),templates:templates,templateTrials:trials);await agent.SendAsync(chat,Guid.NewGuid(),"换成这个原件");
        var after=await templates.GetAsync(id);Assert.Equal(2,after.Revision);Assert.Equal("uploaded",after.State);Assert.Equal(2,(await templates.RevisionsAsync(id)).Count);
        Assert.Equal(original,(await templates.DownloadAsync(before.RevisionId)).Data);Assert.Equal(revised,(await templates.DownloadAsync(after.RevisionId)).Data);
    });

}
