using System.Text.Json;
using System.Text.Json.Serialization;
namespace MonoFlow.Domain;

public sealed class OrderConfirmationSnapshot
{
    public Guid OrderId{get;set;}
    public long OrderVersion{get;set;}
    public string CaptureKind{get;set;}="";
    public DateTime CapturedAt{get;set;}
    public string CapturedByName{get;set;}="";
    [JsonIgnore] public string SnapshotJson{get;set;}="";
    public SalesDocument Document=>JsonSerializer.Deserialize<SalesDocument>(SnapshotJson)??throw new RuleViolation("订单快照无法读取。");
}
