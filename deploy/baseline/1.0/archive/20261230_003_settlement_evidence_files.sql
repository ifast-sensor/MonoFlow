-- A deletion snapshot retains the original file without making it an attachment of another document.
CREATE TABLE public.document_deletion_files (
    company_id uuid NOT NULL,
    document_id uuid NOT NULL,
    evidence_kind text NOT NULL,
    attachment_id uuid NOT NULL,
    file_id uuid NOT NULL,
    PRIMARY KEY (company_id,document_id,evidence_kind,attachment_id),
    FOREIGN KEY (company_id,document_id,evidence_kind)
        REFERENCES public.document_deletion_evidence(company_id,document_id,evidence_kind),
    FOREIGN KEY (company_id,file_id) REFERENCES public.stored_files(company_id,id)
);
CREATE INDEX document_deletion_files_file ON public.document_deletion_files(file_id);
CREATE TRIGGER immutable_document_deletion_files BEFORE UPDATE OR DELETE ON public.document_deletion_files
    FOR EACH ROW EXECUTE FUNCTION public.protect_business_evidence();

-- Protect originals still available for earlier special deletions.
INSERT INTO public.document_deletion_files
SELECT e.company_id,e.document_id,e.evidence_kind,(a->>'id')::uuid,f.id
FROM public.document_deletion_evidence e
CROSS JOIN LATERAL jsonb_array_elements(NULLIF(e.records->'attachments','null'::jsonb)) a
JOIN public.stored_files f ON f.id=(a->>'file_id')::uuid AND f.company_id=e.company_id
WHERE e.evidence_kind IN ('order','contract');
