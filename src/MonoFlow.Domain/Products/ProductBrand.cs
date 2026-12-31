namespace MonoFlow.Domain;
public sealed class ProductBrand
{
 public Guid Id{get;set;}=Guid.NewGuid();public string Name{get;set;}="";public bool Active{get;set;}=true;public bool Default{get;set;}public long Version{get;set;}
 public void Validate(){Name=Rules.Required(Name,"厂商／品牌名称",360);if(Id==Guid.Empty)throw new RuleViolation("厂商／品牌标识无效。");if(Default&&!Active)throw new RuleViolation("默认厂商／品牌必须启用。");}
}
