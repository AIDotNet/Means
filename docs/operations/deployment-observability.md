# 部署与可观测性

本文档覆盖 Means 的本地启动、Docker 部署、实验多节点拓扑、Prometheus 指标、告警规则和生产检查清单。

## 本地运行

要求：

- .NET SDK 10
- Node.js 20+，仅修改前端或 docs-site 时需要

命令：

```bash
dotnet restore Means.slnx
dotnet build Means.slnx
dotnet run --project src/Means/Means.csproj --launch-profile http
```

默认开发地址通常为：

```text
http://localhost:5178
```

本地 S3 alias：

```text
http://localhost:5178/s3/{bucket}/{key}
```

## Docker Compose

单节点默认拓扑：

```bash
docker compose up -d --build
```

实验多节点拓扑：

```bash
docker compose -f compose.multinode.yaml up -d --build
```

实验多节点地址：

```text
http://localhost:5181  means-node1
http://localhost:5182  means-node2
http://localhost:5183  means-node3
```

注意：多节点 compose 主要验证节点/磁盘拓扑、Console 页面、diagnostics、background task observability 和内部 shard RPC。跨节点 shard/manifest 写入、读取、修复和均衡已有基础能力，但仍应把它视为实验多节点拓扑，不要按 MinIO 生产集群标准直接承载无状态入口负载。

内部节点间 shard RPC 使用 `/api/internal/cluster/{shards|manifests}/{diskId}/{relativePath}`，由 `Means:Cluster:InternalAuthToken` 保护。传输策略由 `Means:Cluster:MaxShardTransferBytes`、`Means:Cluster:ShardRpcMaxConnectionsPerNode`、`Means:Cluster:ShardRpcRequestTimeoutSeconds` 和 `Means:Cluster:ShardRpcPooledConnectionLifetimeSeconds` 控制，并会在 Console diagnostics 和 `/metrics` 中暴露。

## Console 与数据面安全

生产环境必须：

- 替换 `Means:Console:AdminUser` 和 `Means:Console:AdminPassword`，并确保密码至少 12 个字符且不等于用户名。
- 替换 `Means:Storage:DefaultAccessKey` 和 `Means:Storage:DefaultSecretKey`。
- 不在浏览器、前端配置、移动端或公开日志中暴露 SecretKey。
- 让浏览器上传使用短期 presigned URL 或受控 bucket policy。
- 限制 `/metrics` 和 Console 的公网访问面。
- 若部署在反向代理之后，显式配置 `Means:Network:TrustedProxies` 或 `Means:Network:TrustedNetworks`；未配置时转发头会被忽略，客户端无法伪造来源 IP 绕过登录锁定。只有可信边缘代理始终覆盖转发头时才可设置 `Means:Network:TrustAllProxies=true`。

非 Development 环境如果仍使用默认 Console 凭证、密码过短或密码与用户名相同，服务会拒绝启动。

Console 登录同时按来源 IP 与用户名做滑动窗口锁定，并采用指数退避与 `Retry-After`。锁定计数保存在进程内；多节点部署时每个节点独立计数，因此还应在边缘层实施限流，并避免直接暴露多个节点入口。

## Console RBAC 配置

Console 管理面支持 4 种内置角色（按角色策略绑定在 ASP.NET Core 授权中间件）：

| 角色 | 权限范围 |
| --- | --- |
| `Admin` | 全部路由：系统设置、AccessKey 管理与轮换、IAM 用户/角色/策略/租户管理、EC profile、租户配额、运维操作及审计日志 |
| `Operator` | 运维与存储操作：bucket/object CRUD、bucket settings/versioning/lifecycle/encryption/quota/replication/policy、复制任务手动重试、预签名 URL 生成、手动触发后台任务 |
| `Auditor` | 所有只读视图，加上 `GET /api/console/audit` 和 `GET /api/console/audit/verify` 审计链校验 |
| `ReadOnly` | 只读浏览 overview、dashboard stats、cluster、diagnostics、background-tasks、storage-classes、buckets/objects/versions/detail、quota、replication tasks |

RBAC 账号支持两种来源：

1. **静态配置（`Means:Console:Users`）**：在 `appsettings.json` 或环境变量中配置，适合固定运维/审计账号。修改密码、禁用账号或变更角色后，基于安全戳（`means:security-stamp`）的 Cookie 校验会立即使旧会话失效。
2. **IAM 用户控制台登录**：通过 `/api/iam/users` 或 `/api/console/iam/users` 创建 IAM 用户时同时设置 `ConsoleRole` 和 `ConsolePassword`，即可使用该身份登录 Console。

配置示例（环境变量）：

