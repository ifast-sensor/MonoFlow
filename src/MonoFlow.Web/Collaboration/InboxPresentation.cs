using MonoFlow.Domain;
using MonoFlow.Application;
namespace MonoFlow.Web;

public static class InboxPresentation
{
    public static string Label(InboxEntry entry)=>entry.Code switch
    {
        "automation_result"=>"自动化任务结果",
        "manual_delivery"=>"本人交付事项", "manual_business"=>"商务待办",
        "price_review"=>"价格调整待复核", "delivery_details"=>"补充交付资料",
        "contract_approve"=>"合同待批准", "contract_sign"=>"合同待签署",
        "shipment_receive"=>"发货待签收", "conversation_joined"=>"已加入群聊",
        "conversation_mentioned"=>"群聊中有人提到了你",
        _=>AuditSummaries.Label(entry.Code)
    };
    public static string Source(InboxEntry entry)=>entry.Source switch
    {
        "scheduled"=>"自动化任务", "workitem"=>"商务待办", "conversation"=>"协作通知",
        _=>entry.Code=="manual_delivery"?"交付事项":"业务流程"
    };
    public static string State(InboxEntry entry,bool tasks)=>!tasks
        ?entry.Status=="open"?"未读":"已读"
        :entry.Status=="open"?"待处理":entry.Status=="completed"?"已完成"
        :entry.Code is "delivery_details" or "shipment_receive"?"已结束（不再适用）":"已取消";
}
