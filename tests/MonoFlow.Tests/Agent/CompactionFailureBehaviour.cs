#pragma warning disable MAAI001 // Pinned framework compaction extensions.
using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using Xunit;
using Xunit.Abstractions;

public class CompactionFailureBehaviour
{
    readonly ITestOutputHelper o;
    public CompactionFailureBehaviour(ITestOutputHelper o) => this.o = o;

    sealed class Throwing : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
            => throw new InvalidOperationException("summarizer exploded");
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
            => throw new InvalidOperationException("summarizer exploded");
        public object? GetService(Type serviceType, object? key = null) => null;
        public void Dispose() { }
        public IChatClient Clone() => this;
    }

    static List<ChatMessage> History()
    {
        var list = new List<ChatMessage>();
        for (var i = 0; i < 12; i++)
        {
            list.Add(new ChatMessage(ChatRole.User, "问题 " + i + " " + new string('字', 400)));
            list.Add(new ChatMessage(ChatRole.Assistant, new List<AIContent> { new FunctionCallContent("call" + i, "search_products", new Dictionary<string, object?> { ["search"] = "x" + i }) }));
            list.Add(new ChatMessage(ChatRole.Tool, new List<AIContent> { new FunctionResultContent("call" + i, JsonSerializer.Serialize(new { hit = i, body = new string('数', 600) })) }));
            list.Add(new ChatMessage(ChatRole.Assistant, "回答 " + i));
        }
        return list;
    }

    [Fact]
    public async Task Summarizer_failure_does_not_escape_the_strategy()
    {
        var messages = History();
        var strategy = new SummarizationCompactionStrategy(new Throwing(), CompactionTriggers.TokensExceed(100), 2, "压缩这段历史");
        var outcome = "returned";
        IEnumerable<ChatMessage>? result = null;
        try { result = await CompactionProvider.CompactAsync(strategy, messages, NullLogger.Instance); }
        catch (Exception ex) { outcome = ex.GetType().Name + ": " + ex.Message; }
        o.WriteLine("OUTCOME=" + outcome);
        o.WriteLine("messages in=" + messages.Count + " out=" + (result?.Count() ?? -1));
        Assert.Equal("returned", outcome);
    }
}
