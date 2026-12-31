#pragma warning disable MAAI001 // Pinned framework compaction extensions.
using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using Xunit;

namespace MonoFlow.Tests;

// The turn is expensive enough that losing it to a failing summarizer would be unacceptable, so this pins the
// framework behaviour MonoFlow relies on: a summarization call that throws degrades to "no compaction" instead
// of escaping CompactAsync. Verified against Microsoft.Agents.AI 1.25.0; re-run after any package bump.
public class CompactionResilienceTests
{
    [Fact]
    public async Task Summarizer_failure_returns_the_messages_unchanged_instead_of_failing_the_round()
    {
        var messages = History();
        var strategy = new SummarizationCompactionStrategy(new Throwing(), CompactionTriggers.TokensExceed(100), 2, "压缩这段历史");
        var result = await CompactionProvider.CompactAsync(strategy, messages, NullLogger.Instance);
        Assert.Equal(messages.Count, result.Count());
        Assert.Equal(messages.Select(m => m.Text), result.Select(m => m.Text));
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
}
