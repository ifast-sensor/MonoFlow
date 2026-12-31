using System.Globalization;
using Dapper;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
 public Task<bool> CustomerCodeExistsAsync(Guid company,string code,Guid exceptId)=>One<bool>(
  "SELECT EXISTS(SELECT 1 FROM customers WHERE company_id=@company AND code=@code AND id<>@exceptId)",new{company,code,exceptId});

 public async Task<string> AllocateCustomerCodeAsync(Guid company,int year)
 {
  if(year is <2000 or >9999)throw new RuleViolation("客户编号年份无效。");
  // Numbers survive rollback-only agent previews; the proposal stores the allocated code.
  // This connection never takes the business lock held by the caller.
  await using var allocator=await source.OpenConnectionAsync();
  await using var allocation=await allocator.BeginTransactionAsync();
  while(true){
   var next=await allocator.QuerySingleOrDefaultAsync<long?>("""
    INSERT INTO customer_code_counters(company_id,year,last_value) VALUES(@company,@year,1)
    ON CONFLICT(company_id,year) DO UPDATE SET last_value=customer_code_counters.last_value+1
    WHERE customer_code_counters.last_value<9223372036854775807 RETURNING last_value
    """,new{company,year},allocation);
   if(next is null)throw new RuleViolation("客户编号序号已达上限。");
   var code="C"+year.ToString("D4",CultureInfo.InvariantCulture)+next.Value.ToString("D4",CultureInfo.InvariantCulture);
   if(await allocator.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM customers WHERE company_id=@company AND code=@code)",new{company,code},allocation))continue;
   await allocation.CommitAsync();return code;
  }
 }
}
