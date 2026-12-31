using System.Globalization;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public async Task<BusinessSearchJob?> ClaimBusinessSearchAsync(string profile)
 {
  await Execute("SELECT pg_advisory_xact_lock(238711204)");
  var job=await One<BusinessSearchJob>("""
   SELECT j.*,coalesce(u.id,'00000000-0000-0000-0000-000000000000'::uuid) requested_by FROM business_search_jobs j
   LEFT JOIN customers c ON j.kind='customer' AND c.company_id=j.company_id AND c.id=j.entity_id
   LEFT JOIN products p ON j.kind='product' AND p.company_id=j.company_id AND p.id=j.entity_id
   LEFT JOIN quotations q ON q.deleted_at IS NULL AND j.kind='quotation' AND q.company_id=j.company_id AND q.id=j.entity_id
   LEFT JOIN orders o ON o.deleted_at IS NULL AND j.kind='order' AND o.company_id=j.company_id AND o.id=j.entity_id
   LEFT JOIN customer_activities ca ON j.kind='customer_activity' AND ca.company_id=j.company_id AND ca.id=j.entity_id
   LEFT JOIN users u ON u.company_id=j.company_id AND u.id=coalesce(c.updated_by,p.updated_by,q.updated_by,o.updated_by,ca.updated_by)
   LEFT JOIN knowledge_user_turns t ON t.company_id=j.company_id AND t.user_id=u.id
   WHERE (j.profile_id<>@profile OR j.state='queued' OR j.state='running' AND j.lease_until<now()
    OR j.state='failed' AND j.updated_at<now()-CASE WHEN j.attempts<3 THEN interval '1 minute' ELSE interval '30 minutes' END)
    AND NOT(j.state='running' AND j.lease_until>now())
   ORDER BY coalesce(t.last_served,0),j.updated_at,j.company_id,j.kind,j.entity_id LIMIT 1 FOR UPDATE OF j SKIP LOCKED
   """,new{profile});
  if(job is null)return null;job.Lease=Guid.NewGuid();job.ProfileId=profile;
  await MarkDocumentUserServedAsync(job.CompanyId,job.RequestedBy);
  await Execute("UPDATE business_search_jobs SET state='running',attempts=CASE WHEN profile_id<>@ProfileId THEN 1 ELSE attempts+1 END,profile_id=@ProfileId,lease=@Lease,lease_until=now()+interval '3 minutes',updated_at=now() WHERE company_id=@CompanyId AND kind=@Kind AND entity_id=@EntityId",job);return job;
 }
 public async Task<bool> RenewBusinessSearchAsync(BusinessSearchJob job)=>await Execute("UPDATE business_search_jobs SET lease_until=now()+interval '3 minutes' WHERE company_id=@CompanyId AND kind=@Kind AND entity_id=@EntityId AND revision=@Revision AND profile_id=@ProfileId AND lease=@Lease AND state='running' AND lease_until>now()",job)==1;
 public async Task<BusinessSearchSlice> ReadBusinessSearchSliceAsync(BusinessSearchJob job)
 {
  if(!await BusinessSearchLeaseAsync(job))throw new OperationCanceledException("Search revision changed");
  var prepared=await One<bool>("SELECT EXISTS(SELECT 1 FROM business_search_chunks WHERE company_id=@CompanyId AND kind=@Kind AND entity_id=@EntityId AND revision=@Revision AND profile_id=@ProfileId)",job);
  var next=await One<SearchSliceRow>("SELECT ordinal,body,commercial FROM business_search_chunks WHERE company_id=@CompanyId AND kind=@Kind AND entity_id=@EntityId AND revision=@Revision AND profile_id=@ProfileId AND embedding IS NULL ORDER BY ordinal LIMIT 1",job);
  return new(prepared,next is null?null:new(next.Ordinal,next.Body,next.Commercial,null));
 }
 public async Task<BusinessSearchChunk?> PrepareBusinessSearchSliceAsync(BusinessSearchJob job,IReadOnlyList<BusinessSearchChunk> chunks)
 {
  if(!await BusinessSearchLeaseAsync(job))throw new OperationCanceledException("Search revision changed");
  var prepared=await One<bool>("SELECT EXISTS(SELECT 1 FROM business_search_chunks WHERE company_id=@CompanyId AND kind=@Kind AND entity_id=@EntityId AND revision=@Revision AND profile_id=@ProfileId)",job);
  if(!prepared){
   await Execute("DELETE FROM business_search_chunks WHERE company_id=@CompanyId AND kind=@Kind AND entity_id=@EntityId",job);
   foreach(var c in chunks)await Execute("INSERT INTO business_search_chunks(company_id,kind,entity_id,revision,ordinal,commercial,body,profile_id) VALUES(@CompanyId,@Kind,@EntityId,@Revision,@Ordinal,@Commercial,@Body,@ProfileId)",new{job.CompanyId,job.Kind,job.EntityId,job.Revision,job.ProfileId,c.Ordinal,c.Commercial,c.Body});
  }
  var next=await One<SearchSliceRow>("SELECT ordinal,body,commercial FROM business_search_chunks WHERE company_id=@CompanyId AND kind=@Kind AND entity_id=@EntityId AND revision=@Revision AND profile_id=@ProfileId AND embedding IS NULL ORDER BY ordinal LIMIT 1",job);
  return next is null?null:new(next.Ordinal,next.Body,next.Commercial,null);
 }
 sealed class SearchSliceRow{public int Ordinal{get;set;}public string Body{get;set;}="";public bool Commercial{get;set;}}
 Task<bool> BusinessSearchLeaseAsync(BusinessSearchJob job)=>One<bool>("SELECT true FROM business_search_jobs WHERE company_id=@CompanyId AND kind=@Kind AND entity_id=@EntityId AND revision=@Revision AND profile_id=@ProfileId AND lease=@Lease AND state='running' AND lease_until>now() FOR UPDATE",job);
 public async Task<bool> FinishBusinessSearchSliceAsync(BusinessSearchJob job,BusinessSearchChunk? chunk,string error)
 {
  if(!await BusinessSearchLeaseAsync(job))return false;
  if(chunk?.Vector is not null){KnowledgeVectors.Validate(chunk.Vector);await Execute("UPDATE business_search_chunks SET embedding=CAST(@vector AS vector) WHERE company_id=@CompanyId AND kind=@Kind AND entity_id=@EntityId AND revision=@Revision AND profile_id=@ProfileId AND ordinal=@Ordinal",new{job.CompanyId,job.Kind,job.EntityId,job.Revision,job.ProfileId,chunk.Ordinal,vector=VectorLiteral(chunk.Vector)});}
  var pending=await One<bool>("SELECT EXISTS(SELECT 1 FROM business_search_chunks WHERE company_id=@CompanyId AND kind=@Kind AND entity_id=@EntityId AND revision=@Revision AND profile_id=@ProfileId AND embedding IS NULL)",job);
  var state=error.Length>0?"failed":pending?"queued":"ready";
  await Execute("UPDATE business_search_jobs SET state=@state,error_code=@error,attempts=CASE WHEN @error='' THEN 0 ELSE attempts END,lease=NULL,lease_until=NULL,updated_at=clock_timestamp() WHERE company_id=@CompanyId AND kind=@Kind AND entity_id=@EntityId",new{job.CompanyId,job.Kind,job.EntityId,state,error});return true;
 }
 public async Task<IReadOnlyList<BusinessSearchSection>> BusinessSearchSourceAsync(BusinessSearchJob job)
 {
  if(job.Kind=="customer_activity")
  {
   var activity=await CustomerActivityAsync(job.CompanyId,job.EntityId);if(activity is null)return [];
   var channel=activity.Channel switch{"phone"=>"电话","wechat"=>"微信","visit"=>"拜访","email"=>"邮件",_=>"其他"};
   return [new(string.Join('\n',new[]{activity.CustomerCode,activity.CustomerName}.Where(x=>!string.IsNullOrWhiteSpace(x)))),new(string.Join('\n',new[]{activity.Title,channel,activity.ContactName,activity.Body,activity.NextStep}.Where(x=>!string.IsNullOrWhiteSpace(x))))];
  }
  if(job.Kind=="customer")
  {
   var c=await CustomerAsync(job.CompanyId,job.EntityId);if(c is null)return [];
   return [new(string.Join('\n',new[]{c.Code,c.Name,c.ShortName,c.CustomerType,c.PaymentTerms}.Concat(c.Addresses.Where(x=>x.Active).Select(x=>x.Line))))];
  }
  if(job.Kind=="product")
  {
   var p=await ProductAsync(job.CompanyId,job.EntityId,false);if(p is null)return [];
   var definitions=await ParameterDefinitionsAsync(job.CompanyId,p.CategoryId);var values=await ParameterValuesAsync(job.CompanyId,p.Id);var specs=await ProductSpecificationsAsync(job.CompanyId,p.Id,false);
   // Keep usage text separate from codes and SKU boilerplate so identifiers do not dilute its meaning.
   var sections=new List<BusinessSearchSection>{new(string.Join('\n',new[]{p.Code,p.Name,p.CategoryName}.Concat(p.Tags).Concat(p.Aliases)))};
   if(!string.IsNullOrWhiteSpace(p.Description))sections.Add(new(p.Name+"\n"+p.Description));
   var parameters=new List<string>();
   foreach(var d in definitions.Where(d=>d.Active)){var v=values.SingleOrDefault(v=>v.DefinitionId==d.Id);if(v is not null)parameters.Add(d.Label+" "+(v.TextValue??v.NumberValue?.ToString(CultureInfo.InvariantCulture)??v.BoolValue?.ToString())+" "+d.Unit);}
   if(parameters.Count>0)sections.Add(new(p.Name+"\n"+string.Join('\n',parameters)));
   foreach(var spec in specs.Where(s=>s.Active))sections.Add(new(p.Name+" "+spec.Code+" "+spec.Name+" "+string.Join(" ",spec.Values.Select(v=>v.Display))));
   return sections;
  }
  var document=job.Kind=="order"?await OrderAsync(job.CompanyId,job.EntityId):await QuoteAsync(job.CompanyId,job.EntityId);
  if(document is null)return [];
  var body=string.Join('\n',new[]{document.Title,document.Number,document.CustomerCode,document.CustomerName,document.CustomerPo,document.DeliveryInstructions}.Where(x=>!string.IsNullOrWhiteSpace(x))
   .Concat(document.Lines.Select(l=>l.ProductCode+" "+l.ProductName+" "+LineSpecification.Read(l.SpecificationJson).Name+" "+string.Join(" ",LineSpecification.Read(l.SpecificationJson).Values.Select(v=>v.Display)))));
  // Commercial terms can reveal amounts; their candidates require the same amount permission as the detail view.
  return [new(body),new((document.Terms??"")+"\n"+(document.DiscountReason??""),true)];
 }
}
