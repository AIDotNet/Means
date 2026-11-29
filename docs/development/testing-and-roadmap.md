# 开发、测试与路线图

本文档面向贡献者，说明仓库结构、构建测试命令、测试覆盖、兼容验证和当前路线图边界。

## 仓库结构

```text
src/
  Means/                         ASP.NET Core host, endpoints, middleware, services
  Means.Core/                    Core models, requests, abstractions, policy evaluator
  Means.Protocol.S3/             S3 addressing, SigV4, XML, compression, validation
  Means.Infrastructure.XlFs/     Default storage backend
SDKs/
  csharp/                        Means.Client
  typescript/packages/sdk        Browser-safe shared SDK
  typescript/packages/sdk-node   Node signing extension
  spec/                          Machine-readable SDK contract and fixtures
  examples/                      Runnable SDK examples
tests/
  Means.UnitTests
  Means.IntegrationTests
  Means.ContractTests
web/                             React/Vite Console
docs/                            Maintainer-facing Markdown docs
docs-site/                       Docs website source, currently untracked in this worktree
```

## 构建

后端：

```bash
dotnet restore Means.slnx
dotnet build Means.slnx
```

C# SDK：

```bash
dotnet build SDKs/csharp/Means.Client.csproj
dotnet pack SDKs/csharp/Means.Client.csproj -c Release
```

TypeScript SDK：

```bash
cd SDKs/typescript
npm install
npm run build
```

Web Console：

```bash
cd web
npm install
npm run build
```

## 测试

全部测试：

```bash
dotnet test Means.slnx
```

测试项目：

| 项目 | 关注点 |
| --- | --- |
| `Means.UnitTests` | 地址解析、bucket policy、placement、XlFs store 行为 |
| `Means.IntegrationTests` | S3 endpoint、Console API、multipart、versioning、lifecycle、metrics、diagnostics |
| `Means.ContractTests` | SDK spec YAML、fixtures、合同完整性 |

兼容脚本：

```bash
scripts/compatibility/run-s3-client-matrix.ps1
scripts/benchmarks/means-s3-benchmark.ps1
```

## 重要测试场景

S3 endpoint integration tests 覆盖：

- path-style 和 virtual-hosted-style。
- bucket/object lifecycle。
- Range GET 与压缩协商。
- SigV4 header 和 query presign（含 STS `SessionToken`）。
- 无效 bucket/key/range 的 XML error。
- Multipart initiate/upload/list/complete/abort 与 UploadPartCopy。
- Versioning、delete marker、versionId。
- Object tagging、Bucket lifecycle、Bucket CORS。
- SSE-S3 / SSE-KMS 默认与显式加密、加密对象 Range GET 与 multipart 加密。
- Object Lock（`?object-lock`、`?retention`、`?legal-hold`、GOVERNANCE/COMPLIANCE 与 bypass 校验）。
- Bucket/Tenant 配额（硬/软配额与 `QuotaExceeded`）、Storage Class。
- Bucket Replication 规则 CRUD、跨 bucket/跨 cluster 复制与失败退避重试。
- IAM REST API（用户、角色、策略、租户、AccessKey 轮换）、STS（`AssumeRole`、`GetSessionToken`）、Policy `Condition` 评估与租户隔离。
- Request body limit 和 upload concurrency SlowDown。

Console API tests 覆盖：

- 登录/session、防爆破锁定与 Console RBAC（`Admin`、`Operator`、`Auditor`、`ReadOnly`）。
- bucket/object 管理、version browser、lifecycle、encryption、quota、replication。
- presigned upload/download 与浏览器 multipart 辅助流程。
- access key 创建、删除、轮换、策略与失效验证，以及 Console IAM 管理。
- settings、SHA-256 哈希链审计日志与 `/api/console/audit/verify` 校验、dashboard stats。
- cluster、diagnostics、EC profiles、storage classes。
- background task 管理和手动触发（含 `replication-worker`）。
- `/metrics` 输出与结构化 JSON 日志。

## 开发注意事项

