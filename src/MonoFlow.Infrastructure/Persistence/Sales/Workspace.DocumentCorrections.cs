using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public Task<IReadOnlyList<PersonOption>> ActiveStaffAsync(Guid company,Guid? id=null)=>Query<PersonOption>(
  "SELECT id,name,login,active FROM users WHERE company_id=@company AND active AND customer_id IS NULL AND (@id::uuid IS NULL OR id=@id) ORDER BY name,login",new{company,id});
 static (string Header,string Lines,string Parent) CorrectionTables(string kind)=>kind switch{
  "order"=>("orders","order_items","order_id"),"contract"=>("contracts","contract_version_items","version_id"),
  "shipment"=>("shipments","shipment_items","shipment_id"),"loan"=>("loans","loan_items","loan_id"),_=>throw new RuleViolation("纠正类型无效。")};
 public async Task LockDocumentCorrectionAsync(Guid company,string kind,Guid id)
 {
  var (table,_,_)=CorrectionTables(kind);await Execute($"SELECT id FROM {table} WHERE company_id=@company AND id=@id FOR UPDATE",new{company,id});
 }
 public Task<IReadOnlyList<DocumentCorrectionReference>> DocumentCorrectionRelatedAsync(Guid company,string kind,Guid id,Guid[] lines)=>kind switch{
  "order"=>Query<DocumentCorrectionReference>("""
   SELECT DISTINCT 'shipment' AS kind,s.id FROM shipments s JOIN shipment_items i ON i.company_id=s.company_id AND i.shipment_id=s.id
    WHERE s.company_id=@company AND i.order_id=@id AND (cardinality(@lines)=0 OR i.order_item_id=ANY(@lines))
   UNION SELECT DISTINCT 'contract',c.id FROM contracts c JOIN contract_versions v ON v.company_id=c.company_id AND v.contract_id=c.id AND v.revision=c.current_revision
    JOIN contract_version_items i ON i.company_id=v.company_id AND i.version_id=v.id
    WHERE c.company_id=@company AND c.order_id=@id AND (cardinality(@lines)=0 OR i.source_line_id=ANY(@lines))
   """,new{company,id,lines}),
  "loan"=>Query<DocumentCorrectionReference>("SELECT DISTINCT 'shipment' AS kind,s.id FROM shipments s JOIN shipment_items i ON i.company_id=s.company_id AND i.shipment_id=s.id WHERE s.company_id=@company AND s.loan_id=@id AND (cardinality(@lines)=0 OR i.loan_item_id=ANY(@lines))",new{company,id,lines}),
  _=>Task.FromResult<IReadOnlyList<DocumentCorrectionReference>>([])};
 public Task<bool> CanRemoveCorrectionLineAsync(Guid company,string kind,Guid document,Guid line)=>kind switch{
  "order"=>One<bool>("""
   SELECT NOT EXISTS(SELECT 1 FROM shipment_items WHERE company_id=@company AND order_id=@document AND order_item_id=@line)
    AND NOT EXISTS(SELECT 1 FROM service_completions WHERE company_id=@company AND order_id=@document AND order_item_id=@line)
    AND NOT EXISTS(SELECT 1 FROM order_quantity_terminations WHERE company_id=@company AND order_id=@document AND order_item_id=@line)
    AND NOT EXISTS(SELECT 1 FROM contract_version_items i JOIN contract_versions v ON v.company_id=i.company_id AND v.id=i.version_id JOIN contracts c ON c.company_id=v.company_id AND c.id=v.contract_id WHERE i.company_id=@company AND COALESCE(i.source_order_id,v.order_id)=@document AND i.source_line_id=@line AND v.revision<>c.current_revision)
   """,new{company,document,line}),
  "contract"=>Task.FromResult(true),
  "loan"=>One<bool>("SELECT NOT EXISTS(SELECT 1 FROM shipment_items WHERE company_id=@company AND loan_id=@document AND loan_item_id=@line) AND NOT EXISTS(SELECT 1 FROM loan_returns WHERE company_id=@company AND loan_id=@document AND loan_item_id=@line) AND NOT EXISTS(SELECT 1 FROM loan_item_serials WHERE company_id=@company AND loan_id=@document AND loan_item_id=@line)",new{company,document,line}),_=>Task.FromResult(false)};
 public async Task SaveDocumentCorrectionAsync(Actor a,DocumentCorrectionInput input,DocumentCorrectionPreview preview)
 {
  await Execute("SET CONSTRAINTS shipment_items_order_product_fk,shipment_items_loan_product_fk DEFERRED");
  foreach(var document in preview.Documents.OrderBy(d=>d.Kind=="order"?0:1)){
   if(document.Kind=="loan"){
    foreach(var row in document.Lines.Where(l=>l.Added))await Execute("INSERT INTO loan_items(id,company_id,loan_id,position,product_id,product_code,product_name,unit,quantity) VALUES(@Id,@company,@loan,@Position,@ProductId,@ProductCode,@ProductName,@Unit,@quantity)",new{row.Id,company=a.CompanyId,loan=document.Id,row.Position,row.After.ProductId,row.After.ProductCode,row.After.ProductName,row.After.Unit,quantity=row.CorrectedQuantity});
    continue;
   }
   var added=document.Lines.Where(l=>l.Added).Select(l=>l.Commercial!).ToArray();
   if(added.Length>0){
    await InsertLines(a.CompanyId,document.VersionId??document.Id,added,document.Kind=="order",document.Kind=="contract");
    if(document.Kind=="contract")await Execute("UPDATE contract_version_items i SET source_order_id=c.order_id FROM contracts c WHERE c.company_id=i.company_id AND c.id=@id AND i.company_id=@company AND i.version_id=@version AND i.id=ANY(@ids)",new{company=a.CompanyId,id=document.Id,version=document.VersionId,ids=added.Select(l=>l.Id).ToArray()});
   }
  }
  foreach(var document in preview.Documents){
   var (header,table,parent)=CorrectionTables(document.Kind);var parentId=document.VersionId??document.Id;var ids=document.Lines.Where(l=>!l.Added).Select(l=>l.Id).ToArray();
   // Persist the complete original rows, including commercial snapshots, before any update.
   var originals=await Query<string>($"SELECT to_jsonb(i)::text FROM {table} i WHERE company_id=@company AND {parent}=@parentId AND id=ANY(@ids) ORDER BY position",new{company=a.CompanyId,parentId,ids});
   Changed(await Execute($"UPDATE {header} SET version=version+1,updated_by=@actor,updated_at=now() WHERE company_id=@company AND id=@Id AND version=@Version",new{company=a.CompanyId,document.Id,document.Version,actor=a.Id}));
   if(document.Contact is {} contact)await SaveBusinessContactAsync("contract_versions",a.CompanyId,parentId,contact.After);
   if(document.ExternalNumber is {} number)
    Changed(await Execute("UPDATE contract_versions SET external_number=@After WHERE company_id=@company AND id=@parentId",new{company=a.CompanyId,parentId,number.After}));
   if(document.Owner is {} owner){
    Changed(await Execute("UPDATE contracts SET owner_id=@owner WHERE company_id=@company AND id=@id",new{company=a.CompanyId,id=document.Id,owner=owner.After.Id}));
    await Execute("DELETE FROM document_participants WHERE company_id=@company AND contract_id=@id AND user_id=@owner",new{company=a.CompanyId,id=document.Id,owner=owner.After.Id});
   }
   if(document.SigningParty is {} party){
    var selected=await SigningPartyAsync(a.CompanyId,party.After.Id!.Value);
    if(selected is not {Active:true}||selected.Version!=party.After.Version)throw new RuleViolation("签约主体资料已变化，请重新核对。","version_conflict");
    await SaveContractPartyAsync(a.CompanyId,parentId,selected.Id,selected.Profile);
   }
   if(document.Kind=="loan"&&document.CorrectedStatus is {} status)await Execute("UPDATE loans SET status=@status WHERE company_id=@company AND id=@Id",new{company=a.CompanyId,document.Id,status});
   if(document.CorrectedDate is {} date){
    var dateTable=document.Kind=="contract"?"contract_versions":header;var field=document.Kind=="order"?"order_date":document.Kind=="loan"?"loan_date":"document_date";
    Changed(await Execute($"UPDATE {dateTable} SET {field}=@date WHERE company_id=@company AND id=@id",new{company=a.CompanyId,id=parentId,date}));
   }
   foreach(var row in document.Lines.Where(l=>!l.Removed)){
    var l=row.After;var snapshot=document.Kind=="loan"?"":",brand=@Brand,manufacturer=@Manufacturer,parameter_snapshot=@ParameterSnapshot::jsonb,specification_json=@SpecificationJson::jsonb";
    if(document.Kind=="shipment")snapshot+=",specification_id=@SpecificationId";
    Changed(await Execute($"UPDATE {table} SET product_id=@ProductId,product_code=@ProductCode,product_name=@ProductName{snapshot} WHERE company_id=@company AND {parent}=@parentId AND id=@Id",new{company=a.CompanyId,parentId,row.Id,l.ProductId,l.ProductCode,l.ProductName,l.Brand,l.Manufacturer,l.ParameterSnapshot,l.SpecificationJson,SpecificationId=LineSpecification.Read(l.SpecificationJson).SpecificationId}));
    if(row.CorrectedQuantity is {} quantity)Changed(await Execute($"UPDATE {table} SET quantity=@quantity WHERE company_id=@company AND {parent}=@parentId AND id=@Id",new{company=a.CompanyId,parentId,row.Id,quantity}));
    if(row.Description is {} description)Changed(await Execute($"UPDATE {table} SET description=@description WHERE company_id=@company AND {parent}=@parentId AND id=@Id",new{company=a.CompanyId,parentId,row.Id,description}));
    if(row.GroupName is {} groupName)Changed(await Execute($"UPDATE {table} SET group_name=@groupName WHERE company_id=@company AND {parent}=@parentId AND id=@Id",new{company=a.CompanyId,parentId,row.Id,groupName}));
    if(row.Commercial is {} money){
     Changed(await Execute($"UPDATE {table} SET quantity=@Quantity,price_source=@PriceSource,unit_price=@UnitPrice,gross_unit_price=@GrossUnitPrice,discount_percent=@DiscountPercent,tax_rate=@TaxRate,original_net=@OriginalNet,original_tax=@OriginalTax,original_gross=@OriginalGross,allocated_discount=@AllocatedDiscount,net=@Net,tax=@Tax,gross=@Gross WHERE company_id=@company AND {parent}=@parentId AND id=@Id",new{company=a.CompanyId,parentId,row.Id,money.Quantity,money.PriceSource,money.UnitPrice,money.GrossUnitPrice,money.DiscountPercent,money.TaxRate,money.OriginalNet,money.OriginalTax,money.OriginalGross,money.AllocatedDiscount,money.Net,money.Tax,money.Gross}));
    }
   }
   if(document.Kind=="order"&&document.Totals is {} totals)await Execute("UPDATE orders SET original_gross=@OriginalGross,net=@Net,tax=@Tax,gross=@Gross WHERE company_id=@company AND id=@Id",new{company=a.CompanyId,document.Id,totals.OriginalGross,totals.Net,totals.Tax,totals.Gross});
   if(document.Kind=="contract"&&document.Amount is {} amount){
    await Execute("UPDATE contract_versions SET amount=@amount WHERE company_id=@company AND id=@id",new{company=a.CompanyId,id=parentId,amount});
    if(document.InvalidatesSettlement)await InvalidateSettlement(a.CompanyId,document.Id);
    if(document.Payments is {} payments)await ContractPayments(new Contract{CompanyId=a.CompanyId,VersionId=parentId,Payments=payments.ToList()});
   }
   await Audit(a,document.Kind+".correction",document.Id,JsonSerializer.Serialize(new{input.Reason,input.Basis,origin=new{input.Kind,input.Id},version=document.Version+1,versionId=document.VersionId,before=originals.Select(s=>JsonSerializer.Deserialize<JsonElement>(s)),status=new{before=document.Status,after=document.CorrectedStatus??document.Status},date=new{before=document.Date,after=document.CorrectedDate??document.Date},document.Owner,document.SigningParty,document.ExternalNumber,document.Contact,document.BeforeTotals,document.Totals,document.BeforeAmount,document.Amount,document.BeforePayments,document.Payments,changes=document.Lines,related=preview.Documents.Select(d=>new{d.Kind,d.Id,d.Number,d.Version})}));
   await Event(a,document.Kind+".save",document.Id,document.Kind=="order"?document.Id:null);
  }
  foreach(var document in preview.Documents.OrderBy(d=>d.Kind=="order"?1:0)){
   var (_,table,parent)=CorrectionTables(document.Kind);
   foreach(var row in document.Lines.Where(l=>l.Removed))Changed(await Execute($"DELETE FROM {table} WHERE company_id=@company AND {parent}=@parentId AND id=@Id",new{company=a.CompanyId,parentId=document.VersionId??document.Id,row.Id}));
  }
 }
}
