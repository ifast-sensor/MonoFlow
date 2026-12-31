ALTER TABLE contracts ADD COLUMN settlement_review_required boolean NOT NULL DEFAULT false;

-- Earlier builds automatically marked a re-payment as settled after an archived reversal.
UPDATE contracts c SET settlement_review_required=true,settled_by=NULL,settled_at=NULL
WHERE EXISTS (
 SELECT 1 FROM contract_versions v
 JOIN contract_receipts r ON r.company_id=v.company_id AND r.contract_id=v.contract_id
 WHERE v.company_id=c.company_id AND v.contract_id=c.id AND v.status='archived'
   AND r.kind='reverse' AND r.created_at>=v.archived_at
   AND NOT EXISTS (SELECT 1 FROM contract_versions newer
     WHERE newer.company_id=v.company_id AND newer.contract_id=v.contract_id
       AND newer.revision>v.revision AND newer.status IN ('signed','archived','terminated'))
);
