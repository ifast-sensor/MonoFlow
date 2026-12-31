using System.Data;
using Dapper;
namespace MonoFlow.Infrastructure;
internal sealed class DateOnlyHandler : SqlMapper.TypeHandler<DateOnly>
{
    public override void SetValue(IDbDataParameter parameter,DateOnly value){parameter.DbType=DbType.Date;parameter.Value=value;}
    public override DateOnly Parse(object value)=>value switch{DateOnly date=>date,DateTime date=>DateOnly.FromDateTime(date),_=>throw new DataException("Expected a PostgreSQL date.")};
}
