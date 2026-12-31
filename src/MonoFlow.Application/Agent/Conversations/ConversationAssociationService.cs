using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed class ConversationAssociation
{
 public Guid Id{get;set;}public long Sequence{get;set;}public string Kind{get;set;}="order";public Guid ResourceId{get;set;}public string Number{get;set;}="";public bool Accessible{get;set;}
 public string Url=>"/"+(Kind=="quotation"?"quotations":Kind=="contract"?"contracts":Kind=="shipment"?"shipments":"orders")+"/"+ResourceId;
}
public partial interface IWorkspace
{
 Task<IReadOnlyList<ConversationAssociation>> ConversationAssociationsAsync(Actor a,Guid conversation,long? beforeSequence=null,int? limit=null,string? kind=null,Guid? resource=null);
 Task AddConversationAssociationAsync(Actor a,Guid conversation,ConversationAssociation link);
}
public sealed class ConversationAssociationService(ICurrentUser current,IUnitOfWork database)
{
 readonly BusinessExecutor run=new(current,database);
 static async Task<AgentConversation> Read(IWorkspace db,Actor a,Guid id)=>await db.AgentConversationAsync(a,id)??throw new RuleViolation("会话不存在或不可访问。");
 static async Task<string> Number(IWorkspace db,Actor a,string kind,Guid id)
 {
  if(kind=="shipment")return(await ShipmentService.Load(db,a,id)).Number;if(kind=="contract")return(await ContractService.Load(db,a,id,includeAmounts:false)).Number;if(kind is "quotation" or "order")return(await SalesService.Load(db,a,id,kind=="order",includeAmounts:false)).Number;throw new RuleViolation("关联对象类型无效。");
 }
 public Task<IReadOnlyList<ConversationAssociation>> GetAsync(Guid conversation,long? beforeSequence=null,int? limit=null)=>run.Read(async(db,a)=>{await Read(db,a,conversation);var links=await db.ConversationAssociationsAsync(a,conversation,beforeSequence,limit);foreach(var link in links){try{link.Number=await Number(db,a,link.Kind,link.ResourceId);link.Accessible=true;}catch(RuleViolation){link.ResourceId=Guid.Empty;link.Number="";link.Accessible=false;}}return links;});
 public Task<IReadOnlyList<ConversationAssociation>> SearchAsync(string kind,string search)=>run.Read<IReadOnlyList<ConversationAssociation>>(async(db,a)=>{a.Require(kind+".view");Rules.Required(search,"单号或客户",100);if(kind is "quotation" or "order"){var page=await db.SalesPageAsync(a,new(){Search=search,PageSize=20},kind=="order");return page.Items.Select(x=>new ConversationAssociation{Kind=kind,ResourceId=x.Id,Number=x.Number+" · "+x.CustomerName,Accessible=true}).ToArray();}if(kind=="contract"){var page=await db.ContractPageAsync(a,new(){Search=search,PageSize=20});return page.Items.Select(x=>new ConversationAssociation{Kind=kind,ResourceId=x.Id,Number=x.Number+" · "+x.CustomerName,Accessible=true}).ToArray();}if(kind=="shipment"){var page=await db.ShipmentPageAsync([a],new(){Search=search,PageSize=20});return page.Items.Select(x=>new ConversationAssociation{Kind=kind,ResourceId=x.Id,Number=x.Number+" · "+x.CustomerName,Accessible=true}).ToArray();}throw new RuleViolation("关联对象类型无效。");});
 public Task<Guid> BindAsync(Guid conversation,string kind,Guid resource,Guid key)=>run.Write(async(db,a)=>{AgentService.RequireOpen(await Read(db,a,conversation));await Number(db,a,kind,resource);return await BusinessExecutor.Once(db,a,"conversation.bind",key,new{conversation,kind,resource},async()=>{var matches=await db.ConversationAssociationsAsync(a,conversation,limit:1,kind:kind,resource:resource);var old=matches.FirstOrDefault();if(old is not null)return old.Id;var link=new ConversationAssociation{Id=Guid.NewGuid(),Kind=kind,ResourceId=resource,Sequence=await db.NextConversationSequenceAsync(a,conversation)};await db.AddConversationAssociationAsync(a,conversation,link);return link.Id;});});
}
