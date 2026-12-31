using System.Security.Cryptography;
using Microsoft.Extensions.AI;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
public sealed class LocalKnowledgeEmbedding(string? modelPath,DocumentResourcePolicy? resources=null):IKnowledgeEmbedding,IEmbeddingWorkStatus,IAsyncDisposable,IEmbeddingGenerator<string,Embedding<float>>
{
 readonly DocumentResourcePolicy resourcePolicy=resources??DocumentResourcePolicy.Recommend(DocumentResourceRuntime.DetectHardware());
 public WorkQueueSnapshot WorkStatus=>gate.WorkStatus;
 readonly EmbeddingWorkGate gate=new((resources??DocumentResourcePolicy.Recommend(DocumentResourceRuntime.DetectHardware())).BackgroundPercent);
 readonly string? resolvedModelPath=KnowledgeModelPaths.Resolve(modelPath);
 public object? GetService(Type type,object? key=null)=>key is null&&type.IsInstanceOfType(this)?this:null;
 void IDisposable.Dispose()=>DisposeAsync().AsTask().GetAwaiter().GetResult();
 public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,EmbeddingGenerationOptions? options=null,CancellationToken cancellationToken=default)
 {
  if(options?.Dimensions is {} dimensions&&dimensions!=512)throw new ArgumentException("The configured embedding model uses 512 dimensions.",nameof(options));
  var query=options?.AdditionalProperties?.TryGetValue("query",out var purpose)==true&&purpose is true;
  var result=new GeneratedEmbeddings<Embedding<float>>();foreach(var value in values)result.Add(new(await EncodeAsync(value,query,cancellationToken)){ModelId=Profile.Id});return result;
 }
 public const string ModelHash="6D0EA863F78B4A84AFA3C7FCBA1EC341572B5E28121AEF77B7092B1DFDF679C7";
 public const string Instruction="Instruct: Given a web search query, retrieve relevant passages that answer the query\nQuery:";
 public EmbeddingProfile Profile{get;}=new("qwen3-0.6b-int8-512-6d0ea863-p1",ModelHash,"CA10D7E9FB3ED18575DD1E277A2579C16D108E32F27439684AFA0E10B1440910:8831E4F1A044471340F7C0A83D7BD71306A5B867E95FD870F74D0C5308A904D5","bpe-bytelevel-eos151645-lasttoken-mrl512-l2-queryinstruction-v1");
 readonly object disposalSync=new();Task? disposal;int stopping;
 InferenceSession? session;string output="";DateTimeOffset retryAt;volatile string state="not_configured",error="";
 public EmbeddingRuntimeState State=>new(state,Profile.Id,512,error);
 public async Task<float[]> EncodeAsync(string text,bool query,CancellationToken token=default)
 {
  ObjectDisposedException.ThrowIf(Volatile.Read(ref stopping)!=0,this);
  if(string.IsNullOrWhiteSpace(resolvedModelPath)){state="not_configured";throw new InvalidOperationException("embedding_not_configured");}
  using var slot=await gate.EnterAsync(query,token);
  try{
   ObjectDisposedException.ThrowIf(Volatile.Read(ref stopping)!=0,this);
   if(session is null&&DateTimeOffset.UtcNow<retryAt)throw new InvalidOperationException("embedding_unavailable");
   using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);timeout.CancelAfter(TimeSpan.FromSeconds(120));
   var result=await Task.Run(()=>{
    if(session is null){state="loading";using var file=File.OpenRead(resolvedModelPath);if(Convert.ToHexString(SHA256.HashData(file))!=ModelHash)throw new InvalidDataException("model_integrity");timeout.Token.ThrowIfCancellationRequested();
     NativeInferenceRuntime.EnsureInitialized();
     using var options=new SessionOptions{GraphOptimizationLevel=GraphOptimizationLevel.ORT_ENABLE_ALL,ExecutionMode=ExecutionMode.ORT_SEQUENTIAL,InterOpNumThreads=1,IntraOpNumThreads=resourcePolicy.EmbeddingThreads,EnableCpuMemArena=false,EnableMemoryPattern=false};
     var candidate=new InferenceSession(resolvedModelPath,options);
     try{
     if(!candidate.InputMetadata.ContainsKey("input_ids")||!candidate.InputMetadata.ContainsKey("attention_mask")||candidate.InputMetadata.Where(i=>!i.Key.StartsWith("past_key_values.")).Any(i=>i.Key is not("input_ids" or "attention_mask" or "position_ids")||i.Value.ElementType!=typeof(long)))throw new InvalidDataException("input_shape");
     var caches=candidate.InputMetadata.Where(i=>i.Key.StartsWith("past_key_values.")).ToArray();if(caches.Length!=56||caches.Any(i=>i.Value.ElementType!=typeof(float)||i.Value.Dimensions.Length!=4||i.Value.Dimensions[1]!=8||i.Value.Dimensions[3]!=128))throw new InvalidDataException("cache_shape");
     output=candidate.OutputMetadata.First(i=>i.Value.ElementType==typeof(float)&&i.Value.Dimensions.Length==3&&i.Value.Dimensions[^1]==1024).Key;session=candidate;
     }catch{candidate.Dispose();throw;}
    }
    var ids=KnowledgeChunker.TokenIds(query?Instruction+text.Trim():text);if(ids.Length>1024)throw new InvalidDataException("embedding_token_budget");var shape=new[]{1,ids.Length};
    List<NamedOnnxValue> inputs=[NamedOnnxValue.CreateFromTensor("input_ids",new DenseTensor<long>(ids,shape)),NamedOnnxValue.CreateFromTensor("attention_mask",new DenseTensor<long>(Enumerable.Repeat(1L,ids.Length).ToArray(),shape))];
    if(session.InputMetadata.ContainsKey("position_ids"))inputs.Add(NamedOnnxValue.CreateFromTensor("position_ids",new DenseTensor<long>(Enumerable.Range(0,ids.Length).Select(x=>(long)x).ToArray(),shape)));
    foreach(var cache in session.InputMetadata.Where(i=>i.Key.StartsWith("past_key_values.")))inputs.Add(NamedOnnxValue.CreateFromTensor(cache.Key,new DenseTensor<float>(Array.Empty<float>(),[1,8,0,128])));
    using var optionsRun=new RunOptions();using var registration=timeout.Token.Register(()=>optionsRun.Terminate=true);timeout.Token.ThrowIfCancellationRequested();using var values=session.Run(inputs,[output],optionsRun);timeout.Token.ThrowIfCancellationRequested();var tensor=values.Single().AsTensor<float>();if(tensor.Dimensions.Length!=3||tensor.Dimensions[0]!=1||tensor.Dimensions[1]!=ids.Length||tensor.Dimensions[2]!=1024)throw new InvalidDataException("output_shape");
    var vector=Enumerable.Range(0,512).Select(i=>tensor[0,ids.Length-1,i]).ToArray();var norm=Math.Sqrt(vector.Sum(v=>(double)v*v));if(!double.IsFinite(norm)||norm<=double.Epsilon)throw new InvalidDataException("invalid_norm");for(var i=0;i<vector.Length;i++)vector[i]=(float)(vector[i]/norm);KnowledgeVectors.Validate(vector);return vector;
   },timeout.Token);
   state="ready";error="";return result;
  }catch(ObjectDisposedException){throw;}
  catch(OperationCanceledException){throw;}
  catch(Exception){state="unavailable";error="embedding_unavailable";retryAt=DateTimeOffset.UtcNow.AddMinutes(1);throw;}
 }
 // Host shutdown and command-line callers release native workers before native runtime teardown.
 public ValueTask DisposeAsync()
 {
  lock(disposalSync){Interlocked.Exchange(ref stopping,1);return new(disposal??=ReleaseAsync());}
 }
 async Task ReleaseAsync()
 {
  using var slot=await gate.EnterAsync(true);
  session?.Dispose();session=null;state="stopped";
  // Leave the managed semaphore alive for already-queued callers to observe stopping safely.
 }
}
