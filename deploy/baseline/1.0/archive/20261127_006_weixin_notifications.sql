ALTER TABLE weixin_bindings
 ADD COLUMN notifications_enabled boolean NOT NULL DEFAULT false,
 ADD COLUMN last_notification_at bigint NOT NULL DEFAULT 0;

ALTER TABLE agent_scheduled_tasks
 ADD COLUMN notify_weixin_success boolean NOT NULL DEFAULT false;

ALTER TABLE weixin_messages DROP CONSTRAINT weixin_messages_phase_check,
 ADD CONSTRAINT weixin_messages_phase_check CHECK (phase IN ('media','notice','input','welcome','answer','receipt','outputs','file','notification','done','failed'));
