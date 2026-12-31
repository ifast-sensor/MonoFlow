using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Rendering;

namespace MonoFlow.Web.Components.Shared;

// Keep InputDate binding, validation and the native calendar. The idle display
// avoids browser locale placeholders such as "yyyy/mm/日".
public sealed class DateInput<TValue> : InputDate<TValue>
{
    [Inject] public UiText Text { get; set; } = null!;

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        var display = CurrentValue switch
        {
            DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateTime date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateTimeOffset date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            _ => null
        };
        builder.OpenElement(0, "span");
        builder.AddAttribute(1, "class", "date-field");
        builder.AddAttribute(2, "data-empty", display is null ? "true" : "false");
        builder.OpenRegion(3);
        base.BuildRenderTree(builder);
        builder.CloseRegion();
        builder.OpenElement(4, "span");
        builder.AddAttribute(5, "class", "date-display");
        builder.AddAttribute(6, "aria-hidden", "true");
        builder.AddContent(7, display ?? Text["选择日期"]);
        builder.CloseElement();
        builder.CloseElement();
    }
}
