using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentReplyProgressRenderingTests
{
 [Theory]
 [InlineData(false,"确认")]
 [InlineData(true,"确认保存变更")]
 public async Task Read_only_proposal_displays_content_and_permission_reason_with_disabled_review(bool receipt,string button)
 {
  var proposal=new AgentProposal{Kind="order",Operation="action",ApprovalReady=true,ExpiresAt=DateTime.UtcNow.AddHours(1),
   ConfirmationBlockedReason="你可以查看此提案，请具备全部操作权限的成员确认。",
   PreviewJson=JsonSerializer.Serialize(new AgentActionPreview("order",Guid.NewGuid(),"SO-TEST",1,"confirm","draft","confirmed","",null,null,null,"确认订单"))};
  if(receipt){
   proposal.Kind="contract";proposal.Operation="receipt";
   proposal.PreviewJson=JsonSerializer.Serialize(new AgentMaintenancePreview("contract","receipt",Guid.NewGuid(),1,"测试合同",
    JsonSerializer.SerializeToElement(new{}),JsonSerializer.SerializeToElement(new{操作="冲销回款",原流水号="TX-1"})){Number="CT-TEST"});
  }
  var html=await Render<AgentProposalCard>(new(){["Proposal"]=proposal});
  Assert.Contains(receipt?"CT-TEST":"SO-TEST",html);Assert.Contains(proposal.ConfirmationBlockedReason,html);
  Assert.Matches("<input[^>]*type=\"checkbox\"[^>]*disabled",html);
  Assert.Matches($"<button[^>]*disabled[^>]*>{button}</button>",html);
  proposal.ConfirmationBlockedReason="";
  html=await Render<AgentProposalCard>(new(){["Proposal"]=proposal});
  Assert.DoesNotMatch("<input[^>]*type=\"checkbox\"[^>]*disabled",html);
 }
}
