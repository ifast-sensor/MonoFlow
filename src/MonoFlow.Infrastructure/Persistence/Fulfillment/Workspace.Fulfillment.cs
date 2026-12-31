using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public async Task LockOrderAsync(Guid company,Guid order){if(await One<Guid?>("SELECT id FROM orders WHERE company_id=@company AND id=@order FOR UPDATE",new{company,order}) is null)throw new RuleViolation("订单不存在。");}
 private async Task Event(Actor a,string type,Guid id,Guid? order)
 {
  await Execute("INSERT INTO business_outbox(id,company_id,event_type,resource_id,payload) VALUES(@eventId,@CompanyId,@type,@id,jsonb_build_object('resourceId',@id::text,'orderId',@order::text))",new{eventId=Guid.NewGuid(),a.CompanyId,type,id,order});
  if(order is not null&&type.StartsWith("shipment.",StringComparison.Ordinal))
   await Execute("INSERT INTO business_outbox(id,company_id,event_type,resource_id,payload) SELECT gen_random_uuid(),@CompanyId,'order.reconcile',order_id,'{}'::jsonb FROM (SELECT @order::uuid AS order_id UNION SELECT order_id FROM shipment_source_orders WHERE company_id=@CompanyId AND shipment_id=@id) sources",new{a.CompanyId,order,id});
 }
 public Task<PageResult<SalesDocument>> DeliverySourcesAsync(Actor a,ListQuery q,Guid? customer=null)=>PageAsync<SalesDocument>(OrderSelect("false"),"FROM orders q JOIN users u ON q.deleted_at IS NULL AND u.id=q.owner_id","q.company_id=@CompanyId AND q.status='confirmed' AND (@customer::uuid IS NULL OR q.customer_id=@customer) AND "+AccessSql(a,"order.view","q",true)+" AND "+AccessSql(a,"shipment.write","q",true)+" AND "+AccessSql(a,"shipment.view","q",true)+" AND EXISTS(SELECT 1 FROM order_delivery_progress dp WHERE dp.company_id=q.company_id AND dp.order_id=q.id AND dp.kind='goods') AND (@Search='' OR q.number ILIKE @pattern ESCAPE '!' OR q.customer_name ILIKE @pattern ESCAPE '!')","q.updated_at DESC,q.id",new{a.CompanyId,a.Id,customer,q.Search,pattern=Pattern(q.Search)},q);
 public async Task AssignDeliveryAsync(Actor a,SalesDocument order,DeliveryAssignment cmd)
 {
  Changed(await Execute("UPDATE orders SET version=version+1,updated_by=@by,updated_at=now() WHERE company_id=@CompanyId AND id=@Id AND version=@Version",new{order.CompanyId,order.Id,order.Version,by=a.Id}));
  await Execute("DELETE FROM order_delivery_users WHERE company_id=@CompanyId AND order_id=@Id",order);
  foreach(var user in cmd.Users)await Execute("INSERT INTO order_delivery_users VALUES(@CompanyId,@Id,@user)",new{order.CompanyId,order.Id,user});
  await Event(a,"order.delivery.assign",order.Id,order.Id);await Audit(a,"order.delivery.assign",order.Id,System.Text.Json.JsonSerializer.Serialize(new{before=order.DeliveryUsers.Order(),after=cmd.Users.Order(),cmd.Reason}));
 }
 public async Task<FulfillmentPolicy> FulfillmentPolicyAsync(Guid company)=>await One<FulfillmentPolicy>("SELECT require_signed_contract,version FROM fulfillment_settings WHERE company_id=@company",new{company})??new(){Version=0};
 public async Task SaveFulfillmentPolicyAsync(Actor a,FulfillmentPolicy p)
 {
  if(p.Version==0)await Execute("INSERT INTO fulfillment_settings(company_id,require_signed_contract) VALUES(@CompanyId,@RequireSignedContract)",new{a.CompanyId,p.RequireSignedContract});
  else Changed(await Execute("UPDATE fulfillment_settings SET require_signed_contract=@RequireSignedContract,version=version+1 WHERE company_id=@CompanyId AND version=@Version",new{a.CompanyId,p.RequireSignedContract,p.Version}));
  await Audit(a,"system.delivery",a.CompanyId,$"发货需签署合同：{p.RequireSignedContract}");
 }
 public Task<bool> HasEffectiveSignedContractAsync(Guid company,Guid order)=>One<bool>("SELECT EXISTS(SELECT 1 FROM contracts c JOIN contract_versions v ON v.contract_id=c.id AND v.company_id=c.company_id JOIN contract_versions current ON current.company_id=c.company_id AND current.contract_id=c.id AND current.revision=c.current_revision WHERE c.company_id=@company AND c.order_id=@order AND current.status NOT IN ('terminated','cancelled') AND v.status IN ('signed','archived') AND v.signed_file_id IS NOT NULL)",new{company,order});
 private const string ShipmentSelect="s.id,s.company_id,s.overage_reason,s.overage_approved_version,s.created_by,s.order_id,s.customer_id,coalesce(o.owner_id,l.handler_user_id,s.owner_id) AS owner_id,s.source_kind,s.original_source_kind,s.advance_reason,s.advance_approved_by,s.advance_approved_at,s.advance_approved_version,s.purpose,s.title,s.loan_id,s.loan_number,s.number,s.order_number,s.customer_name,s.status,s.version,s.document_date AS date,s.planned_date,s.shipped_date,s.received_date,s.recipient_contact_id,s.shipping_address_id,s.recipient,s.phone,s.address,s.address_reason,s.carrier,s.tracking_no,s.received_by,(SELECT string_agg(g.quantity::text||' '||g.unit,' · ' ORDER BY g.unit) FROM (SELECT si.unit,sum(si.quantity-coalesce((SELECT sum(ci.quantity) FROM shipment_correction_items ci WHERE ci.company_id=si.company_id AND ci.shipment_item_id=si.id),0)) AS quantity FROM shipment_items si WHERE si.company_id=s.company_id AND si.shipment_id=s.id GROUP BY si.unit) g) AS quantity_summary,(s.status='posted' AND NOT EXISTS(SELECT 1 FROM shipment_items fi WHERE fi.company_id=s.company_id AND fi.shipment_id=s.id AND fi.quantity>coalesce((SELECT sum(fc.quantity) FROM shipment_correction_items fc WHERE fc.company_id=fi.company_id AND fc.shipment_item_id=fi.id),0))) AS fully_corrected";
 // 首单号随发货单保存。合并发货的其他订单用确认快照，历史数据无快照时才回退到当前单号。
 // 列表、搜索和明细使用相同来源，权限和履约仍以订单 ID 判断。
 private const string ShipmentSourceNumbers="""
  SELECT so.company_id,so.shipment_id,so.order_id,
   coalesce(CASE WHEN so.order_id=sh.order_id THEN nullif(sh.order_number,'') END,
            nullif(snap.snapshot->>'Number',''),src.number) AS number
  FROM shipment_source_orders so
  JOIN shipments sh ON sh.company_id=so.company_id AND sh.id=so.shipment_id
  JOIN orders src ON src.company_id=so.company_id AND src.id=so.order_id
  LEFT JOIN order_confirmation_snapshots snap ON snap.company_id=so.company_id AND snap.order_id=so.order_id
  """;
 private sealed class OrderAccessRow
 {
  public Guid OwnerId{get;set;}
  public Guid[] Business{get;set;}=[];
  public Guid[] Delivery{get;set;}=[];
 }
 public async Task<Shipment?> ShipmentAsync(Guid company,Guid id)
 {
  var d=await One<Shipment>($"SELECT {ShipmentSelect} FROM shipments s LEFT JOIN orders o ON o.company_id=s.company_id AND o.id=s.order_id LEFT JOIN loans l ON l.company_id=s.company_id AND l.id=s.loan_id WHERE s.company_id=@company AND s.id=@id",new{company,id});if(d is null)return null;
  d.BusinessUsers=d.OrderId is Guid order?await BusinessUsersAsync(company,"order",order):[];
  d.DeliveryUsers=d.OrderId is null?new HashSet<Guid>{d.OwnerId}:(await Query<Guid>("SELECT user_id FROM order_delivery_users WHERE company_id=@company AND order_id=@OrderId",new{company,d.OrderId})).ToHashSet();
  d.Lines=(await Query<ShipmentLine>("SELECT i.id,i.approved_overage,i.order_id,coalesce(src.number,'') AS order_number,i.order_item_id,i.loan_item_id,i.product_id,i.specification_id,i.position,i.product_code,i.product_name,i.brand,i.manufacturer,i.group_name,i.unit,i.parameter_snapshot::text,specification_json::text,i.quantity,coalesce((SELECT sum(c.quantity) FROM shipment_correction_items c WHERE c.company_id=i.company_id AND c.shipment_item_id=i.id),0) AS corrected FROM shipment_items i LEFT JOIN ("+ShipmentSourceNumbers+") src ON src.company_id=i.company_id AND src.shipment_id=i.shipment_id AND src.order_id=i.order_id WHERE i.company_id=@company AND i.shipment_id=@id ORDER BY i.position",new{company,id})).ToList();
  d.SetSourceOrders(d.Lines.Where(l=>l.OrderId.HasValue).Select(l=>new ShipmentSourceOrder(d.Id,l.OrderId!.Value,l.OrderNumber)).Distinct());
  if(d.SourceOrders.Count>1){
   var others=await Query<OrderAccessRow>("""
    SELECT o.owner_id,ARRAY(SELECT user_id FROM document_participants p WHERE p.company_id=o.company_id AND p.kind='order' AND p.document_id=o.id) AS business,
     ARRAY(SELECT user_id FROM order_delivery_users u WHERE u.company_id=o.company_id AND u.order_id=o.id) AS delivery
    FROM orders o WHERE o.company_id=@company AND o.id=ANY(@ids) AND o.id<>@primary
    """,new{company,ids=d.OrderIds(),primary=d.OrderId});
   d.AdditionalOrderAccess=others.Select(o=>new ResourceAccess(company,o.OwnerId,o.Business.ToHashSet(),o.Delivery.ToHashSet())).ToArray();
  }
  foreach(var line in d.Lines)line.Serials=(await Query<ShipmentSerial>("SELECT id,shipment_item_id,position,serial FROM shipment_item_serials WHERE company_id=@company AND shipment_item_id=@item ORDER BY position",new{company,item=line.Id})).ToList();
  return d;
 }
 public async Task<PageResult<Shipment>> ShipmentPageAsync(IReadOnlyList<Actor> audience,ShipmentQuery q)
 {
  if(audience.Count==0)throw new RuleViolation("没有可用的查看身份。");
  var args=new DynamicParameters(new{CompanyId=audience[0].CompanyId,q.OrderId,q.LoanId,q.CustomerId,q.SourceKind,q.Purpose,q.Status,q.Search,pattern=Pattern(q.Search)});
  var access=new List<string>();
  for(var i=0;i<audience.Count;i++){var a=audience[i];args.Add("viewer"+i,a.Id);access.Add(a.IsCustomer||a.CompanyId!=audience[0].CompanyId?"false":ShipmentAccessSql(a).Replace("@Id","@viewer"+i));}
  var page=await PageAsync<Shipment>(ShipmentSelect,"FROM shipments s LEFT JOIN orders o ON o.company_id=s.company_id AND o.id=s.order_id LEFT JOIN loans l ON l.company_id=s.company_id AND l.id=s.loan_id","s.company_id=@CompanyId AND "+string.Join(" AND ",access)+" AND (@OrderId::uuid IS NULL OR s.order_id=@OrderId OR EXISTS(SELECT 1 FROM shipment_source_orders so WHERE so.company_id=s.company_id AND so.shipment_id=s.id AND so.order_id=@OrderId)) AND (@LoanId::uuid IS NULL OR s.loan_id=@LoanId) AND (@CustomerId::uuid IS NULL OR s.customer_id=@CustomerId) AND (@SourceKind='all' OR s.source_kind=@SourceKind) AND (@Purpose='all' OR s.purpose=@Purpose) AND (@Status='all' OR s.status=@Status) AND (@Search='' OR s.number ILIKE @pattern ESCAPE '!' OR s.order_number ILIKE @pattern ESCAPE '!' OR EXISTS(SELECT 1 FROM ("+ShipmentSourceNumbers+") so WHERE so.company_id=s.company_id AND so.shipment_id=s.id AND so.number ILIKE @pattern ESCAPE '!') OR s.loan_number ILIKE @pattern ESCAPE '!' OR s.customer_name ILIKE @pattern ESCAPE '!' OR s.title ILIKE @pattern ESCAPE '!')",(q.ActiveFirst?"CASE WHEN s.status='draft' THEN 0 WHEN s.status='posted' THEN 1 ELSE 2 END,fully_corrected,":"")+"s.updated_at DESC,s.id",args,q);
  var orderShipments=page.Items.Where(s=>s.OrderId.HasValue).ToArray();
  if(orderShipments.Length>0){
   var refs=await Query<ShipmentSourceOrder>($"""
    SELECT shipment_id,order_id,number FROM ({ShipmentSourceNumbers}) sources
    WHERE company_id=@company AND shipment_id=ANY(@ids)
    """,new{company=audience[0].CompanyId,ids=orderShipments.Select(s=>s.Id).ToArray()});
   var byShipment=refs.ToLookup(x=>x.ShipmentId);
   foreach(var s in orderShipments)s.SetSourceOrders(byShipment[s.Id]);
  }
  foreach(var group in page.Items.GroupBy(s=>s.OrderId.HasValue?"order":s.LoanId.HasValue?"loan":"direct")){
   var titles=await ShipmentTitlesAsync(audience[0].CompanyId,group.Key,group.Select(s=>s.OrderId??s.LoanId??s.Id).Distinct().ToArray());
   foreach(var shipment in group)shipment.BusinessTitle=shipment.FormatBusinessTitle(titles.GetValueOrDefault(shipment.OrderId??shipment.LoanId??shipment.Id,""));
  }
  return page;
 }
 public async Task LockShipmentAsync(Guid company,Guid id){if(await One<Guid?>("SELECT id FROM shipments WHERE company_id=@company AND id=@id FOR UPDATE",new{company,id}) is null)throw new RuleViolation("发货单不存在。");}
 public async Task<Dictionary<Guid,decimal>> LoanShippedQuantitiesAsync(Guid company,Guid loan)=>(await Query<ReturnedLine>("SELECT i.loan_item_id AS id,sum(i.quantity-coalesce((SELECT sum(c.quantity) FROM shipment_correction_items c WHERE c.company_id=i.company_id AND c.shipment_item_id=i.id),0)) AS quantity FROM shipment_items i JOIN shipments s ON s.company_id=i.company_id AND s.id=i.shipment_id WHERE s.company_id=@company AND s.loan_id=@loan AND s.status IN ('posted','received') GROUP BY i.loan_item_id",new{company,loan})).ToDictionary(x=>x.Id,x=>x.Quantity);
 public Task<bool> HasLoanShipmentsAsync(Guid company,Guid loan)=>One<bool>("SELECT EXISTS(SELECT 1 FROM shipments WHERE company_id=@company AND loan_id=@loan)",new{company,loan});
 public async Task SaveShipmentAsync(Actor a,ShipmentDraft input,Shipment resolved,Shipment? previous)
 {
  var args=new DynamicParameters(input);args.Add("company",a.CompanyId);args.Add("customer",resolved.CustomerId);args.Add("owner",resolved.OwnerId);args.Add("resolvedPurpose",resolved.Purpose);args.Add("by",a.Id);args.Add("customerName",resolved.CustomerName);args.Add("orderNumber",resolved.Lines.FirstOrDefault(l=>l.OrderId==resolved.OrderId)?.OrderNumber??resolved.OrderNumber);args.Add("loanNumber",resolved.LoanNumber);
  if(previous is null){var number=await Number(a,input.Id,"DN",input.Date);args.Add("number",number);await Execute("INSERT INTO shipments(id,company_id,original_source_kind,source_kind,order_id,loan_id,loan_number,purpose,title,overage_reason,owner_id,customer_id,number,numbering_date,document_date,planned_date,customer_name,order_number,recipient_contact_id,shipping_address_id,recipient,phone,address,address_reason,carrier,tracking_no,created_by,updated_by) VALUES(@Id,@company,@SourceKind,@SourceKind,@OrderId,@LoanId,@loanNumber,@resolvedPurpose,coalesce(@Title,''),@OverageReason,@owner,@customer,@number,@Date,@Date,@PlannedDate,@customerName,@orderNumber,@RecipientContactId,@ShippingAddressId,@Recipient,@Phone,@Address,@AddressReason,@Carrier,@TrackingNo,@by,@by)",args);}
  else Changed(await Execute("UPDATE shipments SET overage_reason=@OverageReason,overage_approved_version=NULL,order_number=@orderNumber,title=coalesce(@Title,''),purpose=@resolvedPurpose,recipient_contact_id=@RecipientContactId,shipping_address_id=@ShippingAddressId,planned_date=@PlannedDate,recipient=@Recipient,phone=@Phone,address=@Address,address_reason=@AddressReason,carrier=@Carrier,tracking_no=@TrackingNo,version=version+1,updated_by=@by,updated_at=now() WHERE company_id=@company AND id=@Id AND version=@Version",args));
  await Execute("DELETE FROM shipment_items WHERE company_id=@company AND shipment_id=@Id",args);
  foreach(var line in resolved.Lines)
  {
   await Execute("INSERT INTO shipment_items(id,company_id,shipment_id,source_kind,order_id,order_item_id,loan_id,loan_item_id,product_id,specification_id,position,quantity,product_code,product_name,brand,manufacturer,group_name,unit,parameter_snapshot,specification_json) VALUES(@Id,@company,@shipment,@source,@order,@OrderItemId,@loan,@LoanItemId,@ProductId,@SpecificationId,@Position,@Quantity,@ProductCode,@ProductName,@Brand,@Manufacturer,@GroupName,@Unit,@ParameterSnapshot::jsonb,@SpecificationJson::jsonb)",new{line.Id,company=a.CompanyId,shipment=input.Id,source=resolved.SourceKind,order=line.OrderId,loan=resolved.LoanId,line.OrderItemId,line.LoanItemId,line.ProductId,line.SpecificationId,line.Position,line.Quantity,line.ProductCode,line.ProductName,line.Brand,line.Manufacturer,line.GroupName,line.Unit,line.ParameterSnapshot,line.SpecificationJson});
   foreach(var serial in line.Serials)await Execute("INSERT INTO shipment_item_serials(id,company_id,shipment_item_id,position,serial) VALUES(@Id,@company,@item,@Position,@Serial)",new{serial.Id,company=a.CompanyId,item=line.Id,serial.Position,serial.Serial});
  }
  if(previous is not null&&previous.Title!=(input.Title??""))await Audit(a,"shipment.title",input.Id,System.Text.Json.JsonSerializer.Serialize(new{before=previous.Title,after=input.Title??"",version=input.Version+1}));
  await Audit(a,"shipment.save",input.Id,$"{ShipmentPurposes.SourceLabel(resolved.SourceKind)} {resolved.OrderNumber}{resolved.LoanNumber}；待发货，不计入已发数量；版本 {input.Version+1}");
 }
 public async Task ShipmentActionAsync(Actor a,Shipment s,string action,ShipmentAction cmd,IReadOnlyList<ShipmentOverageLine> overages)
 {
  var change=action switch{"post"=>"status='posted',shipped_date=@Date,posted_at=now()","receive"=>"status='received',received_date=@Date,received_by=@Note","cancel"=>"status='cancelled',cancel_reason=@Note",_=>throw new RuleViolation("未知操作。")};
  Changed(await Execute($"UPDATE shipments SET {change},version=version+1,updated_by=@by,updated_at=now() WHERE company_id=@company AND id=@Id AND version=@Version",new{company=a.CompanyId,cmd.Id,cmd.Version,cmd.Date,cmd.Note,by=a.Id}));
  if(action=="receive"&&cmd.AttachmentId is Guid file)await LinkReceiptAsync(a,s.Id,file);
  if(action=="post"&&(overages.Count>0||s.OverageApprovedVersion.HasValue))await Audit(a,"shipment.overage.post",s.Id,System.Text.Json.JsonSerializer.Serialize(new{s.Number,s.OverageReason,s.OverageApprovedVersion,lines=overages}));
  await Audit(a,"shipment."+action,s.Id,$"{ShipmentPurposes.SourceLabel(s.SourceKind)} {s.OrderNumber}{s.LoanNumber}；版本 {s.Version+1}");await Event(a,"shipment."+action,s.Id,s.OrderId);
 }
 public async Task CorrectShipmentAsync(Actor a,Shipment s,ShipmentCorrectionInput input)
 {
  Changed(await Execute("UPDATE shipments SET version=version+1,updated_by=@by,updated_at=now() WHERE company_id=@CompanyId AND id=@Id AND version=@Version",new{s.CompanyId,s.Id,s.Version,by=a.Id}));var correctionId=Guid.NewGuid();
  await Execute("INSERT INTO shipment_corrections(id,company_id,shipment_id,reason,created_by) VALUES(@correctionId,@CompanyId,@Id,@Reason,@by)",new{correctionId,a.CompanyId,s.Id,input.Reason,by=a.Id});
  foreach(var x in input.Quantities)await Execute("INSERT INTO shipment_correction_items VALUES(@CompanyId,@correctionId,@Id,@line,@quantity)",new{a.CompanyId,correctionId,s.Id,line=x.Key,quantity=x.Value});
  await Audit(a,"shipment.correct",s.Id,System.Text.Json.JsonSerializer.Serialize(new{input.Reason,lines=input.Quantities}));await Event(a,"shipment.correct",s.Id,s.OrderId);
 }
 public Task<IReadOnlyList<ShipmentCorrection>> ShipmentCorrectionsAsync(Guid company,Guid id)=>Query<ShipmentCorrection>("SELECT c.id,c.created_at AS at,u.name AS actor,c.reason,i.shipment_item_id,i.quantity FROM shipment_corrections c JOIN shipment_correction_items i ON i.correction_id=c.id JOIN users u ON u.id=c.created_by WHERE c.company_id=@company AND c.shipment_id=@id ORDER BY c.created_at,c.id,i.shipment_item_id",new{company,id});
}
