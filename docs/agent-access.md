# Agent 接入

在 MonoFlow 登录后，打开右上角账号菜单 → **Agent 接入**。为每个客户端创建一个有辨识度的个人 API Token，创建时复制一次。页面提供 WorkBuddy、Qoder 和 Codex 的可复制配置，自动带入当前站点的 MCP 服务地址。客户端使用 Streamable HTTP，认证请求头为：

```text
Authorization: Bearer <个人 API Token>
```

Token 使用创建人的当前账号、角色和数据范围。可在同一页面单独撤销；撤销、停用或收回权限对后续请求生效。服务端只保存 Token 摘要。客户端可以直接查资料、开单和改单，不创建小易会话，不调用 MonoFlow 的模型。

## 客户端配置示例

以下配置与「Agent 接入」页面一致。将 `https://your-monoflow.example/mcp` 替换为页面显示的完整地址，将 `YOUR_API_TOKEN` 替换为刚创建的 Token。已有其他 MCP 服务时合并配置，保留原有内容；保存后重新连接服务。

### WorkBuddy

在客户端 MCP 设置中添加以下 JSON：

```json
{
  "mcpServers": {
    "MonoFlow": {
      "type": "streamableHttp",
      "url": "https://your-monoflow.example/mcp",
      "headers": {
        "Authorization": "Bearer YOUR_API_TOKEN"
      }
    }
  }
}
```

### Qoder

