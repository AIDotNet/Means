# Means 全对等 Multi-Pool 分布式集群架构设计

> 本设计面向 Means **M8：Multi-Pool Peer-to-Peer Cluster**，对标 MinIO 的 Server Pool 扩容模型：支持任意节点承接 S3 读写流量、支持异构容量节点按 Pool 叠加扩容（例如服务器 A `1T` + 服务器 B `2T` ≈ `3T`）、保持零外部数据库依赖，并完整保留单节点模式的零开销与向后兼容性。

---

## 1. 设计目标与边界

### 1.1 核心目标

1. **异构容量按 Pool 叠加**：允许不同规格的服务器分别组成独立 Storage Pool（例如 `pool-1` = 服务器 A 1T，`pool-2` = 服务器 B 2T），每个 Pool 独立配置冗余策略（单副本 `FullCopy` 或 Reed-Solomon `EC`），对外呈现统一命名空间与聚合容量（单副本下 1T + 2T ≈ 3T）。
2. **全对等入口（Peer-to-Peer）**：集群内任意节点均可承接 S3 数据面与 Console 请求，前端可直接挂载 Nginx / HAProxy / L4-L7 负载均衡，解除单机 `sharedNamespace=false` 限制。
3. **剩余空间比例加权写入**：新对象写入自动按各在线 `Active` Pool 的剩余可用空间比例加权分配（1T 与 2T 约按 1:2 比例写入），且遵循磁盘水位保护（`DiskMinAvailableBytesAfterWrite` / `DiskMinAvailablePercentAfterWrite`）。
4. **零外部依赖**：继续完全基于自研 `MeansLogDb` + `XlFs` + 内部 HTTP/2 RPC，不引入 etcd / PostgreSQL / ZooKeeper。
5. **配置即拓扑 + Console 运维闭环**：通过环境变量 / `appsettings.json` 声明集群 Pools 与节点列表；在 Console 中可视化展示多 Pool 状态，并支持 **Pool 排空（Drain）、跨池迁移、安全摘除** 等在线运维能力。
6. **单节点零开销兼容**：当未配置多节点/多 Pool 时，DI 直接注入原 `XlFsStore`，不产生任何代理或网络开销，既有单节点数据目录无缝升级。

### 1.2 CAP 边界（尤其针对 2 节点部署）

2 节点在物理上无法做自动脑裂仲裁（法定人数至少需要 3 节点），本设计明确约定以下故障行为：

- **控制面（Bucket / IAM / Policy / Quota / Pool 状态）**：
  - 集群指定一个 `SystemPoolId`（默认第一个 Pool，如 `pool-1`），与 MinIO 将 `.minio.sys` 驻留在 Pool 1 的策略一致。
  - **2 节点模式**：`SystemPool` 在线时控制面可读可写并同步给所有 Peer；若 `SystemPool` 离线，存活节点（如 B）控制面自动降级为**只读**（仍允许读取本机池的对象与本地缓存的 IAM 鉴权），彻底杜绝双脑裂。
  - **≥3 节点模式**：预留多数派确认（Quorum Commit）扩展点。
- **数据面（对象读写）**：
  - 若 Pool 1 全部在 A 上、Pool 2 全部在 B 上，且未开启跨节点冗余：任一节点离线时，**仅影响落在该离线 Pool 的对象**（返回 `503 ServiceUnavailable` / `SlowDown`，绝不误报 `404 NoSuchKey`）；在线 Pool 上已知位置的对象仍可正常读写。
  - 若需容忍整机宕机且不中断业务，应让单个 Pool 跨 ≥3～4 台节点并开启 EC。

---

## 2. 总体架构

```mermaid
flowchart TB
    Client["S3 Client / SDK / Console Browser"] --> LB["Load Balancer (Nginx / HAProxy)"]
    LB --> NodeA["Means Node A (pool-1: 1T)"]
    LB --> NodeB["Means Node B (pool-2: 2T)"]

    subgraph NodeA_Detail["Node A 内部层次"]
        S3A["S3Endpoint / ConsoleAPI"] --> RouterA["ClusterRoutingObjectStore + ControlPlaneCoordinator"]
        RouterA --> PlannerA["FreeSpaceWeightedPoolPlanner"]
        RouterA --> LocalStoreA["Local XlFsStore (pool-1)"]
        RouterA --> RpcA["HttpClusterRpcClient (HTTP/2)"]
    end

    subgraph NodeB_Detail["Node B 内部层次"]
        S3B["S3Endpoint / ConsoleAPI"] --> RouterB["ClusterRoutingObjectStore + ControlPlaneCoordinator"]
        RouterB --> PlannerB["FreeSpaceWeightedPoolPlanner"]
        RouterB --> LocalStoreB["Local XlFsStore (pool-2)"]
        RouterB --> RpcB["HttpClusterRpcClient (HTTP/2)"]
    end

    RpcA <-->|"Internal Cluster RPC"| RpcB
```

核心分层策略是**在 `IObjectStore` 与控制面 Store 接口层引入路由协调器**，保持上层 S3 协议层（`src/Means/Endpoints/S3`）与全部 SDK 合约不变：

