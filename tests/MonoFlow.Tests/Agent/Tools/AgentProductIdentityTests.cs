using System.Text.Json;
using MonoFlow.Application;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Brand_and_product_share_existing_atomic_operations()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);
  var steps=new object[]{
   new{key="brand",tool="prepare_product_brand",dependsOn=Array.Empty<string>(),arguments=(object)new{id=(Guid?)null,changes=new{name="Atomic brand"}}},
   new{key="product",tool="prepare_product",dependsOn=new[]{"brand"},arguments=(object)new{code="BRAND-ATOMIC",name="Atomic product",categoryId=product.CategoryId,unit="台",unitPrice=(decimal?)null,brandId=new Dictionary<string,string>{{"$ref","brand.id"}}}}
  };
  var prepared=await PrepareSequence(f,("list_product_categories",new{}),("prepare_operations",new{steps}));Assert.Empty(await f.Workspace.ProductBrandsAsync());
  await prepared.Agent.ConfirmAsync(prepared.Chat,prepared.Proposal.Id,prepared.Proposal.Hash);var brand=Assert.Single(await f.Workspace.ProductBrandsAsync());
  var created=Assert.Single((await f.Workspace.ProductPageAsync(new(){Search="BRAND-ATOMIC"})).Items);Assert.Equal(brand.Id,created.BrandId);Assert.Equal("Atomic brand",created.Brand);
 });
 [PostgreSqlFact]
 public Task Product_identity_tools_use_catalog_and_preserve_omitted_update_fields()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);
  var brand=await PrepareSequence(f,("prepare_product_brand",new{id=(Guid?)null,changes=new{name="Own brand",@default=true}}));
  var brandId=await brand.Agent.ConfirmAsync(brand.Chat,brand.Proposal.Id,brand.Proposal.Hash);
  var prepared=await PrepareSequence(f,("list_product_categories",new{}),("prepare_product",new{code="BRAND-NEW",name="New product",categoryId=p.CategoryId,unit="台",unitPrice=(decimal?)null}));
  var preview=JsonSerializer.Deserialize<SalesProductPreview>(prepared.Proposal.PreviewJson)!;
  Assert.Equal("Own brand",preview.Brand);Assert.Equal(brandId,preview.BrandId);
  await f.Workspace.SaveProductBrandAsync(new(){Name="Other default",Default=true});
  var id=await prepared.Agent.ConfirmAsync(prepared.Chat,prepared.Proposal.Id,prepared.Proposal.Hash);
  Assert.Equal(brandId,(await f.Workspace.ProductAsync(id)).BrandId);
  var edit=await PrepareSequence(f,("get_product",new{id}),("prepare_product_update",new{id,changes=new{description="Unrelated"}}));
  await edit.Agent.ConfirmAsync(edit.Chat,edit.Proposal.Id,edit.Proposal.Hash);Assert.Equal(brandId,(await f.Workspace.ProductAsync(id)).BrandId);
  edit=await PrepareSequence(f,("get_product",new{id}),("prepare_product_update",new{id,changes=new{brandId=(Guid?)null}}));
  await edit.Agent.ConfirmAsync(edit.Chat,edit.Proposal.Id,edit.Proposal.Hash);Assert.Empty((await f.Workspace.ProductAsync(id)).Brand);
  brand=await PrepareSequence(f,("list_product_brands",new{}),("prepare_product_brand",new{id=brandId,changes=new{name="Renamed brand"}}));
  await brand.Agent.ConfirmAsync(brand.Chat,brand.Proposal.Id,brand.Proposal.Hash);Assert.Contains(await f.Workspace.ProductBrandsAsync(),b=>b.Id==brandId&&b.Name=="Renamed brand");
  prepared=await PrepareSequence(f,("list_product_categories",new{}),("prepare_product",new{code="BRAND-BLANK",name="Unspecified identity",categoryId=p.CategoryId,unit="台",unitPrice=(decimal?)null,brandId=(Guid?)null}));
  preview=JsonSerializer.Deserialize<SalesProductPreview>(prepared.Proposal.PreviewJson)!;Assert.Empty(preview.Brand);Assert.Null(preview.BrandId);
 });
}
