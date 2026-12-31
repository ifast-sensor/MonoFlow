using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
// The P0 batch must appear exactly for the grants that can carry it, and each description must keep the
// neighbouring business tool as the explicit alternative so the model does not drift between them.
public sealed class AgentCollaborationToolTests
{
 static Actor Internal(params string[] codes)=>new(Guid.NewGuid(),Guid.NewGuid(),"test",true,codes.Select(c=>new Grant(c,DataScope.All)).ToArray());
 static Actor Customer(params string[] codes)=>new(Guid.NewGuid(),Guid.NewGuid(),"customer",true,codes.Select(c=>new Grant(c,DataScope.All)).ToArray()){CustomerId=Guid.NewGuid()};
 static IReadOnlyList<AgentTool> Catalog(Actor actor)=>AgentService.AvailableTools(actor,stateActions:true);
 static bool Has(Actor actor,string name)=>Catalog(actor).Any(t=>t.Name==name);
 static AgentTool Tool(Actor actor,string name)=>Catalog(actor).Single(t=>t.Name==name);
 [Fact]public void Collaboration_tools_follow_their_grants()
 {
  Assert.True(Has(Internal("quotation.view"),"get_document_collaboration"));
  Assert.False(Has(Internal("product.view","customer.view"),"get_document_collaboration"));
  Assert.True(Has(Internal("document.share"),"prepare_sharing"));
  Assert.False(Has(Internal("quotation.view","order.view","contract.view"),"prepare_sharing"));
  Assert.False(Has(Internal("workitem.complete"),"list_work_items"));
  Assert.True(Has(Internal("order.view","order.amount.read"),"list_work_items"));
  Assert.False(Has(Internal("document.share"),"list_work_items"));
  Assert.True(Has(Internal("order.view"),"get_order_delivery"));
  Assert.True(Has(Internal("order.view","order.amount.read"),"list_document_comments"));
  Assert.False(Has(Internal("order.view"),"list_document_comments"));
  Assert.True(Has(Internal("quotation.view","quotation.amount.read"),"prepare_copy_document"));
  Assert.True(Has(Internal("order.view","order.write"),"prepare_order_delivery"));
  Assert.True(Has(Internal("deliverywork.assign","order.view"),"prepare_delivery_action"));
 }
 [Fact]public void Customer_actor_never_sees_internal_collaboration()
 {
  var actor=Customer("document.share","workitem.assign","document.comment","order.view","quotation.view");
  Assert.DoesNotContain(Catalog(actor),t=>t.Name is "get_document_collaboration" or "prepare_sharing" or "list_work_items" or "prepare_work_item" or "get_order_delivery" or "prepare_delivery_action" or "list_document_comments" or "prepare_document_comment" or "prepare_copy_document" or "prepare_order_delivery" or "prepare_attachment_action");
 }
 [Fact]public void New_prepare_tools_declare_the_keys_the_validator_reads()
 {
  Assert.Equal(new[]{"targetType","id","ownerId","members","reason"},Required(Tool(Internal("document.share"),"prepare_sharing")));
  Assert.Equal(new[]{"action"},Required(Tool(Internal("workitem.assign"),"prepare_work_item")));
  Assert.Equal(new[]{"action","orderId"},Required(Tool(Internal("deliverywork.assign","order.view"),"prepare_delivery_action")));
  Assert.Equal(new[]{"kind","id","body"},Required(Tool(Internal("document.comment"),"prepare_document_comment")));
  Assert.Equal(new[]{"orderId"},Required(Tool(Internal("order.view","order.write"),"prepare_order_delivery")));
  Assert.Equal(new[]{"action"},Required(Tool(Internal("order.view","order.attachment.read"),"prepare_attachment_action")));
 }
 [Fact]public void Descriptions_route_to_the_neighbouring_business_tool()
 {
  Assert.Contains("prepare_business_action",Tool(Internal("deliverywork.assign","order.view"),"prepare_delivery_action").Description);
  Assert.Contains("prepare_shipment_update",Tool(Internal("order.view","order.write"),"prepare_order_delivery").Description);
  Assert.Contains("prepare_quotation_conversion",Tool(Internal("quotation.view","quotation.amount.read"),"prepare_copy_document").Description);
  Assert.Contains("prepare_work_item",Tool(Internal("order.view","order.amount.read"),"list_work_items").Description);
  Assert.Contains("get_order",Tool(Internal("deliverywork.assign","order.view"),"prepare_delivery_action").Description);
  var attachment=Tool(Internal("order.view","order.attachment.read"),"prepare_attachment_action").Description;
  Assert.Contains("双签件",attachment);Assert.Contains("直接归档",attachment);Assert.Contains("uploadFileId",attachment);
 }
 [Fact]public void Direct_reads_are_offered_inside_the_batch_tool()
 {
  var steps=Tool(Internal(PermissionCatalog.All.Select(p=>p.Code).ToArray()),"prepare_operations").Schema.GetProperty("properties").GetProperty("steps").GetProperty("items").GetProperty("properties").GetProperty("tool").GetProperty("enum").EnumerateArray().Select(x=>x.GetString()!).ToArray();
  Assert.Contains("prepare_sharing",steps);
  Assert.Contains("prepare_copy_document",steps);
  Assert.DoesNotContain("get_document_collaboration",steps);
 }
 static string[] Required(AgentTool tool)=>tool.Schema.GetProperty("required").EnumerateArray().Select(x=>x.GetString()!).ToArray();
}
