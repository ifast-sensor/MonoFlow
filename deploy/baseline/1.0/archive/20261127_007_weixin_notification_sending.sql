ALTER TABLE weixin_messages DROP CONSTRAINT weixin_messages_phase_check,
 ADD CONSTRAINT weixin_messages_phase_check CHECK (phase IN ('media','notice','input','welcome','answer','receipt','outputs','file','notification','notification_sending','done','failed'));
