using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using MonoFlow.Web.Components.Agent;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentReplyProgressRenderingTests
{
 [Fact]public async Task Parameter_definition_proposal_renders_a_confirmation_card()
 {
  var preview=new AgentMaintenancePreview("parameter","create",Guid.NewGuid(),0,"输入电压",
   JsonSerializer.SerializeToElement<object?>(null),
   JsonSerializer.SerializeToElement(new{key="INPUT_VOLTAGE",label="输入电压",kind="Text",unit="",required=false,sortOrder=10,active=true}));
  var proposal=new AgentProposal{Id=Guid.NewGuid(),Kind="parameter",Operation="create",State="pending",ApprovalReady=true,ExpiresAt=DateTime.UtcNow.AddMinutes(10),PreviewJson=JsonSerializer.Serialize(preview)};
  var html=await Render<AgentProposalCard>(new(){["Proposal"]=proposal});
  Assert.Contains("新增参数定义",html);
  Assert.Contains("INPUT_VOLTAGE",html);
  Assert.Contains("输入电压",html);
  Assert.Contains("文本",html);
  Assert.Contains("确认新增",html);
  Assert.DoesNotContain("暂时无法显示",html);
  Assert.Equal("新增参数定义",AgentProposalPresentation.Action(proposal));
 }
}