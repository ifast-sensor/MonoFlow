using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.ML.Tokenizers;
using MonoFlow.Domain;
using MonoFlow.Application;
namespace MonoFlow.Infrastructure;
public sealed class KnowledgeChunker
{
 public const string Rule="qwen-bpe-ca10d7e9-8831e4f1-700-100-pack-v2";
 static readonly Lazy<BpeTokenizer> Tokenizer=new(()=>{var root=Path.Combine(AppContext.BaseDirectory,"KnowledgeTokenizer");foreach(var (name,hash) in new[]{("vocab.json","CA10D7E9FB3ED18575DD1E277A2579C16D108E32F27439684AFA0E10B1440910"),("merges.txt","8831E4F1A044471340F7C0A83D7BD71306A5B867E95FD870F74D0C5308A904D5")})if(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(root,name))))!=hash)throw new RuleViolation("tokenizer_integrity");return BpeTokenizer.Create(new BpeOptions(Path.Combine(root,"vocab.json"),Path.Combine(root,"merges.txt")){ByteLevel=true});});
 internal static long[] TokenIds(string text)=>Tokenizer.Value.EncodeToIds(text).Select(i=>(long)i).Append(151645L).ToArray();
 public static int Count(string text)=>Tokenizer.Value.EncodeToIds(text).Count;
 // Extraction keeps its original locations. Only index input is packed; PDF pages,
 // worksheet blocks, Word parts and differing contexts remain separate boundaries.
 static string Boundary(KnowledgeSection section)
 {
  var word=System.Text.RegularExpressions.Regex.Match(section.Location,@"^(word/[^ ]+\.xml) · 段落 \d+$");
  if(word.Success)return word.Groups[1].Value;
  if(System.Text.RegularExpressions.Regex.IsMatch(section.Location,@"^L\d+(?:[–-]L?\d+)?$"))return "text-lines";
  return section.Location;
 }
 static bool Heading(KnowledgeSection section)
 {
  var value=section.Text.Trim();return value.Length<=80&&(value.EndsWith('：')||value.EndsWith(':')||System.Text.RegularExpressions.Regex.IsMatch(value,@"^(?:#{1,6}\s|\d+[.、．]\s*|[一二三四五六七八九十]+[、．])"));
 }
 static KnowledgeSection Join(IReadOnlyList<KnowledgeSection> sections)=>new(sections.Count==1?sections[0].Location:sections[0].Location+" → "+sections[^1].Location,string.Join('\n',sections.Select(s=>s.Text.Trim())),sections[0].Context);
 static IEnumerable<KnowledgeSection> Pack(IReadOnlyList<KnowledgeSection> sections)
 {
  var pending=new List<KnowledgeSection>();
  foreach(var section in sections){
   if(string.IsNullOrWhiteSpace(section.Text))continue;
   if(pending.Count>0&&(Boundary(pending[0])!=Boundary(section)||pending[0].Context!=section.Context)){yield return Join(pending);pending.Clear();}
   if(pending.Count>0&&Count(section.Context+"\n"+string.Join('\n',pending.Select(s=>s.Text.Trim()))+"\n"+section.Text.Trim())>600){
    // Keep a trailing heading with its following text when a block fills up.
    var carry=pending.Count;while(carry>0&&Heading(pending[carry-1]))carry--;
    if(carry>0){yield return Join(pending.Take(carry).ToArray());pending.RemoveRange(0,carry);}
   }
   pending.Add(section);
   if(Count(section.Context+"\n"+string.Join('\n',pending.Select(s=>s.Text.Trim())))>600){yield return Join(pending);pending.Clear();}
  }
  if(pending.Count>0)yield return Join(pending);
 }
 public IReadOnlyList<KnowledgeChunk> Split(IReadOnlyList<KnowledgeSection> sections)
 {
  List<KnowledgeChunk> chunks=[];foreach(var section in Pack(sections)){var text=section.Text.Trim();var prefix=string.IsNullOrWhiteSpace(section.Context)?"":section.Context.Trim()+"\n";if(Count(prefix)>200)throw new RuleViolation("context_too_large");var offset=0;
   while(offset<text.Length){var remaining=text[offset..];var budget=700-Count(prefix)-4;var length=Tokenizer.Value.GetIndexByTokenCount(remaining,budget,out _,out _,true,true);if(length<=0)throw new RuleViolation("chunk_budget");if(length<remaining.Length){for(var i=length-1;i>=length*2/3;i--)if(remaining[i] is '\n' or '。' or '！' or '？' or '.' or '!' or '?'){length=i+1;break;}}if(length<remaining.Length&&char.IsHighSurrogate(remaining[length-1]))length--;if(length<=0)throw new RuleViolation("chunk_budget");var body=prefix+remaining[..length];while(Count(body)>700&&length>1){length--;if(char.IsHighSurrogate(remaining[length-1]))length--;body=prefix+remaining[..length];}var tokens=Count(body);if(tokens>700)throw new RuleViolation("chunk_budget");var location=section.Location+$" · chars {offset+1}–{offset+length}";chunks.Add(new(){Ordinal=chunks.Count+1,Location=location,Body=body,Sha256=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))),Rule=Rule,TokenCount=tokens});if(chunks.Count>3000)throw new RuleViolation("chunk_limit");if(offset+length>=text.Length)break;var end=Tokenizer.Value.GetIndexByTokenCountFromEnd(remaining[..length],100,out _,out _,true,true);var step=Math.Clamp(end,1,length);if(step<remaining.Length&&char.IsLowSurrogate(remaining[step]))step++;offset+=step;}
  }if(chunks.Count==0)throw new RuleViolation("empty_text");return chunks;
 }
}
public sealed class KnowledgeIndexer(IUnitOfWork database,KnowledgeChunker chunker,DocumentResourceRuntime? resources=null)
{
 readonly DocumentResourceRuntime resourceLimits=resources??new();
 public async Task<bool> ProcessOneAsync(CancellationToken token=default)
 {
  token.ThrowIfCancellationRequested();var job=await database.RunBusinessAsync(db=>db.ClaimKnowledgeIndexAsync());if(job is null)return false;
  await DocumentJobLease.RunAsync(async workToken=>{
   using var user=DocumentWorkContext.Use(job.CompanyId,job.RequestedBy,workToken,true);IReadOnlyList<KnowledgeChunk>? chunks=null;var error="";
   try{
    var sections=JsonSerializer.Deserialize<List<KnowledgeSection>>(job.SectionsJson)!;
    // 待校对页面保留在原件和提取结果里，但不进入检索；同一份资料的其他可读页面继续索引。
    sections=sections.Where(s=>s.Ocr?.NeedsReview!=true).ToList();
    using(await resourceLimits.EnterOfficeAsync(workToken))chunks=await Task.Run(()=>chunker.Split(sections),workToken);}
   catch(OperationCanceledException)when(workToken.IsCancellationRequested){throw;}catch(Exception){error="index_failed";}
   workToken.ThrowIfCancellationRequested();await database.RunBusinessAsync(db=>db.FinishKnowledgeIndexAsync(job,chunks,error));
  },()=>database.RunBusinessAsync(db=>db.RenewKnowledgeIndexAsync(job)),token);return true;
 }
}
