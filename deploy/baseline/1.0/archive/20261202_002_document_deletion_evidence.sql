-- 保留被删除单据的原始冲销凭证和复制关系，独立于审计摘要的清理周期。
CREATE TABLE public.document_deletion_evidence (
    company_id uuid NOT NULL REFERENCES public.companies(id),
    document_id uuid NOT NULL,
    evidence_kind text NOT NULL CHECK (evidence_kind IN ('shipment','service','copy')),
    records jsonb NOT NULL,
    PRIMARY KEY(company_id,document_id,evidence_kind)
);
CREATE TRIGGER immutable_document_deletion_evidence BEFORE UPDATE OR DELETE ON public.document_deletion_evidence
    FOR EACH ROW EXECUTE FUNCTION public.protect_business_evidence();

-- 三种受保护的记录只有在同一单据已留存逐字段一致的原件后才可删除。
CREATE FUNCTION public.protect_retained_document_record() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    doc uuid;
BEGIN
    IF TG_OP='DELETE' THEN
        IF TG_TABLE_NAME='commercial_copy_sources' THEN doc=OLD.target_id;
        ELSIF TG_TABLE_NAME='service_completions' THEN doc=OLD.order_id;
        ELSE SELECT order_id INTO doc FROM public.service_completions WHERE company_id=OLD.company_id AND id=OLD.completion_id;
        END IF;
        IF EXISTS (SELECT 1 FROM public.document_deletion_evidence e,
                   LATERAL jsonb_array_elements(e.records->TG_TABLE_NAME) r
                   WHERE e.company_id=OLD.company_id AND e.document_id=doc AND e.evidence_kind=TG_ARGV[0]
                     AND r.value=to_jsonb(OLD)) THEN RETURN OLD;
        END IF;
    END IF;
    RAISE EXCEPTION 'Business evidence is append-only';
END;
$$;
DROP TRIGGER immutable_service_completion ON public.service_completions;
CREATE TRIGGER immutable_service_completion BEFORE UPDATE OR DELETE ON public.service_completions
    FOR EACH ROW EXECUTE FUNCTION public.protect_retained_document_record('service');
DROP TRIGGER immutable_service_reversal ON public.service_completion_reversals;
CREATE TRIGGER immutable_service_reversal BEFORE UPDATE OR DELETE ON public.service_completion_reversals
    FOR EACH ROW EXECUTE FUNCTION public.protect_retained_document_record('service');
DROP TRIGGER immutable_commercial_copy_source ON public.commercial_copy_sources;
CREATE TRIGGER immutable_commercial_copy_source BEFORE UPDATE OR DELETE ON public.commercial_copy_sources
    FOR EACH ROW EXECUTE FUNCTION public.protect_retained_document_record('copy');
