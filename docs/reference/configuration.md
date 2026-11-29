# 配置参考

Means 使用标准 ASP.NET Core configuration。默认配置位于 `src/Means/appsettings.json`，开发环境覆盖位于 `src/Means/appsettings.Development.json`。生产部署应通过环境变量、容器 secret 或配置中心覆盖敏感字段。

## S3 地址配置

| Key | 默认值 | 说明 |
| --- | --- | --- |
| `Means:S3:ServiceHost` | `api.means.local` | path-style S3 host |
| `Means:S3:DomainSuffix` | `means.local` | virtual-hosted-style bucket suffix |
| `Means:S3:AliasPrefix` | `/s3` | 同源 S3 alias 路径，代码默认值来自 `S3AddressingOptions` |
| `Means:S3:Region` | `us-east-1` | `GetBucketLocation` 与 `x-amz-bucket-region` 返回的 region，需与客户端签名 region 一致 |

SDK endpoint 应指向数据面。例如同源 alias 部署时使用 `https://host/s3/`；独立 S3 host 部署时使用 `https://api.means.local/`。

## 存储配置

| Key | 默认值 | 说明 |
| --- | --- | --- |
| `Means:Storage:ObjectsPath` | `/data/objects` | 未配置多盘时的对象根目录（代码默认 `data/objects`） |
| `Means:Storage:Disks` | `/data/xlfs/disk1..4` | XlFs 多盘根目录 |
| `Means:Storage:DeploymentId` | 空 | XlFs deployment 标识，空时生成或从格式读取 |
| `Means:Storage:SetId` | `set-1` | XlFs set 标识 |
| `Means:Storage:ErasureDataShards` | `2`（代码默认 `1`） | Cauchy MDS Reed-Solomon EC 数据分片数；在线磁盘满足 `data + parity` 时启用 |
| `Means:Storage:ErasureParityShards` | `2`（代码默认 `0`） | Cauchy MDS Reed-Solomon EC 校验分片数；磁盘不足时回退 full-copy quorum |
| `Means:Storage:WriteQuorum` | `3` | 写成功 quorum |
| `Means:Storage:ReadQuorum` | `1` | 读 quorum |
| `Means:Storage:MetaSyncMode` | `Always` | MeansLogDb WAL flush 策略（`Always` / `Batch` / `None`） |
| `Means:Storage:ReplicaCount` | `1` | 期望副本数 |
| `Means:Storage:VerifyChecksumOnRead` | `false` | GET 读路径是否同步校验 SHA-256 |
| `Means:Storage:DiskMinAvailableBytesAfterWrite` | `1073741824` | 单个 shard/replica 写入后目标磁盘至少保留的可用字节数 |
| `Means:Storage:DiskMinAvailablePercentAfterWrite` | `0` | 单个 shard/replica 写入后目标磁盘至少保留的可用容量百分比，运行时会限制在 `0..95` |
| `Means:Storage:PlacementMinFaultDomains` | `0` | 单个对象放置要求覆盖的最小故障域数量；`0` 表示只偏好跨故障域，不强制 |
| `Means:Storage:HotObjectCacheMaxBytes` | `67108864` | 热点小对象缓存总预算 |
| `Means:Storage:HotObjectCacheMaxObjectBytes` | `1048576` | 单个可缓存对象上限 |
| `Means:Storage:DefaultAccessKey` | `meansadmin` | 启动时用于引导的 S3 access key；仅在部署尚无任何 access key 时创建 |
| `Means:Storage:DefaultSecretKey` | `meansadminsecret` | 启动时用于引导的 S3 secret key；每次启动都会同步到已存在的同名 bootstrap key（无需清空数据卷） |
| `Means:Storage:AuditLogFilePath` | 空 | 可选的只追加（append-only）NDJSON 审计日志文件路径；配置后每条 SHA-256 哈希链审计记录除写入 MeansLogDb 外，还会同步追加为单行 JSON |

## 维护与复制任务配置

以下键均位于 `Means:Storage:` 节下：

