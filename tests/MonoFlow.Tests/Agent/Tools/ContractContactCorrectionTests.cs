using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
    [Fact]
    public void Archived_contract_contact_edits_keep_the_customer_link_only_for_the_same_person()
    {
        var before=new ContactSnapshot(Guid.NewGuid(),"陈工","111","contact@example.com");
        var after=before with{Phone="222"};
        var edit=Assert.IsType<ContractContactEdit>(ContractContactEdit.Difference(before,after));
        Assert.Equal(new ContractContactEdit(Phone:"222"),edit);
        Assert.Equal(after,edit.Apply(before));
        Assert.Null(new ContractContactEdit(Name:"周工").Apply(before).Id);
        Assert.Equal(ContactSnapshot.Empty,new ContractContactEdit("","","").Apply(before));
        Assert.Throws<RuleViolation>(()=>new ContractContactEdit().Apply(before));
    }

    [PostgreSqlFact]
    public Task Archived_contract_contact_can_be_added_by_xiaoyi_and_partially_corrected_by_mcp()=>DbUpMigrationTests.InAgentDatabase(async cs=>
    {
        await using var f=await Setup(cs);
        var contracts=new ContractService(new FixedUser(f.User),f.Db);
        var id=await contracts.ArchiveAsync(new(){CustomerId=f.Customer,Title="存量合同",CounterpartySigner="签署人"},Guid.NewGuid(),"合同原件.pdf",ArchivePdf());
        var before=await contracts.GetAsync(id);
        var editor=await GroupUser(f,"contact-corrector",[new("contract.view",DataScope.All),new("contract.recording.correct",DataScope.All)]);
        var after=new ContactSnapshot(null,"陈工","111","chen@example.com");
        var brain=new OperationSequenceBrain(("get_contract",new{id}),("prepare_contract_update",new{
            contractId=id,correction=true,reason="依据原件补填",changes=new{contact=new{name=after.Name,phone=after.Phone,email=after.Email}}}));
        var agent=new AgentService(new FixedUser(editor.Id),f.Db,new ProposalRequestModel(brain));
        var chat=await agent.CreateAsync();
        await agent.SendAsync(chat,Guid.NewGuid(),"补填已归档合同的对方联系人");
        var proposals=(await agent.GetAsync(chat)).Proposals;
        Assert.True(proposals.Count==1,brain.Feedback);
        var proposal=proposals.Single();
        var preview=JsonSerializer.Deserialize<DocumentCorrectionPreview>(proposal.PreviewJson)!;
        Assert.Equal(new ContractContactChange(ContactSnapshot.Empty,after),Assert.Single(preview.Documents).Contact);
        Assert.Equal(ContactSnapshot.Empty,(await contracts.GetAsync(id)).BusinessContact);
        await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);

        var token=await new PersonalApiTokens(new FixedUser(editor.Id),f.Db).CreateAsync("纠正合同");
        var identity=await f.Db.RunBusinessAsync(db=>db.FindPersonalTokenAsync(PersonalApiTokens.Digest(token)));
        var api=new AgentAccessBusiness(new(identity!),f.Db);
        var json=new JsonSerializerOptions(JsonSerializerDefaults.Web);
        async Task<JsonElement> Call(string tool,object args)=>JsonSerializer.SerializeToElement(await api.CallAsync(tool,JsonSerializer.SerializeToElement(args,json)),json);
        var current=await Call("get_document_correction",new{kind="contract",id});
        Assert.Equal(after,current.GetProperty("contractOptions").GetProperty("contact").Deserialize<ContactSnapshot>(json));
        var version=current.GetProperty("document").GetProperty("version").GetInt64();
        var input=new{kind="contract",id,version,reason="按原件更正电话",contact=new{phone="222"}};
        var reviewed=await Call("preview_document_correction",input);
        var expected=after with{Phone="222"};
        var change=Assert.Single(reviewed.GetProperty("preview").GetProperty("documents").EnumerateArray()).GetProperty("contact");
        Assert.Equal(new ContractContactChange(after,expected),change.Deserialize<ContractContactChange>(json));
        var save=new{input,requestId=Guid.NewGuid(),previewHash=reviewed.GetProperty("previewHash").GetString()};
        Assert.False((await Call("save_document_correction",save)).GetProperty("replayed").GetBoolean());
        Assert.True((await Call("save_document_correction",save)).GetProperty("replayed").GetBoolean());
        var saved=await contracts.GetAsync(id);
        Assert.Equal(expected,saved.BusinessContact);
        Assert.Equal(("archived",before.VersionId,before.CounterpartySigner),(saved.Status,saved.VersionId,saved.CounterpartySigner));
        Assert.Equal(ArchivePdf().ToArray(),await HistoricalArchiveOriginal(f,id));
        Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE resource_id=@id AND action='contract.correction' AND details::jsonb->'Contact'->'After' IS NOT NULL",new{id}));
    });

    [PostgreSqlFact]
    public Task Archived_order_contract_contact_correction_preserves_the_order_and_rechecks_version_and_permission()=>DbUpMigrationTests.InAgentDatabase(async cs=>
    {
        await using var f=await Setup(cs);
        var family=await CorrectionFamily(f);
        var current=new FixedUser(f.User);
        var contracts=new ContractService(current,f.Db);
        var paid=await PaidContract(current,f.Db,family.Contract);
        await contracts.ActAsync(new(paid.Id,paid.Version,Guid.NewGuid()){SettlementChecked=true},"archive");
        var archived=await contracts.GetAsync(family.Contract.Id);
        Assert.Equal("archived",archived.Status);
        var reader=await GroupUser(f,"contact-reader",[new("contract.view",DataScope.All),new("contract.write",DataScope.All)]);
        var service=new DocumentCorrectionService(current,f.Db);
        var input=new DocumentCorrectionInput{Kind="contract",Id=archived.Id,Version=archived.Version,Reason="依据原件更正",Contact=new("周工","333","z@example.com")};
        var denied=await Assert.ThrowsAsync<RuleViolation>(()=>new DocumentCorrectionService(new FixedUser(reader.Id),f.Db).PreviewAsync(input));
        Assert.Equal("access_denied",denied.Code);
        var review=await service.PreviewAsync(input);
        Assert.Single(review.Documents);
        await service.SaveAsync(input,review,Guid.NewGuid());
        var stale=await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(input,review,Guid.NewGuid()));
        Assert.Equal("version_conflict",stale.Code);
        var saved=await contracts.GetAsync(archived.Id);
        var order=await new SalesService(current,f.Db).OrderAsync(family.Order.Id);
        Assert.Equal((family.Order.Version,family.Order.BusinessContact),(order.Version,order.BusinessContact));
        Assert.Equal(archived.SignedFileId,saved.SignedFileId);
        input.Version=saved.Version;
        input.Contact=new(Name:"");
        await Assert.ThrowsAsync<RuleViolation>(()=>service.PreviewAsync(input));
        input.Contact=new(Phone:"");
        await service.SaveAsync(input,await service.PreviewAsync(input),Guid.NewGuid());
        Assert.Equal(new ContactSnapshot(null,"周工","","z@example.com"),(await contracts.GetAsync(saved.Id)).BusinessContact);
    });
}
