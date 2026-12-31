-- 待确认卡按各自回合保留；单轮唯一约束仍由 agent_proposals_draft_turn 保证。
DROP INDEX IF EXISTS public.agent_one_pending_proposal;
CREATE INDEX IF NOT EXISTS agent_pending_proposals ON public.agent_proposals (company_id, conversation_id) WHERE state='pending';

-- 中断且尚未执行的确认可以重试；仍只允许一个正在执行的审批接续。
DROP INDEX IF EXISTS public.agent_one_continuation;
CREATE UNIQUE INDEX agent_one_continuation ON public.agent_turns (company_id, continuation_proposal_id) WHERE continuation_proposal_id IS NOT NULL AND state='running';
