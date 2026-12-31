using Microsoft.Extensions.AI;
using OpenAI;
using System.ClientModel;
using System.ClientModel.Primitives;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

public sealed class AgentChatClientFactory(HttpClient http,IModelSecretProtector secrets,IAgentModel native,IAgentTokenCounter? tokens=null):IAgentChatClientFactory
{
 public IChatClient Create(ModelConnection connection)=>Create(connection,false);
 public IChatClient CreateSummary(ModelConnection connection)=>Create(connection,true);
 internal IChatClient Create(ModelConnection connection,bool summary)
 {
  // Provider extensions (native web and signed reasoning) stay behind IChatClient.
  if(connection.ApiFormat!=ModelApi.Chat)return new AgentModelChatClient(native,connection,summary);
  var metrics=new ChatTransportMetrics(http,connection,summary);
  var transport=new HttpClient(metrics){Timeout=Timeout.InfiniteTimeSpan};
  var options=new OpenAIClientOptions{Endpoint=new Uri(ModelEndpointGuard.NormalizedUrl(connection.BaseUrl)),Transport=new HttpClientPipelineTransport(transport),RetryPolicy=new ClientRetryPolicy(0)};
  var client=new OpenAIClient(new ApiKeyCredential(secrets.Unprotect(connection.CompanyId,connection.Ciphertext)),options).GetChatClient(connection.Model).AsIChatClient();
  return new MeasuredChatClient(client,transport,metrics,connection,tokens);
 }
}
