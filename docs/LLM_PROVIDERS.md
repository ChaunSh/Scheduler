# LLM Provider Official API Specifications

> 核查日期为 2026-12-23。
>
> **维护原则**：所有内置预设（Gemini / MiniMax / Kimi / DeepSeek）均基于厂商最新官方 API 文档核查结果定义；严禁凭记忆硬编码未核查的 Model ID 或请求格式。同时 UI 必须保留「高级选项」允许用户随时覆写区服、基础 URL 与模型 ID，自定义网关可配置 PDF 能力，以防未来模型迭代或网关代理导致预设失效。

---

## 0. 预设总览与能力矩阵

| 预设名称 | 协议适配层 | 默认 Base URL | 默认推荐 Model ID | `supports_native_pdf` | `supports_vision` | 结构化输出模式 | 单请求体积建议上限 |
| :--- | :--- | :--- | :--- | :---: | :---: | :--- | :--- |
| **Gemini** | Google Gemini 原生 REST | `https://generativelanguage.googleapis.com/v1beta` | `gemini-helium`（备选 `gemini-3.5-flash-lite`） | `true` | `true` | `responseMimeType` + `responseSchema` | 按编码后的请求体大小选择内联或 Files API |
| **MiniMax** | OpenAI 兼容 | `https://api.minimax.io/v1`（国服 `https://api.minimaxi.com/v1`） | `MiniMax-M4` | `false`（OpenAI 兼容端点） | `true` | `response_format: json_schema`（邮件使用提示词约束 JSON） | ≤ 20 MB（邮件单请求） |
| **Kimi (Moonshot)** | OpenAI 兼容 + Files API | `https://api.moonshot.cn/v1`（国际 `https://api.moonshot.ai/v1`） | `kimi-k3`（进阶 `kimi-k3.1-pro`） | `false`（`file-extract` 未保证保留所有图像） | `true` | `response_format: json_schema`（MFJS） | 请求体总大小 ≤ 100 MB |
| **DeepSeek** | Files API + Chat Completions | `https://api.deepseek.com` | `deepseek-flash` | `true`（先上传） | `true` | JSON Object | 文档上传采用 rich_layout_recognition |
| **Custom** | OpenAI 兼容 | 用户自由填写（如 Ollama `http://127.0.0.1:11434/v1`） | 用户自由填写 | 用户勾选（默认 `false`） | 必填 `true`（仅支持多模态视觉模型） | `JsonSchema` / `JsonObject` / `PromptOnly` | 按目标服务限制 |

---

## 1. Gemini（Google Gemini 原生多模态 REST API）

- **官方核查文档**：
  - Models: <https://ai.google.dev/gemini-api/docs/models>
  - Document Processing (PDF): <https://ai.google.dev/gemini-api/docs/document-processing>
  - Image Understanding: <https://ai.google.dev/gemini-api/docs/image-understanding>
  - Structured Outputs: <https://ai.google.dev/gemini-api/docs/structured-output>
  - Files API: <https://ai.google.dev/gemini-api/docs/files>
- **Endpoint Base URL**：`https://generativelanguage.googleapis.com/v1beta`（支持高级选项覆写为自定义网关地址）
- **核心接口路径**：
  - 生成：`POST /models/{model}:generateContent`
  - 文件上传（大 PDF ≥ 20 MB）：`POST https://generativelanguage.googleapis.com/upload/v1beta/files`（支持 `X-Goog-Upload-Protocol: resumable` 或 multipart），查询状态 `GET /v1beta/files/{id}`
- **鉴权 Header**：
  - `x-goog-api-key: <API_KEY>`
  - `Content-Type: application/json`
  - 安全约束：**严禁将 API Key 拼接在 URL Query 参数中写入日志或错误信息**。
- **推荐模型 ID（2026-12 核查）**：
  - 默认：`gemini-helium`（高速通用多模态，1M 上下文）
  - 低成本高吞吐备选：`gemini-3.5-flash-lite`（1M 上下文）
  - 强推理备选：`gemini-4-neon`、`gemini-4-carbon`
  - 弃用提醒：`gemini-2.5-flash` 与 `gemini-2.5-pro` 已进入弃用路由阶段（后端自动路由至新一代模型），新代码不再将其作为默认硬编码值。
