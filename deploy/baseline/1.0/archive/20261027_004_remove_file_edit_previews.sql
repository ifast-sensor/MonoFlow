-- 文件编辑已改为直接生成会话文件：旧 pending 预览不能再被确认，引用列和清理触发器一并回收。
UPDATE public.agent_proposals SET state='cancelled' WHERE kind IN ('pdf','word','excel') AND state='pending';
DROP TRIGGER IF EXISTS release_file_edit_preview ON public.agent_proposals;
DROP FUNCTION IF EXISTS public.release_file_edit_preview();
DROP TRIGGER IF EXISTS file_cleanup_reference ON public.agent_proposals;
ALTER TABLE public.agent_proposals DROP CONSTRAINT IF EXISTS agent_proposals_prepared_file_fkey;
ALTER TABLE public.agent_proposals DROP COLUMN IF EXISTS prepared_file_id;