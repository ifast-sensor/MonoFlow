using MonoFlow.Application;
namespace MonoFlow.Web.Components.Shared;
public sealed record PickerItem(Guid Id,string Code,string Name)
{
    public Guid? SpecificationId {get;init;}
    public long? SpecificationVersion {get;init;}
    public string SpecificationName {get;init;}="";
    public string SpecificationDescription {get;init;}="";
    public string Brand {get;init;}="";
    public string Unit {get;init;}="";
    public Guid? ImageId {get;init;}
    public string ImageScope {get;init;}="none";
    public string ImageCaption {get;init;}="";
    public static PickerItem From(SalesSku sku)=>new(sku.ProductId,sku.Code,sku.ProductName){SpecificationId=sku.Id,SpecificationVersion=sku.Version,SpecificationName=sku.Name,SpecificationDescription=string.Join(" · ",sku.Values.Select(v=>v.Display)),Brand=sku.Brand,ImageId=sku.DisplayImageId,ImageScope=sku.ImageScope,ImageCaption=sku.ImageCaption};
}
