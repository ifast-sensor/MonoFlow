using System.Text.Json;
using System.Text.Json.Nodes;
using MonoFlow.Domain;
namespace MonoFlow.Application;
internal sealed record ToolArgumentIssue(string Path,string[] MissingRequiredFields,string Expected,string Actual,object? Context);
internal sealed class ToolArgumentsException(string? path=null,string[]? missing=null,string expected="符合工具定义的参数",string actual="格式不符",string code="invalid_tool_arguments",object? context=null,IReadOnlyList<ToolArgumentIssue>? errors=null,bool errorsTruncated=false) : Exception
 {
  public string Code {get;}=code;
  public string Path {get;}=path??"$";
  public string[] Missing {get;}=missing??[];
  public string Expected {get;}=expected;
  public string Actual {get;}=actual;
  public object? Context {get;}=context;
  public IReadOnlyList<ToolArgumentIssue> Errors {get;}=errors??[];
  public bool ErrorsTruncated {get;}=errorsTruncated;
 }
public sealed partial class AgentService
{
 static ToolArgumentsException ReferenceError(string path,Guid rejectedId,object candidates)=>new(path,expected:"同类型已授权查询结果中的完整 id",actual:rejectedId.ToString("D"),code:"reference_not_in_results",context:new{rejectedId,candidates});
 static ToolArgumentsException ReferenceError(string path,string rejectedCode,object candidates)=>new(path,expected:"同类型已授权查询结果中的编码；可查询、核对候选或澄清",actual:rejectedCode,code:"reference_not_in_results",context:new{rejectedCode,candidates});
 static Guid ReadReference(JsonElement value,string path)
 {
  if(value.ValueKind==JsonValueKind.String&&value.TryGetGuid(out var id)&&id!=Guid.Empty)return id;
  throw ArgumentError(path,"已授权查询返回的完整 UUID；逐字使用，不猜测或拼接",value);
 }
 // An omitted reference and JSON null keep their existing business meaning (inherit or clear);
 // an empty string is never silently widened into "search everything".
 static Guid? ReadOptionalId(JsonElement value,string path)
 {
  if(value.ValueKind==JsonValueKind.Null)return null;
  if(value.ValueKind==JsonValueKind.String&&value.TryGetGuid(out var id)&&id!=Guid.Empty)return id;
  throw ArgumentError(path,"已授权查询返回的完整 UUID 或 JSON null；空字符串不是有效标识，也不表示扩大范围",value);
 }
 static Guid? OptionalReference(JsonElement args,string key)=>!args.TryGetProperty(key,out var value)?null:ReadOptionalId(value,"$."+key);
 // 非发货附件不读取该字段；校验副本按固定含价格补齐，避免无关字段的形状错误阻塞业务参数。
 static JsonElement ValidationInput(string tool,JsonElement args)
 {
  if(tool!="prepare_file_attachment"||args.ValueKind!=JsonValueKind.Object||!args.TryGetProperty("kind",out var kind)||kind.ValueKind!=JsonValueKind.String||kind.GetString()=="shipment")return args;
  var node=JsonNode.Parse(args.GetRawText())!.AsObject();node["containsPrices"]=true;return JsonSerializer.SerializeToElement(node);
 }
 static bool ReadBoolean(JsonElement value,string path)=>value.ValueKind switch
 {
  JsonValueKind.True=>true,
  JsonValueKind.False=>false,
  _=>throw ArgumentError(path,"JSON 布尔值 true 或 false",value)
 };
 static long ReadInteger(JsonElement value,string path)
 {
  try{return value.Deserialize<long>(Json);}
  catch(JsonException){throw ArgumentError(path,"64 位整数；可使用无损的纯整数字符串，不接受小数、空值或溢出值",value);}
 }
 // Same rule as ReadInteger: money and dates are parsed per field so the receipt names the field and the
 // accepted shape instead of collapsing into "JSON 值无法解析" at the whole-argument level.
 static decimal ReadNumber(JsonElement value,string path)
 {
  try{return value.Deserialize<decimal>(Json);}
  catch(JsonException){throw ArgumentError(path,"十进制数字；可使用无损的纯数字字符串，不接受空值或超出金额范围",value);}
 }
 static DateOnly ReadDate(JsonElement value,string path)
 {
  if(value.ValueKind==JsonValueKind.String&&DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", out var exact))return exact;
  throw ArgumentError(path,"日期 yyyy-MM-dd",value);
 }
 static DateOnly? ReadOptionalDate(JsonElement value,string path)=>value.ValueKind==JsonValueKind.Null?null:ReadDate(value,path);
 static ToolArgumentsException ArgumentError(string path,string expected,JsonElement actual)
 {
  var description=actual.ValueKind is JsonValueKind.Object or JsonValueKind.Array?actual.ValueKind.ToString():actual.GetRawText();
  if(description.Length>120)description=description[..120]+"…";
  return new(path,expected:expected,actual:description);
 }
 static void CheckObject(JsonElement node,params string[] properties)=>CheckObjectAt(node,"$",properties);
 static void CheckObjectAt(JsonElement node,string path,params string[] properties)=>CheckFields(node,path,properties,[]);
 static void CheckOptional(JsonElement node,string[] required,params string[] optional)=>CheckFields(node,"$",required,optional);
 // 直接复用当前已加载的定义，执行查询或向量计算前先退回多余、缺失字段。
 static void CheckToolFields(JsonElement schema,JsonElement args,string path="$")
  =>CheckToolFieldsCore(schema,args,path);
 static void CheckToolFieldsCore(JsonElement schema,JsonElement args,string path,Func<JsonElement,string,bool>? defer=null)
 {
  var errors=new List<ToolArgumentIssue>();var truncated=false;
  void Visit(JsonElement definition,JsonElement value,string at)
  {
   if(errors.Count>=20){truncated=true;return;}
   definition=EffectiveToolSchema(definition,value);
   try{if(defer?.Invoke(value,at)==true)return;CheckToolValue(definition,value,at);}
   catch(ToolArgumentsException ex){errors.Add(new(ex.Path,ex.Missing,ex.Expected,ex.Actual,ex.Context));return;}
   if(definition.TryGetProperty("properties",out var properties)&&value.ValueKind!=JsonValueKind.Null){
    var required=definition.TryGetProperty("required",out var names)?names.EnumerateArray().Select(n=>n.GetString()!).ToArray():[];
    if(value.ValueKind==JsonValueKind.Object&&definition.TryGetProperty("dependentRequired",out var dependencies))required=required.Concat(dependencies.EnumerateObject().Where(d=>value.TryGetProperty(d.Name,out _)).SelectMany(d=>d.Value.EnumerateArray().Select(n=>n.GetString()!))).Distinct().ToArray();
    var allowed=properties.EnumerateObject().Select(p=>p.Name).ToArray();
    try{CheckFields(value,at,required,allowed.Except(required).ToArray());}
    catch(ToolArgumentsException ex){
     // Infer misplaced fields from the same schema for every tool, including
     // object patches and array items. Never move or drop the supplied values.
     var hints=new List<string>();
     void Find(JsonElement current,string prefix,string field,int depth)
     {
      if(current.ValueKind!=JsonValueKind.Object||depth>5||hints.Count>=4)return;
      if(current.TryGetProperty("properties",out var fields))foreach(var child in fields.EnumerateObject()){
       var candidate=prefix+"."+child.Name;if(child.Name==field)hints.Add(candidate);
       Find(child.Value,candidate,field,depth+1);
      }
      if(current.TryGetProperty("items",out var items)&&items.ValueKind==JsonValueKind.Object)Find(items,prefix+"[i]",field,depth+1);
     }
     if(value.ValueKind==JsonValueKind.Object)foreach(var unknown in value.EnumerateObject().Where(p=>!properties.TryGetProperty(p.Name,out _)))Find(definition,at,unknown.Name,0);
     var hint=hints.Count>0?"；该字段声明在 "+string.Join("、",hints.Distinct())+"，请核对业务含义和层级后填写，不要在当前位置重复提交":"";
     errors.Add(new(ex.Path,ex.Missing,ex.Expected+hint,ex.Actual,ex.Context));
    }
    if(value.ValueKind==JsonValueKind.Object)foreach(var property in value.EnumerateObject())
     if(properties.TryGetProperty(property.Name,out var child))Visit(child,property.Value,at+"."+property.Name);
   }
   else if(value.ValueKind==JsonValueKind.Array&&definition.TryGetProperty("items",out var items)){
    var index=0;foreach(var item in value.EnumerateArray())Visit(items,item,$"{at}[{index++}]");
   }
  }
  // null 的未知/继承含义及业务关系仍由原有工具规则判断。
  if(args.ValueKind!=JsonValueKind.Object)throw ArgumentError(path,"JSON 对象",args);
  Visit(schema,args,path);
  if(errors.Count>0){var first=errors[0];throw new ToolArgumentsException(first.Path,first.MissingRequiredFields,first.Expected,first.Actual,context:first.Context,errors:errors,errorsTruncated:truncated);}
 }
 // 复用 Schema 的类型、枚举和长度约束；保留数字字符串兼容，不替模型改写参数。
 static void CheckToolValue(JsonElement definition,JsonElement value,string path)
 {
  if(definition.ValueKind==JsonValueKind.False)throw ArgumentError(path,"当前参数模式不允许此字段，请省略",value);
  if(definition.ValueKind==JsonValueKind.True)return;
  if(value.ValueKind==JsonValueKind.Null)return;
  var types=definition.TryGetProperty("type",out var type)?type.ValueKind==JsonValueKind.Array?type.EnumerateArray().Select(t=>t.GetString()).ToArray():[type.GetString()]:[];
  bool Matches(string? name)=>name switch{
   "object"=>value.ValueKind==JsonValueKind.Object,"array"=>value.ValueKind==JsonValueKind.Array,"string"=>value.ValueKind==JsonValueKind.String,
   "boolean"=>value.ValueKind is JsonValueKind.True or JsonValueKind.False,
   "integer"=>value.ValueKind==JsonValueKind.Number&&value.TryGetInt64(out _)||value.ValueKind==JsonValueKind.String&&long.TryParse(value.GetString(),System.Globalization.NumberStyles.Integer,System.Globalization.CultureInfo.InvariantCulture,out _),
   "number"=>value.ValueKind==JsonValueKind.Number&&value.TryGetDecimal(out _)||value.ValueKind==JsonValueKind.String&&decimal.TryParse(value.GetString(),System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out _),
   _=>false
  };
  if(types.Length>0&&!types.Any(Matches))throw ArgumentError(path,types.Contains("boolean")?"JSON 布尔值 true 或 false（不带引号）":"类型须为 "+string.Join(" 或 ",types.Where(t=>t!="null")),value);
  // tool 是执行目标，继续由执行层返回授权结果；业务字段的枚举在此统一纠错。
  if(!path.EndsWith(".tool",StringComparison.Ordinal)&&definition.TryGetProperty("enum",out var choices)&&!choices.EnumerateArray().Any(c=>c.ValueKind==value.ValueKind&&(c.ValueKind==JsonValueKind.String?c.GetString()==value.GetString():c.GetRawText()==value.GetRawText())))
   throw new ToolArgumentsException(path,expected:"使用 allowedValues 中的值，不使用近义词或别名",actual:ConversationText.Compact(value.GetRawText(),120),context:new{allowedValues=choices.Clone()});
  void Length(string minimum,string maximum,int length,string label){
   if(definition.TryGetProperty(minimum,out var min)&&length<min.GetInt32()||definition.TryGetProperty(maximum,out var max)&&length>max.GetInt32())
    throw new ToolArgumentsException(path,expected:label+"须符合声明的长度范围；按 minimum/maximum 调整后重试，文本超长时保留必要内容并精简，不重复提交原值",actual:length.ToString(System.Globalization.CultureInfo.InvariantCulture),context:new{minimum=definition.TryGetProperty(minimum,out var a)?(int?)a.GetInt32():null,maximum=definition.TryGetProperty(maximum,out var b)?(int?)b.GetInt32():null});
  }
  if(value.ValueKind==JsonValueKind.String&&types.Contains("string"))Length("minLength","maxLength",value.GetString()!.Length,"文本");
  if(value.ValueKind==JsonValueKind.Object&&(definition.TryGetProperty("minProperties",out _)||definition.TryGetProperty("maxProperties",out _)))
   Length("minProperties","maxProperties",value.EnumerateObject().Count(),"对象字段数");
  if(value.ValueKind==JsonValueKind.Array)Length("minItems","maxItems",value.GetArrayLength(),"数组项数");
  if(types.Contains("integer")||types.Contains("number"))
  {
   decimal? number=null;
   if(value.ValueKind==JsonValueKind.Number){if(value.TryGetDecimal(out var literal))number=literal;}
   else if(value.ValueKind==JsonValueKind.String&&decimal.TryParse(value.GetString(),System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out var text))number=text;
   decimal? Bound(string name)=>definition.TryGetProperty(name,out var declared)&&declared.TryGetDecimal(out var bound)?bound:(decimal?)null;
   if(number is {} actual)
   {
    var minimum=Bound("minimum");var maximum=Bound("maximum");var exclusiveMinimum=Bound("exclusiveMinimum");var exclusiveMaximum=Bound("exclusiveMaximum");
    if(exclusiveMinimum is {} lower&&actual<=lower||exclusiveMaximum is {} upper&&actual>=upper)
     throw new ToolArgumentsException(path,expected:"取值须严格大于下界、小于上界（如有）",actual:actual.ToString(System.Globalization.CultureInfo.InvariantCulture),context:new{exclusiveMinimum,exclusiveMaximum});
    if(minimum is {} low&&actual<low||maximum is {} high&&actual>high)
     throw new ToolArgumentsException(path,expected:"取值 "+(minimum is {} min?min.ToString(System.Globalization.CultureInfo.InvariantCulture):"不限")+"～"+(maximum is {} max?max.ToString(System.Globalization.CultureInfo.InvariantCulture):"不限"),actual:actual.ToString(System.Globalization.CultureInfo.InvariantCulture),context:new{minimum,maximum});
   }
  }
 }
 // 必填与允许字段分开校验，纠错回执也保留尚未填写的可选字段。
 static void CheckFields(JsonElement node,string path,string[] required,string[] optional)
 {
  if(node.ValueKind!=JsonValueKind.Object)throw ArgumentError(path,"JSON 对象",node);
  var keys=node.EnumerateObject().Select(p=>p.Name).ToArray();
  // Duplicates are ambiguous and stop. Unknown fields are rejected, never silently dropped;
  // the model may submit corrected arguments in a subsequent framework iteration.
  if(keys.Distinct().Count()!=keys.Length)throw new RuleViolation("工具参数包含重复字段。","duplicate_tool_arguments");
  var allowed=required.Concat(optional).Distinct().ToArray();var unknown=keys.Except(allowed).ToArray();var missing=required.Except(keys).ToArray();
  var context=new{allowedFields=allowed,requiredFields=required,unknownFields=unknown};
  if(unknown.Length>0)throw new ToolArgumentsException(path+"."+unknown[0],missing,expected:"仅允许当前工具定义的字段："+string.Join(", ",allowed)+"；按当前工具定义修正参数，保留用户的业务要求",actual:"未声明字段："+string.Join(", ",unknown),context:context);
  if(missing.Length>0)throw new ToolArgumentsException(path+"."+missing[0],missing,"补齐列出的必填字段；值须来自用户要求或授权查询","字段缺失",context:context);
 }
}
