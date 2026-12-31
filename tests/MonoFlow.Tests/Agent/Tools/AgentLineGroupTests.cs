using System.Text.Json;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
    [PostgreSqlFact]
    public Task Commercial_group_updates_use_existing_approval_and_preserve_unspecified_groups()=>DbUpMigrationTests.InAgentDatabase(async cs=>
    {
        await using var f=await Setup(cs);
        foreach(var kind in new[]{"quotation","order"})
        {
            var s=await CommercialUpdateSetup(f,kind);
            s.Model.Changes=new{lines=s.Document.Lines.Select((l,i)=>new{id=(Guid?)l.Id,productId=l.ProductId,quantity=l.Quantity,unitPrice=l.UnitPrice,discountPercent=l.DiscountPercent,taxRate=l.TaxRate,deliveryDate=l.DeliveryDate,groupName=i==0?"设备":"服务"}).ToArray()};
            var chat=await s.Agent.CreateAsync();await s.Agent.SendAsync(chat,Guid.NewGuid(),"把两行分别归到设备和服务分组");
            var view=await s.Agent.GetAsync(chat);Assert.True(view.Proposals.Count==1,JsonSerializer.Serialize(view.Turns));var proposal=Assert.Single(view.Proposals);
            Assert.All((await CommercialGet(f,kind,s.Document.Id)).Lines,l=>Assert.Empty(l.GroupName));
            var preview=JsonSerializer.Deserialize<CommercialUpdatePreview>(proposal.PreviewJson)!;
            Assert.Equal(new[]{"设备","服务"},preview.After.Lines.Select(l=>l.GroupName));
            await s.Agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
            var saved=await CommercialGet(f,kind,s.Document.Id);Assert.Equal(s.Document.Gross,saved.Gross);
            Assert.Equal(new[]{"设备","服务"},saved.Lines.Select(l=>l.GroupName));
            // An existing tool call that omits groupName must not erase grouping.
            s.Model.Changes=new{lines=saved.Lines.Select(l=>new{id=(Guid?)l.Id,productId=l.ProductId,quantity=l.Quantity,unitPrice=l.UnitPrice,discountPercent=l.DiscountPercent,taxRate=l.TaxRate,deliveryDate=l.DeliveryDate}).ToArray(),terms="更新条款"};
            chat=await s.Agent.CreateAsync();await s.Agent.SendAsync(chat,Guid.NewGuid(),"只更新条款");proposal=Assert.Single((await s.Agent.GetAsync(chat)).Proposals);await s.Agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
            Assert.Equal(new[]{"设备","服务"},(await CommercialGet(f,kind,s.Document.Id)).Lines.Select(l=>l.GroupName));
        }
    });
}
