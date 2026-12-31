using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
// Collaboration, work items and delivery assignment all need a real internal account id. The lookup is the
// lookup is available to active internal members; task assignment is authorized separately.
public sealed class AgentPeopleToolTests
{
 static Actor Internal(params string[] codes)=>new(Guid.NewGuid(),Guid.NewGuid(),"test",true,codes.Select(c=>new Grant(c,DataScope.All)).ToArray());
 static Actor Customer(params string[] codes)=>new(Guid.NewGuid(),Guid.NewGuid(),"customer",true,codes.Select(c=>new Grant(c,DataScope.All)).ToArray()){CustomerId=Guid.NewGuid()};
 static bool Has(Actor actor,string name)=>AgentService.AvailableTools(actor).Any(t=>t.Name==name);
 [Fact]public void People_lookup_does_not_require_assignment_permission()
 {
  Assert.True(Has(Internal("document.share"),"search_people"));
  Assert.True(Has(Internal("workitem.assign"),"search_people"));
  Assert.True(Has(Internal("deliverywork.assign"),"search_people"));
  Assert.True(Has(Internal("customer.view","product.view"),"search_people"));
  Assert.True(Has(Internal(),"search_people"));
  Assert.False(Has(Internal() with{Active=false},"search_people"));
 }
 [Fact]public void Customer_actor_never_sees_the_internal_directory()
 {
  Assert.False(Has(Customer("document.share","workitem.assign"),"search_people"));
 }
 [Fact]public void People_search_requires_a_term_and_leaves_page_optional()
 {
  var tool=AgentService.AvailableTools(Internal("document.share")).Single(t=>t.Name=="search_people");
  var required=tool.Schema.GetProperty("required").EnumerateArray().Select(x=>x.GetString()!).ToArray();
  Assert.Equal(new[]{"search"},required);
  Assert.DoesNotContain("page",required);
  // The catalog must send the model to the customer tools for customer records, not to the directory.
  Assert.Contains("search_customers",tool.Description);
 }
}
