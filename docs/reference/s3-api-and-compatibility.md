# S3 API 与兼容性

Means 实现 S3-compatible 数据面以及配套的 STS/IAM 接口，覆盖 bucket/object/multipart/versioning/lifecycle/tagging/cors/policy/SSE/Object Lock/storage class/replication 等能力，同时保持错误响应、XML 结构、SigV4 签名和分页语义尽量接近 S3。

## 地址风格

Means 支持三种入口：

| 风格 | 示例 | 说明 |
| --- | --- | --- |
| 同源 alias | `http://localhost:5178/s3/{bucket}/{key}` | 默认 `AliasPrefix=/s3`，适合单域名和 Console 浏览器上传 |
| Path-style | `https://api.means.local/{bucket}/{key}` | `Means:S3:ServiceHost` 指定 canonical host |
| Virtual-hosted-style | `https://{bucket}.means.local/{key}` | `Means:S3:DomainSuffix` 指定 bucket 子域后缀 |

本地反向代理或网关部署时，SDK 的 endpoint 必须指向真实 S3 数据面路径。例如服务在同域 `/s3` 下暴露时，endpoint 应配置为 `https://example.com/s3/`，而不是 Console 根路径。

## 认证模式

| 模式 | 适用场景 |
| --- | --- |
| SigV4 header | 服务端 SDK、AWS CLI、可信后端；STS 临时凭证需附带 `x-amz-security-token` 请求头 |
| SigV4 query presign | 临时下载、临时上传、浏览器直传；STS 临时凭证需附带 `X-Amz-Security-Token` 查询参数 |
| Anonymous policy | Bucket policy 显式允许的匿名读取或写入 |
| Console cookie | 仅 `/api/console` 管理面（支持 RBAC），不适用于 S3 数据面 |

SigV4 默认 region 为 `us-east-1`，S3 数据面 service 为 `s3`（`POST /sts` 接受 `sts`/`s3`，`/api/iam/...` 接受 `iam`/`s3`）。预签名 URL 最大有效期为 7 天。请求方法、path、query subresource 和 signed headers 必须与签名一致。

对于永久凭证传入 `x-amz-security-token`，或对临时凭证遗漏/传错 token，服务端返回 `InvalidToken`；临时凭证过期返回 `ExpiredToken`。

Means 不校验 credential scope 里的 region，但 `GetBucketLocation` 和 `x-amz-bucket-region` 会返回 `Means:S3:Region`（默认 `us-east-1`）。部分客户端会用这个值决定签名 region，因此它应与客户端配置保持一致。

## 支持矩阵

