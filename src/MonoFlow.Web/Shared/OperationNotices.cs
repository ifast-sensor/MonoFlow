namespace MonoFlow.Web;
public sealed record OperationNotice(string Message,string Kind,object?[] Values);
public sealed class OperationNotices
{
 public OperationNotice? Current{get;private set;}
 public event Action? Changed;
 public void Show(string message,string kind="success",params object?[] values){if(Current is { } current&&current.Message==message&&current.Kind==kind&&current.Values.SequenceEqual(values))return;Current=new(message,kind,values);Changed?.Invoke();}
 public void Clear(){Current=null;Changed?.Invoke();}
}
