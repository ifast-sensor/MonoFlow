-- 备注随所属单据清理时才移除修订历史，存续备注的历史仍不可单独修改或删除。
CREATE OR REPLACE FUNCTION public.protect_document_comment_revision() RETURNS trigger
    LANGUAGE plpgsql AS $$
BEGIN
 IF TG_OP='DELETE' AND NOT EXISTS (
     SELECT 1 FROM public.document_comments WHERE company_id=OLD.company_id AND id=OLD.comment_id
 ) THEN
     RETURN OLD;
 END IF;
 RAISE EXCEPTION 'Business evidence is immutable';
END;
$$;
DROP TRIGGER immutable_comment_revision ON document_comment_revisions;
CREATE TRIGGER immutable_comment_revision BEFORE DELETE OR UPDATE ON document_comment_revisions
    FOR EACH ROW EXECUTE FUNCTION public.protect_document_comment_revision();
ALTER TABLE document_comment_revisions DROP CONSTRAINT document_comment_revisions_company_id_comment_id_fkey;
ALTER TABLE document_comment_revisions ADD CONSTRAINT document_comment_revisions_company_id_comment_id_fkey
    FOREIGN KEY (company_id, comment_id) REFERENCES document_comments(company_id, id) ON DELETE CASCADE;

CREATE INDEX IF NOT EXISTS audit_deleted_document_sources ON audit_log USING gin ((details::jsonb) jsonb_path_ops)
    WHERE action IN ('order.delete','contract.delete');
