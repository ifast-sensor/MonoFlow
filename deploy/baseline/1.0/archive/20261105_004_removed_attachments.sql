-- Retire legacy soft-deleted attachments. Keep the authorization snapshot in audit,
-- protect evidence references, and leave physical/shared files to the existing sweeper.
WITH retired AS MATERIALIZED (
 SELECT f.*,sf.sha256,
  CASE WHEN f.contract_id IS NOT NULL THEN 'contract' WHEN f.quotation_id IS NOT NULL THEN 'quotation'
       WHEN f.order_id IS NOT NULL THEN 'order' ELSE 'shipment' END AS kind,
  coalesce(f.contract_id,f.quotation_id,f.order_id,f.shipment_id) AS target_id,
  coalesce(c.owner_id,q.owner_id,o.owner_id,so.owner_id,l.handler_user_id,s.owner_id) AS owner_id,
  s.source_kind,
  coalesce(f.order_id,s.order_id) AS delivery_order_id,
  CASE WHEN f.shipment_id IS NOT NULL THEN 'order'
       WHEN f.contract_id IS NOT NULL THEN 'contract' WHEN f.quotation_id IS NOT NULL THEN 'quotation' ELSE 'order' END AS participant_kind,
  coalesce(f.contract_id,f.quotation_id,f.order_id,s.order_id) AS participant_id
 FROM document_attachments f JOIN stored_files sf ON sf.company_id=f.company_id AND sf.id=f.file_id
 LEFT JOIN contracts c ON c.company_id=f.company_id AND c.id=f.contract_id
 LEFT JOIN quotations q ON q.company_id=f.company_id AND q.id=f.quotation_id
 LEFT JOIN orders o ON o.company_id=f.company_id AND o.id=f.order_id
 LEFT JOIN shipments s ON s.company_id=f.company_id AND s.id=f.shipment_id
 LEFT JOIN orders so ON so.company_id=s.company_id AND so.id=s.order_id
 LEFT JOIN loans l ON l.company_id=s.company_id AND l.id=s.loan_id
 WHERE f.removed_at IS NOT NULL
  AND NOT EXISTS(SELECT 1 FROM contract_versions v WHERE v.company_id=f.company_id AND
   (v.signed_file_id=f.id OR v.approved_body_file_id=f.id OR
    (v.id=f.version_id AND btrim(v.terms)='' AND v.status IN ('approved','signed','archived')
     AND f.category IN ('合同正文','签署件') AND f.created_at<=v.approved_at
     AND NOT EXISTS(SELECT 1 FROM attachment_replacements r WHERE r.company_id=f.company_id AND r.old_attachment_id=f.id))))
  AND NOT EXISTS(SELECT 1 FROM shipment_receipt_files r WHERE r.company_id=f.company_id AND r.file_id=f.id)
  AND NOT EXISTS(SELECT 1 FROM contract_termination_evidence r WHERE r.company_id=f.company_id AND r.file_id=f.id)
  AND NOT (EXISTS(SELECT 1 FROM attachment_replacements r WHERE r.company_id=f.company_id AND r.new_attachment_id=f.id)
           AND NOT EXISTS(SELECT 1 FROM attachment_replacements r WHERE r.company_id=f.company_id AND r.old_attachment_id=f.id))
), logged AS (
 INSERT INTO audit_log(company_id,actor_id,action,resource_id,details,safe_details)
 SELECT f.company_id,f.removed_by,f.kind||'.attachment.remove',f.target_id,
  jsonb_build_object(
   'access',jsonb_build_object('CompanyId',f.company_id,'OwnerId',f.owner_id,
    'BusinessUsers',ARRAY(SELECT p.user_id FROM document_participants p WHERE p.company_id=f.company_id AND p.kind=f.participant_kind AND p.document_id=f.participant_id),
    'DeliveryUsers',CASE WHEN f.kind='shipment' AND f.delivery_order_id IS NULL THEN ARRAY[f.owner_id]
       ELSE ARRAY(SELECT d.user_id FROM order_delivery_users d WHERE d.company_id=f.company_id AND d.order_id=f.delivery_order_id) END),
   'sourceKind',f.source_kind,'sources',jsonb_build_array(jsonb_build_object('Kind','attachment','Id',f.id,'ContainsPrices',f.contains_prices)),
   'Id',f.id,'Sha256',f.sha256,'reasonRecorded',true,'removedAt',f.removed_at,'legacyCleanup',true)::text,
  '{"legacyCleanup":true,"contentRecorded":true}'
 FROM retired f WHERE f.owner_id IS NOT NULL
 RETURNING company_id,(details::jsonb->>'Id')::uuid AS attachment_id
)
DELETE FROM document_attachments f USING logged l WHERE f.company_id=l.company_id AND f.id=l.attachment_id;
