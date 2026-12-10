# Means 文档索引

本文档集基于当前仓库代码重新整理，覆盖服务端架构、S3 协议、存储一致性、SDK 使用、部署运维、测试与路线图。旧的散落文档已合并到以下分类中。

## 快速入口

- [架构总览](architecture/overview.md)：项目分层、请求链路、核心抽象、管理面与数据面关系。
- [存储与一致性](architecture/storage-and-consistency.md)：XlFs、MeansLogDb、写入事务、读路径、EC、repair、GC 和当前边界。
- [全对等 Multi-Pool 集群架构设计](architecture/multi-pool-cluster-design.md)：多 Pool 异构容量叠加（如 1T+2T=3T）、双层元数据同步、空间加权放置、跨池扇出路由与 Pool 排空迁移设计。
- [S3 API 与兼容性](reference/s3-api-and-compatibility.md)：支持的 S3 操作、SSE、Object Lock、Storage Class、Replication、STS/IAM、Policy Condition、错误模型和兼容限制。
- [配置参考](reference/configuration.md)：`Means:*` 配置树（存储、加密、日志、复制、RBAC、限流、遥测）、默认值与生产部署注意事项。
- [SDK 使用案例](sdk/sdk-usage-examples.md)：C#、Node.js、浏览器预签名上传、Multipart、Versioning、Lifecycle、STS/IAM、AccessKey 轮换与 Object Lock。
- [部署与可观测性](operations/deployment-observability.md)：本地、Docker、实验多节点、Console RBAC、结构化日志、哈希链审计校验、Replication 监控、Prometheus 与告警规则。
- [开发、测试与路线图](development/testing-and-roadmap.md)：解决方案结构、构建测试命令、测试覆盖、M1–M7 里程碑状态和后续方向。

## 当前项目定位

Means 是一个可自托管的 S3-compatible 对象存储服务。当前实现重点是：

- 用 ASP.NET Core 承载 S3 数据面、STS/IAM API、RBAC Console 管理面、静态 Web 控制台、Prometheus 指标、结构化 JSON 日志和后台任务。
- 默认使用 `Means.Infrastructure.XlFs` 存储后端，提供多盘布局、Cauchy MDS Reed-Solomon EC、quorum 读写、`MeansLogDb` 元数据索引与后台自愈/均衡。
- 内置企业级安全与治理能力：IAM/STS、Policy Condition、多租户隔离、AccessKey 轮换、SSE-S3/SSE-KMS、SHA-256 哈希链审计日志、Object Lock/Retention/Legal Hold、Bucket/Tenant 配额、Storage Class 与跨 bucket/跨 cluster 异步 Replication。
- 提供 C# SDK、浏览器安全 TypeScript SDK、Node.js TypeScript SDK 以及机器可读 SDK spec。

## 文档维护约定

- `docs/architecture` 解释内部设计和一致性边界。
- `docs/reference` 记录对外协议、配置、兼容性和错误模型。
- `docs/sdk` 面向应用开发者，示例优先。
- `docs/operations` 面向部署、监控、故障处理和生产准备。
- `docs/development` 面向贡献者、测试和路线图。

新增能力时优先更新对应分类文档，再同步 SDK README 或 docs-site 内容。