- **能力标记**：`supports_native_pdf = true`，`supports_vision = true`，`supports_json_schema = true`。
- **请求体与原生 PDF / 图像格式**：
  - 小文件内联（原始 PDF < 20 MB）：
    ```json
    {
      "contents": [
        {
          "role": "user",
          "parts": [
            {
              "inlineData": {
                "mimeType": "application/pdf",
                "data": "<BASE64_PDF_BYTES>"
              }
            },
            {
              "text": "Extract holidays, class cancellations, and day substitutions with page evidence."
            }
          ]
        }
      ],
      "generationConfig": {
        "responseMimeType": "application/json",
        "responseSchema": {
          "type": "OBJECT",
          "properties": {
            "entries": {
              "type": "ARRAY",
              "items": {
                "type": "OBJECT",
                "properties": {
                  "kind": { "type": "STRING" },
                  "date": { "type": "STRING" },
                  "page": { "type": "INTEGER" },
                  "evidence_quote": { "type": "STRING" }
                },
                "required": ["kind", "date", "page", "evidence_quote"]
              }
            }
          },
          "required": ["entries"]
        }
      }
    }
    ```
  - 大文件 Files API：将 `inlineData` 替换为 `{"fileData": {"mimeType": "application/pdf", "fileUri": "https://generativelanguage.googleapis.com/v1beta/files/<id>"}}`。
  - 图像输入：`inlineData.mimeType` 可为 `image/png`、`image/jpeg`、`image/webp`。

---

## 2. MiniMax（OpenAI 兼容 Chat Completions 协议）

- **官方核查文档**：
  - 国际站：<https://platform.minimax.io/docs>
  - 中国大陆站：<https://platform.minimaxi.com/document>
- **区服 Base URL 差异**：
  - 国际站（International，默认）：`https://api.minimax.io/v1`
  - 中国大陆站（China Mainland）：`https://api.minimaxi.com/v1`
  - 美国节点（US Hosting，可选按量付费）：`https://api-us.minimax.io/v1`
- **核心接口路径**：
  - `POST {base_url}/chat/completions`
  - `GET {base_url}/models`
- **鉴权 Header**：
  - `Authorization: Bearer <MINIMAX_API_KEY>`
  - `Content-Type: application/json`
- **推荐模型 ID（2026-12 核查）**：
  - 默认：`MiniMax-M4`（2.74T 原生多模态旗舰，1M 上下文）
  - 备选：`MiniMax-M4-Highspeed`（高速版）、`MiniMax-M3.1-Flash`（可调思考深度多模态）
- **能力标记与 PDF 处理策略**：
  - 在 OpenAI 兼容的 `/v1/chat/completions` 协议下：`supports_vision = true`，`supports_native_pdf = false`，`supports_json_schema = true`。
  - 说明：MiniMax 另有 Anthropic 兼容端点（`https://api.minimax.io/anthropic`）及文件管理接口提供独立 PDF 传入能力；但为保持统一 OpenAI 兼容适配层稳定，校历 PDF 在 M3 阶段走**本地逐页高清 PNG 栅格化 + 文本层抽取（附页码引用）**。
- **视觉图像与结构化输出格式**：
  ```json
  {
    "model": "MiniMax-M4",
    "messages": [
      {
        "role": "user",
        "content": [
          { "type": "text", "text": "Extract academic calendar rules from these page images." },
          {
            "type": "image_url",
            "image_url": { "url": "data:image/png;base64,<BASE64_PNG>" }
          }
        ]
      }
    ],
    "response_format": {
      "type": "json_schema",
      "json_schema": {
        "name": "calendar_extraction",
        "strict": true,
        "schema": {
          "type": "object",
          "properties": {
            "entries": { "type": "array", "items": { "type": "object" } }
          },
          "required": ["entries"],
          "additionalProperties": false
        }
      }
    }
  }
  ```
  - 以上结构化参数示例供校历与兼容网关参考。Windows 邮件路径把 JSON Schema 放在系统提示中，通过本地反序列化及日程校验检查结果。M4 邮件请求不依赖未声明的 response_format 扩展。
