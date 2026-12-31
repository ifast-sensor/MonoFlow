namespace MonoFlow.Domain;
public sealed class AgentConversation
{
 public bool TemporaryChat{get;set;}
 public string Origin{get;set;}="manual";
 public string ConfirmationMode{get;set;}="manual";
 public bool HasDeletedTurns{get;set;}
 public string Kind{get;set;}="private";public bool Closed{get;set;}public bool Archived{get;set;}public string TitleSource{get;set;}="default";public Guid? TitleTurnId{get;set;}public DateTime LastActivityAt{get;set;}public string Preview{get;set;}="";public long ContextRevision{get;set;}=1;public long MessageSequence{get;set;}
 public Guid Id{get;set;}public Guid OwnerId{get;set;}public string Title{get;set;}="";public string SecurityStamp{get;set;}="";public string GuardJson{get;set;}="{}";public DateTime CreatedAt{get;set;}public Guid? TemplateId{get;set;}
}
public sealed record AgentOutputSelection(long Version,Guid[] Publications);
public sealed class AgentGuard {public Dictionary<Guid,long> Templates{get;set;}=[];public Dictionary<string,AgentOutputSelection> OutputSelections{get;set;}=[];public Dictionary<string,long> MasterEdits{get;set;}=[];public HashSet<Guid> KnowledgeDocuments{get;set;}=[];public HashSet<Guid> Outputs{get;set;}=[];public HashSet<Guid> Artifacts{get;set;}=[];public HashSet<Guid> Files{get;set;}=[];public HashSet<Guid> AttachmentReads{get;set;}=[];public List<KnowledgeReference> Knowledge{get;set;}=[];public Dictionary<string,long> CommercialEdits{get;set;}=[];public Dictionary<Guid,long> ShipmentEdits{get;set;}=[];public Dictionary<Guid,long> ContractEdits{get;set;}=[];public Dictionary<Guid,long> LoanEdits{get;set;}=[];public HashSet<Guid> ContractSources{get;set;}=[];public HashSet<Guid> ShipmentSources{get;set;}=[];public HashSet<Guid> Customers{get;set;}=[];public HashSet<Guid> Products{get;set;}=[];public bool ProductPrices{get;set;}public List<AgentDocumentReference> Documents{get;set;}=[];
 // 汇总来源只用于历史权限核验，不作为已读取合同的操作依据。
 public HashSet<Guid> PastTurns{get;set;}=[];
 public bool InternalMemory{get;set;}
 public HashSet<Guid> ReceiptContracts{get;set;}=[];
 // Collaboration, delivery and comment tools only accept identities a prior authorized read returned here.
 // Values are the owning document/product version observed together with the identity.
 public HashSet<Guid> People{get;set;}=[];public Dictionary<Guid,long> WorkItems{get;set;}=[];public Dictionary<Guid,long> Comments{get;set;}=[];public Dictionary<Guid,long> Attachments{get;set;}=[];public Dictionary<Guid,long> ProductImages{get;set;}=[];public Dictionary<Guid,long> ParameterDefinitions{get;set;}=[];public Dictionary<Guid,long> Categories{get;set;}=[];public Dictionary<Guid,long> DeliveryWorks{get;set;}=[];}
