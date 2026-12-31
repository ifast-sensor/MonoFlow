-- 补齐已实现的评论、协作和资料操作；保留旧提案约束及历史记录。
DO $$ DECLARE predicate text; BEGIN
 SELECT pg_get_expr(conbin,conrelid) INTO predicate FROM pg_constraint
 WHERE conrelid='public.agent_proposals'::regclass AND conname='agent_proposals_kind_check';
 ALTER TABLE public.agent_proposals DROP CONSTRAINT agent_proposals_kind_check;
 EXECUTE format('ALTER TABLE public.agent_proposals ADD CONSTRAINT agent_proposals_kind_check CHECK ((%s) OR kind IN (''delivery'',''workitem'',''parameter''))',predicate);
 SELECT pg_get_expr(conbin,conrelid) INTO predicate FROM pg_constraint
 WHERE conrelid='public.agent_proposals'::regclass AND conname='agent_proposals_operation_check';
 ALTER TABLE public.agent_proposals DROP CONSTRAINT agent_proposals_operation_check;
 EXECUTE format('ALTER TABLE public.agent_proposals ADD CONSTRAINT agent_proposals_operation_check CHECK ((%s) OR ((kind IN (''quotation'',''order'',''contract'') AND operation IN (''comment'',''share''))
 OR (kind=''customer'' AND operation=''share'')
 OR (kind IN (''quotation'',''order'') AND operation=''copy'')
 OR (kind=''order'' AND operation=''delivery'')
 OR (kind=''delivery'' AND operation IN (''assign_members'',''create_work'',''complete_work''))
 OR (kind=''workitem'' AND operation IN (''create'',''complete'',''cancel''))
 OR (kind=''knowledge'' AND operation IN (''scope'',''retry'',''index_retry'',''cancel'',''remove'',''correction_save'',''correction_submit'',''artifact_import''))))',predicate);
END $$;
