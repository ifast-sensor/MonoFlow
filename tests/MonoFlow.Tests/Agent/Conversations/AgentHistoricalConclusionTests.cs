using Dapper;
using MonoFlow.Application;
using MonoFlow.Infrastructure;
using System.Text.Json;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Historical_conclusions_remain_attributed_while_current_capabilities_and_user_request_stay_authoritative()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var model=new ContextProbeModel(f.Model){AnswerOnly=true};var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model),documents:new(new FixedUser(f.User),f.Db,new KnowledgeExtractor()));
  var chat=await agent.CreateAsync();var first=Guid.NewGuid();await agent.SendAsync(chat,first,"长度2米，分析这份报价，暂不保存。");
  const string old="系统不支持读取表格，文件有15个工作表，必须改用截图。";
  await f.Sql.ExecuteAsync("UPDATE agent_turns SET answer=@old,maf_messages_json='' WHERE id=@first",new{old,first});
  var file=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(chat,Guid.NewGuid(),"quote.xlsx",new MemoryStream(OfficeDocumentReaderTests.Workbook()));
  var company=await f.Sql.ExecuteScalarAsync<Guid>("SELECT company_id FROM agent_turns WHERE id=@first",new{first});
  await f.Sql.ExecuteAsync("INSERT INTO agent_tool_results(company_id,turn_id,round,tool,arguments,result,outline_json) VALUES(@company,@first,1,'read_conversation_file','{}',@result,'{}')",new{company,first,result=JsonSerializer.Serialize(new{status="read",source=new{id=file,name="quote.xlsx"},totalPages=10,readPages="1-4",readPageNumbers=new[]{1,2,3,4},unreadPages=new[]{5,6,7,8,9,10},failedPages=Array.Empty<int>(),isComplete=false})});
  model.Snapshots.Clear();await agent.SendAsync(chat,Guid.NewGuid(),"依据这个再看看填写一组价格");var messages=InitialRequest(model);
  Assert.Contains(messages,m=>m.GetProperty("role").GetString()=="assistant"&&Content(m)==old);
  var facts=RuntimeFacts(messages);var metadata=Assert.Single(facts.GetProperty("files").EnumerateArray());Assert.Equal(file,metadata.GetProperty("id").GetGuid());Assert.False(metadata.GetProperty("contentIncluded").GetBoolean());Assert.Equal("structured_sections",metadata.GetProperty("capabilities").GetProperty("textReading").GetString());
  var read=metadata.GetProperty("read");Assert.Equal(first,read.GetProperty("turnId").GetGuid());Assert.Equal(4,read.GetProperty("readPageNumbers").GetArrayLength());Assert.Equal(6,read.GetProperty("unreadPages").GetArrayLength());Assert.Equal(5,read.GetProperty("unreadPages")[0].GetInt32());Assert.Contains("不代表未读",facts.GetProperty("fileMemory").GetString());
  Assert.Equal("依据这个再看看填写一组价格",messages[^1].GetProperty("content").GetString());Assert.Contains(messages,m=>(m.GetProperty("content").GetString()??"").Contains("长度2米"));
  Assert.Equal(old,(await agent.GetAsync(chat)).Turns.First().Answer);Assert.Empty((await agent.GetAsync(chat)).Proposals);
 });
}