- MiniMax 邮件使用单次请求。当前客户端默认总量上限为 20 MiB。每张 PNG 控制在 10 MiB 内，超出时报错，避免静默丢页。

---

## 3. Kimi / Moonshot AI（OpenAI 兼容 + Files API）

- **官方核查文档**：
  - 国际站：<https://platform.moonshot.ai/docs>
  - 中国大陆站：<https://platform.moonshot.cn/docs>
- **区服 Base URL 差异**：
  - 中国大陆站（`.cn`）：`https://api.moonshot.cn/v1`
  - 国际站（`.ai`）：`https://api.moonshot.ai/v1`
- **核心接口路径**：
  - `POST {base_url}/chat/completions`
  - `POST {base_url}/files`（`purpose="image" | "file-extract" | "video" | "batch"`）
- **鉴权 Header**：`Authorization: Bearer <MOONSHOT_API_KEY>`
- **推荐模型 ID（2026-12 核查）**：
  - 默认：`kimi-k3`（原生多模态 + 推理，1M+ 上下文）
  - 进阶：`kimi-k3.1-pro`（支持 `reasoning_effort`: `"low" | "high" | "max"`，多轮对话需原样保留 `reasoning_content`；兼容旧名 `kimi-k2.5`）
- **能力标记与关键约束**：
  - `supports_vision = true`
  - `supports_native_pdf = false`（`/v1/files` 的 `purpose="file-extract"` 没有保证原样传递表格底色、日期格和跨列合并等视觉结构，因此校历 PDF 统一走**本地逐页 PNG 栅格化 + 文本层抽取**）。
  - `supports_json_schema = true`（采用 **Moonshot Flavored JSON Schema / MFJS** 子集：支持基础类型、`$defs`、本地 `$ref`、`required`、`additionalProperties: false`；**禁用**外部 `$ref` 与 `prefixItems`）。
  - **重要图片输入限制**：Moonshot API **不支持**直接传入外部公网 `https://` 图片链接，必须使用 **Base64 Data URI**（`data:image/png;base64,...`）或先通过 `/v1/files` (`purpose="image"`) 上传后引用 **`ms://<file_id>`**。
  - 支持图像格式：JPEG、PNG、GIF、WebP、BMP、HEIC/HEIF；推荐分辨率 ≤ 4K（`4096×2160`）。
- **请求体大小上限**：HTTP 请求体总大小 **≤ 100 MB**。

---

## 4. DeepSeek（OpenAI 兼容协议 — 仅多模态 `deepseek-flash`）

- **官方核查文档**：
  - 总览：<https://api-docs.deepseek.com/>
  - 模型与定价：<https://api-docs.deepseek.com/quick_start/pricing>
  - JSON Output 指南：<https://api-docs.deepseek.com/guides/json_mode>
- **Endpoint Base URL**：`https://api.deepseek.com`（支持 `POST /chat/completions`、`GET /models`、`POST /files`；同时兼容 `/v1` 前缀）
- **鉴权 Header**：`Authorization: Bearer <DEEPSEEK_API_KEY>`
- **内置模型（仅保留多模态）**：
  - **`deepseek-flash`**（后端 `DeepSeek-V4.1-Flash-1214`，1M 上下文，最高 384K 输出）：**`supports_vision = true`**，支持 JPEG / PNG / GIF / WebP 的 `image_url`（`data:image/...;base64,...`）输入、JSON 输出与 Tool Calls。
  - 已按架构决策移除纯文本模型（如 `deepseek-v4-pro`），不保留纯文本降级分支。
  - 旧模型名 `deepseek-chat`、`deepseek-reasoner` 已逐步退休/路由；`deepseek-v4-flash` / `deepseek-v4-flash-vision-exp` 自动路由至 `deepseek-flash`。