- S3 数据面错误必须保持 XML；Console API 错误必须保持 JSON。
- 浏览器 SDK 不能加入 SecretKey 签名能力。
- 修改 S3 操作时同步更新 `SDKs/spec/means-sdk-v1.yaml`、SDK 和 contract tests。
- 修改配置时同步更新 `docs/reference/configuration.md`。
- 修改指标时同步更新 `docs/operations/deployment-observability.md`。
- 修改存储一致性或后台任务时同步更新 `docs/architecture/storage-and-consistency.md`。

## 当前已完成能力

- **数据面与 S3 协议**：Bucket/Object CRUD、ListObjects v1/v2、DeleteObjects、GetBucketLocation、owner-only `?acl`、Range GET、流式压缩、条件头（`If-Match`/`If-None-Match`）、`aws-chunked` 与多算法 checksum 校验、Multipart（含 UploadPartCopy）、Versioning/ListObjectVersions/Delete Marker、Object Tagging、Lifecycle、CORS、Notification 配置持久化。
- **存储引擎与容错**：XlFs 多盘存储、MeansLogDb WAL + snapshot/restore + schema migration、多副本 quorum 读写、Cauchy MDS Reed-Solomon EC 写入/读取/重建、故障域与水位准入放置、后台 scrub / repair / rebalance / GC / 元数据一致性自检、内部 shard RPC、热点对象缓存。
- **安全与多租户**：IAM 用户/角色/策略/租户模型、STS 临时凭证（`AssumeRole` / `GetSessionToken`）、完整 Policy `Condition` 操作符与上下文键、Per-Tenant 隔离、AccessKey 轮换、SSE-S3 / SSE-KMS（分块 AES-256-GCM）、不可篡改 SHA-256 哈希链审计日志（含 NDJSON 落盘与在线校验）、Console RBAC（4 角色）、登录防爆破与 API 限流。
- **数据治理与合规**：Object Lock（GOVERNANCE/COMPLIANCE Retention 与 Legal Hold）、Bucket/Tenant 硬软配额、7 种 S3 Storage Class、跨 bucket/跨 cluster 异步 Replication 与指数退避重试。
- **可观测性与生态**：Prometheus `/metrics`、OpenTelemetry tracing、结构化 JSON 请求日志、统一后台任务框架、React Web 控制台、C# / TypeScript / Node SDK（含 Versioning、Lifecycle、IAM/STS、Object Lock）与契约测试。

## 里程碑状态

与仓库根目录 `IMPLEMENTATION_PLAN.md` 保持一致：

| 里程碑 | 范围 | 状态 |
| --- | --- | --- |
| **M1** | 单机生产化 hardening（配置校验、防爆破、限流、备份恢复） | ✅ 已完成 |
| **M2** | 多副本分布式存储（集群拓扑、placement、quorum、shard RPC、repair） | ✅ 已完成 |
| **M3** | Versioning + Lifecycle | ✅ 已完成 |
| **M4** | IAM/STS + Policy Condition + Multi-Tenancy + SSE-S3/KMS + 审计链 + RBAC | ✅ 已完成 |
| **M5** | Replication（跨 bucket/跨 cluster + 重试）+ Object Lock + Quotas + Storage Class | ✅ 已完成 |
| **M6** | Cauchy MDS Reed-Solomon EC + 自动 repair/rebalance | ✅ 已完成 |
| **M7** | S3 兼容矩阵稳定通过（AWS CLI、boto3、aws-sdk-js v3、rclone、mc、s3fs-fuse 持续回归验证） | 🚧 进行中 |

## 剩余边界与后续方向

| 方向 | 状态 |
| --- | --- |
| M7 真实 S3 客户端兼容矩阵回归 | 进行中：脚本位于 `scripts/compatibility/run-s3-client-matrix.ps1`，持续补齐真实客户端场景验证 |
| 共享分布式 metadata 命名空间 | 后续演进：当前 `MeansLogDb` 为节点本地 WAL/snapshot，多节点暂不建议直接挂载无状态写入口负载均衡 |
| Bucket Notification 事件投递 worker | 预留：`?notification` 配置读写已支持，外部 webhook/队列投递 worker 待实现 |
| Small object packing | 暂不实现：优先通过热点缓存和前缀索引优化，待 inode 或小对象规模成为瓶颈后再评估 |
