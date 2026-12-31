-- 被下游引用的来源保留原键、明细及授权关系。业务查询只展示未删除的来源。
ALTER TABLE public.orders ADD COLUMN deleted_at timestamptz;
ALTER TABLE public.quotations ADD COLUMN deleted_at timestamptz;
ALTER TABLE public.loans ADD COLUMN deleted_at timestamptz;
ALTER TABLE public.document_deletion_evidence DROP CONSTRAINT document_deletion_evidence_evidence_kind_check;
ALTER TABLE public.document_deletion_evidence ADD CONSTRAINT document_deletion_evidence_evidence_kind_check
    CHECK (evidence_kind IN ('shipment','service','copy','contract','loan','order','quotation'));

-- 仅允许把凭证移入同公司、同单据的不可变留档。禁止无留档删除或原地修改。
CREATE FUNCTION public.protect_archived_document_evidence() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP='DELETE' AND EXISTS (
        SELECT 1 FROM public.document_deletion_evidence e
        CROSS JOIN LATERAL jsonb_array_elements(e.records->TG_TABLE_NAME) r
        WHERE e.company_id=OLD.company_id AND e.document_id=(to_jsonb(OLD)->>TG_ARGV[1])::uuid
          AND e.evidence_kind=TG_ARGV[0] AND r.value=to_jsonb(OLD)
    ) THEN RETURN OLD; END IF;
    RAISE EXCEPTION 'Business evidence is append-only';
END;
$$;
DROP TRIGGER immutable_actual_return ON public.shipment_returns;
CREATE TRIGGER immutable_actual_return BEFORE UPDATE OR DELETE ON public.shipment_returns
    FOR EACH ROW EXECUTE FUNCTION public.protect_archived_document_evidence('shipment','shipment_id');
DROP TRIGGER immutable_contract_termination ON public.contract_termination_evidence;
CREATE TRIGGER immutable_contract_termination BEFORE UPDATE OR DELETE ON public.contract_termination_evidence
    FOR EACH ROW EXECUTE FUNCTION public.protect_archived_document_evidence('contract','contract_id');
DROP TRIGGER immutable_loan_return ON public.loan_returns;
CREATE TRIGGER immutable_loan_return BEFORE UPDATE OR DELETE ON public.loan_returns
    FOR EACH ROW EXECUTE FUNCTION public.protect_archived_document_evidence('loan','loan_id');