| 能力 | 状态 | 说明 |
| --- | --- | --- |
| ListBuckets | 支持 | `GET /`，需要签名；租户凭证仅返回本租户 bucket |
| CreateBucket | 支持 | `PUT /{bucket}`；支持 `x-amz-bucket-object-lock-enabled: true` |
| HeadBucket | 支持 | `HEAD /{bucket}`，返回 `x-amz-bucket-region` |
| DeleteBucket | 支持 | 非空 bucket 返回 `BucketNotEmpty` |
| GetBucketLocation | 支持 | `GET /{bucket}?location`，region 为 `us-east-1` 时按 S3 惯例返回空 constraint |
| ListObjects (v1) | 支持 | 无 `list-type` 参数时生效；`prefix`、`delimiter`、`marker`、`max-keys`、`encoding-type` |
| ListObjectsV2 | 支持 | `prefix`、`delimiter`、`continuation-token`、`start-after`、`max-keys`、`encoding-type` |
| DeleteObjects | 支持 | `POST /{bucket}?delete`，单次最多 1000 个 key，支持 `Quiet` 与 `x-amz-bypass-governance-retention` |
| Bucket / Object ACL | 有限支持 | `?acl` 只读表达 owner 与 policy 推导出的 public-read；写入仅接受 owner-only canned ACL |
| PutObject | 支持 | metadata、content type、cache-control、content-disposition、SSE、Object Lock、storage class、tagging |
| GetObject | 支持 | Range、压缩、versionId、response-* 响应头覆盖、SSE 透明解密（支持 Range 随机定位） |
| HeadObject | 支持 | metadata、versionId、SSE、Object Lock、storage class、replication status 响应头 |
| DeleteObject | 支持 | versioning 下写 delete marker 或永久删除指定版本；受 Object Lock 保护，支持 `x-amz-bypass-governance-retention` |
| CopyObject | 支持 | `x-amz-copy-source`，`COPY`/`REPLACE` metadata directive，支持 SSE、Object Lock、storage class |
| Conditional headers | 支持 | `If-Match`、`If-None-Match` 覆盖 GET/HEAD/PUT |
| Multipart Upload | 支持 | initiate/upload part/upload part copy/list/complete/abort，支持 SSE、Object Lock、storage class |
| ListMultipartUploads | 支持 | marker、max、delimiter/common prefixes |
| ListParts | 支持 | part marker、max parts |
| Bucket Versioning | 支持 | `Enabled`、`Suspended`、未配置 |
| ListObjectVersions | 支持 | prefix、delimiter、key marker、version marker、max-keys |
| Object tagging | 支持 | current version 和指定 versionId |
| Bucket Lifecycle | 支持 | expiration、noncurrent expiration、abort incomplete multipart |
| Bucket CORS | 支持 | 配置 CRUD 与 OPTIONS preflight |
| Bucket Notification | 预留 | 配置可持久化和读取，事件投递 worker 尚未实现 |
| Bucket / IAM Policy | 支持 | Allow/Deny、Principal、Action、Resource 及完整 `Condition` 操作符与上下文键 |
| Server-Side Encryption | 支持 | `GET/PUT/DELETE /{bucket}?encryption`，SSE-S3 (`AES256`) 与 SSE-KMS (`aws:kms`) |
| Object Lock / Retention / Legal Hold | 支持 | `GET/PUT ?object-lock`、`?retention`、`?legal-hold` 及对象级 WORM 头 |
| Storage Class | 支持 | `x-amz-storage-class`（7 种 S3 存储类别） |
| Bucket Replication | 支持 | `GET/PUT/DELETE /{bucket}?replication`，跨 bucket/跨 cluster 异步复制与状态追踪 |
| Bucket / Tenant Quotas | 支持 | 硬/软配额（字节数与对象数），超硬配额返回 `QuotaExceeded`（通过 Console API 管理） |
| STS / IAM & Multi-Tenancy | 支持 | `POST /sts`（`AssumeRole`、`GetSessionToken`）、`/api/iam/...` REST API、租户隔离、AccessKey 轮换 |

未实现的 bucket subresource（`?accelerate`、`?analytics`、`?intelligent-tiering`、`?inventory`、`?logging`、`?metrics`、`?ownershipControls`、`?publicAccessBlock`、`?requestPayment`、`?tagging`、`?website`）以及未实现的 object subresource（`?attributes`、`?restore`、`?select`、`?torrent`）均显式返回 `501 NotImplemented`，而不会退化成其他操作。这些请求同样要求先通过认证，避免匿名探测。

### ACL 模型

Means 使用 IAM 策略与 Bucket Policy 控制权限，不持久化复杂 ACL 列表：

- `GET ?acl` 返回单一部署 owner（ID/DisplayName 均为 `means`）的 `FULL_CONTROL` grant。如果 bucket policy 允许匿名读取，响应会额外包含 `AllUsers` 的 `READ` grant，使 ACL 与实际可访问性一致。
- `PUT ?acl` 与写请求上的 `x-amz-acl` 只接受 owner-only canned ACL（`private`、`bucket-owner-read`、`bucket-owner-full-control`）；其他值返回 `NotImplemented`，而不是静默忽略。
- 需要匿名访问或精细授权时请使用 Bucket Policy 或 IAM Policy。

