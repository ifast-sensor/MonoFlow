using System.Collections.Concurrent;
using MonoFlow.Domain;
namespace MonoFlow.Application;

// 一个用户回合内复用相同检索词的向量。每次查询仍独立鉴权，读取最新业务数据。
internal sealed class AgentQueryVectors(IKnowledgeEmbedding? embedding,CancellationToken turn)
{
 readonly ConcurrentDictionary<string,Lazy<Task<EmbeddingQuery?>>> queries=new(StringComparer.Ordinal);

 public async Task<EmbeddingQuery?> GetAsync(string text,CancellationToken caller)
 {
  caller.ThrowIfCancellationRequested();
  if(embedding is null)return null;
  var entry=queries.GetOrAdd(text,key=>new(()=>KnowledgeVectors.TryQueryAsync(embedding,key,turn)));
  // 个别工具超时只结束自己的等待，不取消仍有其他调用在使用的计算。
  var result=await entry.Value.WaitAsync(caller);
  if(result is null)queries.TryRemove(new(text,entry));
  return result;
 }
}