```bash
Means__Console__Users__0__UserName=ops-operator
Means__Console__Users__0__Password=replace-with-strong-password
Means__Console__Users__0__Role=Operator
Means__Console__Users__1__UserName=sec-auditor
Means__Console__Users__1__Password=replace-with-auditor-password
Means__Console__Users__1__Role=Auditor
```

## 结构化日志（Structured Logging）

生产环境建议将控制台日志切换为 JSON 格式，以便直接被 Fluent Bit、Vector、Loki 或 ELK 采集：

```bash
Means__Logging__Format=Json
Means__Logging__IncludeScopes=true
Means__Logging__LogRequests=true
Means__Logging__UseUtcTimestamp=true
```

- `Means:Logging:Format` 支持 `Text`（默认单行文本）和 `Json`（ISO-8601 UTC 时间戳）。
- 启用 `LogRequests=true` 后，`StructuredRequestLoggingMiddleware`（日志类别 `Means.Http.Requests`）会为每个请求记录方法、路径、状态码、耗时（ms）、`RequestId`（优先取 `x-amz-request-id` / `X-Request-ID`）、`TraceId`、`ClientIp`，并对 S3 请求自动解析 `S3Operation`、`S3Bucket`、`S3Key`。
- `IncludeScopes=true` 时，上述上下文键同时附加到请求作用域内所有下游日志条目中，可直接按 `RequestId` / `TraceId` / `S3Bucket` 关联排障。

## 不可篡改审计日志与哈希链校验

Means 将管理面、IAM/STS 及关键操作写入递增序号的 SHA-256 哈希链审计日志（每条 `AuditEntry` 包含 `SequenceNumber`、`PreviousHash` 与 `EntryHash`）：

- **落盘只追加副本**：配置 `Means:Storage:AuditLogFilePath`（例如 `/data/audit/means-audit.ndjson`）后，每条哈希链审计记录都会同步以单行 NDJSON 追加写入该文件，便于外部只读归档或接入 SIEM。
- **在线完整性校验**：具备 `Admin` 或 `Auditor` 角色的账号可调用 `GET /api/console/audit/verify` 校验整条审计链：

```bash
curl -fsS -b cookies.txt http://localhost:5178/api/console/audit/verify
```

响应返回 `AuditChainVerificationResult`（包含 `isValid`、`totalEntries`、`verifiedEntries`、`firstBrokenSequence`、`firstBrokenReason`、`latestEntryHash`）。若 `isValid=false`，说明底层审计记录出现缺失或篡改，应立即告警并核查 `firstBrokenSequence` 前后的存储卷访问记录。

## Replication 后台任务监控与重试

跨 bucket / 跨 cluster 复制由 `StorageMaintenanceService` 中的 `replication-worker` 后台任务驱动（包装 `ReplicationWorkerService`）：

- **调度与退避参数**（位于 `Means:Storage`）：
  - `ReplicationIntervalSeconds`（默认 `3600`）：轮询周期；对复制延迟敏感的部署建议调低（如 `15`–`60` 秒）。
  - `ReplicationBatchSize`（默认 `100`）：每轮最多处理的待复制任务数。
  - `ReplicationMaxAttempts`（默认 `5`）：单个任务失败重试上限，超过后标记为 `FAILED` 并同步将对象 `x-amz-replication-status` 更新为 `FAILED`。
  - `ReplicationBaseRetryDelaySeconds`（默认 `5`）：指数退避基础延迟，每次失败按尝试次数计算 `NextAttemptAt`。
- **任务查看与手动重试**（Console API）：
  - `GET /api/console/replication/tasks`：查看 `pendingCount`、`completedCount`、`failedCount` 及任务明细（含 `attemptCount`、`maxAttempts`、`nextAttemptAt`、`lastError`）。
  - `POST /api/console/replication/tasks/{taskId}/retry`（需 `Admin`/`Operator`）：将失败或挂起的复制任务重新入队。
  - `POST /api/console/background-tasks/replication-worker/run`（需 `Admin`/`Operator`）：立即触发一轮 `replication-worker`。
- **Prometheus 监控**：`/metrics` 通过 `means_background_task_success_count{task="replication-worker"}`、`means_background_task_failure_count{task="replication-worker"}`、`means_background_task_last_duration_milliseconds{task="replication-worker"}` 和 `means_background_task_status{task="replication-worker",status="..."}` 暴露执行状态。复制重试与失败明细同时写入应用日志（`ReplicationWorkerService`）。

## Metrics

Means 在 `/metrics` 暴露 Prometheus 文本指标，不依赖 Console cookie。示例 scrape：

```yaml
scrape_configs:
  - job_name: means
    metrics_path: /metrics
    static_configs:
      - targets:
          - localhost:5178
```

核心指标：