### 服务端加密（SSE-S3 / SSE-KMS）

Means 使用分块 AES-256-GCM 信封加密（每个对象生成独立 256-bit DEK，由本地 KMS KEK 封装，默认 64 KiB 分块以支持流式写入与 `O(1)` Range GET 随机解密）：

| 操作 / 请求头 | 说明 |
| --- | --- |
| `GET /{bucket}?encryption` | 读取 bucket 默认加密配置（未配置返回 `404 ServerSideEncryptionConfigurationNotFoundError`） |
| `PUT /{bucket}?encryption` | 设置 bucket 默认加密配置（`SSEAlgorithm` 支持 `AES256` 或 `aws:kms`，可附带 `KMSMasterKeyID`） |
| `DELETE /{bucket}?encryption` | 删除 bucket 默认加密配置（`204 No Content`） |
| `x-amz-server-side-encryption` | 请求头与响应头；支持 `AES256`（SSE-S3）与 `aws:kms`（SSE-KMS） |
| `x-amz-server-side-encryption-aws-kms-key-id` | 请求头与响应头；指定 KMS Key ID/ARN/alias，省略时使用 `Means:Encryption:DefaultKmsKeyId`（默认 `alias/means/s3`） |

`PutObject`、`CopyObject`、`InitiateMultipartUpload` 均支持显式传入加密头，未传入时自动继承 bucket 默认加密配置。`PutObject`、`UploadPart`、`CompleteMultipartUpload`、`CopyObject`、`GetObject`、`HeadObject` 会在响应中回显加密头。

### Object Lock、Retention 与 Legal Hold

Means 支持 S3 兼容的 WORM（一次写入、多次读取）合规保护：

| 操作 / 请求头 | 说明 |
| --- | --- |
| `x-amz-bucket-object-lock-enabled` | `PUT /{bucket}` 创建 bucket 时设为 `true` 开启 Object Lock（会自动启用 Versioning） |
| `GET /{bucket}?object-lock` | 获取 bucket Object Lock 及默认保留策略（未配置返回 `404 ObjectLockConfigurationNotFoundError`） |
| `PUT /{bucket}?object-lock` | 设置 bucket Object Lock 及 `DefaultRetention`（`Mode`: `GOVERNANCE` / `COMPLIANCE`，以及 `Days` 或 `Years`） |
| `GET /{bucket}/{key}?retention[&versionId=...]` | 获取对象版本的保留策略（未配置返回 `404 NoSuchObjectLockConfiguration`） |
| `PUT /{bucket}/{key}?retention[&versionId=...]` | 设置或延长对象版本保留期；缩短/覆盖 `GOVERNANCE` 需 `x-amz-bypass-governance-retention: true` 及 `s3:BypassGovernanceRetention` 权限；`COMPLIANCE` 模式在到期前不可缩短或绕过 |
| `GET /{bucket}/{key}?legal-hold[&versionId=...]` | 获取对象版本的 Legal Hold 状态（`ON` / `OFF`） |
| `PUT /{bucket}/{key}?legal-hold[&versionId=...]` | 开启或关闭 Legal Hold（`ON` 状态下禁止删除该版本，不受保留期影响） |
| `x-amz-object-lock-mode` | 对象写入请求头与 GET/HEAD 响应头：`GOVERNANCE` 或 `COMPLIANCE` |
| `x-amz-object-lock-retain-until-date` | 对象写入请求头与 GET/HEAD 响应头：ISO-8601 UTC 保留截止时间 |
| `x-amz-object-lock-legal-hold` | 对象写入请求头与 GET/HEAD 响应头：`ON` 或 `OFF` |
| `x-amz-bypass-governance-retention` | 设为 `true` 时允许具备 `s3:BypassGovernanceRetention` 权限的调用方绕过 `GOVERNANCE` 保留期执行 `DeleteObject`、`DeleteObjects` 或修改保留期 |

