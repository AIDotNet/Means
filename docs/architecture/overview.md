# 架构总览

Means 的主服务在 `src/Means`，通过 ASP.NET Core 同时承载 S3-compatible 数据面、Console 管理面、静态 Web 控制台、Prometheus 指标和后台任务。核心设计目标是让协议层、存储层、管理层和 SDK 合约彼此解耦，使后续替换元数据后端或扩展分布式能力时不破坏 S3 API 与 SDK 语义。

## 解决方案分层

| 层级 | 路径 | 职责 |
| --- | --- | --- |
| Host/Service | `src/Means` | 组合依赖注入、中间件、S3 endpoint、Console API、metrics、后台任务、认证和静态站点 |
| Core | `src/Means.Core` | 定义 bucket/object/upload/version/cluster/audit/task 等模型和抽象接口 |
| Protocol | `src/Means.Protocol.S3` | S3 地址解析、SigV4 header/query 签名校验、S3 XML 序列化、压缩协商、命名校验 |
| XlFs Storage | `src/Means.Infrastructure.XlFs` | 默认后端，多盘对象文件布局、`MeansLogDb` 元数据、replica manifest、repair、GC、cluster maintenance |
| Console UI | `web` | React/Vite 控制台，构建后作为静态资源由 `src/Means` 提供 |
| Docs Site | `docs-site` | Next/Fumadocs 风格文档站点，当前为未跟踪目录，不属于主构建链路 |
| SDKs | `SDKs` | C#、浏览器 TypeScript、Node TypeScript SDK，以及 SDK 合同规范 |
| Tests | `tests` | Unit、Integration、Contract 测试 |

## 服务启动链路

`Program.cs` 保持轻量：

1. `ConfigureMeansStructuredLogging` 绑定 `Means:Logging` 并配置单行文本或 JSON 结构化日志。
2. `AddMeansDataPlane` 注册配置、SSE 加密与本地 KMS、存储后端、Cookie 认证与 Console RBAC 授权策略、限流、Telemetry、核心服务和后台任务。
3. 启用转发头处理、结构化请求日志中间件（`UseMeansStructuredRequestLogging`）、安全头、API rate limit、Console API 错误转换、请求体大小限制。
4. 映射 `/api/console` 管理面、`/api/iam` IAM REST API、`/sts` STS 临时凭证端点、`/metrics` 指标端点、`/api/internal/cluster` 内部 shard RPC 与 S3 数据面。
5. 最后 fallback 到 Web 控制台静态页面。

核心组合点在 `src/Means/Composition/MeansDataPlaneServiceCollectionExtensions.cs`。它按配置绑定以下区域：

- `Means:S3` -> `S3AddressingOptions`
- `Means:Storage` -> `XlFsOptions`
- `Means:Cluster` -> `ClusterOptions`
- `Means:Console` -> `ConsoleOptions`
- `Means:Encryption` -> `EncryptionOptions`
- `Means:Logging` -> `LoggingOptions`
- `Means:Network` -> `NetworkOptions`
- `Means:RequestLimits` -> `RequestLimitsOptions`
- `Means:RateLimits` -> `MeansRateLimitOptions`
- `Means:Telemetry` -> `TelemetryOptions`

## 数据面请求链路

```mermaid
flowchart LR
    Client["S3 client / SDK"] --> Middleware["Structured log + Rate limit + Body limit"]
    Middleware --> S3Endpoint["S3Endpoint.HandleAsync"]
    S3Endpoint --> Address["S3AddressResolver"]
    Address --> Auth["S3RequestAuthorizer (SigV4/STS + Tenant + IAM + BucketPolicy)"]
    Auth --> Router["S3RequestRouter"]
    Router --> Bucket["S3BucketEndpoint"]
    Router --> Object["S3ObjectEndpoint"]
    Router --> Policy["S3PolicyEndpoint"]
    Bucket --> Store["IObjectStore + Governance Stores"]
    Object --> Store
    Policy --> PolicyRepo["IBucketPolicyRepository"]
    Store --> XlFs["XlFsStore (SSE + EC + MeansLogDb)"]
```

数据面以 catch-all 路由承接 S3 请求。S3 并不是传统 REST 控制器风格，而是由 method、host、path、query subresource 和 header 共同决定语义，因此 `S3EndpointRouteBuilderExtensions` 注册：

- `/s3/{**path}`：同源别名前缀，适合单域名部署和 Console 浏览器上传。
- `/{**path}` + `RequireHost(serviceHost, *.domainSuffix)`：标准 path-style 和 virtual-hosted-style 域名。

进入 `S3Endpoint` 后，流程固定为：地址解析 -> `S3RequestAuthorizer`（SigV4/STS 验签 -> 租户隔离 -> IAM/AccessKey 策略 -> STS 会话策略 -> 含 `Condition` 的 Bucket Policy）-> 按 service/bucket/object/policy 子资源分发 -> 调用 Core 抽象（含 SSE 加解密、Object Lock、配额、存储类别与复制入队）-> 写回 S3 XML 或对象流响应。

