UPDATE agent_conversations c
SET title='微信-小易', title_source='manual', title_turn_id=NULL
FROM weixin_bindings b
WHERE b.conversation_id=c.id AND b.user_id=c.owner_id
  AND c.kind='private' AND c.title_source IN ('default','fallback','generated');