### Storage Class

`PutObject`、`CopyObject`、`InitiateMultipartUpload` 支持通过 `x-amz-storage-class` 指定对象存储类别，未指定时默认为 `STANDARD`，并在 `GetObject`/`HeadObject` 响应头中回显：

- `STANDARD`
- `STANDARD_IA`
- `ONEZONE_IA`
- `GLACIER`
- `DEEP_ARCHIVE`
- `REDUCED_REDUNDANCY`
- `INTELLIGENT_TIERING`

传入非法值返回 `400 InvalidStorageClass`。可通过 Console API `GET /api/console/storage-classes` 查看各存储类别的内置 profile。

### Bucket Replication

Means 支持同集群跨 bucket 以及跨集群（远端 S3 端点）异步对象复制：

| 操作 / 请求头 | 说明 |
| --- | --- |
| `GET /{bucket}?replication` | 读取 bucket 复制规则（未配置返回 `404 ReplicationConfigurationNotFoundError`） |
| `PUT /{bucket}?replication` | 设置复制规则（包含 `Role` 与按 `Priority` 升序评估的规则列表：支持 `Status`、`Prefix`、对象 `Tags`、`DeleteMarkerReplication`、`Destination` 的 bucket/ARN、storage class 及跨集群远端 endpoint/region/凭据） |
| `DELETE /{bucket}?replication` | 删除 bucket 复制规则（`204 No Content`） |
| `x-amz-replication-status` | 对象复制状态头：`PENDING`（待复制）、`COMPLETED`（已完成）、`FAILED`（重试耗尽失败）、`REPLICA`（目标端副本标记，防止循环复制） |

写入或删除匹配规则的对象时，系统会自动入队复制任务，由后台 `replication-worker` 按指数退避重试执行。

### 安全、STS、IAM 与多租户隔离

#### STS 临时凭证（`POST /sts`）

STS Query API 挂载在 `POST /sts`（同时在 `POST /` 上拦截包含 `Action=AssumeRole` 或 `Action=GetSessionToken` 的表单/查询请求），支持 SigV4（service 为 `sts` 或 `s3`）：

- **`AssumeRole`**：参数 `RoleArn`、`RoleSessionName`（2–64 字符）、可选 `DurationSeconds`（默认 `3600`，最大 `43200` 且不超过角色 `MaxSessionDurationSeconds`）、可选 `Policy`（会话内联裁剪策略 JSON）。校验调用方身份策略的 `sts:AssumeRole` 权限与目标角色信任策略（`AssumeRolePolicyJson`），且禁止跨租户 `AssumeRole`。
- **`GetSessionToken`**：参数可选 `DurationSeconds`（默认 `3600`，最大 `129600`）。仅允许永久凭证调用（临时凭证调用返回 `403 AccessDenied`）。
- 签发的临时凭证包含 `AccessKeyId`（`ASIA...` 前缀）、`SecretAccessKey`、`SessionToken` 和 `Expiration`。访问 S3 / IAM API 时需通过请求头 `x-amz-security-token`（或预签名查询参数 `X-Amz-Security-Token`）携带 `SessionToken`。

#### IAM REST API（`/api/iam/...`）

所有 `/api/iam/...` 端点均通过 SigV4 鉴权（接受 service `iam` 或 `s3`），按对应的 `iam:*` Action 和资源 ARN（`arn:aws:iam::means:...`）执行策略校验，并强制租户边界隔离：

