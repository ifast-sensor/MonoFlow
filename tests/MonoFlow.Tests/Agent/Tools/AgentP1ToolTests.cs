using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
// P1 adds deletion, parameter definitions, product images, knowledge lifecycle and history. Visibility,
// required keys, routing and the revision extension are all pinned here.
public sealed class AgentP1ToolTests
{
 static Actor Internal(params string[] codes)=>new(Guid.NewGuid(),Guid.NewGuid(),"test",true,codes.Select(c=>new Grant(c,DataScope.All)).ToArray());
 static Actor Customer(params string[] codes)=>new(Guid.NewGuid(),Guid.NewGuid(),"customer",true,codes.Select(c=>new Grant(c,DataScope.All)).ToArray()){CustomerId=Guid.NewGuid()};
 static IReadOnlyList<AgentTool> Catalog(Actor actor)=>AgentService.AvailableTools(actor,stateActions:true);
 static bool Has(Actor actor,string name)=>Catalog(actor).Any(t=>t.Name==name);
 static AgentTool Tool(Actor actor,string name)=>Catalog(actor).Single(t=>t.Name==name);
 static string[] Required(AgentTool tool)=>tool.Schema.GetProperty("required").EnumerateArray().Select(x=>x.GetString()!).ToArray();
 [Fact]public void P1_tools_follow_their_grants()
 {
  Assert.True(Has(Internal("customer.view","customer.delete"),"prepare_record_deletion"));
  Assert.False(Has(Internal("customer.view"),"prepare_record_deletion"));
  Assert.True(Has(Internal("product.view","product.write"),"prepare_parameter_definition"));
  Assert.True(Has(Internal("product.view","product.write"),"prepare_product_image"));
  Assert.True(Has(Internal("knowledge.view"),"get_knowledge_document"));
  Assert.True(Has(Internal("knowledge.view"),"get_knowledge_correction"));
  Assert.True(Has(Internal("knowledge.view","knowledge.write"),"prepare_knowledge_scope"));
  Assert.True(Has(Internal("knowledge.view","knowledge.write"),"prepare_knowledge_version"));
  Assert.True(Has(Internal("knowledge.view","knowledge.write"),"prepare_knowledge_action"));
  Assert.True(Has(Internal("knowledge.view","knowledge.write"),"prepare_knowledge_correction"));
  Assert.True(Has(Internal("order.view"),"get_document_history"));
  Assert.False(Has(Internal("knowledge.view"),"prepare_knowledge_scope"));
 }
 [Fact]public void Customer_actor_never_sees_internal_p1_tools()
 {
  var actor=Customer("customer.delete","product.write","knowledge.write","order.view");
  Assert.DoesNotContain(Catalog(actor),t=>t.Name is "prepare_record_deletion" or "prepare_parameter_definition" or "prepare_product_image" or "get_knowledge_document" or "get_knowledge_correction" or "prepare_knowledge_scope" or "prepare_knowledge_version" or "prepare_knowledge_action" or "prepare_knowledge_correction" or "get_document_history");
 }
 [Fact]public void P1_prepare_tools_declare_their_keys()
 {
  Assert.Equal(new[]{"kind","items"},Required(Tool(Internal("customer.view","customer.delete"),"prepare_record_deletion")));
  Assert.Equal(new[]{"categoryId","key","label","kind","unit","required","sortOrder","active"},Required(Tool(Internal("product.view","product.write"),"prepare_parameter_definition")));
  Assert.Equal(new[]{"action","productId"},Required(Tool(Internal("product.view","product.write"),"prepare_product_image")));
  Assert.Equal(new[]{"documentId","scope","products"},Required(Tool(Internal("knowledge.view","knowledge.write"),"prepare_knowledge_scope")));
  Assert.Equal(new[]{"documentId","fileId"},Required(Tool(Internal("knowledge.view","knowledge.write"),"prepare_knowledge_version")));
  Assert.Equal(new[]{"documentId","action"},Required(Tool(Internal("knowledge.view","knowledge.write"),"prepare_knowledge_action")));
  Assert.Equal(new[]{"documentId","action"},Required(Tool(Internal("knowledge.view","knowledge.write"),"prepare_knowledge_correction")));
  Assert.Equal(new[]{"documentId"},Required(Tool(Internal("knowledge.view"),"get_knowledge_correction")));
  Assert.Equal(new[]{"kind","id","sections"},Required(Tool(Internal("order.view"),"get_document_history")));
 }
 [Fact]public void P1_descriptions_route_to_the_neighbouring_tool()
 {
  Assert.Contains("prepare_sku_delete",Tool(Internal("customer.view","customer.delete"),"prepare_record_deletion").Description);
  var parameter=Tool(Internal("product.view","product.write"),"prepare_parameter_definition");
  Assert.Contains("prepare_product_parameters",parameter.Description);
  Assert.Contains("完整回执",parameter.Description);
  Assert.Contains("并行",parameter.Description);
  Assert.Contains("回执登记分类版本",Tool(Internal("product.view"),"list_product_categories").Description);
  Assert.Contains("完整回执",Tool(Internal("product.view","product.write"),"prepare_product_category").Description);
  Assert.Contains("prepare_product_update",Tool(Internal("product.view","product.write"),"prepare_product_image").Description);
  Assert.Contains("prepare_product_document_link",Tool(Internal("knowledge.view","knowledge.write"),"prepare_knowledge_scope").Description);
  Assert.Contains("prepare_product_document",Tool(Internal("knowledge.view","knowledge.write"),"prepare_knowledge_version").Description);
  Assert.Contains("prepare_knowledge_access",Tool(Internal("knowledge.view","knowledge.write"),"prepare_knowledge_action").Description);
  Assert.Contains("search_knowledge",Tool(Internal("knowledge.view"),"get_knowledge_document").Description);
  Assert.Contains("get_quotation",Tool(Internal("order.view"),"get_document_history").Description);
 }
 [Fact]public void Quote_and_contract_reads_accept_a_revision_but_orders_do_not()
 {
  var quotation=Tool(Internal("quotation.view"),"get_quotation").Schema.GetProperty("properties");
  var contract=Tool(Internal("contract.view"),"get_contract").Schema.GetProperty("properties");
  var order=Tool(Internal("order.view"),"get_order").Schema.GetProperty("properties");
  Assert.True(quotation.TryGetProperty("revision",out _));
  Assert.True(contract.TryGetProperty("revision",out _));
  Assert.False(order.TryGetProperty("revision",out _));
 }
}
