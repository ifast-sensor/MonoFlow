using System.Globalization;
using System.Text.Json;
using MonoFlow.Application;

namespace MonoFlow.Web;

// Preview collections can be reordered by validation. Pair business identities, never array positions.
public static class AgentChangePresentation
{
 public sealed record Row(string Label,string Before,string After);
 public sealed record Group(string Title,string Action,IReadOnlyList<Row> Rows);
 public sealed record Pair(JsonElement Before,JsonElement After);
 static readonly JsonElement Missing=JsonSerializer.SerializeToElement<object?>(null);
 public static bool Visible(string key)=>key is not("sourceArtifactId" or "sha256" or "id" or "definitionId" or "categoryId" or "brandId" or "productId" or "valuesJson" or "display" or "version" or "priceVersion" or "displayImageId" or "imageScope");

 public static IReadOnlyList<Group> Groups(JsonElement before,JsonElement after,string title,Func<string,string> label,Func<JsonElement,string> display)
 {
  var result=new List<Group>();
  void Add(JsonElement b,JsonElement a,string name)
  {
   var rows=Changes(b,a,"",label,display).ToArray();
   if(rows.Length>0)result.Add(new(name,Absent(b)?"新增":Absent(a)?"删除":"修改",rows));
  }
  if(IsCollection(before,after)&&Pairs(before,after) is { } root)
   foreach(var pair in root)Add(pair.Before,pair.After,Name(Absent(pair.After)?pair.Before:pair.After,title,label));
  else if(before.ValueKind==JsonValueKind.Object&&after.ValueKind==JsonValueKind.Object)
  {
   var scalar=new List<Row>();
   foreach(var key in Keys(before,after))
   {
    var b=Property(before,key);var a=Property(after,key);
    if(IsCollection(b,a)&&Pairs(b,a) is { } pairs)
     foreach(var pair in pairs)Add(pair.Before,pair.After,label(key)+" · "+Name(Absent(pair.After)?pair.Before:pair.After,label(key),label));
    else scalar.AddRange(Changes(b,a,label(key),label,display));
   }
   if(scalar.Count>0)result.Insert(0,new(title,"修改",scalar));
  }
  else Add(before,after,title);
  return result;
 }

 static IEnumerable<Row> Changes(JsonElement before,JsonElement after,string path,Func<string,string> label,Func<JsonElement,string> display)
 {
  if(AgentPreviewValues.Equal(before,after))yield break;
  if((before.ValueKind==JsonValueKind.Object||Absent(before))&&(after.ValueKind==JsonValueKind.Object||Absent(after)))
  {
   foreach(var key in Keys(before,after))
   {
    if(key=="minimum"&&(!Absent(Property(before,"unitPrice"))||!Absent(Property(after,"unitPrice"))))continue;
    foreach(var row in Changes(Property(before,key),Property(after,key),Join(path,label(key)),label,display))yield return row;
   }
  }
  else if(IsCollection(before,after)&&Pairs(before,after) is { } pairs)
  {
   foreach(var pair in pairs)
   {
    var item=Absent(pair.After)?pair.Before:pair.After;
    var name=Join(path,Name(item,path,label));
    // A specification attribute is one named value, including its unit.
    if(item.ValueKind==JsonValueKind.Object&&item.TryGetProperty("name",out _)&&(item.TryGetProperty("number",out _)||item.TryGetProperty("text",out _)))
    {
     var b=Attribute(pair.Before,display);var a=Attribute(pair.After,display);
     if(b!=a)yield return new(name,b,a);
    }
    else foreach(var row in Changes(pair.Before,pair.After,name,label,display))yield return row;
   }
  }
  else yield return new(path.Length>0?path:label("内容"),Absent(before)?"—":display(before),Absent(after)?"—":display(after));
 }

