-- Keep version identity and authorization context after clearing old original bytes.
ALTER TABLE knowledge_versions ALTER COLUMN file_id DROP NOT NULL;
ALTER TABLE knowledge_versions ADD COLUMN cleaned_at timestamptz;
ALTER TABLE knowledge_versions ADD COLUMN cleaned_metadata jsonb;
ALTER TABLE knowledge_versions ADD CONSTRAINT knowledge_cleaned_file_check CHECK
 ((cleaned_at IS NULL AND file_id IS NOT NULL AND cleaned_metadata IS NULL)
 OR (cleaned_at IS NOT NULL AND file_id IS NULL AND cleaned_metadata IS NOT NULL));
CREATE OR REPLACE VIEW knowledge_versions_read AS
 SELECT b.id,b.company_id,b.document_id,b.revision,b.status,b.sections_json,b.extractor,b.created_at,b.legacy_oversize,
 b.origin_json,b.file_id,coalesce(b.display_name,f.name,b.cleaned_metadata->>'name') AS name,
 coalesce(f.content_type,b.cleaned_metadata->>'contentType') AS content_type,
 coalesce(f.size,(b.cleaned_metadata->>'size')::bigint) AS size,
 coalesce(f.sha256,b.cleaned_metadata->>'sha256') AS sha256,b.cleaned_at
 FROM knowledge_versions b LEFT JOIN stored_files f ON f.company_id=b.company_id AND f.id=b.file_id;
