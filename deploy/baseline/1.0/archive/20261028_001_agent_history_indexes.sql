-- 打开会话与每次工具执行都要按会话取提案；此前只有 state='pending' 的部分索引，非 pending 查询只能全表扫描。
CREATE INDEX IF NOT EXISTS agent_proposals_conversation ON public.agent_proposals (company_id, conversation_id, created_at, id);

-- 未读提醒与待处理邀请每次页面刷新都要查，两张表只增不减；按用户取最近若干条需要走索引。
CREATE INDEX IF NOT EXISTS conversation_notice_unread ON public.conversation_notices (company_id, user_id, created_at DESC) WHERE read_at IS NULL AND dismissed_at IS NULL;
CREATE INDEX IF NOT EXISTS conversation_invitation_pending_user ON public.conversation_invitations (company_id, user_id, created_at DESC) WHERE state='pending';