 // A missing or ambiguous identity is displayed as whole before/after collections, not guessed.
 public static IReadOnlyList<Pair>? Pairs(JsonElement before,JsonElement after)
 {
  var b=Items(before);var a=Items(after);var all=b.Concat(a).ToArray();
  if(all.Length==0)return [];
  foreach(var key in new[]{"id","definitionId","key","name","label","minimum"})
  {
   if(!all.All(v=>Identity(v,key) is not null))
   {
    if(key is "id" or "definitionId"&&all.Any(v=>Identity(v,key) is not null))return null;
    continue;
   }
   var old=b.Select(v=>Identity(v,key)!).ToArray();var next=a.Select(v=>Identity(v,key)!).ToArray();
   if(old.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=old.Length||next.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=next.Length)return null;
   var left=old.Zip(b).ToDictionary(p=>p.First,p=>p.Second,StringComparer.OrdinalIgnoreCase);
   var right=next.Zip(a).ToDictionary(p=>p.First,p=>p.Second,StringComparer.OrdinalIgnoreCase);
   return next.Concat(old).Distinct(StringComparer.OrdinalIgnoreCase).Select(id=>new Pair(left.GetValueOrDefault(id,Missing),right.GetValueOrDefault(id,Missing))).ToArray();
  }
  return null;
 }
 static string? Identity(JsonElement value,string key)
 {
  var item=Property(value,key);
  if(item.ValueKind==JsonValueKind.Number&&item.TryGetDecimal(out var number))return number.ToString("G29",CultureInfo.InvariantCulture);
  if(item.ValueKind!=JsonValueKind.String)return null;
  var text=item.GetString();return string.IsNullOrWhiteSpace(text)||text==Guid.Empty.ToString()?null:text;
 }
 static string Name(JsonElement item,string fallback,Func<string,string> label)
 {
  var code=Property(item,"code");var name=Property(item,"name");var title=Property(item,"label");
  if(code.ValueKind==JsonValueKind.String)return string.Join(" · ",new[]{code.GetString(),name.ValueKind==JsonValueKind.String?name.GetString():null}.Where(s=>!string.IsNullOrWhiteSpace(s)));
  if(name.ValueKind==JsonValueKind.String)return name.GetString()!;
  if(title.ValueKind==JsonValueKind.String)return title.GetString()!;
  var minimum=Property(item,"minimum");if(minimum.ValueKind==JsonValueKind.Number)return label("minimum")+" ≥ "+minimum.GetDecimal().ToString("0.##########",CultureInfo.CurrentCulture);
  return fallback;
 }
 static string Attribute(JsonElement value,Func<JsonElement,string> display)
 {
  if(Absent(value))return "—";
  var number=Property(value,"number");var unit=Property(value,"unit");
  return display(Absent(number)?Property(value,"text"):number)+(unit.ValueKind==JsonValueKind.String&&!string.IsNullOrWhiteSpace(unit.GetString())?" "+unit.GetString():"");
 }
 static IEnumerable<string> Keys(JsonElement before,JsonElement after)=>ObjectKeys(before).Union(ObjectKeys(after)).Where(Visible);
 static IEnumerable<string> ObjectKeys(JsonElement value)=>value.ValueKind==JsonValueKind.Object?value.EnumerateObject().Select(p=>p.Name):[];
 static JsonElement Property(JsonElement value,string key)=>value.ValueKind==JsonValueKind.Object&&value.TryGetProperty(key,out var result)?result:Missing;
 static JsonElement[] Items(JsonElement value)=>value.ValueKind==JsonValueKind.Array?value.EnumerateArray().ToArray():[];
 static bool Absent(JsonElement value)=>value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;
 static bool IsCollection(JsonElement before,JsonElement after)=>(before.ValueKind==JsonValueKind.Array||Absent(before))&&(after.ValueKind==JsonValueKind.Array||Absent(after))&&(before.ValueKind==JsonValueKind.Array||after.ValueKind==JsonValueKind.Array);
 static string Join(string path,string name)=>path.Length==0||path==name?name:path+" · "+name;
}
