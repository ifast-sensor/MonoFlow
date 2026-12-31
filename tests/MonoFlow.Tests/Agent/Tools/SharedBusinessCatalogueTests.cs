using System.Text.Json;
using System.Text.Json.Nodes;
using MonoFlow.Application;
using Xunit;
namespace MonoFlow.Tests;

public sealed class SharedBusinessCatalogueTests
{
    [Fact]
    public void Contract_evidence_replacement_accepts_a_staged_file_or_an_existing_attachment()
    {
        var tool=AgentAccessBusiness.RegisteredTools.Single(t=>t.Name=="replace_contract_evidence");
        Assert.Contains("uploadFileId",tool.Description);
        Assert.Contains("双签件",tool.Description);
        Assert.Contains("直接归档",tool.Description);
        var properties=tool.Schema.GetProperty("properties").GetProperty("input").GetProperty("properties");
        Assert.True(properties.TryGetProperty("uploadFileId",out _),tool.Schema.GetRawText());
        Assert.True(properties.TryGetProperty("replacementId",out _));
        var required=tool.Schema.GetProperty("properties").GetProperty("input").GetProperty("required").EnumerateArray().Select(v=>v.GetString());
        Assert.DoesNotContain("replacementId",required);
        Assert.DoesNotContain("uploadFileId",required);
    }
    [Fact]
    public void Every_chat_tool_has_a_remote_business_equivalent_or_an_explicit_boundary()
    {
        var chat=AgentService.ToolSearchIndex().Select(t=>t.Name).Append("search_tools").ToHashSet();
        var remote=AgentAccessBusiness.RegisteredTools.Select(t=>t.Name).ToHashSet();
        // An alias may cover one branch of a chat tool, e.g. document receipt linking.
        var aliases=new Dictionary<string,string>
        {
            ["get_products"]="get_product",
            ["prepare_template_action"]="act_print_template",
            ["propose_template_patch"]="apply_template_patch",
            ["import_print_template"]="save_print_template",
            ["revise_print_template"]="save_print_template",
            ["prepare_file_rename"]="rename_knowledge_file",
            ["list_customers"]="search_customers",
            ["list_products"]="search_products",
            ["prepare_attachment_action"]="replace_contract_evidence replace_shipment_evidence cleanup_contract_evidence cleanup_shipment_evidence link_shipment_receipt remove_order_attachment remove_shipment_attachment remove_contract_attachment remove_quotation_attachment",
            ["prepare_business_action"]="act_order act_quotation act_shipment act_contract",
            ["prepare_contract"]="save_contract",
            ["prepare_contract_archive"]="archive_contract",
            ["prepare_contract_body_output"]="select_contract_body",
            ["prepare_contract_update"]="save_contract preview_document_correction save_document_correction",
            ["prepare_copy_document"]="copy_order copy_quotation",
            ["prepare_customer"]="create_customer",
            ["prepare_customer_activity"]="save_customer_activity",
            ["prepare_customer_update"]="save_customer",
            ["prepare_delivery_action"]="assign_delivery_members save_delivery_work complete_delivery_work",
            ["prepare_document_comment"]="save_document_comment",
            ["prepare_file_attachment"]="attach_order_file attach_shipment_file attach_contract_file attach_quotation_file",
            ["prepare_knowledge_access"]="change_knowledge_access",
            ["prepare_knowledge_action"]="act_knowledge",
            ["prepare_knowledge_correction"]="save_knowledge_correction submit_knowledge_correction",
            ["prepare_knowledge_scope"]="set_knowledge_scope",
            ["prepare_knowledge_version"]="save_knowledge_file",
            ["prepare_loan"]="save_loan",
            ["prepare_loan_update"]="get_document_correction preview_document_correction save_document_correction",
            ["prepare_loan_close"]="close_loan",
            ["prepare_loan_return"]="return_loan",
            ["prepare_order"]="save_order",
            ["prepare_order_delivery"]="save_order_delivery",
            ["prepare_order_update"]="save_order preview_document_correction save_document_correction",
            ["prepare_parameter_definition"]="save_parameter_definition",
            ["prepare_product"]="create_product",
            ["prepare_product_alias_disable"]="disable_product_alias",
            ["prepare_product_alias_review"]="review_product_alias",
            ["prepare_product_alias_submission"]="submit_product_alias",
            ["prepare_product_brand"]="save_product_brand",
            ["prepare_product_category"]="save_product_category",
            ["prepare_product_document"]="save_knowledge_file",
            ["prepare_product_document_link"]="link_product_document unlink_product_document",
            ["prepare_product_image"]="change_product_image",
            ["prepare_product_parameters"]="save_product_parameters",
            ["prepare_product_specifications"]="save_skus",
            ["prepare_product_update"]="save_product",
            ["prepare_quotation"]="save_quotation",
            ["prepare_quotation_conversion"]="convert_quotation",
            ["prepare_quotation_update"]="save_quotation",
            ["prepare_record_deletion"]="delete_order delete_quotation delete_shipment delete_contract",
            ["prepare_service_completion"]="confirm_service_completion",
            ["prepare_service_reversal"]="reverse_service_completion",
            ["prepare_sharing"]="share_document",
            ["prepare_shipment"]="save_shipment",
            ["prepare_shipment_follow_up"]="release_advance_shipment link_shipment_order",
            ["prepare_shipment_update"]="save_shipment preview_document_correction save_document_correction",
            ["prepare_signing_party"]="save_signing_party",
            ["prepare_sku_delete"]="delete_sku",
            ["prepare_sku_prices"]="save_sku_prices",
            ["prepare_work_item"]="create_work_item act_work_item",
            ["search_customers"]="find_customers",
        };
        foreach(var pair in aliases)
        {
            Assert.Contains(pair.Key,chat);
            Assert.All(pair.Value.Split(' '),name=>Assert.Contains(name,remote));
        }
        // Discovery and proposals belong to MAF. Chat files have their own ownership and lifecycle.
        var chatOnly="""
            search_tools commit_proposal discard_proposal prepare_operations prepare_receipt prepare_invoice
            search_conversation_history read_conversation_message set_conversation_presentation list_conversation_files
            read_conversation_file inspect_conversation_page prepare_artifact prepare_artifact_knowledge render_artifact
            inspect_word edit_word inspect_excel edit_excel inspect_pdf edit_pdf optimize_image read_web_page
            list_automation_tasks prepare_automation_task prepare_automation_action
            """.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
        // These two template tools explicitly invoke the configured MonoFlow model.
        var separate="""
            analyze_print_template
            inspect_print_template_image
            """.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
        // Conversation memory and past chats require the interactive user's own context.
        var excluded=chatOnly.Concat(separate).Concat(AgentToolResult.MemoryTools).ToArray();
        Assert.All(excluded,name=>{Assert.Contains(name,chat);Assert.DoesNotContain(name,remote);});
        Assert.Empty(chat.Except(remote).Except(aliases.Keys).Except(excluded));
    }

    [Fact]
    public void Shared_queries_use_the_same_schema_and_writes_hide_the_server_owned_key()
    {
        var remote=AgentAccessBusiness.RegisteredTools.ToDictionary(t=>t.Name);
        var specs=BusinessAgentReads.ByName.Values.Select(q=>q.Tool)
            .Append(BusinessAgentQueries.Skus).Append(BusinessAgentQueries.Customers with{Name="find_customers"});
        foreach(var spec in specs)
        {
            var tool=remote[spec.Name];
            Assert.True(tool.ReadOnly);
            Assert.Equal(spec.Description,tool.Description);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(spec.Schema.GetRawText()),JsonNode.Parse(tool.Schema.GetRawText())));
        }
        var command=remote["return_loan"];
        Assert.False(command.ReadOnly);
        var input=command.Schema.GetProperty("properties").GetProperty("input");
        Assert.False(input.GetProperty("properties").TryGetProperty("key",out _));
        Assert.DoesNotContain(input.GetProperty("required").EnumerateArray(),p=>p.GetString()=="key");
    }
}
