using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static void AddContractOutputTool(Actor a,List<AgentTool> tools)
 {
  if(!a.Has("template.use")||!new[]{"contract.view","contract.write","contract.amount.read","contract.print"}.All(a.Has))return;
  tools.Add(new("prepare_contract_body_output","准备选用已生成文件作为当前合同版本正文的确认卡。id 使用已查询合同，outputId 使用输出工作区或本轮生成结果中的真实文件。确认时检查文件、合同版本及权限；选用正文不会批准合同或登记签署；签署前标题微调导致旧生成正文不一致时，也复用此工具选用按当前标题重新生成并带 PDF 的正文，批准时的历史文件不覆盖。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"id":{"type":"string","format":"uuid"},"outputId":{"type":"string","format":"uuid"}},"required":["id","outputId"]}""")));
 }
 static async Task<(string Text,bool Prepared)> PrepareContractOutput(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckObject(args,"id","outputId");var id=ReadReference(args.GetProperty("id"),"$.id");var outputId=ReadReference(args.GetProperty("outputId"),"$.outputId");
  var input=new ContractOutputSelection(id,ObservedVersion(guard,"contract",id),outputId,Guid.Empty);
  if(!guard.Outputs.Contains(outputId))throw new ToolArgumentsException("$.outputId",expected:"使用已查询输出选项或生成结果中的文件",actual:"输出未查询");
  foreach(var viewer in audience)await ReadContractOutput(db,viewer,input);
  var preview=await ContractService.PreviewOutputWithinAsync(db,executor,input);var payload=JsonSerializer.Serialize(input);var json=JsonSerializer.Serialize(preview);
  await db.AddAgentProposalAsync(requester,new(){Id=Guid.NewGuid(),ConversationId=conversation,TurnId=running.Id,RequestedBy=requester.Id,ExecutorUserId=executor.Id,ContextRevision=running.ContextRevision,AudienceStamp=running.AudienceStamp,Kind="contract",Operation="body_output",PayloadJson=payload,PreviewJson=json,Hash=Hash(new{Kind="contract",Operation="body_output",Payload=payload,Preview=json})});
  return("已准备选用合同正文，尚未提交；尚未绑定文件或批准合同。",true);
 }
 static async Task ReadContractOutput(IWorkspace db,Actor a,ContractOutputSelection input)
 {
  var c=await ContractService.Load(db,a,input.Id,includeAmounts:false);ResourceAuthorization.For("contract",c.Access).Require(a,"contract.amount.read");
  var output=await DocumentPrintService.ReadOutputWithinAsync(db,a,input.OutputId);if(output.Kind!="contract"||output.DocumentId!=c.Id)throw new RuleViolation("正文文件与合同不匹配。");
 }
 static Task CheckContractOutputProposal(IWorkspace db,Actor a,AgentProposal p)=>ReadContractOutput(db,a,JsonSerializer.Deserialize<ContractOutputSelection>(p.PayloadJson)!);
 static async Task<Guid> ConfirmContractOutput(IWorkspace db,Actor a,AgentProposal p,bool record=true)
 {
  var input=JsonSerializer.Deserialize<ContractOutputSelection>(p.PayloadJson)!;var preview=await ContractService.PreviewOutputWithinAsync(db,a,input);
  if(!await ModulePreviewMatches(db,a,p,preview,record))return Guid.Empty;
  var id=await BusinessAgentCommands.SelectContractBody.Execute(db,a,input with{Key=p.Id});if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,preview.Number);return id;
 }
}