| 方法与路径 | IAM Action | 说明 |
| --- | --- | --- |
| `GET /api/iam/users[?tenantId=...]` | `iam:ListUsers` | 列出 IAM 用户 |
| `POST /api/iam/users` | `iam:CreateUser` | 创建 IAM 用户（可绑定 `TenantId`、`AttachedPolicies`/`Policies`、`InlinePolicyJson`、`ConsoleRole`、`ConsolePassword`） |
| `GET /api/iam/users/{userName}` | `iam:GetUser` | 获取 IAM 用户详情 |
| `DELETE /api/iam/users/{userName}` | `iam:DeleteUser` | 删除 IAM 用户 |
| `POST /api/iam/users/{userName}/access-keys` | `iam:CreateAccessKey` | 为指定 IAM 用户创建 AccessKey |
| `GET /api/iam/roles[?tenantId=...]` | `iam:ListRoles` | 列出 IAM 角色 |
| `POST /api/iam/roles` | `iam:CreateRole` | 创建可被 STS 扮演的 IAM 角色（含信任策略 `AssumeRolePolicyJson`/`AssumeRolePolicyDocument` 与权限策略） |
| `GET /api/iam/roles/{roleName}` | `iam:GetRole` | 获取 IAM 角色详情 |
| `DELETE /api/iam/roles/{roleName}` | `iam:DeleteRole` | 删除 IAM 角色 |
| `GET /api/iam/policies[?tenantId=...]` | `iam:ListPolicies` | 列出托管 IAM 策略 |
| `GET /api/iam/policies/{policyName}` | `iam:GetPolicy` | 获取托管 IAM 策略 |
| `PUT /api/iam/policies/{policyName}` | `iam:PutPolicy` | 创建或更新托管 IAM 策略 |
| `DELETE /api/iam/policies/{policyName}` | `iam:DeletePolicy` | 删除托管 IAM 策略 |
| `POST /api/iam/access-keys/{accessKey}/rotate` | `iam:UpdateAccessKey` | 轮换指定 AccessKey（生成新密钥对，可通过 `DisableOldKey`/`DeactivateOldKey` 控制是否立即停用旧密钥，默认 `true`） |
| `GET /api/iam/tenants` | `iam:ListTenants` | 列出租户（租户凭证仅见自身租户） |
| `POST /api/iam/tenants` | `iam:CreateTenant` | 创建租户（仅全局凭证允许） |
| `DELETE /api/iam/tenants/{tenantId}` | `iam:DeleteTenant` | 删除租户（仅全局凭证允许） |

#### 多租户隔离（Per-Tenant Isolation）

- 创建 IAM 用户、角色、策略、AccessKey 和 STS 会话时均可绑定 `TenantId`。
- 租户凭证创建 bucket 时会自动归属该租户；`ListBuckets` 仅返回本租户的 bucket；跨租户访问其他租户的 bucket、IAM 实体或跨租户 `AssumeRole` 均直接拒绝（`403 AccessDenied`）。
- 授权评估顺序固定为：**SigV4 验签（含 STS token 与过期校验） → 租户隔离检查 → IAM/AccessKey 身份策略 → STS 会话策略 → Bucket Policy**，显式 `Deny` 始终优先。

### 目录语义

Means 不维护目录树，`dir/` 只是一个普通 key：

- 以 `/` 结尾的零字节对象可以写入、`HEAD`、删除，FUSE 客户端用它保存目录的 POSIX mode。
- 带 `delimiter=/` 的列举会把 `dir/` 折叠成 `CommonPrefixes`；用 `prefix=dir/` 列举时，`dir/` 自身出现在 `Contents` 中。这与 S3 一致。
- 重命名是 copy + delete，客户端负责递归。

## 上传完整性

AWS SDK 默认用 SigV4 streaming 上传对象：请求体被切成 `<hex-size>;chunk-signature=<sig>` 帧，末尾附带 `x-amz-checksum-*` 等 trailer，`Content-Encoding` 为 `aws-chunked`，真实载荷长度放在 `x-amz-decoded-content-length`。

`PutObject` 和 `UploadPart` 在写入存储前处理这一层：

