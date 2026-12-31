using MonoFlow.Domain;
using MonoFlow.Application;
using System.Text.Json;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 private const string AttachmentColumns="f.id,f.file_id,f.contract_id,f.version_id,f.shipment_id,f.quotation_id,f.quotation_version_id,f.order_id,f.name,f.category,f.description,f.contains_prices,f.content_type,f.sha256,f.size,f.created_at,u.name AS created_by_name,f.removed_at,f.removal_reason,ru.name AS removed_by_name,ar.new_attachment_id AS replaced_by_id,ar.new_name AS replacement_name,ar.replaced_at,ar.reason AS replacement_reason,replacement_user.name AS replaced_by_name,(SELECT r.new_name FROM attachment_replacements r WHERE r.company_id=f.company_id AND r.old_attachment_id=f.id) AS replacement_name,(SELECT r.replaced_at FROM attachment_replacements r WHERE r.company_id=f.company_id AND r.old_attachment_id=f.id) AS replaced_at,(SELECT r.reason FROM attachment_replacements r WHERE r.company_id=f.company_id AND r.old_attachment_id=f.id) AS replacement_reason,(EXISTS(SELECT 1 FROM contract_versions v WHERE v.company_id=f.company_id AND (v.signed_file_id=f.id OR v.approved_body_file_id=f.id OR (v.id=f.version_id AND btrim(v.terms)='' AND v.status IN ('approved','signed','archived') AND f.category IN ('合同正文','签署件') AND f.created_at<=v.approved_at AND NOT EXISTS(SELECT 1 FROM attachment_replacements ar WHERE ar.company_id=f.company_id AND ar.old_attachment_id=f.id)))) OR EXISTS(SELECT 1 FROM shipment_receipt_files rf WHERE rf.company_id=f.company_id AND rf.file_id=f.id) OR EXISTS(SELECT 1 FROM contract_invoices ci WHERE ci.company_id=f.company_id AND ci.attachment_id=f.id) OR EXISTS(SELECT 1 FROM contract_receipts cr WHERE cr.company_id=f.company_id AND cr.attachment_id=f.id) OR EXISTS(SELECT 1 FROM contract_termination_evidence te WHERE te.company_id=f.company_id AND te.file_id=f.id) OR (EXISTS(SELECT 1 FROM attachment_replacements ar WHERE ar.company_id=f.company_id AND ar.new_attachment_id=f.id) AND NOT EXISTS(SELECT 1 FROM attachment_replacements ar WHERE ar.company_id=f.company_id AND ar.old_attachment_id=f.id))) AS evidence";
 private const string AttachmentFrom="FROM document_attachments_read f JOIN users u ON u.id=f.created_by LEFT JOIN users ru ON ru.id=f.removed_by LEFT JOIN attachment_replacements ar ON ar.company_id=f.company_id AND ar.old_attachment_id=f.id LEFT JOIN users replacement_user ON replacement_user.id=ar.replaced_by";
 public Task<IReadOnlyList<DocumentAttachment>> AttachmentsAsync(Guid company,AttachmentTarget target,bool amounts)=>Query<DocumentAttachment>($"SELECT {AttachmentColumns} {AttachmentFrom} WHERE f.company_id=@company AND ((@Kind='contract' AND f.contract_id=@Id AND f.version_id=@VersionId) OR (@Kind='shipment' AND f.shipment_id=@Id) OR (@Kind='quotation' AND f.quotation_id=@Id AND f.quotation_version_id=@VersionId) OR (@Kind='order' AND f.order_id=@Id)) AND (@amounts OR NOT f.contains_prices) ORDER BY f.created_at DESC,f.id",new{company,target.Kind,target.Id,target.VersionId,amounts});
 public Task<DocumentAttachment?> AttachmentAsync(Guid company,Guid id,bool data=false)=>ReadFile(One<DocumentAttachment>($"SELECT {AttachmentColumns} {AttachmentFrom} WHERE f.company_id=@company AND f.id=@id",new{company,id}),data);
 public Task BumpAttachmentOwnerAsync(Actor a,AttachmentTarget target,long version)=>target.Kind switch
 {
  "contract"=>BumpContract(a,new(){CompanyId=a.CompanyId,Id=target.Id,Version=version}),
  "quotation"=>BumpQuote(a,new(){CompanyId=a.CompanyId,Id=target.Id,Version=version}),
  "order"=>BumpOrderVersionAsync(a,target.Id,version),
  _=>BumpShipment(a,new(){CompanyId=a.CompanyId,Id=target.Id,Version=version})
 };
 private async Task BumpOrderVersionAsync(Actor a,Guid id,long version)=>Changed(await Execute("UPDATE orders SET version=version+1,updated_by=@by,updated_at=now() WHERE company_id=@company AND id=@id AND version=@version",new{company=a.CompanyId,by=a.Id,id,version}));
 private Task BumpShipment(Actor a,Shipment s)=>ExecuteAndCheckShipment(a,s);
 private async Task ExecuteAndCheckShipment(Actor a,Shipment s)=>Changed(await Execute("UPDATE shipments SET version=version+1,updated_by=@by,updated_at=now() WHERE company_id=@CompanyId AND id=@Id AND version=@Version",new{s.CompanyId,s.Id,s.Version,by=a.Id}));
 public async Task<Guid> AddAttachmentAsync(Actor a,AttachmentTarget target,long version,DocumentAttachment f,Guid? stagedFileId=null)
 {
  await BumpAttachmentOwnerAsync(a,target,version);
  var fileId=stagedFileId??await fileService.UploadAsync(a,f.Name,f.ContentType,f.Data,f.Sha256);
  await InsertAttachmentAsync(a,target,f,fileId);
  await Audit(a,target.Kind+".attachment.upload",target.Id,System.Text.Json.JsonSerializer.Serialize(new{file=f.Id,contentRecorded=true}));return f.Id;
 }
 private Task InsertAttachmentAsync(Actor a,AttachmentTarget target,DocumentAttachment f,Guid fileId)=>Execute("INSERT INTO document_attachments(id,company_id,contract_id,version_id,shipment_id,quotation_id,quotation_version_id,order_id,file_id,category,description,contains_prices,created_by) VALUES(@Id,@company,@contract,@versionId,@shipment,@quotation,@quotationVersion,@order,@fileId,@Category,@Description,@ContainsPrices,@by)",new{f.Id,fileId,company=a.CompanyId,contract=target.Kind=="contract"?(Guid?)target.Id:null,versionId=target.Kind=="contract"?target.VersionId:null,quotation=target.Kind=="quotation"?(Guid?)target.Id:null,quotationVersion=target.Kind=="quotation"?target.VersionId:null,order=target.Kind=="order"?(Guid?)target.Id:null,shipment=target.Kind=="shipment"?(Guid?)target.Id:null,f.Category,f.Description,f.ContainsPrices,by=a.Id});
 public async Task RemoveAttachmentAsync(Actor a,DocumentAttachment f,long version,string reason)
 {
  await BumpAttachmentOwnerAsync(a,f.Target,version);
  await DeleteAttachmentAsync(a,f,"remove",reason);
 }
 public async Task LinkReceiptAsync(Actor a,Guid shipment,Guid file)
 {
  await Execute("INSERT INTO shipment_receipt_files(company_id,shipment_id,file_id,linked_by) VALUES(@CompanyId,@shipment,@file,@Id) ON CONFLICT DO NOTHING",new{a.CompanyId,a.Id,shipment,file});await Audit(a,"shipment.receipt.attach",shipment,$"签收凭证 {file}");
 }
 // Change only current evidence pointers. Older version references continue to protect the original.
 public async Task ReplaceAttachmentAsync(Actor a,DocumentAttachment before,DocumentAttachment after,long version,string reason,bool draft)
 {
  await BumpAttachmentOwnerAsync(a,before.Target,version);
  await FinishReplacementAsync(a,before,after,reason,draft);
 }
 public async Task<Guid> ReplaceAttachmentWithFileAsync(Actor a,DocumentAttachment before,DocumentAttachment after,long version,string reason,bool draft)
 {
  await BumpAttachmentOwnerAsync(a,before.Target,version);
  var fileId=after.FileId==Guid.Empty?await fileService.UploadAsync(a,after.Name,after.ContentType,after.Data,after.Sha256):after.FileId;
  after.FileId=fileId;
  await InsertAttachmentAsync(a,before.Target,after,fileId);
  await FinishReplacementAsync(a,before,after,reason,draft);
  return after.Id;
 }
 private async Task FinishReplacementAsync(Actor a,DocumentAttachment before,DocumentAttachment after,string reason,bool draft)
 {
  if(draft)await DeleteAttachmentAsync(a,before,"remove",reason);
  else await SwitchAttachmentEvidenceAsync(a,before,after,reason);
  await Audit(a,before.Target.Kind+".attachment.replace",before.Target.Id,JsonSerializer.Serialize(new{oldAttachment=before.Id,newAttachment=after.Id,oldName=before.Name,newName=after.Name,before.Sha256,newHash=after.Sha256,reason}));
 }
 private async Task SwitchAttachmentEvidenceAsync(Actor a,DocumentAttachment before,DocumentAttachment after,string reason)
 {
  if(before.Target.Kind=="contract")
   await Execute("UPDATE contract_versions SET signed_file_id=CASE WHEN signed_file_id=@old THEN @next ELSE signed_file_id END,approved_body_pdf_file_id=CASE WHEN approved_body_file_id=@old THEN @pdf ELSE approved_body_pdf_file_id END,approved_body_file_id=CASE WHEN approved_body_file_id=@old THEN @next ELSE approved_body_file_id END WHERE company_id=@CompanyId AND contract_id=@contract AND id=@revision",new{a.CompanyId,old=before.Id,next=after.Id,contract=before.ContractId,revision=before.VersionId,pdf=after.ContentType=="application/pdf"?(Guid?)after.FileId:null});
  else
  {
   Changed(await Execute("DELETE FROM shipment_receipt_files WHERE company_id=@CompanyId AND shipment_id=@shipment AND file_id=@old",new{a.CompanyId,shipment=before.ShipmentId,old=before.Id}));
   await LinkReceiptAsync(a,before.ShipmentId!.Value,after.Id);
  }
  await Execute("INSERT INTO attachment_replacements(company_id,old_attachment_id,new_attachment_id,old_name,new_name,old_sha256,new_sha256,reason,replaced_by) VALUES(@CompanyId,@old,@next,@oldName,@newName,@oldHash,@newHash,@reason,@by)",new{a.CompanyId,old=before.Id,next=after.Id,oldName=before.Name,newName=after.Name,oldHash=before.Sha256,newHash=after.Sha256,reason,by=a.Id});
 }
 public async Task CleanReplacedAttachmentAsync(Actor a,DocumentAttachment file,long version,string reason)
 {
  await BumpAttachmentOwnerAsync(a,file.Target,version);
  await DeleteAttachmentAsync(a,file,"cleanup",reason);
 }
 // 清理和普通移除共用删除与审计；解除引用后交给文件回收任务处理物理文件。
 async Task DeleteAttachmentAsync(Actor a,DocumentAttachment file,string action,string reason)
 {
  var shipment=file.Target.Kind=="shipment"?await ShipmentAsync(a.CompanyId,file.Target.Id):null;
  var access=file.Target.Kind switch{
   "contract"=>(await ContractAsync(a.CompanyId,file.Target.Id,amounts:false))!.Access,
   "quotation"=>(await QuoteAsync(a.CompanyId,file.Target.Id,amounts:false))!.Access,
   "order"=>(await OrderAsync(a.CompanyId,file.Target.Id,amounts:false))!.Access,
   _=>shipment!.Access};
  await Audit(a,file.Target.Kind+".attachment."+action,file.Target.Id,JsonSerializer.Serialize(new{
   access=DeletedAccess.From(access),
   sourceKind=shipment?.SourceKind,sources=new[]{new DeletedSourceRef("attachment",file.Id,file.ContainsPrices)},file.Id,file.Sha256,file.ReplacedById,
   Name=action=="cleanup"?file.Name:null,reason=action=="cleanup"?reason:null,reasonRecorded=true}));
  Changed(await Execute("DELETE FROM document_attachments WHERE company_id=@CompanyId AND id=@Id",new{a.CompanyId,file.Id}));
 }
 public async Task CleanContractAttachmentsAsync(Actor a,Contract c,Guid[] files)
 {
  await BumpContract(a,c);
  var details=await Query<DocumentAttachment>($"SELECT {AttachmentColumns} {AttachmentFrom} WHERE f.company_id=@CompanyId AND f.contract_id=@Id AND f.id=ANY(@files)",new{a.CompanyId,c.Id,files});
  if(details.Count!=files.Length||details.Any(f=>f.Evidence))throw new RuleViolation("附件引用关系已变化，请重新检查。");
  var access=c.Access;
  await Audit(a,"contract.attachment.cleanup",c.Id,JsonSerializer.Serialize(new{
   access=DeletedAccess.From(access),
   sources=details.Select(f=>new DeletedSourceRef("attachment",f.Id,true)),
   files=details.Select(f=>new{f.Id,f.VersionId,f.Name,f.Sha256,f.Size})}));
  var removed=await Execute("DELETE FROM document_attachments WHERE company_id=@CompanyId AND contract_id=@Id AND id=ANY(@files)",new{a.CompanyId,c.Id,files});
  if(removed!=files.Length)throw new RuleViolation("附件已变化，请重新检查。");
 }
}
