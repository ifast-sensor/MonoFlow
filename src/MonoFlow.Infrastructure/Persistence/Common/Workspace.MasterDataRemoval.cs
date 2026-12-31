using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public async Task<MasterDataRemoval> PreviewMasterDataRemovalAsync(Actor a,string kind,DeleteItem item)
 {
  a.Require("product.view");a.Require("product.write");a.Require("product.delete");
  string label;bool used;
  if(kind=="category")
  {
   var c=await One<Category>("SELECT * FROM product_categories WHERE company_id=@CompanyId AND id=@id",new{a.CompanyId,id=item.Id})??throw new RuleViolation("分类不存在或不可访问。");if(c.Version!=item.Version)throw new RuleViolation("记录已变化，请刷新列表后重新选择。");label=c.Name;
   used=await One<bool>("SELECT EXISTS(SELECT 1 FROM products WHERE company_id=@CompanyId AND category_id=@id UNION ALL SELECT 1 FROM product_categories WHERE company_id=@CompanyId AND parent_id=@id UNION ALL SELECT 1 FROM product_parameter_definitions WHERE company_id=@CompanyId AND category_id=@id)",new{a.CompanyId,id=item.Id});
  }
  else if(kind=="parameter")
  {
   var d=await One<ParameterDefinition>("SELECT * FROM product_parameter_definitions WHERE company_id=@CompanyId AND id=@id",new{a.CompanyId,id=item.Id})??throw new RuleViolation("参数定义不存在或不可访问。");if(d.Version!=item.Version)throw new RuleViolation("记录已变化，请刷新列表后重新选择。");label=d.Key+" · "+d.Label;
   used=await One<bool>("SELECT EXISTS(SELECT 1 FROM product_parameter_values WHERE company_id=@CompanyId AND definition_id=@id UNION ALL SELECT 1 FROM quotation_items WHERE company_id=@CompanyId AND parameter_snapshot @> CAST(@snapshot AS jsonb) UNION ALL SELECT 1 FROM order_items WHERE company_id=@CompanyId AND parameter_snapshot @> CAST(@snapshot AS jsonb) UNION ALL SELECT 1 FROM contract_version_items WHERE company_id=@CompanyId AND parameter_snapshot @> CAST(@snapshot AS jsonb))",new{a.CompanyId,id=item.Id,snapshot=JsonSerializer.Serialize(new[]{new{Id=item.Id}})});
  }
  else throw new RuleViolation("请选择有效的分类或参数定义。");
  return new(kind,item,label,used?"deactivate":"delete",used?(kind=="category"?"已有型号、下级分类或参数引用，将仅停用本分类；既有型号、下级分类和单据保留。":"已有参数值或单据快照引用，将停用此定义并保留历史参数值。"):"没有引用，将永久删除此记录；删除后不可恢复。");
 }
 public async Task RemoveMasterDataAsync(Actor a,MasterDataRemoval plan)
 {
  var table=plan.Kind switch{"category"=>"product_categories","parameter"=>"product_parameter_definitions",_=>throw new RuleViolation("请选择有效的分类或参数定义。")};
  await One<Guid?>( $"SELECT id FROM {table} WHERE company_id=@CompanyId AND id=@id FOR UPDATE",new{a.CompanyId,id=plan.Item.Id});
  var actual=await PreviewMasterDataRemovalAsync(a,plan.Kind,plan.Item);if(actual.Action!=plan.Action)throw new RuleViolation("引用状态已变化，请重新预览处理方式后确认。");
  if(plan.Kind=="parameter")
  {
   var definition=(await One<ParameterDefinition>("SELECT * FROM product_parameter_definitions WHERE company_id=@CompanyId AND id=@id",new{a.CompanyId,id=plan.Item.Id}))!;
   await Execute("UPDATE products SET version=version+1 WHERE company_id=@CompanyId AND category_id=@CategoryId",new{a.CompanyId,definition.CategoryId});
  }
  var sql=actual.Action=="deactivate"?$"UPDATE {table} SET active=false,version=version+1 WHERE company_id=@CompanyId AND id=@id AND version=@version":$"DELETE FROM {table} WHERE company_id=@CompanyId AND id=@id AND version=@version";
  Changed(await Execute(sql,new{a.CompanyId,id=plan.Item.Id,version=plan.Item.Version}));
  await Audit(a,plan.Kind+"."+(actual.Action=="deactivate"?"deactivate":"delete"),plan.Item.Id,JsonSerializer.Serialize(new{plan.Item.Version,trigger="remove_master_data"}));
 }
}
