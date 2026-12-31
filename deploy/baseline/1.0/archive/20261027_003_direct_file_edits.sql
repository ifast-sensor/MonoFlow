-- 文件编辑改为直接执行：保留 confirmed 记录作为结果与审计，不再需要人工确认。
ALTER TABLE public.agent_proposals DROP CONSTRAINT IF EXISTS agent_proposals_confirmation_source_check;
ALTER TABLE public.agent_proposals ADD CONSTRAINT agent_proposals_confirmation_source_check
 CHECK (confirmation_source = ANY (ARRAY[''::text, 'manual'::text, 'automatic'::text, 'direct'::text]));