- 识别 `x-amz-content-sha256: STREAMING-*`（或 `aws-chunked` + `x-amz-decoded-content-length`）并剥离帧头与 trailer，因此对象内容不会包含 `chunk-signature` 等框架字节。
- 解码后的字节数必须等于 `x-amz-decoded-content-length`，否则返回 `IncompleteBody`。连接在帧边界断开时，框架看起来是完整的但载荷是截断的，没有这项检查会静默写入损坏对象。
- 校验客户端携带的完整性值，不匹配则拒绝写入：trailer 或请求头里的 `x-amz-checksum-crc32`、`x-amz-checksum-crc32c`、`x-amz-checksum-crc64nvme`、`x-amz-checksum-sha1`、`x-amz-checksum-sha256`，以及 `Content-MD5`。
- 响应回显协商到的 `x-amz-checksum-*`，让 SDK 侧的上传校验闭环。

Means 不识别的 checksum 算法会被忽略而不是拒绝，这样更新的客户端仍能上传，只是少了服务端校验。存储的 checksum 目前不会在 `GetObject`/`HeadObject` 上回显，因此 `x-amz-checksum-mode: ENABLED` 的读取不做校验。

## Multipart 规则

- `partNumber` 范围：`1..10000`。
- 非最终 part 至少 `5 MiB`。
- SDK 默认 part size：`16 MiB`。
- `CompleteMultipartUpload` 要求 part 编号升序且 ETag 匹配。
- Means 不模拟 AWS `CompleteMultipartUpload` 的 `200 OK` 内嵌错误边缘行为；失败直接返回 4xx XML 错误。

## 错误模型

S3 数据面统一返回 XML 错误：

```xml
<Error>
  <Code>NoSuchKey</Code>
  <Message>...</Message>
  <Resource>/bucket/key</Resource>
  <RequestId>...</RequestId>
</Error>
```

常见错误：

| Code | HTTP | 场景 |
| --- | --- | --- |
| `AccessDenied` | 403 | 未认证、租户隔离拒绝、IAM/STS/Bucket policy 不允许、Object Lock 合规阻止删除、presign 过期或参数不完整 |
| `SignatureDoesNotMatch` | 403 | 方法、path、query、host、signed headers 或 secret 不匹配 |
| `ExpiredToken` | 403 | STS 临时凭证已过期 |
| `InvalidToken` | 403 | STS 临时凭证缺少或携带了错误的 `x-amz-security-token` / `X-Amz-Security-Token`，或永久凭证携带了 security token |
| `NoSuchBucket` | 404 | bucket 不存在 |
| `NoSuchKey` | 404 | object 不存在 |
| `NoSuchVersion` | 404 | versionId 不存在 |
| `ServerSideEncryptionConfigurationNotFoundError` | 404 | bucket 未配置默认 SSE |
| `ObjectLockConfigurationNotFoundError` | 404 | bucket 未启用/未配置 Object Lock |
| `NoSuchObjectLockConfiguration` | 404 | 对象版本未配置 retention 或 legal-hold |
| `ReplicationConfigurationNotFoundError` | 404 | bucket 未配置 replication 规则 |
| `BucketAlreadyExists` | 409 | bucket 已存在 |
| `BucketNotEmpty` | 409 | 删除非空 bucket |
| `QuotaExceeded` | 403 | 超出 bucket 或 tenant 硬配额（字节数或对象数） |
| `InvalidArgument` | 400 | bucket/key 命名、range、参数非法 |
| `InvalidStorageClass` | 400 | `x-amz-storage-class` 不在支持的存储类别列表中 |
| `InvalidRetentionPeriod` | 400 | Object Lock 保留期无效或试图缩短未到期的保留期 |
| `IncompleteBody` | 400 | 上传字节数与 `x-amz-decoded-content-length` 不一致，或 `aws-chunked` 请求体被截断 |
| `XAmzContentChecksumMismatch` | 400 | `x-amz-checksum-*`（trailer 或请求头）与实际载荷不匹配 |
| `BadDigest` | 400 | `Content-MD5` 与实际载荷不匹配 |
| `InvalidDigest` | 400 | `Content-MD5` 不是合法的 base64 128-bit digest |
| `InvalidPart` | 400 | multipart complete 的 part 或 ETag 不匹配 |
| `InvalidPartOrder` | 400 | multipart complete part 顺序错误 |
| `EntityTooSmall` | 400 | 非最终 multipart part 小于 5 MiB |
| `EntityTooLarge` | 413 | 请求体超过配置限制 |
| `MalformedXML` | 400 | 请求 XML 结构非法，例如 `Delete` 缺少 `Object` 或超过 1000 条 |
| `NotImplemented` | 501 | 未实现的 subresource，或不支持的 ACL grant |
| `SlowDown` | 503 | 上传并发或 API 固定窗口限流 |

