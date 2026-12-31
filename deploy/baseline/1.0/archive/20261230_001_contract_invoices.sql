-- One ledger per contract, including revisions. Reversals retain the original entry and evidence.
CREATE TABLE contract_invoices (
 id uuid PRIMARY KEY, company_id uuid NOT NULL, contract_id uuid NOT NULL,
 revision integer NOT NULL, amount numeric(24,2) NOT NULL CHECK(amount>0),
 issued_date date, invoice_number text NOT NULL, note text NOT NULL, attachment_id uuid,
 reversal_of uuid UNIQUE, created_by uuid NOT NULL REFERENCES users(id), created_at timestamptz NOT NULL DEFAULT now(),
 UNIQUE(company_id,contract_id,id),
 FOREIGN KEY(company_id,contract_id) REFERENCES contracts(company_id,id),
 FOREIGN KEY(company_id,contract_id,reversal_of) REFERENCES contract_invoices(company_id,contract_id,id),
 FOREIGN KEY(company_id,attachment_id) REFERENCES document_attachments(company_id,id),
 CHECK((reversal_of IS NULL)=(issued_date IS NOT NULL)),
 CHECK(reversal_of IS NULL OR (reversal_of<>id AND length(trim(note))>0))
);
CREATE INDEX contract_invoices_attachment ON contract_invoices(attachment_id) WHERE attachment_id IS NOT NULL;

-- A new draft does not replace the last effective amount. No receipt or delivery condition applies.
CREATE FUNCTION contract_invoicing(co uuid,doc uuid)
RETURNS TABLE(revision integer,gross numeric,invoiced numeric,remaining numeric)
LANGUAGE sql STABLE AS $$
 WITH effective AS (
  SELECT v.revision,v.amount FROM contract_versions v
  WHERE v.company_id=co AND v.contract_id=doc AND v.status IN ('signed','archived','terminated')
  ORDER BY v.revision DESC LIMIT 1
 ), ledger AS (
  SELECT coalesce(sum(CASE WHEN reversal_of IS NULL THEN amount ELSE -amount END),0) total
  FROM contract_invoices WHERE company_id=co AND contract_id=doc
 )
 SELECT e.revision::integer,e.amount,l.total,e.amount-l.total FROM effective e CROSS JOIN ledger l
$$;

INSERT INTO permissions VALUES ('contract.invoice.write','登记合同开票',true),
 ('contract.invoice.reverse','冲销合同开票',true) ON CONFLICT(code) DO NOTHING;

DO $$ DECLARE predicate text; BEGIN
 SELECT pg_get_expr(conbin,conrelid) INTO STRICT predicate FROM pg_constraint WHERE conrelid='agent_proposals'::regclass AND conname='agent_proposals_operation_check';
 ALTER TABLE agent_proposals DROP CONSTRAINT agent_proposals_operation_check;
 EXECUTE format('ALTER TABLE agent_proposals ADD CONSTRAINT agent_proposals_operation_check CHECK ((%s) OR (kind=''contract'' AND operation=''invoice''))',predicate);
END $$;
