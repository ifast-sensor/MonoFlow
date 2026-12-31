using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed class DocumentNumberTests
{
 [PostgreSqlFact]public Task New_year_inherits_format_resets_sequence_and_keeps_previous_year_closed()=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var f=await RemainingRolloutTests.Fixture.Create(cs);var service=new DocumentNumberService(f.User,f.Db);var year=BusinessDate.Today.Year;
  await service.SaveAsync(new(){Kind="QT",Year=year-1,Prefix="QUOTE",Width=3},Guid.NewGuid());
  for(var n=1;n<=3;n++){var old=f.Quote();old.Date=new(year-1,12,31);old.ValidUntil=BusinessDate.Today.AddDays(1);await f.Sales.SaveQuoteAsync(old,Guid.NewGuid());}
  var previous=Assert.Single(await service.GetAsync());await service.SetYearAsync(new("QT",year-1,previous.Revision,Guid.NewGuid(),false));
  var first=f.Quote();var second=f.Quote();
  await Task.WhenAll(f.Sales.SaveQuoteAsync(first,Guid.NewGuid()),f.Sales.SaveQuoteAsync(second,Guid.NewGuid()));
  var numbers=new[]{(await f.Sales.QuoteAsync(first.Id)).Number,(await f.Sales.QuoteAsync(second.Id)).Number}.Order().ToArray();
  Assert.Equal(new[]{$"QUOTE-{year}-001",$"QUOTE-{year}-002"},numbers);
  var rules=await service.GetAsync();var current=rules.Single(r=>r.Year==year);previous=rules.Single(r=>r.Year==year-1);
  Assert.True(current.Open);Assert.Equal(3,current.Width);Assert.Equal(2,current.LastValue);
  Assert.False(previous.Open);Assert.Equal(3,previous.LastValue);
  await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(new(){Kind="QT",Year=year,Prefix="OTHER",Width=5,Revision=current.Revision},Guid.NewGuid()));
 });

 [PostgreSqlFact]public Task Explicit_current_rules_win_and_noncurrent_years_still_require_configuration()=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var f=await RemainingRolloutTests.Fixture.Create(cs);var service=new DocumentNumberService(f.User,f.Db);var year=BusinessDate.Today.Year;
  await service.SaveAsync(new(){Kind="QT",Year=year-1,Prefix="OLD",Width=2},Guid.NewGuid());
  await service.SaveAsync(new(){Kind="QT",Year=year,Prefix="CUSTOM",Width=4},Guid.NewGuid());
  var current=(await service.GetAsync()).Single(r=>r.Year==year);await service.SetYearAsync(new("QT",year,current.Revision,Guid.NewGuid(),false));
  var denied=await Assert.ThrowsAsync<RuleViolation>(()=>f.Sales.SaveQuoteAsync(f.Quote(),Guid.NewGuid()));Assert.Equal("number_period_closed",denied.Code);
  current=(await service.GetAsync()).Single(r=>r.Year==year);Assert.False(current.Open);Assert.Equal(0,current.LastValue);
  await service.SetYearAsync(new("QT",year,current.Revision,Guid.NewGuid(),true));
  var input=f.Quote();await f.Sales.SaveQuoteAsync(input,Guid.NewGuid());Assert.Equal($"CUSTOM-{year}-0001",(await f.Sales.QuoteAsync(input.Id)).Number);
  foreach(var otherYear in new[]{year-2}){
   var other=f.Quote();other.Date=new(otherYear,1,1);other.ValidUntil=new(otherYear+1,1,1);
   var error=await Assert.ThrowsAsync<RuleViolation>(()=>f.Sales.SaveQuoteAsync(other,Guid.NewGuid()));Assert.Equal("number_period_unconfigured",error.Code);
   Assert.DoesNotContain(await service.GetAsync(),r=>r.Year==otherYear);
  }
  await service.SaveAsync(new(){Kind="QT",Year=year+1,Prefix="FUTURE",Width=3},Guid.NewGuid());
  var future=f.Quote();future.Date=new(year+1,1,1);future.ValidUntil=future.Date.AddDays(30);
  var invalidDate=await Assert.ThrowsAsync<RuleViolation>(()=>f.Sales.SaveQuoteAsync(future,Guid.NewGuid()));Assert.Contains("不晚于今天",invalidDate.Message);
  Assert.Equal(0,(await service.GetAsync()).Single(r=>r.Year==year+1).LastValue);
 });

 [PostgreSqlFact]public Task Numbering_uses_latest_earlier_format_or_defaults_without_reading_future_rules()=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var f=await RemainingRolloutTests.Fixture.Create(cs);var service=new DocumentNumberService(f.User,f.Db);var year=BusinessDate.Today.Year;
  await service.SaveAsync(new(){Kind="QT",Year=year-3,Prefix="OLDER",Width=4},Guid.NewGuid());
  await service.SaveAsync(new(){Kind="QT",Year=year-2,Prefix="LAST",Width=2},Guid.NewGuid());
  await service.SaveAsync(new(){Kind="QT",Year=year+1,Prefix="FUTURE",Width=5},Guid.NewGuid());
  var input=f.Quote();var key=Guid.NewGuid();await f.Sales.SaveQuoteAsync(input,key);await f.Sales.SaveQuoteAsync(input,key);
  Assert.Equal($"LAST-{year}-01",(await f.Sales.QuoteAsync(input.Id)).Number);
  await f.Sql.ExecuteAsync("UPDATE number_counters SET last_value=99 WHERE kind='QT' AND year=@year",new{year});
  input=f.Quote();await f.Sales.SaveQuoteAsync(input,Guid.NewGuid());Assert.Equal($"LAST-{year}-100",(await f.Sales.QuoteAsync(input.Id)).Number);
  var order=new OrderDraft{CustomerId=f.Customer.Id,Lines=[new(){ProductId=f.Product.Id,UnitPrice=100}]};
  await f.Sales.SaveOrderDraftAsync(order,Guid.NewGuid());Assert.Equal($"SO-{year}-000001",(await f.Sales.OrderAsync(order.Id)).Number);
  foreach(var invalid in new[]{"X","PREFIXTOOLONGAB","A-"})await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(new(){Kind="DN",Year=year,Prefix=invalid},Guid.NewGuid()));
 });
}
