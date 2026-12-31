using Microsoft.Extensions.DependencyInjection;
using MonoFlow.Application;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed class EmbeddingLifetimeTests
{
 [Fact]
 public async Task Host_owned_embedding_stops_once_and_rejects_use_after_shutdown()
 {
  var services=new ServiceCollection();services.AddSingleton<IKnowledgeEmbedding>(_=>new LocalKnowledgeEmbedding(null));
  var provider=services.BuildServiceProvider();var embedding=(LocalKnowledgeEmbedding)provider.GetRequiredService<IKnowledgeEmbedding>();
  await provider.DisposeAsync();await Task.WhenAll(embedding.DisposeAsync().AsTask(),embedding.DisposeAsync().AsTask());Assert.Equal("stopped",embedding.State.State);
  await Assert.ThrowsAsync<ObjectDisposedException>(()=>embedding.EncodeAsync("query",true));
 }
}
