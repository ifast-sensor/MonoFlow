using Microsoft.Extensions.AI;
using MonoFlow.Application;
using Xunit;

namespace MonoFlow.Tests;

// A round that ends at the iteration cap or an interrupted request must not erase the traffic of the round that
// just ran; erasing it is what forced users to type "继续" and watch Xiaoyi re-query everything.
public class AgentHistoryPersistenceTests
{
    static ChatMessage Call() => new(ChatRole.Assistant, new List<AIContent> { new FunctionCallContent("call-1", "search_products", new Dictionary<string, object?> { ["search"] = "探头" }) });
    static ChatMessage Receipt() => new(ChatRole.Tool, new List<AIContent> { new FunctionResultContent("call-1", "{\"hits\":1}") });

    [Fact]
    public async Task Actual_outgoing_requests_preserve_tool_pairs_before_a_later_framework_error()
    {
        var turn=Guid.NewGuid();var old=new ChatMessage(ChatRole.User,"old"){MessageId="old"};
        IReadOnlyList<ChatMessage> saved=[];var provider=new WorkspaceChatHistoryProvider([old],messages=>{saved=messages.ToArray();return Task.CompletedTask;});
        var user=new ChatMessage(ChatRole.User,"current"){MessageId=turn+"/user"};var call=Call();var receipt=Receipt();
        await provider.CaptureRequestAsync([old,user],turn);
        await provider.CaptureRequestAsync([old,user,call,receipt],turn);
        await provider.CaptureRequestAsync([old,user],turn); // The exception path only has the user request.
        Assert.Equal(new[]{user,call,receipt},saved);Assert.DoesNotContain(old,saved);
    }

    [Fact]
    public void An_interrupted_request_keeps_the_completed_tool_exchange_and_drops_the_partial_answer()
    {
        var call = Call();
        var receipt = Receipt();
        var partial = new ChatMessage(ChatRole.Assistant, "写到一半");
        var kept = WorkspaceChatHistoryProvider.Keep([call, receipt], [partial], new InvalidOperationException("capped"));
        Assert.Equal([call, receipt], kept);
    }

    [Fact]
    public void A_successful_request_still_keeps_its_own_response()
    {
        var answer = new ChatMessage(ChatRole.Assistant, "已找到 1 个型号");
        Assert.Equal([answer], WorkspaceChatHistoryProvider.Keep([], [answer], null));
    }

    [Fact]
    public void Keeping_an_interrupted_exchange_never_leaves_a_tool_call_without_its_result()
    {
        // The framework appends results before the next request, so a request body is always paired; the partial
        // response is the only place an unmatched call can come from, and Keep discards exactly that.
        var call = Call();
        var kept = WorkspaceChatHistoryProvider.Keep([call, Receipt()], [call], new TimeoutException());
        Assert.Equal(2, kept.Count);
        Assert.Equal(ChatRole.Tool, kept[^1].Role);
    }
}