- **PDF 图文路径** 使用 [Files API](https://api-docs.deepseek.com/guides/files_api/) 和 [文档解析](https://api-docs.deepseek.com/guides/document_parsing/)。multipart 表单必须先写 purpose=rich_layout_recognition，再写 file。解析完成后以返回的 id 引用文档。仅文本模式无法保留文档插图。
- **JSON Output 强制规则**：
  - 使用 `response_format: {"type": "json_object"}`。
  - **官方硬性要求**：`system` 或 `user` 提示词中**必须显式出现 `"json"` 字样**并附带结构说明/示例；若模型输出异常，极端情况可能返回空白字符，因此 Rust 层必须做 JSON 解析 + Schema 校验 + 失败显式报错。

---

## 5. Custom（通用 OpenAI 兼容多模态预设）

- 面向 Ollama、vLLM、LiteLLM、OpenRouter 或私有代理网关。
- 本应用**仅支持具备视觉能力的多模态模型**；配置校验强制要求 `supports_vision == true`。
- 可配置字段：
  - `base_url`（例如 `http://127.0.0.1:11434/v1`）
  - `model_id`
  - `api_key`（可选，本地推理服务可留空）
  - `supports_vision`（默认 `true`，保存与调用前强校验必须为 `true`）
  - `supports_native_pdf`（默认 `false`，用户显式勾选开启）
  - `structured_output_mode`：`JsonSchema` | `JsonObject` | `PromptOnly`

---

## 6. Windows 邮件实现

收信与导入 EML 只写本机数据库。用户明确选择发送后，服务从原始字节重建邮件，将主题、发件人、日期、正文、图片和 PDF 附件页组成一份 PDF。图片按正文与附件顺序追加到文末。正文按文本排版，HTML 只用于提取内容。避免执行脚本或重复叠加相同的 MIME 正文。

| 预设 | 发送内容 | 官方接口依据 |
| --- | --- | --- |
| Gemini | generateContent 中的 inlineData，MIME 为 application/pdf。按 Base64 后体积预留请求头部空间，大文件先用 resumable Files 上传，再以 fileData 引用 | [PDF 文档处理](https://ai.google.dev/gemini-api/docs/document-processing)、[Files](https://ai.google.dev/api/files) |
| DeepSeek | POST /files 后，POST /chat/completions。user.content 首项为 {"type":"file","file_id":"file-api-…"}，后接文本。响应后尝试删除临时文件 | [文件上传](https://api-docs.deepseek.com/guides/files_api/)、[图文解析](https://api-docs.deepseek.com/guides/document_parsing/) |
| MiniMax | 将同一 PDF 的所有页按顺序放在一条消息的 image_url 对象中。以 data:image/png;base64, 开头 | [Chat Completions](https://platform.minimax.io/docs/api-reference/text-openai-api)、[文件用途](https://platform.minimax.io/docs/api-reference/file-management-upload) |
| Kimi | 逐页 PNG，按序置入同一个 user.content 数组。文件抽取接口没有保证文档中的所有原图随文本传递给模型 | [视觉输入](https://platform.kimi.com/docs/guide/use-kimi-vision-model)、[文件问答](https://platform.kimi.com/docs/guide/use-kimi-api-for-file-based-qa)、[更新记录](https://platform.kimi.com/docs/changelog?release=2026-11-58988e23) |
| Custom | 支持原生 PDF 时使用兼容 Chat 的 file.filename 与 file.file_data。其他视觉网关使用与 Kimi 相同的传图方式 | 由网关能力决定 |

请区分文档上传、文件文本抽取和模型视觉输入。邮件处理禁止退回纯文本，也不要将外链 URL 直接交给模型。校历仍使用 pdf_pipeline.rs，按预设选择 PDF 或逐页图文。

邮件提示词在 crates/win-ai-mail/src/email_pdf.rs 的 PROMPT。输出字段以 proposals.rs 的 email_extraction_json_schema 为准。模型只提议日程，正式写入需要人工审核。每次调用的审计文件是生成的单份 PDF，页图按需在内存中生成。审计与原始邮件均含敏感内容，禁止提交到仓库。测试只使用本机模拟接口，不能据此推断用户账号的模型权限、额度或网关兼容性。
