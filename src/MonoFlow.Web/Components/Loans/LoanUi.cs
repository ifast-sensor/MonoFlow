using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Web.Components.Loans;

public static class LoanUi
{
    public static string State(string status) => status switch
    {
        "open" => "租借中",
        "returned" => "已归还",
        "closed" => "已结束",
        _ => status
    };
    public static string Tag(Loan loan) => loan.IsOverdue ? "red" : loan.Status switch
    {
        "open" => "amber",
        "returned" => "green",
        _ => ""
    };
    public static string Summary(Loan loan) => loan.IsOverdue ? "已逾期" : State(loan.Status);
    public static string Tag(LoanPageItem item) => item.Overdue ? "red" : item.Status switch
    {
        "open" => "amber",
        "returned" => "green",
        _ => ""
    };
    public static string Summary(LoanPageItem item) => item.Overdue ? "已逾期" : State(item.Status);
}
