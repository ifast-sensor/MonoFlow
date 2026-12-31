-- 群聊确认方式按成员保存，避免一人切换后改变其他成员的写入授权。
ALTER TABLE public.conversation_members
 ADD COLUMN IF NOT EXISTS confirmation_mode text NOT NULL DEFAULT 'manual'
 CONSTRAINT conversation_members_confirmation_mode_check CHECK (confirmation_mode IN ('manual','automatic'));
