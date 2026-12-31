-- Logical names keep other references to the same immutable file unchanged.
ALTER TABLE public.conversation_files ADD COLUMN display_name text CHECK (length(display_name) BETWEEN 1 AND 180);
ALTER TABLE public.conversation_files ADD COLUMN name_version bigint NOT NULL DEFAULT 1;
ALTER TABLE public.knowledge_versions ADD COLUMN display_name text CHECK (length(display_name) BETWEEN 1 AND 180);
CREATE OR REPLACE VIEW public.conversation_files_read AS
 SELECT b.id,b.company_id,b.conversation_id,b.sequence,b.created_by,b.created_at,b.extraction_json,b.extraction_error,
 b.file_id,b.removed_at,coalesce(b.display_name,f.name) AS name,f.content_type,f.size,f.sha256,b.origin_json,b.name_version
 FROM public.conversation_files b JOIN public.stored_files f ON f.company_id=b.company_id AND f.id=b.file_id;
CREATE OR REPLACE VIEW public.knowledge_versions_read AS
 SELECT b.id,b.company_id,b.document_id,b.revision,b.status,b.sections_json,b.extractor,b.created_at,b.legacy_oversize,
 b.origin_json,b.file_id,coalesce(b.display_name,f.name) AS name,f.content_type,f.size,f.sha256
 FROM public.knowledge_versions b JOIN public.stored_files f ON f.company_id=b.company_id AND f.id=b.file_id;
DO $$ DECLARE predicate text; BEGIN
 SELECT pg_get_expr(conbin,conrelid) INTO predicate FROM pg_constraint
 WHERE conrelid='public.conversation_events'::regclass AND conname='conversation_events_kind_check';
 ALTER TABLE public.conversation_events DROP CONSTRAINT conversation_events_kind_check;
 EXECUTE format('ALTER TABLE public.conversation_events ADD CONSTRAINT conversation_events_kind_check CHECK ((%s) OR kind=''file_rename'')',predicate);
 SELECT pg_get_expr(conbin,conrelid) INTO predicate FROM pg_constraint
 WHERE conrelid='public.agent_proposals'::regclass AND conname='agent_proposals_kind_check';
 ALTER TABLE public.agent_proposals DROP CONSTRAINT agent_proposals_kind_check;
 EXECUTE format('ALTER TABLE public.agent_proposals ADD CONSTRAINT agent_proposals_kind_check CHECK ((%s) OR kind=''file'')',predicate);
 SELECT pg_get_expr(conbin,conrelid) INTO predicate FROM pg_constraint
 WHERE conrelid='public.agent_proposals'::regclass AND conname='agent_proposals_operation_check';
 ALTER TABLE public.agent_proposals DROP CONSTRAINT agent_proposals_operation_check;
 EXECUTE format('ALTER TABLE public.agent_proposals ADD CONSTRAINT agent_proposals_operation_check CHECK ((%s) OR (kind=''file'' AND operation=''rename''))',predicate);
END $$;