Console API 错误为 JSON，不使用 XML。

## Policy Action、Condition 操作符与上下文键

Bucket Policy、IAM 身份策略、STS 信任策略与 STS 会话策略均由 `BucketPolicyEvaluator` 统一评估，支持 `Allow`/`Deny`、`Principal`、`Action`（通配符）、`Resource`（ARN 或简写）以及 `Condition`。

### 支持的 S3 Action

- 服务与存储桶：`s3:ListAllMyBuckets`、`s3:CreateBucket`、`s3:DeleteBucket`、`s3:ListBucket`、`s3:ListBucketVersions`、`s3:GetBucketLocation`、`s3:GetBucketAcl`、`s3:PutBucketAcl`、`s3:GetBucketVersioning`、`s3:PutBucketVersioning`、`s3:GetLifecycleConfiguration`、`s3:PutLifecycleConfiguration`、`s3:GetBucketCORS`、`s3:PutBucketCORS`、`s3:GetBucketNotification`、`s3:PutBucketNotification`、`s3:GetEncryptionConfiguration`、`s3:PutEncryptionConfiguration`、`s3:GetBucketObjectLockConfiguration`、`s3:PutBucketObjectLockConfiguration`、`s3:GetReplicationConfiguration`、`s3:PutReplicationConfiguration`
- 对象与分片：`s3:GetObject`、`s3:PutObject`、`s3:DeleteObject`、`s3:GetObjectTagging`、`s3:PutObjectTagging`、`s3:DeleteObjectTagging`、`s3:GetObjectAcl`、`s3:PutObjectAcl`、`s3:GetObjectRetention`、`s3:PutObjectRetention`、`s3:GetObjectLegalHold`、`s3:PutObjectLegalHold`、`s3:BypassGovernanceRetention`、`s3:ReplicateObject`、`s3:ReplicateDelete`、`s3:AbortMultipartUpload`、`s3:ListMultipartUploadParts`
- IAM / STS：`sts:AssumeRole`，以及 `/api/iam/...` 对应的 `iam:ListUsers`、`iam:CreateUser`、`iam:GetUser`、`iam:DeleteUser`、`iam:CreateAccessKey`、`iam:ListRoles`、`iam:CreateRole`、`iam:GetRole`、`iam:DeleteRole`、`iam:ListPolicies`、`iam:GetPolicy`、`iam:PutPolicy`、`iam:DeletePolicy`、`iam:UpdateAccessKey`、`iam:ListTenants`、`iam:CreateTenant`、`iam:DeleteTenant`

`DeleteObjects` 按每个 key 单独授权（并在携带 `x-amz-bypass-governance-retention: true` 时检查 `s3:BypassGovernanceRetention`）：被拒绝的 key 以 `<Error>` 条目返回，其余 key 正常删除，与 S3 的部分失败语义一致。

### 支持的 Policy `Condition` 操作符