| 指标 | 含义 |
| --- | --- |
| `means_storage_buckets` | 当前 bucket 数量 |
| `means_storage_objects` | 当前可见对象数量，不含未完成 multipart |
| `means_storage_object_bytes` | 当前可见对象逻辑大小 |
| `means_cluster_capacity_bytes{state}` | total/available/used 容量 |
| `means_cluster_nodes{status}` | online/offline 节点数 |
| `means_cluster_disks{status}` | online/offline 磁盘数 |
| `means_object_replica_desired` | 配置期望副本数 |
| `means_object_replica_records{state}` | 副本元数据记录状态 |
| `means_object_replica_files{state}` | 副本文件存在性 |
| `means_object_replica_objects{state}` | 对象副本健康状态，包含 `under_replicated`、`degraded`、`recoverable_degraded`、`unrecoverable`、`read_quorum_lost`、`write_quorum_lost`、`without_manifest` |
| `means_replica_repair_queue{status}` | repair 队列状态 |
| `means_replica_repair_queue_failed{state}` | 达到最大重试等失败状态 |
| `means_metadata_sync_mode{mode}` | 当前 MeansLogDb WAL sync 模式 |
| `means_metadata_durable_writes` | metadata commit 是否在可见前执行 fsync |
| `means_metadata_shared_namespace` | metadata 是否为共享分布式命名空间 |
| `means_metadata_multi_node_write_risk` | 多在线节点但 metadata 仍为本地命名空间时置为 1 |
| `means_metadata_wal_bytes` | 当前 metadata WAL 文件大小 |
| `means_metadata_key_count` | 当前 metadata key 数量 |
| `means_erasure_coding_profiles{state}` | EC profile 启用/禁用数量 |
| `means_cluster_shard_rpc_enabled` | 内部 shard RPC 是否启用 |
| `means_cluster_shard_rpc_max_transfer_bytes` | 内部 shard RPC 单次传输上限 |
| `means_cluster_shard_rpc_max_connections_per_node` | 每个远端节点的 outbound shard RPC 连接上限 |
| `means_cluster_shard_rpc_request_timeout_seconds` | shard RPC 请求超时秒数 |
| `means_cluster_shard_rpc_pooled_connection_lifetime_seconds` | shard RPC 连接池连接生命周期秒数 |
| `means_capacity_admission_enabled` | 写入容量水位准入是否启用 |
| `means_capacity_admission_min_disk_available_bytes_after_write` | shard/replica 写入后目标磁盘需保留的最小可用字节数 |
| `means_capacity_admission_min_disk_available_percent_after_write` | shard/replica 写入后目标磁盘需保留的最小可用容量百分比 |
| `means_capacity_admission_disks{state}` | writable/low_watermark 磁盘数 |
| `means_capacity_admission_pools{state}` | writable/low_watermark 存储池数 |
| `means_capacity_admission_largest_writable_object_bytes` | 保持水位前提下可放置的最大单 shard/replica 大小 |
| `means_placement_min_fault_domains` | 对象放置要求覆盖的最小故障域数量 |
| `means_placement_fault_domains{state}` | online/writable 故障域数量 |
| `means_placement_pools{state}` | 满足或不满足故障域策略的存储池数量 |
| `means_background_task_success_count{task}` | 后台任务成功次数 |
| `means_background_task_failure_count{task}` | 后台任务失败次数 |
| `means_background_task_last_duration_milliseconds{task}` | 最近一次任务耗时 |
| `means_background_task_interval_seconds{task}` | 任务配置周期 |
| `means_background_task_status{task,status}` | 当前任务状态 |
| `means_diagnostics_generated_timestamp_seconds` | diagnostics 快照生成时间 |

## 核心告警

