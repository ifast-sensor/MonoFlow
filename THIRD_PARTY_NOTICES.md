# 第三方资源

MonoFlow 自有代码使用 [MIT 许可证](LICENSE)。仓库保留下列资源各自的版权声明与许可。

| 资源 | 用途 | 随附许可 |
| --- | --- | --- |
| Noto Sans SC 字体子集 | PDF 中文排版 | [SIL Open Font License 1.1](src/MonoFlow.Infrastructure/Pdf/Fonts/OFL.txt) |
| Qwen3-Embedding-0.6B 词表与合并规则 | 分词及上下文预算 | [Apache 2.0](src/MonoFlow.Infrastructure/KnowledgeTokenizer/LICENSE.txt) · [来源与版本](src/MonoFlow.Infrastructure/KnowledgeTokenizer/README.txt) |
| docx-preview | Word 预览 | [许可](src/MonoFlow.Web/wwwroot/vendor/LICENSE-docx-preview.txt) |
| ExcelJS | Excel 预览 | [许可](src/MonoFlow.Web/wwwroot/vendor/LICENSE-exceljs.txt) |
| JSZip | 解析 Office 文件 | [许可](src/MonoFlow.Web/wwwroot/vendor/LICENSE-jszip.txt) |

通过 NuGet 还原的依赖以各项目的锁文件和上游许可为准。对话模型、向量模型和 OCR 模型的权重不随源码提供。自行配置或分发时请核对各自的使用及再分发条件。
