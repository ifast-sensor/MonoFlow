namespace MonoFlow.Domain;
public sealed record KnowledgePageCachePolicy(bool Enabled=true,long MaximumBytes=536870912,int MaximumPages=1000,int RetentionDays=7)
{
 public void Validate(){if(MaximumBytes is <1 or >2147483648||MaximumPages is <1 or >10000||RetentionDays is <1 or >30)throw new ArgumentOutOfRangeException(nameof(KnowledgePageCachePolicy));}
}
public sealed class KnowledgePageCacheStatus{public long Pages{get;set;}public long Bytes{get;set;}public long Hits{get;set;}}
public sealed class KnowledgePageImage{public byte[] Data{get;set;}=[];public string Sha256{get;set;}="";}
