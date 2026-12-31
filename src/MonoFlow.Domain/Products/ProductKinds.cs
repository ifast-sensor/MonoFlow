namespace MonoFlow.Domain;
public static class ProductKinds
{
 public const string Goods="goods",Service="service";
 public static bool Contains(string value)=>value is Goods or Service;
 public static decimal DefaultTaxRate(string kind)=>kind==Service?6m:13m;
 public static string Label(string value)=>value==Service?"服务":"实物";
}
public static class QuantityRules
{
 public static int Precision(string unit)=>unit is "人天" or "小时"?2:0;
 public static decimal Step(string unit)=>Precision(unit)==0?1m:0.01m;
 public static bool Valid(decimal value,string unit)=>value>0&&value<=999999999999m&&decimal.Round(value,Precision(unit))==value;
 public static bool ValidTier(decimal value)=>value>0&&value<=999999999999m&&decimal.Round(value,2)==value;
 public static string Format(decimal value)=>value.ToString("0.##",System.Globalization.CultureInfo.InvariantCulture);
}