| 层次 | 单节点模式（默认） | 多节点 / Multi-Pool 模式 |
| --- | --- | --- |
| 数据面 `IObjectStore` / `IObjectLockStore` | 直接绑定 `XlFsStore` | `ClusterRoutingObjectStore` 包装本地 `XlFsStore` + `IClusterPoolRpcClient` |
| 控制面 `IAccessKeyStore` / `IIamStore` / `IBucketPolicyRepository` / `IQuotaStore` / `IBucketEncryptionStore` / `IReplicationStore` | 直接绑定 `XlFsStore` | `ClusterControlPlaneStore`（本地直读 + 写转发 System Leader 并同步增量到所有节点） |
| 集群管理 `IClusterStore` | 本地 `XlFsStore` | `ClusterMeshStateStore`（融合静态配置 + Peer 实时心跳 + Pool 状态机） |
| 底层分片存储 `IClusterShardStore` | `XlFsStore` | `XlFsStore`（支持同一 Pool 内多节点 EC 分片传输，复用 `HttpClusterShardTransport`） |

---

## 3. 双层元数据切分与一致性模型

### 3.1 全局控制面元数据（Control-Plane Metadata）

体量小（KB～MB 级）、低频变更、所有节点在鉴权和路由时高频读取：

| Key 前缀 | 内容 | 同步策略 |
| --- | --- | --- |
| `b:*`, `bv:*`, `bs:*` | Bucket 定义、Versioning、BucketSettings | Control-Plane 强一致广播 |
| `policy:*`, `lc:*`, `cors:*`, `notif:*` | Bucket Policy / Lifecycle / CORS / Notification | Control-Plane 强一致广播 |
| `buckets/*/encryption`, `buckets/*/replication`, `buckets/*/object-lock`, `buckets/*/quota`, `buckets/*/tenant` | Bucket 治理与加密配置 | Control-Plane 强一致广播 |
| `ak:*`, `iam/*`, `sts/sessions/*`, `tenants/*/quota` | AccessKey、IAM、STS 会话、租户配额 | Control-Plane 强一致广播 |
| `cluster:info`, `cluster:pool:*`, `ecp:*`, `sys:settings` | 集群信息、Pool 状态（`Active`/`Draining`/`Drained`）、EC Profile、系统设置 | Control-Plane 强一致广播 |

**读写协议：**
1. **读路径（零网络 RTT）**：任意节点直接读取本地 `MeansLogDb`。
2. **写路径（单主定序 + 同步复制）**：
   - 任意节点收到控制面写操作时，若自身不是 `SystemPool` 的 Leader，则通过 `POST /api/internal/cluster/control/mutate` 转发给 Leader。
   - Leader 在本地 `MeansLogDb` 事务中递增全局单调 `ControlRevision` 并记录增量日志 `clog:{revision:D20}`，然后并行推送到所有在线 Peer 的 `POST /api/internal/cluster/control/apply`。
   - 节点重启或断连恢复后，通过心跳中的 `ControlRevision` 自动发现落后并调用 `GET /api/internal/cluster/control/sync?sinceRevision={rev}` 追平（落后超过保留窗口时自动全量快照追平）。

### 3.2 Pool 级对象数据面元数据（Pool-Scoped Object Metadata）

体量大、高频读写，**严格归属对象所在的 Storage Pool**，不跨 Pool 复制：

- `o:{bucket}:{key}`（Current Object 指针，带 `HlcTimestamp`）
- `v:{bucket}:{key}:{versionId}`（对象版本与 Delete Marker，带 `HlcTimestamp`）
- `mpu:{bucket}:{key}:{uploadId}` & `mpp:*`（`uploadId` 编码 `{poolId}~{guid}`，定向直达）
- `objects/{bucket}/{key}/versions/{versionId}/retention` & `legal-hold`
- `heal:*`, `metric:*`, `replication/tasks/*`, `replication/status/*`

### 3.3 混合逻辑时钟（HLC）

引入 128-bit `HlcTimestamp(PhysicalTimeMs, LogicalCounter, NodeId)`：
- 内部 RPC 请求/响应头携带 `x-means-hlc`，每次收发推进本地时钟。
- `XlObjectRecord` 与 `XlObjectManifest` 记录 `WriteClock`，跨 Pool 扇出查询遇到同名 Key 时按最大 `WriteClock` 胜出（旧数据缺省按 `LastModified` 兼容）。

---

## 4. 配置模型、节点发现与 1T+2T 部署形态

### 4.1 扩展 `ClusterOptions`

- 新增 `SystemPoolId`、`PlacementStrategy`（默认 `FreeSpaceWeighted`）、`PeerHeartbeatIntervalSeconds`、`PeerRequestTimeoutSeconds`、`ControlSyncRetentionEntries`、`Pools[]`。
- 每个 `ClusterPoolConfig` 独立声明 `PoolId`、`Name`、`Storage`（`Mode`、`ReplicaCount`、`ErasureDataShards`、`ErasureParityShards`、`WriteQuorum`、`ReadQuorum`）以及 `Nodes[]`（`NodeId`、`Endpoint`、`FaultDomain`）。
- 修复 `TryPlanFullCopyTargetsAsync` 忽略 `ReplicaCount` 的既有问题，严格按 Pool 配置的 `ReplicaCount`（`>= WriteQuorum`）规划副本数。

