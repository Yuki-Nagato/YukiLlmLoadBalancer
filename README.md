# YukiLlmLoadBalancer

.NET 10 单实例 OpenAI 兼容网关。支持 `GET /v1/models`、`POST /v1/chat/completions`（JSON 和 SSE）、按模型分组的请求亲和、健康检查，以及本地 SQLite 日志查询。

## 启动

默认没有上游。将 [appsettings.json](./YukiLlmLoadBalancer/appsettings.json) 中 `LoadBalancer.Models` 的空数组替换为实际配置。`BaseUrl` 应包含 API 前缀，例如 `/v1`，不要包含具体接口、查询串或凭据。

```json
[
  {
    "Name": "qwen4-35b-a3b",
    "Upstreams": [
      {
        "Id": "gpu-a",
        "BaseUrl": "http://127.0.0.1:8001/v1",
        "ApiKey": "",
        "ModelId": "Qwen/Qwen4-35B-A3B"
      },
      {
        "Id": "gpu-b",
        "BaseUrl": "http://127.0.0.1:8002/v1",
        "ApiKey": "",
        "ModelId": "qwen4-35b-a3b-q4",
        "Timeouts": { "ConnectSeconds": 2.5, "FirstContentSeconds": null }
      }
    ]
  },
  {
    "Name": "qwen3.5-4b",
    "Upstreams": [
      {
        "Id": "gpu-c",
        "BaseUrl": "http://127.0.0.1:8003/v1",
        "ApiKey": "",
        "ModelId": "Qwen3.5-4B"
      }
    ]
  }
]
```

在仓库根目录使用 PowerShell 7 启动。按需通过环境变量注入上游密钥；无密钥的节点不发送 Authorization。

```powershell
$env:LoadBalancer__AdminPassword = Read-Host -MaskInput '管理密码'
# 如第一个模型的第一个上游需要密钥：
# $env:LoadBalancer__Models__0__Upstreams__0__ApiKey = Read-Host -MaskInput '上游密钥'
dotnet run --project .\YukiLlmLoadBalancer --launch-profile http
```

- API 示例：[YukiLlmLoadBalancer.http](./YukiLlmLoadBalancer/YukiLlmLoadBalancer.http)。客户端 Authorization **仅用于请求亲和，不是网关的访问控制**。对外部署时在入口限制访问，关闭反向代理对 SSE 的缓冲。
- 管理入口：`http://localhost:5123/admin`，HTTP Basic 用户名 `admin`。未设置管理密码时管理页返回 404。仅限本机或通过 HTTPS 访问；管理页能查看完整对话和客户端请求头。
- 使用 Docker 时监听端口为 8080，建议挂载可供容器用户写入的 `/app/data` 持久化日志。
- 测试：`dotnet test .\YukiLlmLoadBalancer.slnx`。测试使用本地临时 HTTP 服务，不需要 GPU。

## 路由与故障转移

模型名称区分大小写。每个模型内的 `Id` 必须唯一且稳定。网关按客户端 IP、可为空的 Authorization、模型名和上游 ID 计算 Rendezvous Hash 排名，**不使用客户端端口**。同一出口 IP 且 Authorization 相同的客户端会集中到同一上游。直连默认使用 TCP 对端；仅当 `KnownProxies` 显式列出受信任的代理 IP 时，才解析一跳 `X-Forwarded-For`。代理未提供源端口时可能显示 0。

只在 DNS/TCP 连接失败且确定请求未发送时依序尝试备用上游。已发送的请求即使超时或收到 5xx 也不重放。响应已开始后若发生故障，终止连接并记录失败，日志中的 HTTP 状态仍可能是 200。客户端取消不计为上游故障。

启动时探测每个模型的 `GET /models`，首次成功即可接流量。`HealthCheck.VerifyModelId` 默认要求返回的 `data[].id` 包含实际模型 ID。探测或推理连续失败达到 `FailureThreshold` 后摘除，连续探测成功达到 `RecoveryThreshold` 后恢复。401、403、429 立即摘除，并尊重 `Retry-After`。模型列表始终显示已配置的别名；未知模型返回 404，没有健康上游返回 503。

模型、转发超时及健康检查支持配置重载。路由校验失败时记录错误并保留上一份有效路由；在途请求使用原配置。日志存储与可信代理配置变更需要重启。

## 时间配置与日志

所有时长键以 `Seconds` 结尾，值为秒数，支持小数（计时器向上取整到毫秒）。**显式 `null`、0 或负数表示无限；省略键则使用默认值或继承全局设置。** 单个有限计时器最大 4,294,967.294 秒。以下路径相对于 `LoadBalancer`。

| 配置键 | 默认秒数 | 实际耗时及含义 |
| --- | ---: | --- |
| `Timeouts.RequestBodySeconds` | 60 | `RequestBodyMs`：读取客户端请求体 |
| `Timeouts.ConnectSeconds` | 5 | `ConnectMs`：新连接的 DNS 和 TCP 建连，复用时为空 |
| `Timeouts.ResponseHeadersSeconds` | 120 | `ResponseHeadersMs`：发出请求体后到收到上游响应头 |
| `Timeouts.FirstContentSeconds` | 120 | `FirstContentMs`：响应头后到首个正文块或非空 SSE 数据事件，不计 SSE 心跳注释 |
| `Timeouts.StreamIdleSeconds` | 60 | `MaxStreamIdleMs`：首个内容后等待下一次上游读取的最长时间，包括 JSON 读取 |
| `Timeouts.RequestTotalSeconds` | 1800 | `RequestTotalMs`：整个处理过程，含请求体、全部尝试和响应转发 |
| `HealthCheck.TimeoutSeconds` | 5 | 单次探测，最近一次实际耗时见上游状态页 |
| `HealthCheck.IntervalSeconds` | 10 | 一次探测结束到下次开始；无限时只在启动或配置重载后探测一次，摘除后不会定时恢复 |
| `RequestLog.RetentionSeconds` | 2592000 | 日志保留期，无限时永久保留 |
| `RequestLog.CleanupIntervalSeconds` | 3600 | 清理间隔，无限时只在启动时清理 |

单个上游的 `Timeouts` 可覆盖 `ConnectSeconds`、`ResponseHeadersSeconds`、`FirstContentSeconds` 和 `StreamIdleSeconds`。请求体与总预算适用于整个请求。`ResponseBodyMs` 包含首内容等待及后续转发，不能与其他阶段直接相加。`FirstTokenMs` 从请求开始计至 SSE 首个文本、推理内容或工具调用；非流式不估算。Token 数取自上游 `usage`。

响应头 `X-Request-Id` 可用于检索。日志包含 UTC 时间、客户端 IP 和端口、客户端请求头、模型、逐次尝试、实际生效的上限、耗时和超时阶段。网关配置的上游 API Key 不属于请求头，不会写入日志。管理页可按时间、模型、上游、客户端、状态码、请求 ID、请求头或正文查询。

`RequestLog` 默认启用，文件为工作目录下的 `data/requests.db`。`RecordRequestHeaders` 和 `RecordRequestBody` 默认开，`RecordResponseBody` 默认关，`MaxBodyChars` 为每个正文的字符截断上限，不影响转发；请求头不截断（受 Kestrel 请求头大小限制）。消息和请求头均保存在数据库中。日志由有界队列异步写入，队列满或写入失败时记录应用告警及丢失计数。