此外，`/sts`（及 `POST /` 的 STS Query 请求）提供 `AssumeRole` 与 `GetSessionToken`；`/api/iam/...` 提供 SigV4 鉴权的 IAM 用户、角色、策略、租户与密钥轮换管理接口。

## 管理面请求链路

Console API 在 `/api/console`，使用 Cookie session 与 RBAC 角色授权（`Admin`、`Operator`、`Auditor`、`ReadOnly`），与 S3 access key/secret key 分离。管理面覆盖：

- 登录、登出、会话检查（支持 `Means:Console:Users` 静态账号与配置了 `ConsoleRole` 的 IAM 用户）。
- Bucket、对象浏览、对象详情、复制、删除。
- Bucket settings、versioning、lifecycle、SSE 默认加密、bucket/tenant quota、replication 规则与任务重试、policy。
- Console 生成 presigned upload/download URL。
- Multipart 浏览器上传辅助接口。
- Access key 管理与轮换、IAM 用户/角色/策略/租户管理。
- 系统设置、SHA-256 哈希链审计日志与完整性校验（`/api/console/audit/verify`）、dashboard stats。
- Cluster、diagnostics、EC profiles、storage classes、后台任务手动触发。

管理面异常通过 `ConsoleApiExceptionMiddleware` 转换为 JSON，S3 数据面错误保持 XML，以避免客户端协议混淆。

## 核心抽象

| 抽象 | 主要用途 |
| --- | --- |
| `IObjectStore` | Bucket/Object/Multipart/Versioning/Lifecycle/CORS/Notification 的数据面能力 |
| `IAccessKeyStore` | SigV4 永久密钥与 STS 临时会话凭证查找 |
| `IIamStore` | IAM 用户、角色、策略、租户、STS 会话与 AccessKey 轮换 |
| `IBucketPolicyRepository` | Bucket policy 持久化与读取 |
| `IBucketEncryptionStore` / `IServerSideEncryptionProvider` / `IKmsKeyProvider` | Bucket 默认加密配置、分块 AES-256-GCM 流式加解密与本地 KMS KEK 封装 |
| `IObjectLockStore` | Bucket Object Lock 配置、对象 Retention（GOVERNANCE/COMPLIANCE）与 Legal Hold |
| `IQuotaStore` | Bucket 与租户级硬/软容量和对象数配额 |
| `IStorageClassPolicy` | S3 存储类别校验与内置配置映射 |
| `IReplicationStore` / `IObjectReplicationClient` | Bucket 复制规则、异步复制队列、跨 bucket/跨 cluster 复制客户端 |
| `IConsoleStore` | Console dashboard、settings、哈希链 audit 与验证、access key、bucket usage |
| `IClusterStore` | 节点、磁盘、pool、heartbeat、topology |
| `IErasureCodingProfileStore` | EC profile 管理 |
| `IMetadataMaintenanceStore` | metadata snapshot、consistency check、GC、diagnostics |
| `IStorageMaintenanceOperations` | repair、rebalance、scrub、lifecycle、replication worker 的后台任务入口 |
| `IObjectPlacementPlanner` | 根据 topology 与 seed 规划对象副本/EC shard 放置，并保持对象位于单一 storage pool |

这些接口是未来替换存储/元数据实现时必须保持稳定的边界。

## 后台任务模型

后台任务由 `IBackgroundTaskRegistry` 和 `IBackgroundTaskManager` 管理，服务注册了：

- `LocalClusterNodeHeartbeatService`
- `DiskHealthIsolationService`
- `ReplicaRepairService`
- `StorageMaintenanceService`（包含 EC repair、rebalance、lifecycle、object scrub、metadata consistency、storage GC、以及调用 `ReplicationWorkerService` 的 `replication-worker`）
- `MultipartUploadCleanupService`

任务类别包括 heartbeat、disk health、replica repair、rebalance、EC repair、lifecycle、object scrub、metadata consistency、storage garbage collection、replication worker 和 multipart cleanup。Console 可读取状态并手动触发运维任务。

## SDK 与协议合同

SDK 不是旁路实现，而是围绕 S3 数据面合同构建：

- C# SDK：`SDKs/csharp`，签名、请求、XML 解析都在包内完成。
- Browser TypeScript SDK：`SDKs/typescript/packages/sdk`，不包含 secret signing，仅执行匿名或 presigned URL 请求。
- Node TypeScript SDK：`SDKs/typescript/packages/sdk-node`，在可信环境中提供 SigV4 签名和 presign。
- SDK spec：`SDKs/spec/means-sdk-v1.yaml`，Contract tests 校验 spec 与 fixtures 完整性。

## 关键边界

- Console cookie 与 S3 access key 是两套认证体系，不能互换。
- 浏览器端 SDK 不应持有 SecretKey，只使用匿名 policy 或短期 presigned URL。
- 当前多节点 compose 用于验证 topology、健康检查和运维页面，不代表生产级多节点数据面负载均衡。