在 Qoder 的 MCP 设置中添加以下 JSON；CLI 可合并到 `~/.qoder/settings.json`。Qoder 使用 `http` 表示 Streamable HTTP。[官方配置说明](https://docs.qoder.com/cli/mcp-reference)

```json
{
  "mcpServers": {
    "MonoFlow": {
      "type": "http",
      "url": "https://your-monoflow.example/mcp",
      "headers": {
        "Authorization": "Bearer YOUR_API_TOKEN"
      }
    }
  }
}
```

### Codex

将以下 TOML 添加到 `~/.codex/config.toml`；若已有 `[mcp_servers.MonoFlow]`，更新原有段落。HTTP 请求头使用 `http_headers`。[官方配置说明](https://developers.openai.com/codex/mcp)

```toml
[mcp_servers.MonoFlow]
url = "https://your-monoflow.example/mcp"
http_headers = { Authorization = "Bearer YOUR_API_TOKEN" }
```

## 使用工具与传输文件

- 用 `tools/list` 获取对当前账号开放的能力。可查和维护客户、产品与 SKU、业务单据、租借、服务履约、协作、资料与打印模板。按需效果由客户端决定，服务端通过 MCP 的标准目录发现工具；小易的 search_tools 只用于本地模型加载定义。能看哪些单据和金额、能改哪些内容，取决于当前账号权限和单据状态。
- 写入前，工具说明要求智能体告诉用户准备改什么、还会影响哪些单据。比如改已确认订单的规格，先用 `preview_order_adjustment` 看哪些发货草稿会一起更新。删单先用 `check_delete_*` 检查，能删就说明结果并请用户确认，不能删就说明原因。用户已确认相同内容，无需重复询问。客户端决定如何展示提示，MonoFlow 在保存时检查权限、版本和业务规则。
- 写入使用 `{ "requestId": "<UUID>", "input": { ... } }`。一次提交使用一个 UUID；网络中断后，用相同的 UUID 和参数重发。单据回执带记录 ID 和当前可见版本。其他操作返回对象标识或作业状态；重放同一请求可取回结果。修改参数是新提交，须用新 UUID。版本冲突应先重读单据。
- 修改单据时先取对应的 `get_quotation_draft`、`get_order_draft`、`get_contract_draft` 或 `get_shipment_draft`，在完整输入上修改，保留 ID、版本、明细标识和计价口径。流程动作先取对应单据的 `*_actions`，使用返回的 transition 并填写必填项。业务审批、已履约限制、金额权限与页面一致。
- 上传文件时，以同一个 Bearer 向 MCP 地址后追加的 `/files?name=<URL编码后的文件名>` POST 原始字节。拿到 `fileId` 后，调用 `attach_order_file` 等工具挂到单据，`archive_contract` 归档合同，`save_knowledge_file` 新建资料或增加版本，`save_print_template` 上传或修订模板。文件暂存 24 小时，单文件上限 50 MB，模板上限 20 MB，每账号暂存上限 100 MB。业务操作成功后才消费句柄。模型参数只传文件标识。
- 下载单据附件时，`read_document_attachment` 返回文件名、大小、摘要和 `downloadPath`。正式打印用 `get_document_output_options` 选模板，再用 `generate_document_output` 取得 Office 或 PDF 下载路径。以 MonoFlow 站点为基址访问这些路径，下载请求也须携带同一 Bearer。客户端负责读取本地文件、发起带认证的 HTTP 请求及保存下载结果。只实现 MCP 协议的客户端需要文件传输适配；模型只接收文件标识和业务结果。
- **草稿替换文件**。用 `get_contract` 取当前合同版本，用 `list_document_attachments` 查到旧附件，将它的 `id` 填入 `attachmentId`。当前可编辑草稿中，未被引用的合同正文或签署件可用 `replace_contract_evidence` 替换。传入 `version` 和 `reason`，再用 `uploadFileId` 指定 `/files` 返回的新文件标识，或用 `replacementId` 指定同一合同版本中已上传、同类别且未作凭证的新附件，二选一。完成后旧附件从列表移除，审计保留，合同仍为草稿。
- **归档后新增附件**。将文件上传至 `/files`，调用 `attach_contract_file`，把返回的标识填入 `fileId`。`category` 仅可填「补充协议」或「其他」。新附件单独保存，原凭证继续保留。
- **归档后更正凭证**。在附件清单中找到错传的正文或签署件，用 `replace_contract_evidence` 提交旧附件标识、当前版本和原因。使用新上传文件时填 `uploadFileId`，新件沿用旧类别。直接归档合同的原正文或签署件尚未关联为批准或签署凭证时，也可用此上传方式更正。旧件与更正记录保留，签署状态和日期不变。需要清理已替换且无凭证引用的旧件时，用 `cleanup_contract_evidence`。重新签约或变更条款走合同变更流程。
- 发货单签收凭证用 `replace_shipment_evidence` 替换，在同一发货单中选择旧凭证和已上传的同类别新附件，提交当前版本和原因。清理无凭证引用的旧件用 `cleanup_shipment_evidence`。
- 纠正已有订单、合同、发货单或租借记录时，用 `get_document_correction` 读取当前版本与行标识，再用 `preview_document_correction` 提交原因和待改字段。合同的 `externalNumber` 是对方合同号，省略保留，空字符串清空。客户端向用户展示全部关联差异，核对后调用 `save_document_correction`，传入原参数对象 `input`、预览返回的 `previewHash` 和本次的 `requestId`。同一次保存重试沿用原请求。每张受影响单据都须具备相应的录入纠正权限；纠正金额时还须能查看每张受影响订单和合同的金额。单据或差异变化后须重新预览。
- 归档后补改对方联系人时，使用合同的 `contract.recording.correct` 权限。用 `get_document_correction` 传 `kind="contract"` 和合同 ID，从 `contractOptions.contact` 读取当前联系人，从 `document.version` 取版本。预览时只传要修改的联系人字段，例如 `"contact": {"phone": "010-12345678"}` 会保留姓名和邮箱。空字符串清空对应字段，有电话或邮箱时须有姓名。手工更换姓名会解除旧客户名片关联。核对预览中的 `contact.before` 和 `contact.after` 后，按上述流程保存。
- 小易与远端共用业务校验和事务服务。小易在聊天中生成提案、校验群成员可见范围，并按会话设置人工确认或自动处理；远端在客户端说明影响，再用 Token 用户的权限直接执行。会话中的原图、聊天历史、个人小易自动化及模型分析工具保留在小易入口。
- 小易读取会话附件用 `read_conversation_file`，读取单据附件用 `read_document_attachment`；两者默认提取正文，`mode=file` 仅返回原件元数据和通用 `fileSource`，不做 OCR、复制或压缩。图片优化与 PDF/Word/Excel 文件处理工具共用此来源引用，按各自格式处理并另存会话副本；资料来源继续使用有权限的资料版本 ID。无需重新上传单据原件，也不新增权限。读取、文件处理、关联、凭证替换和旧件清理分别由各自工具完成，模型按任务选择；业务原件的替换和删除仍走现有确认与审计。
- 写入、业务审计和幂等回执同一事务提交。扩展工具时直接调用所属应用服务的事务方法；会话、群成员、模型、提案和确认卡由小易入口维护。