```yaml
groups:
  - name: means-storage
    rules:
      - alert: MeansClusterNodeOffline
        expr: means_cluster_nodes{status="offline"} > 0
        for: 2m
        labels:
          severity: critical
        annotations:
          summary: Means storage node is offline
          description: Check node heartbeat, process health, and network reachability.

      - alert: MeansClusterDiskOffline
        expr: means_cluster_disks{status="offline"} > 0
        for: 2m
        labels:
          severity: critical
        annotations:
          summary: Means storage disk is offline
          description: A registered disk is offline or failed health probing.

      - alert: MeansReplicaFileMissing
        expr: means_object_replica_files{state="missing"} > 0
        for: 1m
        labels:
          severity: critical
        annotations:
          summary: Means object replica files are missing
          description: Replica manifests reference unreadable files. Inspect repair queue immediately.

      - alert: MeansObjectReadQuorumLost
        expr: means_object_replica_objects{state="read_quorum_lost"} > 0
        for: 1m
        labels:
          severity: critical
        annotations:
          summary: Means objects lost read quorum
          description: At least one object is no longer readable from its available shards. Stop writes, inspect disks/nodes, and run repair after restoring capacity.

      - alert: MeansObjectDegraded
        expr: means_object_replica_objects{state="recoverable_degraded"} > 0
        for: 5m
        labels:
          severity: warning
        annotations:
          summary: Means objects are degraded but recoverable
          description: Objects are missing at least one shard or manifest copy while enough shards remain for recovery. Check repair queue progress.

      - alert: MeansObjectUnderReplicated
        expr: means_object_replica_objects{state="under_replicated"} > 0
        for: 5m
        labels:
          severity: warning
        annotations:
          summary: Means objects are under-replicated
          description: Some objects have fewer replica records than the desired replica count.

      - alert: MeansReplicaRepairBacklog
        expr: means_replica_repair_queue{status="pending"} > 0
        for: 10m
        labels:
          severity: warning
        annotations:
          summary: Means repair queue has pending work
          description: Replica repair backlog has not drained within 10 minutes.

      - alert: MeansReplicaRepairMaxAttemptsReached
        expr: means_replica_repair_queue_failed{state="max_attempts_reached"} > 0
        for: 1m
        labels:
          severity: critical
        annotations:
          summary: Means replica repair exhausted retries
          description: Operator action is required for at least one repair item.

      - alert: MeansBackgroundTaskFailures
        expr: means_background_task_failure_count > 0
        for: 2m
        labels:
          severity: warning
        annotations:
          summary: Means background task is failing
          description: Check Console diagnostics and service logs.

      - alert: MeansMetadataMultiNodeWriteRisk
        expr: means_metadata_multi_node_write_risk > 0
        for: 1m
        labels:
          severity: critical
        annotations:
          summary: Means has multiple online nodes with local-only metadata
          description: Do not load-balance S3 writes across nodes until a shared/distributed metadata namespace is configured.

      - alert: MeansCapacityLow
        expr: means_cluster_capacity_bytes{state="available"} / means_cluster_capacity_bytes{state="total"} < 0.15
        for: 10m
        labels:
          severity: warning
        annotations:
          summary: Means storage capacity is below 15 percent
          description: Add capacity or move data before writes are impacted.

      - alert: MeansCapacityAdmissionLowWatermark
        expr: means_capacity_admission_disks{state="low_watermark"} > 0
        for: 5m
        labels:
          severity: warning
        annotations:
          summary: Means capacity admission is blocking at least one disk
          description: One or more online disks cannot accept new shard writes while preserving the configured free-space watermark.

      - alert: MeansPlacementFaultDomainPolicyAtRisk
        expr: means_placement_min_fault_domains > 0 and on() (sum(means_placement_pools{state="below_fault_domain_policy"}) > 0)
        for: 5m
        labels:
          severity: warning
        annotations:
          summary: Means placement fault-domain policy is not satisfiable in at least one pool
          description: Add nodes/fault domains or lower the configured minimum before writes start failing for that pool.

      - alert: MeansCapacityCritical
        expr: means_cluster_capacity_bytes{state="available"} / means_cluster_capacity_bytes{state="total"} < 0.05
        for: 2m
        labels:
          severity: critical
        annotations:
          summary: Means storage capacity is below 5 percent
          description: Write failures are likely.
```

## 处置优先级

1. 先处理数据文件缺失、磁盘离线、repair 达到最大重试。
2. 再处理节点离线、网络和 heartbeat。
3. 再处理容量不足。
4. 最后检查 under-replicated、without_manifest、后台任务积压和 lifecycle/GC 失败。

## 生产检查清单

- Console 管理员密码已替换，并已按最小权限配置 `Means:Console:Users` 或 IAM Console RBAC 账号。
- 默认 access key/secret key 已替换，且定期通过 `/api/iam/access-keys/{accessKey}/rotate` 轮换密钥。
- 如使用 SSE-S3 / SSE-KMS，已显式配置 `Means:Encryption:MasterKeyBase64`（及所需 `KmsKeys`）并纳入外部密钥备份。
- 已设置 `Means:Logging:Format=Json` 接入集中日志系统。
- 已配置 `Means:Storage:AuditLogFilePath` 持久化只追加审计副本，并定期调用 `/api/console/audit/verify` 验证哈希链。
- 如启用跨 bucket/跨 cluster replication，已合理调低 `ReplicationIntervalSeconds` 并监控 `replication-worker` 任务与失败队列。
- `/metrics` 只允许 Prometheus 或内网访问。
- `Means:Storage:Disks` 指向持久化卷。
- `WriteQuorum`、`ReadQuorum` 与磁盘数匹配。
- 已建立 metadata snapshot 和数据目录备份策略。
- 已启用 Prometheus scrape 和核心告警。
- 如需 tracing，已启用 `Means:Telemetry:Enabled` 并配置 OTLP endpoint。
- 已验证 SDK endpoint 指向 S3 数据面，而不是 Console 根路径。
