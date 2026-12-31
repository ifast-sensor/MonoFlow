using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
 const string WeixinColumns="b.id,b.user_id,b.conversation_id,b.peer,b.bot,b.generation,b.credential,b.endpoint,b.site,b.cursor,b.state,b.challenge,b.deadline,b.attempts";
 const string WeixinNotifications=",b.notifications_enabled,b.last_notification_at";
 const string WeixinOwner=" FROM weixin_bindings b JOIN users u ON u.id=b.user_id AND u.active LEFT JOIN customers customer ON customer.id=u.customer_id JOIN agent_conversations c ON c.id=b.conversation_id AND c.company_id=u.company_id AND c.owner_id=u.id AND c.kind='private' AND NOT c.closed AND NOT c.archived WHERE (u.customer_id IS NULL OR customer.active) ";
 public Task<WeixinBinding?> WeixinForUserAsync(Guid user)=>One<WeixinBinding>("SELECT "+WeixinColumns+",EXISTS(SELECT 1 FROM weixin_messages m WHERE m.binding_id=b.id AND m.phase='failed' AND m.completed_at>=now()-interval '7 days') has_failures"+WeixinNotifications+" FROM weixin_bindings b WHERE b.user_id=@user",new{user});
 public Task<IReadOnlyList<WeixinBinding>> WeixinConnectionsAsync()=>Query<WeixinBinding>("SELECT "+WeixinColumns+",false has_failures"+WeixinNotifications+WeixinOwner+"AND (b.state='active' OR (b.state='pairing' AND b.deadline>now()))");
 // Keep the validated generation stable through a write transaction.
 public Task<bool> ActiveWeixinAsync(Guid generation,Guid user)=>One<bool>("SELECT EXISTS(SELECT 1 "+WeixinOwner+
  "AND b.generation=@generation AND b.user_id=@user AND b.state='active'"+(readOnly?"":" FOR SHARE OF b")+")",new{generation,user});
 public async Task SaveWeixinBindingAsync(Actor actor,WeixinBinding binding){
  Changed(await Execute("""
   INSERT INTO weixin_bindings(id,user_id,conversation_id,peer,bot,generation,credential,endpoint,site,cursor,state,challenge,deadline)
   VALUES (@Id,@UserId,@ConversationId,@Peer,@Bot,@Generation,@Credential,@Endpoint,@Site,@Cursor,@State,@Challenge,@Deadline)
   ON CONFLICT(id) DO UPDATE SET bot=excluded.bot,generation=excluded.generation,credential=excluded.credential,endpoint=excluded.endpoint,
   site=excluded.site,cursor=excluded.cursor,reply_context='',last_notification_at=0,state='pairing',attempts=0,challenge=excluded.challenge,deadline=excluded.deadline
   WHERE weixin_bindings.user_id=excluded.user_id AND weixin_bindings.peer=excluded.peer AND weixin_bindings.state<>'active'
   """,binding));
  await ClosePreviousNotificationAttemptsAsync(binding.Id);
  await Audit(actor,"weixin.connect",binding.Id,"个人微信扫码绑定");
 }
 public async Task RemoveWeixinAsync(Actor actor,Guid generation){
  var id=await One<Guid?>("DELETE FROM weixin_bindings WHERE user_id=@Id AND generation=@generation RETURNING id",new{actor.Id,generation});
  if(id is null)throw new RuleViolation("绑定已变化，请刷新后再解除绑定。");
  await Audit(actor,"weixin.disconnect",id.Value,"解除个人微信绑定");
 }
 public Task<WeixinBinding?> LockWeixinForReceiveAsync(WeixinBinding expected)=>One<WeixinBinding>("SELECT "+WeixinColumns+",false has_failures"+WeixinNotifications+WeixinOwner+
  "AND b.user_id=@UserId AND b.generation=@Generation AND b.cursor=@Cursor AND (b.state='active' OR (b.state='pairing' AND b.deadline>now())) FOR UPDATE OF b",expected);
 public async Task AdvanceWeixinCursorAsync(Guid generation,string cursor)=>Changed(await Execute("UPDATE weixin_bindings SET cursor=@cursor WHERE generation=@generation",new{generation,cursor}));
 public async Task<bool> AddWeixinMessageAsync(WeixinMessage message)=>await Execute("""
  INSERT INTO weixin_messages(id,binding_id,external_id,payload,phase,proposal_id,completed_at)
  SELECT @Id,@BindingId,@ExternalId,@Payload,@Phase,@ProposalId,CASE WHEN @Phase='done' THEN now() END
  WHERE NOT EXISTS (SELECT 1 FROM weixin_seen WHERE binding_id=@BindingId AND external_id=@ExternalId)
  ON CONFLICT (binding_id,external_id) DO NOTHING
  """,message)==1;
 public async Task<bool> UpsertWeixinReceiptAsync(WeixinMessage message)=>await Execute("""
  INSERT INTO weixin_messages(id,binding_id,external_id,payload,phase,proposal_id,completed_at,web_confirmation_only)
  SELECT @Id,@BindingId,@ExternalId,@Payload,@Phase,@ProposalId,NULL,false
  WHERE NOT EXISTS (SELECT 1 FROM weixin_seen WHERE binding_id=@BindingId AND external_id=@ExternalId)
  ON CONFLICT (binding_id,external_id) DO UPDATE SET
   sequence=DEFAULT,payload=excluded.payload,phase='receipt',proposal_id=excluded.proposal_id,completed_at=NULL,
   retry_after='-infinity',failures=0,failure='',web_confirmation_only=false
  WHERE weixin_messages.phase='receipt'
  """,message)==1;
 // Receive holds the binding lock until its cursor commits. Take the same lock when moving
 // an inbound key from the queue to the archive so a concurrent replay always sees one copy.
 public Task<int> PruneWeixinMessagesAsync()=>One<int>($$"""
  WITH interrupted AS (
   SELECT id FROM weixin_messages WHERE phase='notification_sending' AND retry_after<=now()
   ORDER BY retry_after LIMIT 1000 FOR UPDATE SKIP LOCKED
  ), settled AS (
   UPDATE weixin_messages SET {{UnconfirmedNotification}} WHERE id IN (SELECT id FROM interrupted) RETURNING id
  ), expired AS (
   SELECT m.id FROM weixin_messages m JOIN weixin_bindings b ON b.id=m.binding_id
   WHERE m.phase IN ('done','failed') AND m.completed_at<now()-interval '7 days'
   ORDER BY m.completed_at LIMIT 1000 FOR UPDATE OF b,m SKIP LOCKED
  ), removed AS (
   DELETE FROM weixin_messages m USING expired WHERE m.id=expired.id RETURNING m.binding_id,m.external_id
  ), archived AS (
   INSERT INTO weixin_seen(binding_id,external_id)
   SELECT binding_id,external_id FROM removed WHERE external_id LIKE 'in/%' ON CONFLICT DO NOTHING
  )
  SELECT ((SELECT count(*) FROM removed)+(SELECT count(*) FROM settled))::int
  """);
 public Task RememberWeixinContextAsync(Guid generation,string context)=>Execute("UPDATE weixin_bindings SET reply_context=@context WHERE generation=@generation AND state='active'",new{generation,context});
 public Task<string?> WeixinContextAsync(Guid generation)=>One<string>("SELECT reply_context FROM weixin_bindings WHERE generation=@generation AND state='active'",new{generation});
 public Task DelayWeixinMessageAsync(Guid id,int seconds)=>Execute("UPDATE weixin_messages SET retry_after=now()+@seconds*interval '1 second' WHERE id=@id AND phase<>'done'",new{id,seconds});
 public Task SetWeixinPairingAsync(Guid generation,bool matched)=>Execute("""
  UPDATE weixin_bindings SET attempts=attempts+1,state=CASE WHEN @matched THEN 'active' WHEN attempts>=4 THEN 'offline' ELSE state END,
  challenge=CASE WHEN @matched OR attempts>=4 THEN '' ELSE challenge END,credential=CASE WHEN NOT @matched AND attempts>=4 THEN '' ELSE credential END
  WHERE generation=@generation AND state='pairing' AND deadline>now()
  """,new{generation,matched});
 public Task PauseWeixinAsync(Guid generation)=>Execute("UPDATE weixin_bindings SET state='offline',credential='',challenge='' WHERE generation=@generation",new{generation});
 public Task<IReadOnlyList<WeixinMessage>> PendingWeixinAsync(Guid binding,bool media=false)=>Query<WeixinMessage>("""
  SELECT m.id,m.binding_id,m.external_id,m.payload,m.phase,m.proposal_id,m.failures,m.received_at,m.web_confirmation_only
  FROM weixin_messages m LEFT JOIN agent_proposals p ON p.id=m.proposal_id
  WHERE m.binding_id=@binding AND m.phase NOT IN ('done','failed','notification_sending') AND (m.phase='media')=@media AND m.retry_after<=now()
   AND (m.phase<>'receipt' OR ((p.id IS NULL OR p.state<>'pending' OR p.expires_at<=now()) AND NOT EXISTS(
       SELECT 1 FROM weixin_messages response JOIN agent_turns turn ON turn.id=response.id
       WHERE response.binding_id=m.binding_id AND response.proposal_id=m.proposal_id AND response.phase IN ('input','answer')
       AND (turn.policy_json::jsonb->>'confirmedProposalId')=m.proposal_id::text)))
   AND (@media OR m.phase NOT IN ('input','answer','notice') OR NOT EXISTS(SELECT 1 FROM weixin_messages prior WHERE prior.binding_id=m.binding_id
       AND prior.phase IN ('media','input','answer','notice') AND prior.sequence<m.sequence))
  ORDER BY (m.phase='notification'),m.sequence LIMIT 100
  """,new{binding,media});
 public Task<IReadOnlyList<WeixinMessage>> WeixinPendingConfirmationNoticesAsync(Guid binding,bool requireIdle=false)=>Query<WeixinMessage>("""
  SELECT m.id,m.binding_id,m.external_id,m.payload,m.phase,m.proposal_id,m.failures,m.received_at,
   (m.web_confirmation_only OR EXISTS(
    SELECT 1 FROM weixin_messages newer WHERE newer.binding_id=m.binding_id
    AND newer.external_id LIKE 'receipt/%' AND newer.sequence>m.sequence)) AS web_confirmation_only
  FROM weixin_messages m JOIN agent_proposals p ON p.id=m.proposal_id
  WHERE m.binding_id=@binding AND m.external_id LIKE 'receipt/%' AND m.phase='receipt'
  AND p.state='pending' AND p.expires_at>now()
  AND (NOT @requireIdle OR NOT EXISTS(SELECT 1 FROM weixin_messages waiting WHERE waiting.binding_id=@binding AND waiting.phase IN ('media','input','answer','outputs')))
  ORDER BY m.sequence DESC LIMIT 2
  """,new{binding,requireIdle});
 public Task RefreshWeixinReceiptAsync(Guid id,string payload)=>Execute("UPDATE weixin_messages SET sequence=DEFAULT,payload=@payload WHERE id=@id AND phase='receipt'",new{id,payload});
 public Task CompleteWeixinReceiptAsync(Guid binding,Guid proposal)=>Execute("""
  UPDATE weixin_messages SET phase='done',payload='',completed_at=now(),retry_after='-infinity',failures=0,failure=''
  WHERE binding_id=@binding AND external_id=@key AND phase='receipt'
  """,new{binding,key="receipt/"+proposal});
 public Task<WeixinMessage?> NextWeixinInputAsync(Guid binding,Guid after)=>One<WeixinMessage>("""
  SELECT m.id,m.binding_id,m.external_id,m.payload,m.phase,m.proposal_id,m.failures,m.received_at,m.web_confirmation_only
  FROM weixin_messages head JOIN weixin_messages m ON m.binding_id=head.binding_id AND m.sequence>head.sequence
  WHERE head.binding_id=@binding AND head.id=@after AND m.external_id LIKE 'in/%'
  ORDER BY m.sequence LIMIT 1
  """,new{binding,after});
 public Task SaveWeixinChunkAsync(Guid message,Guid upload,int part,byte[] data)=>Execute("INSERT INTO weixin_media_chunks(message_id,upload_id,part,data) VALUES(@message,@upload,@part,@data)",new{message,upload,part,data});
 public async Task<byte[]> WeixinChunkAsync(Guid message,Guid upload,int part)=>await One<byte[]>("SELECT data FROM weixin_media_chunks WHERE message_id=@message AND upload_id=@upload AND part=@part",new{message,upload,part})??throw new InvalidDataException("微信暂存附件不完整。");
 public Task<bool> LockWeixinMessageAsync(Guid generation,Guid id,string phase)=>One<bool>("SELECT true "+WeixinOwner+
  "AND b.generation=@generation AND b.state='active' AND EXISTS(SELECT 1 FROM weixin_messages m WHERE m.id=@id AND m.binding_id=b.id AND m.phase=@phase FOR UPDATE OF m) FOR UPDATE OF b",new{generation,id,phase});
 public Task RecordWeixinFailureAsync(Guid id,string phase,string reason,string payload,int failures,int delay)=>Execute("""
  UPDATE weixin_messages SET phase=@phase, failure=@reason, failures=@failures,payload=@payload,
   completed_at=CASE WHEN @phase='failed' THEN now() END,retry_after=now()+@delay*interval '1 second' WHERE id=@id;
  DELETE FROM weixin_media_chunks WHERE message_id=@id AND @phase='failed'
  """,new{id,phase,reason,payload,failures,delay});
 public Task FinishWeixinMessageAsync(Guid id,string phase,string payload)=>Execute("UPDATE weixin_messages SET phase=@phase,payload=@payload,failures=0,failure=CASE WHEN @phase='failed' THEN failure ELSE '' END,completed_at=CASE WHEN @phase IN ('done','failed') THEN now() END,retry_after='-infinity' WHERE id=@id;DELETE FROM weixin_media_chunks WHERE message_id=@id AND @phase IN ('answer','done','failed')",new{id,phase,payload});
}