| Key | 默认值 | 说明 |
| --- | --- | --- |
| `ReplicaOfflineAfterSeconds` | `60` | 副本离线判定窗口 |
| `ReplicaRepairIntervalSeconds` | `300` | 副本 repair 周期 |
| `ReplicaRepairBatchSize` | `100` | 每批 repair 数量 |
| `ReplicaRepairMaxConcurrency` | `2` | 副本 repair 最大并发数 |
| `ReplicaRepairThrottleDelayMilliseconds` | `0` | repair 限速间隔（毫秒） |
| `ReplicaRepairMaxAttempts` | `5` | repair 最大重试次数 |
| `ShardTransferMaxConcurrency` | `8` | shard 传输最大并发数 |
| `RebalanceIntervalSeconds` | `600` | rebalance 周期 |
| `RebalanceBatchSize` | `100` | rebalance 批量 |
| `ErasureCodingRepairIntervalSeconds` | `600` | EC repair 周期 |
| `LifecycleIntervalSeconds` | `3600` | lifecycle worker 周期 |
| `LifecycleBatchSize` | `100` | lifecycle 批量 |
| `ScrubIntervalSeconds` | `3600` | scrub 周期 |
| `ScrubBatchSize` | `100` | scrub 批量 |
| `MetadataConsistencyIntervalSeconds` | `3600` | metadata consistency 周期 |
| `MetadataConsistencyBatchSize` | `1000` | consistency 检查批量 |
| `GarbageCollectionIntervalSeconds` | `3600` | storage GC 周期 |
| `GarbageCollectionBatchSize` | `1000` | GC 批量 |
| `GarbageCollectionTempFileAgeMinutes` | `60` | temp/orphan 文件年龄保护 |
| `MultipartUploadCleanupAgeHours` | `24` | 未完成 multipart 清理年龄 |
| `MultipartUploadCleanupIntervalMinutes` | `60` | multipart cleanup 周期 |
| `ReplicationIntervalSeconds` | `3600` | 跨 bucket/跨 cluster replication worker 轮询周期（秒） |
| `ReplicationBatchSize` | `100` | replication worker 每次最多处理的待复制任务数 |
| `ReplicationMaxAttempts` | `5` | 单个复制任务进入终态 `FAILED` 前的最大尝试次数 |
| `ReplicationBaseRetryDelaySeconds` | `5` | 复制失败后的指数退避基础延迟秒数 |

## 服务端加密配置（SSE-S3 / SSE-KMS）

所有配置项位于 `Means:Encryption:` 节下（绑定到 `EncryptionOptions`）：

| Key | 默认值 | 说明 |
| --- | --- | --- |
| `Means:Encryption:MasterKeyBase64` | 空 | 可选的 32 字节（256-bit）Base64 编码主 KEK；为空时服务会自动生成 256-bit 随机密钥并持久化到 `<首个数据根>/.means.sys/meta/kms-master.key`（Unix 下限制为 `0600`） |
| `Means:Encryption:DefaultKmsKeyId` | `alias/means/s3` | `aws:kms` 请求省略 `x-amz-server-side-encryption-aws-kms-key-id` 时使用的默认 KMS Key ID |
| `Means:Encryption:KmsKeys` | `{}` | 可选的命名 KMS 密钥映射（Key ID / ARN / alias -> Base64 编码的 32 字节密钥材料）；未命中命名密钥时基于主密钥通过 HKDF-SHA256 按 Key ID 派生 KEK |
| `Means:Encryption:ChunkSizeBytes` | `65536`（64 KiB） | 流式分块 AES-256-GCM 加密的明文分块大小（运行时限制在 `4096..4194304` 字节），支持有界内存流式写入与 `O(1)` 随机 Range GET 解密 |

> 生产环境建议显式配置 `Means:Encryption:MasterKeyBase64`（或命名 `KmsKeys`）并纳入外部密钥/Secret 管理，避免仅依赖本地回退密钥文件。

## 结构化日志配置

所有配置项位于 `Means:Logging:` 节下（绑定到 `LoggingOptions`）：

| Key | 默认值 | 说明 |
| --- | --- | --- |
| `Means:Logging:Format` | `Text` | 控制台日志格式：`Text`（单行文本）或 `Json`（结构化 JSON，便于接入 ELK/Loki/Datadog） |
| `Means:Logging:IncludeScopes` | `true` | 是否附带请求作用域字段（`RequestId`、`TraceId`、`Method`、`Path`、`ClientIp`、`S3Bucket`、`S3Key`、`S3Operation`） |
| `Means:Logging:LogRequests` | `true` | 是否由 `StructuredRequestLoggingMiddleware`（类别 `Means.Http.Requests`）记录每条 HTTP 请求的耗时与状态码 |
| `Means:Logging:UseUtcTimestamp` | `true` | 日志时间戳是否使用 UTC（ISO-8601 `O` 格式） |

## Cluster 配置

