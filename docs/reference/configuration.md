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
| `Means:Storage:ObjectsPath` | `/data/objects` | 未配置多盘时的对象根目录 |
| `Means:Storage:Disks` | `/data/xlfs/disk1..4` | XlFs 多盘根目录 |
| `Means:Storage:DeploymentId` | 空 | XlFs deployment 标识，空时生成或从格式读取 |
| `Means:Storage:SetId` | `set-1` | XlFs set 标识 |
| `Means:Storage:WriteQuorum` | `3` | 写成功 quorum |
| `Means:Storage:ReadQuorum` | `1` | 读 quorum |
| `Means:Storage:MetaSyncMode` | `Always` | MeansLogDb WAL flush 策略 |
| `Means:Storage:ReplicaCount` | `1` | 期望副本数 |
| `Means:Storage:VerifyChecksumOnRead` | `false` | GET 读路径是否同步校验 SHA-256 |
| `Means:Storage:DiskMinAvailableBytesAfterWrite` | `1073741824` | 单个 shard/replica 写入后目标磁盘至少保留的可用字节数 |
| `Means:Storage:DiskMinAvailablePercentAfterWrite` | `0` | 单个 shard/replica 写入后目标磁盘至少保留的可用容量百分比，运行时会限制在 `0..95` |
| `Means:Storage:PlacementMinFaultDomains` | `0` | 单个对象放置要求覆盖的最小故障域数量；`0` 表示只偏好跨故障域，不强制 |
| `Means:Storage:HotObjectCacheMaxBytes` | `67108864` | 热点小对象缓存总预算 |
| `Means:Storage:HotObjectCacheMaxObjectBytes` | `1048576` | 单个可缓存对象上限 |
| `Means:Storage:DefaultAccessKey` | `meansadmin` | 启动时用于引导的 S3 access key；仅在部署尚无任何 access key 时创建 |
| `Means:Storage:DefaultSecretKey` | `meansadminsecret` | 启动时用于引导的 S3 secret key；每次启动都会同步到已存在的同名 bootstrap key（无需清空数据卷） |

## 维护任务配置

| Key | 默认值 | 说明 |
| --- | --- | --- |
| `ReplicaOfflineAfterSeconds` | `60` | 副本离线判定窗口 |
| `ReplicaRepairIntervalSeconds` | `300` | 副本 repair 周期 |
| `ReplicaRepairBatchSize` | `100` | 每批 repair 数量 |
| `ReplicaRepairMaxAttempts` | `5` | repair 最大重试 |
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
| `ReplicationIntervalSeconds` | `3600` | replication worker 预留周期 |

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
| `Means:Console:AdminUser` | `admin` | Console 管理员用户名 |
| `Means:Console:AdminPassword` | `meansadmin` | Console 管理员密码；非 Development 环境最少 12 个字符 |
| `Means:Console:SessionHours` | `8` | Cookie session 有效小时 |
| `Means:Console:MaxFailedAttemptsPerIp` | `10` | 窗口内单来源 IP 的失败次数上限 |
| `Means:Console:MaxFailedAttemptsPerUser` | `20` | 单用户名的失败次数上限，用于阻止分布式爆破 |
| `Means:Console:FailureWindowMinutes` | `15` | 失败次数滑动窗口（分钟） |
| `Means:Console:InitialLockoutSeconds` | `30` | 首次锁定时长，之后每次失败翻倍 |
| `Means:Console:MaxLockoutSeconds` | `900` | 指数退避锁定上限 |
| `Means:Console:FailedAuthenticationDelayMilliseconds` | `250` | 凭据校验失败时附加延迟 |

非 Development 环境下，如果仍使用默认 Console 用户名或密码、密码少于 12 个字符，或密码与用户名相同，服务会拒绝启动。生产环境也应替换默认 S3 access key/secret key。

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
Means__Console__AdminPassword=change-me
Means__Console__MaxFailedAttemptsPerIp=10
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
