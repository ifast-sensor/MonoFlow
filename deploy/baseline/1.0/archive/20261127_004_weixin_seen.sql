-- Live queue keys cover retries until the terminal row is archived.
ALTER TABLE weixin_messages ADD UNIQUE (binding_id,external_id);

-- Inbound keys whose queue rows were already pruned must survive the upgrade.
DELETE FROM weixin_seen s
WHERE s.external_id NOT LIKE 'in/%'
   OR EXISTS (SELECT 1 FROM weixin_messages m WHERE m.binding_id=s.binding_id AND m.external_id=s.external_id);