| Key | 默认值 | 说明 |
| --- | --- | --- |
| `Means:Cluster:ClusterId` | `local` | 集群 ID |
| `Means:Cluster:ClusterName` | `Local Means Cluster` | 集群显示名 |
| `Means:Cluster:NodeId` | 空 | 节点 ID，空时服务生成 |
| `Means:Cluster:NodeEndpoint` | `http://localhost` | 节点对外端点 |
| `Means:Cluster:FaultDomain` | 空 | 节点故障域，如 rack/zone；空时使用 NodeId |
| `Means:Cluster:PoolId` | `pool-1` | 存储池 ID |
| `Means:Cluster:PoolName` | `Pool 1` | 存储池显示名 |
| `Means:Cluster:ObjectDiskId` | `local-objects` | 单对象盘 ID |
| `Means:Cluster:PlacementSeed` | `means-v1` | deterministic placement seed |
| `Means:Cluster:HeartbeatIntervalSeconds` | `15` | heartbeat 周期 |
| `Means:Cluster:OfflineAfterSeconds` | `60` | 节点离线判定窗口 |
| `Means:Cluster:DiskHealthIntervalSeconds` | `30` | 磁盘健康检查周期 |
| `Means:Cluster:InternalAuthToken` | 空 | 内部节点间 shard RPC token；为空时 `/api/internal/cluster` 关闭并返回 404 |
| `Means:Cluster:MaxShardTransferBytes` | `5368709120` | 单个内部 shard 流式 PUT 上限 |
| `Means:Cluster:ShardRpcMaxConnectionsPerNode` | `64` | 每个远端节点的 outbound shard RPC 连接上限，运行时会限制在 `1..1024` |
| `Means:Cluster:ShardRpcRequestTimeoutSeconds` | `600` | 单个 shard RPC 请求超时秒数，运行时会限制在 `5..86400` |
| `Means:Cluster:ShardRpcPooledConnectionLifetimeSeconds` | `300` | outbound shard RPC 连接池连接生命周期秒数，运行时会限制在 `30..86400` |

## 请求限制与限流

| Key | 默认值 | 说明 |
| --- | --- | --- |
| `Means:RequestLimits:MaxUploadSizeBytes` | `1073741824` | 单次 PUT 或 UploadPart 请求体上限 |
| `Means:RequestLimits:MaxConcurrentUploadRequests` | `64` | PUT/UploadPart 全局并发上限 |
| `Means:RateLimits:Enabled` | `true` | 是否启用固定窗口 API 限流 |
| `Means:RateLimits:ConsoleLoginPermitLimit` | `10` | 登录窗口请求数 |
| `Means:RateLimits:ConsoleLoginWindowSeconds` | `60` | 登录限流窗口 |
| `Means:RateLimits:ConsoleApiPermitLimit` | `600` | Console API 窗口请求数 |
| `Means:RateLimits:ConsoleApiWindowSeconds` | `60` | Console API 窗口 |
| `Means:RateLimits:S3PermitLimit` | `1200` | S3 数据面窗口请求数 |
| `Means:RateLimits:S3WindowSeconds` | `60` | S3 限流窗口 |

限流触发时，S3 返回 XML `SlowDown` 和 `Retry-After`，Console 返回 JSON error。

## Telemetry 与 Console

| Key | 默认值 | 说明 |
| --- | --- | --- |
| `Means:Telemetry:Enabled` | `false` | 是否启用 OpenTelemetry tracing |
| `Means:Telemetry:ServiceName` | `Means` | trace service name |
| `Means:Telemetry:ServiceVersion` | 空 | trace service version |
| `Means:Telemetry:OtlpEndpoint` | 空 | OTLP exporter endpoint |
| `Means:Telemetry:SampleRatio` | `1.0` | trace 采样比例 |
| `Means:Console:AdminUser` | `admin` | Console 管理员用户名（始终拥有 `Admin` 角色） |
| `Means:Console:AdminPassword` | `meansadmin` | Console 管理员密码；非 Development 环境最少 12 个字符 |
| `Means:Console:Users` | `[]` | 可选的额外 Console RBAC 账号数组（`ConsoleUserAccount`），支持字段：`UserName`、`Password`、`Role`（`Admin` / `Operator` / `Auditor` / `ReadOnly`，默认 `ReadOnly`）、`Enabled`（默认 `true`）、`TenantId`（可选） |
| `Means:Console:SessionHours` | `8` | Cookie session 有效小时 |
| `Means:Console:MaxFailedAttemptsPerIp` | `10` | 窗口内单来源 IP 的失败次数上限 |
| `Means:Console:MaxFailedAttemptsPerUser` | `20` | 单用户名的失败次数上限，用于阻止分布式爆破 |
| `Means:Console:FailureWindowMinutes` | `15` | 失败次数滑动窗口（分钟） |
| `Means:Console:InitialLockoutSeconds` | `30` | 首次锁定时长，之后每次失败翻倍 |
| `Means:Console:MaxLockoutSeconds` | `900` | 指数退避锁定上限 |
| `Means:Console:FailedAuthenticationDelayMilliseconds` | `250` | 凭据校验失败时附加延迟 |

