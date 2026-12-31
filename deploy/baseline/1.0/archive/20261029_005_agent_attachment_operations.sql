-- 小易附件提案区分“移除”和“签收回单登记”，旧白名单只允许笼统的 attachment。
DO $$ DECLARE predicate text; BEGIN
 SELECT pg_get_expr(conbin,conrelid) INTO predicate FROM pg_constraint
 WHERE conrelid='public.agent_proposals'::regclass AND conname='agent_proposals_operation_check';
 ALTER TABLE public.agent_proposals DROP CONSTRAINT agent_proposals_operation_check;
 EXECUTE format('ALTER TABLE public.agent_proposals ADD CONSTRAINT agent_proposals_operation_check CHECK ((%s) OR (operation IN (''attachment_remove'',''attachment_receipt'')))',predicate);
END $$;
