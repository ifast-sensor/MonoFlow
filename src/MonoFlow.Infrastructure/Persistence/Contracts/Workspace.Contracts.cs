using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public Task<bool> HasContractArchiveFileAsync(Guid company,Guid customer,string sha256)=>One<bool>("SELECT EXISTS(SELECT 1 FROM contracts c JOIN document_attachments_read f ON f.company_id=c.company_id AND f.contract_id=c.id WHERE c.company_id=@company AND c.customer_id=@customer AND f.sha256=@sha256 AND f.removed_at IS NULL)",new{company,customer,sha256});
 public async Task SaveContractArchiveAsync(Actor a,ContractArchiveInput input,Customer customer)
 {
  var number=await Number(a,input.Id,"CT",input.Date);var versionId=Guid.NewGuid();var ownerId=input.OwnerId??a.Id;
  await Execute("INSERT INTO contracts(id,company_id,order_id,customer_id,owner_id,number,numbering_date,customer_name,order_number,business_kind,created_by,updated_by,receipts_verified) VALUES(@Id,@CompanyId,NULL,@customer,@ownerId,@number,@Date,@name,'',@BusinessKind,@actor,@actor,false)",new{input.Id,a.CompanyId,customer=customer.Id,ownerId,actor=a.Id,number,input.Date,input.BusinessKind,name=customer.Name});
  await Execute("INSERT INTO contract_versions(id,company_id,contract_id,order_id,revision,source_order_version,document_date,title,external_number,status,amount,terms,effective_from,effective_to,counterparty_signer,counterparty_signer_title,archived_at) VALUES(@versionId,@CompanyId,@Id,NULL,1,0,@Date,@Title,@ExternalNumber,'archived',@Amount,@Note,@EffectiveFrom,@EffectiveTo,@CounterpartySigner,@CounterpartySignerTitle,now())",new{versionId,a.CompanyId,input.Id,input.Date,input.Title,input.ExternalNumber,input.Amount,input.Note,input.EffectiveFrom,input.EffectiveTo,input.CounterpartySigner,input.CounterpartySignerTitle});
  var handler=await HandlerSnapshotAsync(a.CompanyId,ownerId);
  await Execute("UPDATE contract_versions SET handler_name=@Name,handler_phone=@Phone,handler_email=@Email WHERE company_id=@CompanyId AND id=@versionId",new{a.CompanyId,versionId,Name=handler.Item1,Phone=handler.Item2,Email=handler.Item3});
  await Audit(a,"contract.archive_import",input.Id,"历史合同归档；未生成订单、批准或签署事实。");
 }
 public Task<OrderContractLink?> MainContractLinkAsync(Actor a,Guid order)
 {
  var draft=ResourceAuthorization.For("contract",new(a.CompanyId,a.Id)).Can(a,"contract.write","contract.amount.read");
  // Only visible contracts supply link metadata. Even a hidden contract occupies the main-contract slot.
  return One<OrderContractLink>($"""
   SELECT c.id,c.number,v.status,(@draft AND o.status IN ('draft','confirmed') AND {AccessSql(a,"order.amount.read","o",true)}
     AND NOT EXISTS(SELECT 1 FROM contracts existing WHERE existing.company_id=o.company_id AND existing.order_id=o.id)) AS CanDraft
   FROM orders o LEFT JOIN contracts c ON c.company_id=o.company_id AND c.order_id=o.id AND {AccessSql(a,"contract.view","c")}
   LEFT JOIN contract_versions v ON v.company_id=c.company_id AND v.contract_id=c.id AND v.revision=c.current_revision
   WHERE o.deleted_at IS NULL AND o.company_id=@CompanyId AND o.id=@order AND {AccessSql(a,"order.view","o",true)}
   """,new{a.Id,a.CompanyId,order,draft});
 }
 public Task<SourceOrderLink?> SourceOrderLinkAsync(Actor a,Guid order)=>One<SourceOrderLink>($"""
  SELECT o.id,o.number,o.status FROM orders o WHERE o.deleted_at IS NULL AND o.company_id=@CompanyId AND o.id=@order AND {AccessSql(a,"order.view","o",true)}
  """,new{a.Id,a.CompanyId,order});
 public Task<bool> HasContractAsync(Guid company,Guid order)=>One<bool>("SELECT EXISTS(SELECT 1 FROM contracts WHERE company_id=@company AND order_id=@order)",new{company,order});
 private static string ContractSelect(string allowed)=>$"c.id,c.independent_draft,c.business_kind,c.company_id,c.owner_id,c.order_id,c.customer_id,c.number,c.version,u.name AS owner_name,c.order_number,c.customer_name,v.id AS version_id,v.revision,v.status,v.title,v.external_number,v.contact_id,v.contact_name,v.contact_phone,v.contact_email,v.handler_name,v.handler_phone,v.handler_email,v.counterparty_signer,v.counterparty_signer_title,v.signing_party_id,coalesce(v.signing_party_snapshot->>'Name','') AS signing_party_name,v.body_output_id,(SELECT snapshot_json::jsonb->'Fields'->>'contract.title' FROM document_outputs output WHERE output.company_id=c.company_id AND output.id=v.body_output_id) AS body_title,v.approved_body_file_id,v.approved_body_pdf_file_id,CASE WHEN {allowed} THEN v.signing_party_snapshot::text END AS signing_party_json,v.document_date AS date,v.effective_from,v.effective_to,v.signed_date,v.signed_file_id,v.source_order_version,v.draft_order_source,o.status AS order_status,v.cancelled_at,CASE WHEN {allowed} THEN v.billing_snapshot::text END AS billing_json,{Financial("v",["amount","terms","cancel_reason","amount_reason"],allowed)}";
 private const string ContractFrom="FROM contracts c JOIN contract_versions v ON v.company_id=c.company_id AND v.contract_id=c.id LEFT JOIN orders o ON o.deleted_at IS NULL AND o.company_id=c.company_id AND o.id=c.order_id JOIN users u ON u.id=c.owner_id";
 public async Task<Contract?> ContractAsync(Guid company,Guid id,int? revision=null,bool amounts=true)
 {
  var d=await One<Contract>($"SELECT {ContractSelect("@amounts")} {ContractFrom} WHERE c.company_id=@company AND c.id=@id AND v.revision=coalesce(@revision,c.current_revision)",new{company,id,revision,amounts});if(d is null)return null;
  d.BusinessUsers=await BusinessUsersAsync(company,"contract",id);
  d.Lines=(await Query<SalesLine>($"SELECT id,product_id,source_line_id,position,product_code,product_name,brand,manufacturer,kind,description,group_name,unit,parameter_snapshot::text,specification_json::text,quantity,delivery_date,{Financial("i",LineMoneyColumns,"@amounts")} FROM contract_version_items i WHERE company_id=@company AND version_id=@VersionId ORDER BY position",new{company,d.VersionId,amounts})).ToList();
  if(amounts && d.DraftOrderSource && d.OrderId is Guid order && (d.Status=="draft" || d.Status=="approved" && d.OrderStatus=="draft"))
   d.OrderLinesChanged=await ContractOrderLinesChangedAsync(company,order,d.VersionId);
  if(amounts)d.Payments=(await Query<PaymentMilestone>("SELECT position,label,trigger,due_date,amount,percentage FROM contract_payments WHERE company_id=@company AND version_id=@VersionId ORDER BY position",new{company,d.VersionId})).ToList();return d;
 }
 private Task<bool> ContractOrderLinesChangedAsync(Guid company,Guid order,Guid version)
 {
   // Compare commercial values, not document versions, fulfillment counts or internal notes.
   const string fields="id,position,product_id,product_code,product_name,kind,description,group_name,brand,manufacturer,unit,parameter_snapshot,specification_json,quantity,delivery_date,unit_price,gross_unit_price,discount_percent,tax_rate,allocated_discount,net,tax,gross";
   return One<bool>($"""
    WITH current_lines AS (SELECT {fields} FROM order_items WHERE company_id=@company AND order_id=@order),
         saved_lines AS (SELECT {fields} FROM contract_version_items WHERE company_id=@company AND version_id=@version)
    SELECT EXISTS((TABLE current_lines EXCEPT TABLE saved_lines) UNION ALL (TABLE saved_lines EXCEPT TABLE current_lines))
    """,new{company,order,version});
 }
 public async Task<bool> ApprovedContractLinesChangedAsync(Guid company,Guid order)
 {
  // A pending revision does not replace the last approved agreement.
  var version=await One<Guid?>("""
   SELECT approved.id FROM contracts c
   JOIN contract_versions current ON current.company_id=c.company_id AND current.contract_id=c.id AND current.revision=c.current_revision
   JOIN contract_versions approved ON approved.company_id=c.company_id AND approved.contract_id=c.id
   WHERE c.company_id=@company AND c.order_id=@order AND current.status<>'cancelled' AND approved.status='approved' AND approved.draft_order_source
   ORDER BY approved.revision DESC LIMIT 1
   """,new{company,order});
  return version is Guid id && await ContractOrderLinesChangedAsync(company,order,id);
 }
 public async Task<PageResult<Contract>> ContractPageAsync(Actor a,BusinessListQuery q)
 {
  var scope=ReceiptAccess(a,q.ReceiptAudience,"c");
  // 发票号码会泄露金额资料的关联关系，匹配前也要对全体查看人校验合同及金额范围。
  var invoiceMatch=$" OR EXISTS(SELECT 1 FROM contract_invoices i WHERE i.company_id=c.company_id AND i.contract_id=c.id AND i.invoice_number<>'' AND i.invoice_number ILIKE @pattern ESCAPE '!' AND {scope})";
  var page=await PageAsync<Contract>(ContractSelect(AccessSql(a,"contract.amount.read","c")),ContractFrom,"c.company_id=@CompanyId AND v.revision=c.current_revision AND "+AccessSql(a,"contract.view","c")+ReceiptFilter(q.CollectionStatus,scope,false)+InvoiceFilter(q.InvoiceStatus,scope)+" AND (@CustomerId::uuid IS NULL OR c.customer_id=@CustomerId) AND (@BusinessKind='all' OR c.business_kind=@BusinessKind) AND (@OrderId::uuid IS NULL OR c.order_id=@OrderId) AND (@ExternalNumber='' OR v.external_number=@ExternalNumber) AND (@FileSha256='' OR ("+AccessSql(a,"contract.attachment.read","c")+" AND EXISTS(SELECT 1 FROM document_attachments_read f WHERE f.company_id=c.company_id AND f.contract_id=c.id AND f.removed_at IS NULL AND f.sha256=@FileSha256))) AND (@Status='all' OR v.status=@Status) AND (@Search='' OR c.number ILIKE @pattern ESCAPE '!' OR c.order_number ILIKE @pattern ESCAPE '!' OR c.customer_name ILIKE @pattern ESCAPE '!' OR v.external_number ILIKE @pattern ESCAPE '!' OR v.title ILIKE @pattern ESCAPE '!'"+invoiceMatch+")",(q.ActiveFirst?"CASE WHEN v.status='approved' THEN 0 WHEN v.status='draft' THEN 1 WHEN v.status='signed' THEN 2 ELSE 3 END,":"")+"c.updated_at DESC,c.id",new{a.CompanyId,a.Id,q.CustomerId,q.BusinessKind,q.OrderId,q.Status,q.Search,q.ExternalNumber,q.FileSha256,receiptDate=BusinessDate.Today,pattern=Pattern(q.Search)},q);
  if(page.Items.Count==0)return page;
  var ids=page.Items.Select(c=>c.Id).ToArray();
  if(q.ReceiptAudience is {Count:>0}){
   var participants=await BusinessUsersAsync(a.CompanyId,"contract",ids);
   foreach(var item in page.Items)item.BusinessUsers=participants[item.Id].ToHashSet();
  }
  if(a.Has("contract.amount.read")){
   var balances=await Query<ContractBalance>($"SELECT c.id contract_id,b.*,c.settlement_review_required,v.status='archived' AS archived FROM contracts c CROSS JOIN LATERAL contract_receivable(c.company_id,c.id,@today) b JOIN contract_versions v ON v.company_id=c.company_id AND v.contract_id=c.id AND v.revision=b.revision WHERE c.company_id=@CompanyId AND c.id=ANY(@ids) AND {scope}",new{a.CompanyId,ids,today=BusinessDate.Today});
   var invoices=(await Query<InvoiceBalance>($"SELECT c.id contract_id,i.* FROM contracts c CROSS JOIN LATERAL contract_invoicing(c.company_id,c.id) i WHERE c.company_id=@CompanyId AND c.id=ANY(@ids) AND {scope}",new{a.CompanyId,ids})).ToDictionary(i=>i.ContractId);
   foreach(var item in page.Items)item.Invoices=invoices.GetValueOrDefault(item.Id);
   var lookup=balances.ToDictionary(b=>b.ContractId);
   foreach(var item in page.Items)item.Balance=lookup.GetValueOrDefault(item.Id);
  }
  return page;
 }
 public Task<IReadOnlyList<ContractRevision>> ContractRevisionsAsync(Guid company,Guid id)=>Query<ContractRevision>("SELECT id,revision,status,signed_date FROM contract_versions WHERE company_id=@company AND contract_id=@id ORDER BY revision DESC",new{company,id});
 private Task InsertContractVersion(Contract d)=>Execute("INSERT INTO contract_versions(id,company_id,contract_id,order_id,independent_draft,revision,source_order_version,draft_order_source,document_date,title,external_number,amount,effective_from,effective_to,terms,contact_id,contact_name,contact_phone,contact_email,handler_name,handler_phone,handler_email,counterparty_signer,counterparty_signer_title) VALUES(@VersionId,@CompanyId,@Id,@OrderId,@IndependentDraft,@Revision,@SourceOrderVersion,@DraftOrderSource,@Date,@Title,@ExternalNumber,@Amount,@EffectiveFrom,@EffectiveTo,@Terms,@ContactId,@ContactName,@ContactPhone,@ContactEmail,@HandlerName,@HandlerPhone,@HandlerEmail,@CounterpartySigner,@CounterpartySignerTitle)",d);
 private async Task ContractPayments(Contract d)
 {
  await Execute("DELETE FROM contract_payments WHERE company_id=@CompanyId AND version_id=@VersionId",d);var pos=0;
  foreach(var x in d.Payments)await Execute("INSERT INTO contract_payments(company_id,version_id,position,label,trigger,due_date,amount,percentage) VALUES(@CompanyId,@VersionId,@pos,@Label,@Trigger,@DueDate,@Amount,@Percentage)",new{d.CompanyId,d.VersionId,pos=++pos,x.Label,x.Trigger,x.DueDate,x.Amount,x.Percentage});
 }
 private async Task BumpContract(Actor a,Contract d)=>Changed(await Execute("UPDATE contracts SET version=version+1,updated_by=@by,updated_at=now() WHERE company_id=@CompanyId AND id=@Id AND version=@Version",new{d.CompanyId,d.Id,d.Version,by=a.Id}));
 public async Task CorrectContractMetadataAsync(Actor a,Contract c,string title,ContactSnapshot contact)
 {
  await BumpContract(a,c);
  if(title!=c.Title){await Execute("UPDATE contract_versions SET title=@title WHERE company_id=@CompanyId AND id=@VersionId",new{a.CompanyId,c.VersionId,title});await Audit(a,"contract.title",c.Id,System.Text.Json.JsonSerializer.Serialize(new{before=c.Title,after=title,revision=c.Revision,version=c.Version+1}));}
  await SaveBusinessContactAsync("contract_versions",a.CompanyId,c.VersionId,contact);
  if(contact!=c.BusinessContact)await Audit(a,"contract.contact",c.Id,System.Text.Json.JsonSerializer.Serialize(new{before=c.BusinessContact,after=contact,revision=c.Revision,version=c.Version+1}));
  await Event(a,title!=c.Title?"contract.title":"contract.contact",c.Id,c.OrderId);
 }
 public async Task SaveContractAsync(Actor a,ContractDraft input,SalesDocument order,Contract? previous)
 {
  var d=new Contract{OwnerId=previous?.OwnerId??input.OwnerId??order.OwnerId,Id=input.Id,CompanyId=a.CompanyId,OrderId=order.Id,DraftOrderSource=order.Status=="draft",VersionId=previous?.VersionId??Guid.NewGuid(),Revision=previous?.Revision??1,SourceOrderVersion=previous?.SourceOrderVersion??order.Version,Date=input.Date,CounterpartySigner=input.CounterpartySigner,CounterpartySignerTitle=input.CounterpartySignerTitle,Title=input.Title,ExternalNumber=input.ExternalNumber,Terms=input.Terms,Amount=input.Amount??previous?.Amount??order.Gross,AmountReason=input.AmountReason,EffectiveFrom=input.EffectiveFrom,EffectiveTo=input.EffectiveTo,Payments=input.Payments};
  (d.HandlerName,d.HandlerPhone,d.HandlerEmail)=await HandlerSnapshotAsync(a.CompanyId,d.OwnerId);
  if(previous is null){var number=await Number(a,input.Id,"CT",input.Date);await Execute("INSERT INTO contracts(id,company_id,order_id,customer_id,owner_id,number,numbering_date,customer_name,order_number,business_kind,created_by,updated_by) VALUES(@Id,@company,@OrderId,@customer,@ownerId,@number,@date,@customerName,@orderNumber,'sale',@by,@by)",new{input.Id,company=a.CompanyId,input.OrderId,customer=order.CustomerId,ownerId=d.OwnerId,by=a.Id,number,date=input.Date,customerName=order.CustomerName,orderNumber=order.Number});await InsertContractVersion(d);
  }else{await BumpContract(a,previous);await Execute("UPDATE contract_versions SET amount=@Amount,amount_reason=@AmountReason,counterparty_signer=@CounterpartySigner,counterparty_signer_title=@CounterpartySignerTitle,title=@Title,external_number=@ExternalNumber,terms=@Terms,handler_name=@HandlerName,handler_phone=@HandlerPhone,handler_email=@HandlerEmail,body_output_id=NULL,effective_from=@EffectiveFrom,effective_to=@EffectiveTo WHERE company_id=@CompanyId AND id=@VersionId",d);}
  if(previous is null || input.ReviewedOrderVersion.HasValue)
  {
   if(previous is not null)
   {
    await Execute("DELETE FROM contract_version_items WHERE company_id=@CompanyId AND version_id=@VersionId",d);
    await Execute("UPDATE contract_versions SET source_order_version=@version WHERE company_id=@company AND id=@id",new{version=order.Version,company=a.CompanyId,id=d.VersionId});
   }
   // Draft order lines can be replaced. Preserve their original IDs as evidence without pinning mutable rows.
   var select=string.Join(',',LineColumns.Split(',').Select(c=>c=="source_line_id"?"i.id":"i."+c));await Execute($"INSERT INTO contract_version_items(version_id,{LineColumns},source_order_id) SELECT @VersionId,{select},CASE WHEN @draftOrder THEN NULL ELSE @OrderId END FROM order_items i WHERE company_id=@CompanyId AND order_id=@OrderId",new{d.CompanyId,d.VersionId,d.OrderId,draftOrder=order.Status=="draft"});
  }
  await Execute("UPDATE contract_versions SET amount_reason=@AmountReason WHERE company_id=@CompanyId AND id=@VersionId",d);await SaveBillingAsync("contract_versions",a.CompanyId,d.VersionId,input.Billing??previous?.Billing??order.Billing);await ContractPayments(d);await Event(a,"contract.save",input.Id,order.Id);await Audit(a,"contract.save",input.Id,$"R{d.Revision}；订单 {order.Number}；版本 {input.Version+1}");
 }
 public async Task SaveRentalContractAsync(Actor a,ContractDraft input,Customer customer,IReadOnlyList<SalesLine> lines,Contract? previous)
 {
  var d=new Contract{OwnerId=previous?.OwnerId??input.OwnerId??a.Id,IndependentDraft=true,Id=input.Id,CompanyId=a.CompanyId,VersionId=previous?.VersionId??Guid.NewGuid(),Revision=previous?.Revision??1,Date=input.Date,Title=input.Title,ExternalNumber=input.ExternalNumber,Amount=input.Amount,Terms=input.Terms,EffectiveFrom=input.EffectiveFrom,EffectiveTo=input.EffectiveTo,CounterpartySigner=input.CounterpartySigner,CounterpartySignerTitle=input.CounterpartySignerTitle,Payments=input.Payments};
  (d.HandlerName,d.HandlerPhone,d.HandlerEmail)=await HandlerSnapshotAsync(a.CompanyId,d.OwnerId);
  if(previous is null)
  {
   var number=await Number(a,input.Id,"CT",input.Date);
   await Execute("INSERT INTO contracts(id,company_id,customer_id,owner_id,number,numbering_date,customer_name,order_number,business_kind,independent_draft,created_by,updated_by) VALUES(@Id,@CompanyId,@customer,@ownerId,@number,@Date,@name,'','rental',true,@by,@by)",new{input.Id,a.CompanyId,customer=customer.Id,ownerId=d.OwnerId,by=a.Id,number,input.Date,name=customer.Name});
   await InsertContractVersion(d);
  }
  else
  {
   await BumpContract(a,previous);
   await Execute("UPDATE contract_versions SET amount=@Amount,title=@Title,external_number=@ExternalNumber,terms=@Terms,effective_from=@EffectiveFrom,effective_to=@EffectiveTo,counterparty_signer=@CounterpartySigner,counterparty_signer_title=@CounterpartySignerTitle,body_output_id=NULL WHERE company_id=@CompanyId AND id=@VersionId",d);
   await Execute("DELETE FROM contract_version_items WHERE company_id=@CompanyId AND version_id=@VersionId",d);
  }
  await InsertLines(a.CompanyId,d.VersionId,lines,false,true);
  await SaveBillingAsync("contract_versions",a.CompanyId,d.VersionId,input.Billing??previous?.Billing??BillingSnapshot.Resolve(customer,null,null));
  await ContractPayments(d);await Audit(a,"contract.save",input.Id,$"独立租赁拟稿 R{d.Revision}；{lines.Count} 行；版本 {input.Version+1}");await Event(a,"contract.save",input.Id,null);
 }
 public async Task ContractActionAsync(Actor a,Contract d,string action,ContractAction cmd)
 {
  await BumpContract(a,d);
  if(action=="revise")
  {
   var old=d.VersionId;d.DraftOrderSource=d.OrderStatus=="draft";d.VersionId=Guid.NewGuid();d.Revision++;d.Date=BusinessDate.Today;await Execute("UPDATE contracts SET current_revision=@Revision WHERE company_id=@CompanyId AND id=@Id",d);(d.HandlerName,d.HandlerPhone,d.HandlerEmail)=await HandlerSnapshotAsync(d.CompanyId,d.OwnerId);await InsertContractVersion(d);await SaveContractPartyAsync(a.CompanyId,d.VersionId,d.SigningPartyId,d.SigningParty);await Execute("UPDATE contract_versions SET amount_reason=@AmountReason WHERE company_id=@CompanyId AND id=@VersionId",d);
   await Execute($"INSERT INTO contract_version_items(version_id,{LineColumns},source_order_id) SELECT @VersionId,{LineColumns},source_order_id FROM contract_version_items WHERE company_id=@CompanyId AND version_id=@old",new{d.VersionId,d.CompanyId,old});await SaveBillingAsync("contract_versions",a.CompanyId,d.VersionId,d.Billing);await ContractPayments(d);
  }
  else
  {
   var change=action switch{"approve"=>"status='approved',approved_by=@by,approved_at=now(),approved_body_file_id=@FileId,approved_body_pdf_file_id=@BodyPdf,body_output_id=CASE WHEN @FileId::uuid IS NULL THEN body_output_id ELSE NULL END","sign"=>"status='signed',signed_by=@by,signed_date=@SignedDate,signed_file_id=@FileId","archive"=>"status='archived',archived_at=now()",_=>throw new RuleViolation("未知操作。")};
   Changed(await Execute($"UPDATE contract_versions SET {change} WHERE company_id=@CompanyId AND id=@VersionId",new{d.CompanyId,d.VersionId,by=a.Id,cmd.SignedDate,cmd.FileId,BodyPdf=cmd.BodyPdfFileId}));
  }
  if(action is "archive" or "sign")await Execute("UPDATE contracts SET settlement_review_required=false,settled_by=CASE WHEN @settled THEN @actor END,settled_at=CASE WHEN @settled THEN now() END WHERE company_id=@CompanyId AND id=@Id",new{d.CompanyId,d.Id,settled=action=="archive",actor=a.Id});
  await Audit(a,"contract."+action,d.Id,$"R{d.Revision}；版本 {d.Version+1}"+(action=="archive"?"；已核实回款全部结清":""));await Event(a,"contract."+action,d.Id,d.OrderId);
 }
 public Task<IReadOnlyList<ContractFile>> ContractFilesAsync(Guid company,Guid contract,Guid version)=>Query<ContractFile>("SELECT id,contract_id,version_id,name,content_type,sha256,size,created_at FROM document_attachments_read WHERE company_id=@company AND contract_id=@contract AND version_id=@version AND removed_at IS NULL AND NOT EXISTS(SELECT 1 FROM attachment_replacements ar WHERE ar.company_id=document_attachments_read.company_id AND ar.old_attachment_id=document_attachments_read.id) ORDER BY created_at,id",new{company,contract,version});
 public Task<ContractFile?> ContractFileAsync(Guid company,Guid id,bool data)=>ReadFile(One<ContractFile>($"SELECT id,file_id,contract_id,version_id,name,content_type,sha256,size,created_at FROM document_attachments_read WHERE company_id=@company AND id=@id AND contract_id IS NOT NULL AND removed_at IS NULL",new{company,id}),data);
 public Task<ContractApprovedBody?> ContractApprovedBodyFileAsync(Guid company,Guid fileId)=>One<ContractApprovedBody>("SELECT id AS file_id,name,content_type FROM stored_files WHERE company_id=@company AND id=@id",new{company,id=fileId});
}