### 4.2 A(1T) + B(2T) ≈ 3T 部署配置示例

两台节点共享同一份 `Means:Cluster:Pools` 声明，仅 `Means__Cluster__NodeId` 和本地 `Means__Storage__Disks` 不同：
- `pool-1`：Server A（1T），`FullCopy / ReplicaCount=1 / WriteQuorum=1`
- `pool-2`：Server B（2T），`FullCopy / ReplicaCount=1 / WriteQuorum=1`
- 前端负载均衡轮询转发到 A 和 B。

---

## 5. 剩余空间加权放置策略（`FreeSpaceWeightedPoolPlanner`）

1. **Pool 准入过滤**：仅选状态为 `Active`、在线磁盘数与故障域满足策略、且扣除写入量后满足 `HasWriteCapacity` 的 Pool。
2. **有效剩余空间加权**：
   - 按 `CapacityGroupId` 去重计算 Pool 真实可用字节 $F_i$。
   - 扣除冗余系数后得有效容量 $E_i$（`FullCopy`: $F_i / R$；`EC`: $F_i \times \frac{D}{D+P}$）。
   - Pool $i$ 选中概率 $P(i) = E_i / \sum E_j$。1T 与 2T 自然按 1:2 写入，直至一起接近满载。
3. **非 Versioning 同名覆盖（原地优先）**：
   - 并发轻探各 Pool；若 Key 已存在于 Pool X 且 Pool X 为 `Active` 且有足够空间，**原地覆写 Pool X**；
   - 若 Pool X 已满或 `Draining`，写入新 Pool Y（更高 HLC）并清理 Pool X 旧副本。
4. **Versioning 与 Multipart 优化**：
   - Multipart `uploadId` 编码 `{poolId}~{guid}`，`UploadPart` / `Complete` / `Abort` / `ListParts` 均 O(1) 直达目标 Pool。

---

## 6. 全对等 S3 数据面路由与内部 RPC

`ClusterRoutingObjectStore : IObjectStore` 包装本地 `XlFsStore`：
- `PutObject`：空间加权选 Pool → 本地直写或 HTTP/2 流式转发（无二次落盘）。
- `GetObject` / `HeadObject`：并发轻探所有在线 Pool `meta`，按最高 HLC 确定目标 Pool 后流式透传（支持 `Range`、`If-Match`、SSE）。若某 Pool 离线且在线 Pool 未找到，返回 `503` 而非误报 `404`。
- `ListObjects` / `ListObjectVersions` / `ListMultipartUploads`：并发拉取所有 Pool 有序页，在入口节点执行 **K 路最小堆归并**，按 HLC 去重并合并 `CommonPrefixes`。
- `DeleteObject` / `DeleteObjects`：非 Versioning 并发删除所有持有该 Key 的 Pool；Versioning 无 `versionId` 写入更高 HLC Delete Marker。
- `CopyObject`：同 Pool 内本地直拷，跨 Pool 流式拉取写入。

内部 RPC 全部挂载在 `/api/internal/cluster` 下，使用 `x-means-cluster-token` 恒定时间鉴权与 `x-means-hlc` 逻辑时钟头。

---

## 7. Pool 排空、跨池迁移与 Console 可视化

- **Pool 状态机**：`Active` ↔ `Draining` → `Drained` → `Removed`（以及心跳超时自动标记 `Offline`）。
- **`PoolDrainMigrationService`**：`Draining` Pool 停止接收新对象，后台任务流式扫描并将对象与历史版本迁移到其他 `Active` Pool，校验 ETag 与长度后删除源副本，全量清零后自动进入 `Drained`。
- **Console API & UI**：
  - `GET /api/console/cluster` 返回多 Pool 实时权重、容量、对象数、状态与迁移进度；
  - 新增 `POST /api/console/cluster/pools/{poolId}/drain`、`POST /api/console/cluster/pools/{poolId}/resume`、`GET /api/console/cluster/pools/{poolId}/drain-status`、`POST /api/console/cluster/rebalance`；
  - 更新 `ClusterPage.tsx`、`HealthPage.tsx`、`/api/console/diagnostics`（多节点启用时 `sharedNamespace=true`）与 Prometheus `/metrics`。

---

## 8. 分阶段实施路线图（M8）

- **Phase 1**：拓扑配置（`ClusterOptions.Pools`）、Peer Mesh 心跳与单副本放置修复
- **Phase 2**：双层控制面同步（`ControlRevision` + 增量日志 + 转发/推送/追平）与 `HlcTimestamp`
- **Phase 3**：空间加权放置（`FreeSpaceWeightedPoolPlanner`）、`ClusterRoutingObjectStore` 与 Pool 对象 RPC
- **Phase 4**：Pool 状态机、`PoolDrainMigrationService` 与跨池均衡
- **Phase 5**：Console API、观测指标、前端 `ClusterPage`/`HealthPage`、`compose.multinode.yaml` 与端到端多节点测试
