ALTER TABLE weixin_messages ADD COLUMN web_confirmation_only boolean NOT NULL DEFAULT false;

-- Existing unresolved deliveries can also overlap a confirmation offered before the upgrade.
UPDATE weixin_messages message SET web_confirmation_only=true
WHERE (message.phase='receipt' OR (message.phase='input' AND message.proposal_id IS NOT NULL)) AND EXISTS (
 SELECT FROM weixin_messages notice WHERE notice.binding_id=message.binding_id AND
 (notice.phase='notification_sending' OR (notice.phase='notification' AND notice.failures>0)
  OR (notice.phase='failed' AND notice.failure IN ('notification/unconfirmed','notification/network','notification/timeout')))
);
