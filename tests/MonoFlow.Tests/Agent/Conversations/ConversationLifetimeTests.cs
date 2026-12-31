using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
    [PostgreSqlFact]
    public Task Established_conversation_can_query_another_customer_after_one_hundred()=>DbUpMigrationTests.InAgentDatabase(async cs=>
    {
        await using var f=await Setup(cs);
        f.Model.Mode="text";
        var chat=await f.Agent.CreateAsync();
        var turn=Guid.NewGuid();
        await f.Agent.SendAsync(chat,turn,"之前的客户查询");
        var customers=await f.Sql.QueryAsync<Guid>("""
            INSERT INTO customers(id,company_id,owner_id,created_by,updated_by,code,name)
            SELECT gen_random_uuid(),company_id,id,id,id,'HIST-'||n,'历史客户'||n FROM users,generate_series(1,100) n WHERE id=@user
            RETURNING id
            """,new{user=f.User});
        var guard=new AgentGuard{Customers=customers.ToHashSet()};
        await f.Sql.ExecuteAsync("UPDATE agent_turns SET guard_json=@snapshot WHERE id=@turn",new{turn,snapshot=JsonSerializer.Serialize(guard)});
        var brain=new OperationSequenceBrain(("search_customers",new{search="AGENT-C"}));
        var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));
        await agent.SendAsync(chat,Guid.NewGuid(),"查询 AGENT-C");
        Assert.Contains(f.Customer.ToString(),brain.Feedback);
        var stored=await f.Sql.ExecuteScalarAsync<string>("SELECT guard_json FROM agent_conversations WHERE id=@chat",new{chat});
        Assert.Equal(101,JsonSerializer.Deserialize<AgentGuard>(stored!)!.Customers.Count);
    });

    [PostgreSqlFact]
    public Task Conversation_can_render_a_fourth_distinct_pdf_and_reuse_it_on_retry()=>DbUpMigrationTests.InAgentDatabase(async cs=>
    {
        await using var f=await Setup(cs);
        var seed=await GeneratedArtifact(f);
        var service=new AgentArtifactService(new FixedUser(f.User),f.Db,new PdfArtifactRenderer());
        for(var i=0;i<4;i++)
        {
            var content=new ArtifactContent($"文件 {i}",[new ArtifactBlock("paragraph",$"正文 {i}")]);
            var id=await service.SaveAsync(new(Guid.NewGuid(),seed.Chat,seed.Turn,"report",content,[]));
            var file=await service.RenderAsync(new(id,"pdf"));
            Assert.Equal(file.FileId,(await service.RenderAsync(new(id,"pdf"))).FileId);
        }
        Assert.Equal(4,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_artifact_files WHERE conversation_id=@chat AND format='pdf'",new{chat=seed.Chat}));
    });

    [PostgreSqlFact]
    public Task Users_with_over_one_hundred_chats_can_restore_and_join_groups()=>DbUpMigrationTests.InAgentDatabase(async cs=>
    {
        await using var f=await Setup(cs);
        var peer=await GroupUser(f,"many-chats");
        var archived=await peer.Agent.CreateAsync();
        await peer.Agent.ArchiveAsync(archived);
        for(var i=0;i<101;i++)await peer.Agent.CreateAsync();
        await peer.Agent.RestoreAsync(archived);
        var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"继续协作",[]));
        await peer.Agent.SetPreferenceAsync("ask");
        await f.Agent.InviteAsync(group,peer.Id);
        var invitation=Assert.Single((await peer.Agent.PreferencesAsync()).Invitations);
        await peer.Agent.RespondInvitationAsync(invitation.Id,true);
        Assert.Equal(group,(await peer.Agent.GetAsync(group)).Conversation.Id);
    });

    [PostgreSqlFact]
    public Task Long_running_chat_can_bind_more_than_fifty_documents_and_upload_more_than_fifty_files()=>DbUpMigrationTests.InAgentDatabase(async cs=>
    {
        await using var f=await Setup(cs);
        var chat=await f.Agent.CreateAsync();
        var actor=new FixedUser(f.User);
        var links=new ConversationAssociationService(actor,f.Db);
        var sales=new SalesService(actor,f.Db);
        var quotes=new List<Guid>();
        for(var i=0;i<51;i++)
        {
            var draft=new QuoteDraft{CustomerId=f.Customer,ValidUntil=BusinessDate.Today.AddDays(10),Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100}]};
            await sales.SaveQuoteAsync(draft,Guid.NewGuid());
            await links.BindAsync(chat,"quotation",draft.Id,Guid.NewGuid());
            quotes.Add(draft.Id);
        }
        var all=await links.GetAsync(chat);
        Assert.Equal(quotes.AsEnumerable().Reverse(),all.Select(x=>x.ResourceId));
        Assert.Equal(all[^1].Id,await links.BindAsync(chat,"quotation",quotes[0],Guid.NewGuid()));
        var next=await links.GetAsync(chat,all[49].Sequence,25);
        Assert.Equal(quotes[0],Assert.Single(next).ResourceId);
        var files=new AttachmentService(actor,f.Db);
        var quote=await sales.QuoteAsync(quotes[0]);
        var target=new AttachmentTarget("quotation",quote.Id,quote.VersionId);
        for(var i=0;i<51;i++)
        {
            quote=await sales.QuoteAsync(quote.Id);
            using var stream=new MemoryStream("%PDF-1.7 test"u8.ToArray());
            await files.UploadAsync(new(target,quote.Version,Guid.NewGuid(),"其他","",true,true),$"附件-{i}.pdf",stream);
        }
        Assert.Equal(51,(await files.ListAsync(target)).Count);
    });
}
