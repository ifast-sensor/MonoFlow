using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;

public sealed class TemplateReviewTests
{
    [Fact]
    public async Task Custom_fixed_text_preview_hides_original_and_renders_literal_safely()
    {
        var source=Source();var mapping=TemplateMapping.Empty(source);var b=mapping.Bindings[0];b.Field="$text";b.Text="新的固定标题\n<script>literal</script>";
        var filled=await Render(source,mapping,true,raw:true);Assert.Contains("新的固定标题",System.Net.WebUtility.HtmlDecode(filled));Assert.Contains("&lt;script&gt;literal&lt;/script&gt;",filled);Assert.DoesNotContain("固定公司抬头",filled);
        Assert.Contains("固定公司抬头",await Render(source,mapping,false));
    }

    [Fact]
    public async Task Excel_merged_heading_does_not_inflate_first_column_width()
    {
        var source=new TemplateStructure{MainPart="xl/worksheets/sheet1.xml",PrintArea="A1:C2",Nodes=[
            new("xl/worksheets/sheet1.xml/A1","标题","旧客户","xl/worksheets/sheet1.xml/row/1",1,3,6000),
            new("xl/worksheets/sheet1.xml/A2","名称","产品","xl/worksheets/sheet1.xml/row/2",1,1,1000),
            new("xl/worksheets/sheet1.xml/B2","规格","规格","xl/worksheets/sheet1.xml/row/2",2,1,2000),
            new("xl/worksheets/sheet1.xml/C2","数量","数量","xl/worksheets/sheet1.xml/row/2",3,1,3000),
        ]};
        var html=await Render(source,TemplateMapping.Empty(source),true);
        Assert.Contains("colspan=\"3\"",html);
        foreach(var width in new[]{102,205,307})Assert.Contains($"width:{width}px",html);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Excel_preview_renders_cells_before_and_after_mapping_without_leaking_sample_values(bool printArea)
    {
        var source=new MonoFlow.Infrastructure.OfficeTemplateInspector().Inspect("quotation.xlsx",TemplateIntakeTests.Sample("quotation","xlsx"));
        if(printArea)source.PrintArea="A1:H21";
        var mapping=TemplateMapping.Empty(source);
        var original=await Render(source,mapping,false);
        var filled=await Render(source,mapping,true);
        foreach(var node in source.Nodes)
        {
            Assert.Contains($"data-wire-key=\"{node.Key}\"",original);
            Assert.Contains($"data-wire-key=\"{node.Key}\"",filled);
        }
        Assert.Contains("SAMPLE_PRIVATE",original);
        Assert.DoesNotContain("SAMPLE_PRIVATE",filled);
        Assert.Contains("（待判断）",filled);
        var customer=source.Nodes.Single(n=>n.Text=="customer.name");
        mapping.Bindings.Single(b=>b.Key==customer.Key).Field="customer.name";
        Assert.Contains("试打客户（虚构）",await Render(source,mapping,true));
    }

    [Theory][InlineData("docx")][InlineData("xlsx")]
    public async Task Every_business_binding_is_annotated_including_non_loop_cells(string format)
    {
        var (_,source,mapping)=TemplateGroupingTests.Fixture(format);
        var html=await Render(source,mapping,true);
        foreach(var field in mapping.Bindings.Where(b=>!b.Field.StartsWith('$')).GroupBy(b=>b.Field))
            Assert.Equal(field.Count(),System.Text.RegularExpressions.Regex.Matches(html,$"data-wire-field=\"{System.Text.RegularExpressions.Regex.Escape(field.Key)}\"").Count);
    }
    [Fact]
    public async Task Word_cell_annotations_and_selection_include_each_paragraph_and_empty_bound_header()
    {
        var source=Source();
        source.Nodes[0]=source.Nodes[0] with{Text=""};
        source.Nodes.Insert(2,new("word/document.xml/p/extra","同一单元格第二段","旧电话","word/document.xml/row/1",1));
        var mapping=TemplateMapping.Empty(source);
        mapping.Bindings[0].Field="company.name";mapping.Bindings[1].Field="customer.name";mapping.Bindings[2].Field="shipment.phone";
        var html=await Render(source,mapping,true);
        foreach(var node in source.Nodes.Take(3))
        {
            Assert.Contains($"data-wire-key=\"{node.Key}\"",html);
            Assert.Contains($"data-wire-field=\"{mapping.Bindings.Single(b=>b.Key==node.Key).Field}\"",html);
        }
        Assert.DoesNotContain("旧电话",html);
    }
    [Fact]
    public async Task Excel_loop_annotation_respects_merged_columns()
    {
        var source=new TemplateStructure{MainPart="xl/worksheets/sheet1.xml",PrintArea="A1:C1",Nodes=[
            new("xl/worksheets/sheet1.xml/A1","名称","旧名称","xl/worksheets/sheet1.xml/row/1",1,2,2000),
            new("xl/worksheets/sheet1.xml/C1","数量","2","xl/worksheets/sheet1.xml/row/1",3,1,1000)]};
        var mapping=TemplateMapping.Empty(source);mapping.RepeatGroup=source.Nodes[0].Group;
        mapping.Bindings[0].Field="item.product_name";mapping.Bindings[1].Field="item.quantity";
        var html=await Render(source,mapping,true);
        Assert.Contains("class=\"code\" colspan=\"2\"",html);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(html,"data-wire-field=\"item.product_name\""));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(html,"data-wire-field=\"item.quantity\""));
    }

    [Fact]
    public async Task Blank_review_cells_are_neutral_but_uncached_formulas_still_need_review()
    {
        var source=new TemplateStructure{MainPart="xl/worksheets/sheet1.xml",PrintArea="A1:B1",Nodes=[
            new("xl/worksheets/sheet1.xml/A1","空白","  ","xl/worksheets/sheet1.xml/row/1",1,1,2000),
            new("xl/worksheets/sheet1.xml/B1","公式","","xl/worksheets/sheet1.xml/row/1",2,1,2000,Formula:"SUM(A1)")]};
        var mapping=TemplateMapping.Empty(source);Assert.Single(mapping.Pending(source));
        var html=await Render(source,mapping,true);
        var blank=System.Text.RegularExpressions.Regex.Match(html,@"<td[^>]*data-wire-key=""xl/worksheets/sheet1.xml/A1""[^>]*>").Value;
        var formula=System.Text.RegularExpressions.Regex.Match(html,@"<td[^>]*data-wire-key=""xl/worksheets/sheet1.xml/B1""[^>]*>").Value;
        Assert.NotEmpty(blank);Assert.DoesNotContain("class=\"review",blank);Assert.Contains("class=\"review",formula);
        Assert.Contains("（待判断）",html);
        Assert.Equal("",TemplateTrialData.Samples("quotation",mapping)[0].PreviewValue("  ",mapping.Bindings[0],"（待判断）"));
    }

    static TemplateStructure Source()=>new(){MainPart="word/document.xml",PageWidth=11906,PageHeight=16838,MarginLeft=1000,MarginRight=1000,Nodes=[
        new("word/header1.xml/p/1","页眉","固定公司抬头",""),
        new("word/document.xml/p/1","表头","数量","word/document.xml/row/1",1),
        new("word/document.xml/p/2","产品","旧产品样张","word/document.xml/row/2",1),
        new("word/document.xml/p/3","数量","12","word/document.xml/row/2",2),
        new("word/document.xml/p/4","空位","","word/document.xml/row/2",3),
        new("word/footer1.xml/p/1","页脚","固定页脚",""),
    ]};

    [Fact]
    public async Task Fresh_review_shows_headers_sample_rows_and_footer_without_assuming_their_use()
    {
        var source=Source();var mapping=TemplateMapping.Empty(source);
        var html=await Render(source,mapping,false);
        foreach(var node in source.Nodes.Where(n=>n.Text.Length>0))Assert.Contains(node.Text,html);
        Assert.DoesNotContain("（样张内容）",html);Assert.DoesNotContain("class=\"sample-summary\"",html);
        Assert.Contains("data-wire-key=\"word/header1.xml/p/1\"",html);
        Assert.Contains("data-wire-key=\"word/footer1.xml/p/1\"",html);
        Assert.Equal(5,mapping.Pending(source).Count);
    }

    [Fact]
    public async Task Filled_preview_preserves_fixed_text_and_hides_only_explicitly_cleared_values()
    {
        var source=Source();var mapping=TemplateMapping.Empty(source);
        mapping.Bindings[0].Field="$keep";mapping.Bindings[0].Prefix="抬头：";mapping.Bindings[0].Suffix="（固定）";mapping.Bindings[2].Field="$clear";
        var review=await Render(source,mapping,false);Assert.Contains("旧产品样张",review);Assert.Contains("marked-clear",review);
        var filled=await Render(source,mapping,true);
        Assert.Contains("抬头：固定公司抬头（固定）",filled);Assert.DoesNotContain("旧产品样张",filled);Assert.Contains("（待判断）",filled);
    }

    [Fact]
    public async Task Preview_resolves_each_paragraph_in_a_cell_without_leaking_unreviewed_or_cleared_source()
    {
        var source=Source();
        source.Nodes.AddRange([
            new("word/document.xml/p/5","收件人","旧客户王某 13912345678","word/document.xml/row/1",1),
            new("word/document.xml/p/6","旧地址","旧客户私人地址","word/document.xml/row/1",1),
            new("word/document.xml/p/7","客户","旧客户有限公司",""),
        ]);
        var mapping=TemplateMapping.Empty(source);
        mapping.Bindings.Single(b=>b.Key=="word/document.xml/p/1").Field="$keep";
        mapping.Bindings.Single(b=>b.Key=="word/document.xml/p/6").Field="$clear";
        mapping.Bindings.Single(b=>b.Key=="word/document.xml/p/7").Field="customer.name";
        var html=await Render(source,mapping,true);
        Assert.Contains("数量",html);Assert.Contains("试打客户（虚构）",html);
        Assert.DoesNotContain("旧客户",html);Assert.DoesNotContain("13912345678",html);
        var sample=TemplateTrialData.Samples("shipment")[0];
        foreach(var node in source.Nodes.Where(n=>n.Text.Contains("旧客户")))
            Assert.DoesNotContain("旧客户",sample.PreviewValue(node.Text,mapping.Bindings.Single(b=>b.Key==node.Key),"待判断"));
        var original=await Render(source,mapping,false);
        Assert.Contains("旧客户王某 13912345678",original);
    }

    [Fact]
    public void Patches_preserve_unchanged_bindings_and_only_replace_explicit_changes()
    {
        var source=Source();var mapping=TemplateMapping.Empty(source);
        mapping.Bindings[0].Field="$keep";mapping.Bindings[0].Confidence=0.95m;
        mapping.Bindings[1].Field="$keep";mapping.Bindings[1].Confidence=0.9m;
        var original=System.Text.Json.JsonSerializer.Serialize(mapping);
        var patch=new TemplatePatch(null,null,[new(mapping.Bindings[0].Key,"$keep","",""),new(mapping.Bindings[1].Key,"$text","",""){Text="更新标题"}],[],"test");
        var applied=TemplatePatchRules.Apply(patch,source,"shipment",mapping);
        Assert.Equal(0.95m,applied.Bindings[0].Confidence);
        Assert.Equal("更新标题",applied.Bindings[1].Text);Assert.Null(applied.Bindings[1].Confidence);
        Assert.Equal(original,System.Text.Json.JsonSerializer.Serialize(mapping));
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(mapping.Bindings.Skip(2)),System.Text.Json.JsonSerializer.Serialize(applied.Bindings.Skip(2)));
    }

    [Fact]
    public void Full_analysis_and_partial_patches_share_loop_validation_before_completion()
    {
        var source=Source();var mapping=TemplateMapping.Empty(source);mapping.RepeatGroup="word/document.xml/row/2";
        mapping.Bindings[1].Field="item.quantity";
        Assert.Contains("循环行",Assert.Throws<RuleViolation>(()=>mapping.Validate("shipment",source,false)).Message);
        var patch=new TemplatePatch(null,null,[new(mapping.Bindings[1].Key,"item.quantity","","")],[],"test");
        Assert.Contains("循环行",TemplatePatchRules.Invalid(patch,source,"shipment",mapping.RepeatGroup));
        mapping.Bindings[1].Field="$keep";mapping.Bindings[3].Field="item.quantity";
        var moved=new TemplatePatch("word/document.xml/row/1",null,[],[],"test");
        Assert.Contains("循环行",TemplatePatchRules.Invalid(moved,source,"shipment",mapping.RepeatGroup,mapping));
        var fixedPatch=new TemplatePatch(null,null,[new(mapping.Bindings[1].Key,"$keep","","")],[],"test");
        var applied=TemplatePatchRules.Apply(fixedPatch,source,"shipment",mapping);
        Assert.NotSame(mapping,applied);Assert.Equal("$keep",applied.Bindings[1].Field);
    }

    [Fact]
    public async Task Drawer_upload_failure_refreshes_its_child_without_another_input_event()
    {
        using var text=new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance);
        await using var services=new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton<IJSRuntime>(new Js())
            .AddSingleton(new TemplateService(null!,null!,null!,null!)).AddSingleton(new OperationNotices()).BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
        await renderer.Dispatcher.InvokeAsync(async()=>{
            UploadProbe? component=null;
            var root=await renderer.RenderComponentAsync<UploadProbe>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"ExternalActions",true},{"Capture",(Action<UploadProbe>)(value=>component=value)}}));
            typeof(TemplateUploadForm).GetField("file",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.SetValue(component,new BrokenUpload());
            await component!.UploadAsync();
            Assert.Contains(text["上传连接中断，请重新选择文件。"],System.Net.WebUtility.HtmlDecode(root.ToHtmlString()));
            Assert.False(component.Busy);
        });
    }
    public sealed class UploadProbe:TemplateUploadForm
    {
        [Parameter]public Action<UploadProbe> Capture{get;set;}=null!;
        protected override void OnInitialized(){base.OnInitialized();Capture(this);}
    }
    sealed class BrokenUpload:Microsoft.AspNetCore.Components.Forms.IBrowserFile
    {
        public string Name=>"test.xlsx";public DateTimeOffset LastModified=>DateTimeOffset.UtcNow;
        public long Size=>1;public string ContentType=>"application/octet-stream";
        public Stream OpenReadStream(long maxAllowedSize=512000,CancellationToken cancellationToken=default)=>throw new IOException("test interrupted upload");
    }

    static async Task<string> Render(TemplateStructure source,TemplateMapping mapping,bool filled,bool raw=false)
    {
        using var text=new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance);
        await using var services=new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton<IJSRuntime>(new Js()).BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async()=>{
            var root=await renderer.RenderComponentAsync<TemplateWireframe>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"Structure",source},{"Mapping",mapping},{"Kind","shipment"},{"FilledPreview",filled}}));
            return raw?root.ToHtmlString():System.Net.WebUtility.HtmlDecode(root.ToHtmlString());
        });
    }
    sealed class Js:IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string id,object?[]? args)=>ValueTask.FromResult(default(T)!);
        public ValueTask<T> InvokeAsync<T>(string id,CancellationToken token,object?[]? args)=>InvokeAsync<T>(id,args);
    }
}