public sealed record AgentDocumentReference(string Kind,Guid Id,string Number,bool Amounts);
public sealed record AgentMessageFile(Guid TurnId,Guid Id,string Name,string ContentType,long Size,string Sha256);
public sealed class AgentTurn
{
 public const string RestrictedMessage="这条历史答复的资料访问权限当前无法核验，暂时隐藏。你可以继续使用此会话。";
 public HashSet<string> UnavailableSources{get;set;}=[];
 public bool ContentRestricted{get;set;}
 public IReadOnlyList<AgentMessageFile> Attachments{get;set;}=[];
 public Guid? ContinuationProposalId{get;set;}
 public Guid Id{get;set;}public Guid ConversationId{get;set;}public string Input{get;set;}="";public string Answer{get;set;}="";public string State{get;set;}="running";public string Error{get;set;}="";public Guid? ModelVersionId{get;set;}public Guid? AuthorId{get;set;}public string AuthorName{get;set;}="";public Guid? ExecutorUserId{get;set;}public long Sequence{get;set;}public long ContextRevision{get;set;}=1;public string AudienceStamp{get;set;}="";public string GuardJson{get;set;}="{}";public bool InvokeAgent{get;set;}=true;public string PolicyJson{get;set;}="";public DateTime CreatedAt{get;set;}public DateTime Deadline{get;set;}
}
public sealed class AgentProposal
{
 public HashSet<string> UnavailableSources{get;set;}=[];
 public bool ResultUnavailable{get;set;}
 public string ConfirmationSource{get;set;}="";
 public string ConfirmationReason{get;set;}="";
 public string ConfirmationBlockedReason{get;set;}="";
 public bool ApprovalReady{get;set;}
 public bool IsOpenForReview()=>State=="pending"&&ExpiresAt>DateTime.UtcNow;
 public bool HasConfirmationCard()=>ApprovalReady&&IsOpenForReview();
 public string? ConfirmationCardUrl()=>HasConfirmationCard()?$"/xiaoyi/{ConversationId}?message={TurnId}":null;
 public string Operation{get;set;}="create";
 public Guid Id{get;set;}public Guid ConversationId{get;set;}public Guid TurnId{get;set;}public Guid? RequestedBy{get;set;}public Guid? ExecutorUserId{get;set;}public long ContextRevision{get;set;}=1;public string AudienceStamp{get;set;}="";public string Kind{get;set;}="";public string PayloadJson{get;set;}="";public string PreviewJson{get;set;}="";public string Hash{get;set;}="";public string State{get;set;}="pending";public Guid? ResultId{get;set;}public string ResultNumber{get;set;}="";public DateTime ExpiresAt{get;set;}public DateTime CreatedAt{get;set;}
}
public sealed record AgentQuotePreview(string Kind,Guid OwnerId,string OwnerName,Guid CustomerId,string CustomerCode,string CustomerName,long CustomerVersion,DateOnly Date,DateOnly? ValidUntil,string Recipient,string Phone,string Address,string Terms,string DiscountReason,decimal? NegotiatedGross,PricingTotals Totals,bool NeedsReview,List<SalesLine> Lines){[System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public string? PriceBasis{get;init;}public ContactSnapshot? Contact{get;init;}
 [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] public Guid ExecutorId{get;init;}
 [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public string? ExecutorName{get;init;}
 // 空标题不写入预览，兼容升级前待确认卡的摘要校验。
 [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
 public string? Title{get;init;}
}
public sealed record AgentTurnCursor(long Sequence,DateTime CreatedAt,Guid Id)
{
 public static AgentTurnCursor From(AgentTurn turn)=>new(turn.Sequence,turn.CreatedAt,turn.Id);
}
public sealed record AgentTurnWindow(AgentTurnCursor? Before=null,AgentTurnCursor? From=null,int Limit=20,Guid? Target=null,bool DeferHistory=false);
public sealed record AgentTurnPage(IReadOnlyList<AgentTurn> Turns,bool HasEarlier);
public sealed record AgentConversationView(AgentConversation Conversation,IReadOnlyList<AgentTurn> Turns,IReadOnlyList<AgentProposal> Proposals){public string EventAccessRevision{get;init;}="";public bool HasEarlier{get;init;}public IReadOnlyList<AgentProgressEvent> Events{get;init;}=[];public IReadOnlyList<KnowledgeReference> Knowledge{get;init;}=[];public IReadOnlyList<AgentDocumentReference> Documents{get;init;}=[];public Guid ViewerId{get;init;}public IReadOnlyList<ConversationMember> Members{get;init;}=[];}
public sealed record AgentShipmentPreview(Guid? OrderId,string OrderNumber,long OrderVersion,string CustomerName,Guid ExecutorId,string ExecutorName,DateOnly Date,DateOnly? PlannedDate,string Recipient,string Phone,string Address,string AddressReason,string Carrier,string TrackingNo,bool RequiresSignedContract,bool ContractSigned,List<AgentShipmentPreviewLine> Lines){[System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public string? Title{get;init;}[System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public string? OverageReason{get;init;}public Guid? RecipientContactId{get;init;}public Guid? ShippingAddressId{get;init;}public string SourceKind{get;init;}="order";public Guid? LoanId{get;init;}public string LoanNumber{get;init;}="";public long LoanVersion{get;init;}public string Purpose{get;init;}="sale";}
public sealed record AgentShipmentPreviewLine(Guid? OrderItemId,int Position,string ProductCode,string ProductName,string Unit,decimal Ordered,decimal Shipped,decimal Remaining,decimal Quantity,DateOnly? DeliveryDate,string ParameterSnapshot){[System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public string? SourceOrderNumber{get;init;}
 public string GroupName{get;init;}="";public string SpecificationJson{get;init;}="{}";public Guid Id{get;init;}public Guid? LoanItemId{get;init;}public Guid ProductId{get;init;}public Guid? SpecificationId{get;init;}public IReadOnlyList<string> Serials{get;init;}=[];}
public sealed record AgentContractPreview(Guid OrderId,string OrderNumber,long OrderVersion,string CustomerName,Guid ExecutorId,string ExecutorName,DateOnly Date,string Title,string ExternalNumber,DateOnly? EffectiveFrom,DateOnly? EffectiveTo,string Terms,string Currency,decimal? Amount,List<PaymentMilestone> Payments,List<AgentContractPreviewLine> Lines){[System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]public bool IndependentRental{get;init;}[System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]public Guid CustomerId{get;init;}public Guid? SigningPartyId{get;init;}public SigningPartyProfile? SigningParty{get;init;}public ContactSnapshot? Contact{get;init;}public string CounterpartySigner{get;init;}="";public string CounterpartySignerTitle{get;init;}="";[System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]public Guid OwnerId{get;init;}[System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public string? OwnerName{get;init;}[System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public string? DifferentOrderOwnerName{get;init;}}
public sealed record AgentContractPreviewLine(int Position,string ProductCode,string ProductName,string Unit,decimal Quantity,decimal? UnitPrice,decimal? DiscountPercent,decimal? TaxRate,decimal? AllocatedDiscount,decimal? Net,decimal? Tax,decimal? Gross,DateOnly? DeliveryDate,string ParameterSnapshot){public string GroupName{get;init;}="";public string SpecificationJson{get;init;}="{}";[System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public decimal? GrossUnitPrice{get;init;}
 [System.Text.Json.Serialization.JsonIgnore]public decimal? InclusiveUnitPrice=>PricingCalculator.InclusiveUnitPrice(GrossUnitPrice,UnitPrice,TaxRate);}

public sealed class AgentContractInput
{
 public Guid? OwnerId{get;set;}
 public ContactSnapshot? Contact{get;set;}public string CounterpartySigner{get;set;}="";public string CounterpartySignerTitle{get;set;}="";
 public Guid OrderId{get;set;}public DateOnly Date{get;set;}public string Title{get;set;}="";public string ExternalNumber{get;set;}="";public string Terms{get;set;}="";public DateOnly? EffectiveFrom{get;set;}public DateOnly? EffectiveTo{get;set;}public List<AgentContractPayment> Payments{get;set;}=[];
}
public sealed record AgentContractPayment(string Label,string Trigger,DateOnly? DueDate,decimal Amount);

public sealed record AgentContractValues(string Title,string ExternalNumber,DateOnly? EffectiveFrom,DateOnly? EffectiveTo,string Terms,List<PaymentMilestone> Payments){public Guid? SigningPartyId{get;init;}public SigningPartyProfile? SigningParty{get;init;}public ContactSnapshot? Contact{get;init;}public string CounterpartySigner{get;init;}="";public string CounterpartySignerTitle{get;init;}="";}
public sealed record AgentContractUpdatePreview(Guid Id,string Number,long Version,int Revision,Guid VersionId,Guid OrderId,string OrderNumber,long OrderVersion,string CustomerName,Guid OwnerId,string OwnerName,Guid ExecutorId,string ExecutorName,DateOnly Date,decimal? Amount,AgentContractValues Before,AgentContractValues After,List<AgentContractPreviewLine> Lines)
{
 [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public ContractOrderReview? OrderReview{get;init;}
}
public sealed record ContractOrderReview(decimal? PreviousAmount,List<SalesLine> PreviousLines,List<SalesLine> ReviewedLines);

public sealed record AgentShipmentValues(DateOnly? PlannedDate,string Recipient,string Phone,string Address,string AddressReason,string Carrier,string TrackingNo){[System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public string? Title{get;init;}[System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public string? OverageReason{get;init;}public Guid? RecipientContactId{get;init;}public Guid? ShippingAddressId{get;init;}public string Purpose{get;init;}="sale";}
public sealed record AgentShipmentUpdateLine(Guid? OrderItemId,int Position,string ProductCode,string ProductName,string Unit,decimal Ordered,decimal Shipped,decimal Remaining,decimal? Before,decimal? After,DateOnly? DeliveryDate,string ParameterSnapshot){[System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public string? SourceOrderNumber{get;init;}
 public string GroupName{get;init;}="";public string SpecificationJson{get;init;}="{}";
 public string? BeforeSpecificationJson{get;init;}
 [System.Text.Json.Serialization.JsonIgnore] public bool SpecificationChanged=>Before.HasValue&&After.HasValue&&BeforeSpecificationJson is not null&&System.Text.Json.JsonSerializer.Serialize(LineSpecification.Read(BeforeSpecificationJson))!=System.Text.Json.JsonSerializer.Serialize(LineSpecification.Read(SpecificationJson));
 [System.Text.Json.Serialization.JsonIgnore] public bool Changed=>Before!=After||!BeforeSerials.SequenceEqual(AfterSerials)||SpecificationChanged;
 public Guid Id{get;init;}public Guid? LoanItemId{get;init;}public Guid ProductId{get;init;}public Guid? SpecificationId{get;init;}public IReadOnlyList<string> BeforeSerials{get;init;}=[];public IReadOnlyList<string> AfterSerials{get;init;}=[];}
public sealed record AgentShipmentUpdatePreview(Guid Id,string Number,long Version,Guid? OrderId,string OrderNumber,long OrderVersion,string CustomerName,Guid ExecutorId,string ExecutorName,DateOnly Date,AgentShipmentValues Before,AgentShipmentValues After,bool RequiresSignedContract,bool ContractSigned,List<AgentShipmentUpdateLine> Lines){public string SourceKind{get;init;}="order";public Guid? LoanId{get;init;}public string LoanNumber{get;init;}="";public long LoanVersion{get;init;}}

public sealed record AgentCommercialInputLine(Guid? Id,Guid ProductId,decimal Quantity,decimal UnitPrice,decimal DiscountPercent,decimal TaxRate,DateOnly? DeliveryDate){public decimal? GrossUnitPrice{get;init;}public Guid? SpecificationId{get;init;}public List<SpecificationValue>? CustomSpecifications{get;init;}};

public sealed record AgentConversationCursor(DateTime LastActivityAt,Guid Id)
{
 public static AgentConversationCursor From(AgentConversation conversation)=>new(conversation.LastActivityAt,conversation.Id);
}
public sealed record AgentConversationPage(IReadOnlyList<AgentConversation> Items,bool HasMore);
