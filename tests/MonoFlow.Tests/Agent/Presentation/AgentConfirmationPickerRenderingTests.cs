using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentReplyProgressRenderingTests
{
 [Theory][InlineData("manual","每次询问")][InlineData("automatic","自动处理（必要时询问）")]
 public async Task Group_confirmation_picker_explains_member_scope_and_model_choice(string mode,string label)
 {
  var html=await Render<ConversationConfirmationPicker>(new(){["Group"]=true,["Mode"]=mode});
  Assert.Matches("<summary[^>]*>[\\s\\S]*?<span[^>]*>"+label+"</span>",html);Assert.Contains("小易按你的要求处理，需要你决定时再询问。",html);
  Assert.Contains("保存前，由任一有权限的群成员核对并确认。",html);Assert.Contains("仅用于你在本群后续发起的请求，按你的权限执行；已有提案仍需确认。",html);
  var disabled=await Render<ConversationConfirmationPicker>(new(){["Group"]=true,["Mode"]=mode,["Disabled"]=true});Assert.Contains("aria-disabled=\"true\"",disabled);Assert.Contains("tabindex=\"-1\"",disabled);
 }
}