非 Development 环境下，如果仍使用默认 Console 用户名或密码、密码少于 12 个字符，或密码与用户名相同，服务会拒绝启动。生产环境也应替换默认 S3 access key/secret key。

Console RBAC 支持两种账号来源：配置文件中的 `Means:Console:Users` 与通过 IAM API 创建且配置了 `ConsoleRole` / `ConsolePassword` 的 IAM 用户。四种内置角色权限如下：

- `Admin`：全部管理面路由，包括系统设置、AccessKey/IAM 管理、EC profile、租户配额和审计日志。
- `Operator`：运维与桶/对象操作，包括 bucket/object CRUD、策略、生命周期、加密、配额、复制规则、复制重试、预签名链接以及手动触发后台任务。
- `Auditor`：所有只读视图，外加 `/api/console/audit` 与 `/api/console/audit/verify` 审计日志链校验。
- `ReadOnly`：只读浏览 overview、cluster、diagnostics、bucket/object/version、配额、复制任务列表等，无写入或审计权限。

`Means:Console:Users` 配置示例：

```json
{
  "Means": {
    "Console": {
      "Users": [
        {
          "UserName": "ops-user",
          "Password": "change-me-strong-password",
          "Role": "Operator",
          "Enabled": true
        },
        {
          "UserName": "sec-auditor",
          "Password": "change-me-auditor-password",
          "Role": "Auditor",
          "Enabled": true
        },
        {
          "UserName": "viewer",
          "Password": "change-me-viewer-password",
          "Role": "ReadOnly",
          "TenantId": "tenant-a",
          "Enabled": true
        }
      ]
    }
  }
}
```

## 反向代理与客户端 IP

| Key | 默认值 | 说明 |
| --- | --- | --- |
| `Means:Network:TrustedProxies` | 空 | 允许提供 `X-Forwarded-*` 头的代理 IP |
| `Means:Network:TrustedNetworks` | 空 | 允许提供 `X-Forwarded-*` 头的 CIDR 网段 |
| `Means:Network:TrustAllProxies` | `false` | 信任所有转发头；仅当可信边缘代理会覆盖这些头时启用 |

未配置受信代理或网段时，转发头会被忽略，避免客户端伪造 `X-Forwarded-For` 绕过登录限流与锁定。

## 环境变量示例

ASP.NET Core 环境变量使用双下划线：

```bash
Means__Console__AdminUser=ops-admin
Means__Console__AdminPassword=change-me-strong-secret
Means__Console__MaxFailedAttemptsPerIp=10
Means__Console__Users__0__UserName=sec-auditor
Means__Console__Users__0__Password=change-me-auditor-secret
Means__Console__Users__0__Role=Auditor
Means__Logging__Format=Json
Means__Logging__IncludeScopes=true
Means__Logging__LogRequests=true
Means__Encryption__MasterKeyBase64=<32-byte-base64-key>
Means__Encryption__DefaultKmsKeyId=alias/means/s3
Means__Storage__AuditLogFilePath=/data/audit/means-audit.ndjson
Means__Storage__ReplicationIntervalSeconds=60
Means__Storage__ReplicationBatchSize=100
Means__Storage__ReplicationMaxAttempts=5
Means__Storage__ReplicationBaseRetryDelaySeconds=5
Means__Network__TrustedNetworks__0=10.0.0.0/8
Means__Storage__DefaultAccessKey=means-prod
Means__Storage__DefaultSecretKey=change-me-too
Means__S3__ServiceHost=s3.example.com
Means__S3__DomainSuffix=objects.example.com
```


## Bootstrap Access Key 行为

- Compose 中的 `${MEANS_SECRET_KEY:-...}` 只从**宿主机环境变量 / `.env` 文件**插值，不会读取 `environment:` 块里同名的兄弟变量。
- 推荐写法：

```bash
export MEANS_ACCESS_KEY=meansadmin
export MEANS_SECRET_KEY='your-strong-secret'
docker compose up -d
```

或在仓库根目录创建 `.env`：

```env
MEANS_ACCESS_KEY=meansadmin
MEANS_SECRET_KEY=your-strong-secret
```

- 修改 `Means__Storage__DefaultSecretKey` / `MEANS_SECRET_KEY` 后，执行 `docker compose up -d`（必要时 `docker compose up -d --force-recreate`）即可生效，**不必**删除 persistent volume。
- 控制台可以禁用或删除 bootstrap access key，但系统至少保留一把已启用的 access key。若要移除 `meansadmin`，请先创建另一把密钥。