| 类别 | 操作符 |
| --- | --- |
| 字符串 | `StringEquals`、`StringNotEquals`、`StringEqualsIgnoreCase`、`StringLike`、`StringNotLike`（`*` 和 `?` 通配符） |
| IP / CIDR | `IpAddress`、`NotIpAddress`（支持单 IP 与 IPv4/IPv6 CIDR） |
| 布尔 | `Bool` |
| 数值 | `NumericEquals`、`NumericNotEquals`、`NumericLessThan`、`NumericLessThanEquals`、`NumericGreaterThan`、`NumericGreaterThanEquals` |
| 时间 | `DateEquals`、`DateLessThan`、`DateLessThanEquals`、`DateGreaterThan`、`DateGreaterThanEquals`（ISO-8601 或 Unix epoch 秒） |
| ARN | `ArnEquals`、`ArnLike` |
| 修饰符 | 支持 `IfExists` 后缀（如 `StringEqualsIfExists`）以及 `ForAnyValue:` / `ForAllValues:` 前缀；未知操作符默认按 fail-closed 拒绝 |

### 支持的 `Condition` 上下文键

| 上下文键 | 说明 |
| --- | --- |
| `aws:SourceIp` | 经受信代理策略解析后的客户端 IP |
| `aws:SecureTransport` | 是否通过 HTTPS 访问（`"true"` / `"false"`） |
| `aws:CurrentTime` | 当前 UTC 时间（`yyyy-MM-dd'T'HH:mm:ss'Z'`） |
| `aws:EpochTime` | 当前 Unix 秒级时间戳 |
| `aws:PrincipalArn` | 调用方主体 ARN（IAM 用户/扮演角色/AccessKey） |
| `aws:username` | 调用方用户名（未绑定 IAM 用户时回退为 AccessKey） |
| `s3:prefix` | `ListObjects` / `ListObjectsV2` / `ListObjectVersions` 请求中的 `prefix` 查询参数 |
| `s3:x-amz-acl` | 写入请求中的 `x-amz-acl` 头 |
| `s3:x-amz-server-side-encryption` | 写入请求中的 `x-amz-server-side-encryption` 头 |
| `means:tenant` | 当前调用方所属的租户 ID |

## 客户端兼容性目标

| 客户端 | 目标验证范围 |
| --- | --- |
| AWS CLI | bucket/object/multipart/versioning/tagging/cors/lifecycle 基础命令 |
| boto3 | 同步 S3 client API smoke tests |
| aws-sdk-js v3 | S3Client command smoke tests |
| rclone | copy、sync、ls、cat、delete |
| MinIO Client (`mc`) | mb、cp、ls、cat、rm、stat |
| s3fs-fuse | mount、ls、read/write、mkdir/rmdir、mv、chmod |

辅助脚本位于 `scripts/compatibility/run-s3-client-matrix.ps1`。

### s3fs-fuse 挂载

s3fs 默认发送 ListObjects v1 并在启动时读取 bucket region，两者现在都已支持，因此不需要额外开关：

```bash
echo "ACCESS_KEY:SECRET_KEY" > ~/.passwd-s3fs
chmod 600 ~/.passwd-s3fs

s3fs my-bucket /mnt/means \
  -o passwd_file=~/.passwd-s3fs \
  -o url=https://api.means.local \
  -o use_path_request_style \
  -o endpoint=us-east-1
```

要点：

- `use_path_request_style` 用于未配置 bucket 子域的部署；使用 virtual-hosted-style 时可以省略。
- `endpoint` 必须与 `Means:S3:Region` 一致，否则 s3fs 会因签名 region 不匹配而重试失败。
- 同源 alias 部署时 `url` 需要包含 alias，例如 `https://example.com/s3`。
- `-o listobjectsv2` 可选：v1 与 v2 均受支持。
- s3fs 依赖 `x-amz-meta-*` 保存 mode/uid/gid/mtime，并用 CopyObject 更新它们；这些请求会重写对象元数据，不会保留旧版本以外的 ACL 信息。
