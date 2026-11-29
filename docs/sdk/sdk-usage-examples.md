# SDK 使用案例

Means 提供三类 SDK：

- `Means.Client`：C# SDK，适合 .NET 服务端、后台任务和 CLI。
- `@means/sdk`：浏览器安全 TypeScript SDK，不包含 SecretKey 签名能力。
- `@means/sdk-node`：Node.js 扩展，适合可信服务端生成签名请求和 presigned URL。

可运行示例位于 `SDKs/examples`：

- `SDKs/examples/csharp-basic`
- `SDKs/examples/csharp-aws-sdk`
- `SDKs/examples/typescript/node-basic.mjs`
- `SDKs/examples/typescript/aws-sdk-v3.mjs`
- `SDKs/examples/typescript/browser-presigned-upload.ts`

## 端点选择

SDK endpoint 必须指向 S3 数据面：

| 部署方式 | endpoint 示例 |
| --- | --- |
| 本地同源 alias | `http://localhost:5178/s3/` |
| 独立 path-style host | `https://api.means.local/` |
| 网关 path prefix | `https://storage.example.com/s3/` |
| virtual-hosted-style | `https://means.local/` 并设置 virtual hosted suffix |

如果 endpoint 指向 Console 根路径，而真实 S3 数据面在 `/s3`，预签名 PUT/GET 会打到错误路由。

## C#：基础对象操作

```csharp
using Means;

using var client = new MeansClient(new MeansClientOptions
{
    Endpoint = new Uri("http://localhost:5178/s3/"),
    Credentials = new MeansCredentials("meansadmin", "meansadminsecret"),
    ForcePathStyle = true
});

await client.CreateBucketAsync("photos");

await using var body = File.OpenRead("image.jpg");
await client.PutObjectAsync(
    "photos",
    "2026/image.jpg",
    body,
    contentType: "image/jpeg",
    metadata: new Dictionary<string, string> { ["origin"] = "camera" });

await using var downloaded = await client.GetObjectAsync("photos", "2026/image.jpg");
await using var output = File.Create("downloaded.jpg");
await downloaded.Content.CopyToAsync(output);
```

## C#：预签名上传和下载

```csharp
var putUrl = client.CreatePresignedPutUrl(
    "photos",
    "incoming/browser-upload.jpg",
    TimeSpan.FromMinutes(10));

var getUrl = client.CreatePresignedGetUrl(
    "photos",
    "incoming/browser-upload.jpg",
    TimeSpan.FromMinutes(10));

Console.WriteLine(putUrl.Url);
Console.WriteLine(getUrl.Url);
```

预签名 URL 最大有效期为 7 天。PUT URL 必须用 PUT 方法调用，GET URL 必须用 GET 方法调用。

## C#：Multipart 上传

```csharp
await using var largeFile = File.OpenRead("video.mp4");
var completed = await client.UploadObjectMultipartAsync(
    "photos",
    "videos/video.mp4",
    largeFile,
    contentType: "video/mp4");

Console.WriteLine(completed.ETag);
```

高阶 helper 默认使用 16 MiB part，并在失败时自动 abort。需要自定义调度、断点续传或 presigned part URL 时，使用 `InitiateMultipartUploadAsync`、`UploadPartAsync`、`CompleteMultipartUploadAsync` 等低阶 API。

## Node.js：可信服务端签名

```ts
import { MeansNodeClient } from "@means/sdk-node";

const client = new MeansNodeClient({
  endpoint: "http://localhost:5178/s3/",
  addressingStyle: "path",
  credentials: {
    accessKey: process.env.MEANS_ACCESS_KEY!,
    secretKey: process.env.MEANS_SECRET_KEY!,
  },
});

await client.putObject({
  bucket: "assets",
  key: "app/main.js",
  body: "console.log('means')",
  contentType: "application/javascript",
  cacheControl: "public, max-age=31536000, immutable",
});

const url = client.createPresignedGetUrl({
  bucket: "assets",
  key: "app/main.js",
  expiresIn: 900,
});
```

Node SDK 可以直接签名请求，也可以为浏览器端生成短期 presigned URL。

## 官方 AWS SDK：S3-compatible 接入

Means 的 S3 数据面可以通过官方 AWS S3 SDK 访问。示例位于 `SDKs/examples/csharp-aws-sdk` 和 `SDKs/examples/typescript/aws-sdk-v3.mjs`。

C# `AWSSDK.S3` 需要配置自定义 `ServiceURL`、签名 region 和 path-style：

```csharp
using Amazon.S3;

using var client = new AmazonS3Client(
    accessKey,
    secretKey,
    new AmazonS3Config
    {
        ServiceURL = "http://localhost:5178/s3/",
        AuthenticationRegion = "us-east-1",
        ForcePathStyle = true,
        UseHttp = true
    });
```

Node.js `@aws-sdk/client-s3` 同样需要自定义 endpoint 和 `forcePathStyle`：

```ts
import { S3Client } from "@aws-sdk/client-s3";

const client = new S3Client({
  endpoint: "http://localhost:5178/s3/",
  region: "us-east-1",
  forcePathStyle: true,
  credentials: {
    accessKeyId: process.env.MEANS_ACCESS_KEY!,
    secretAccessKey: process.env.MEANS_SECRET_KEY!,
  },
});
```

如果生产环境通过 `/s3/` 前缀暴露数据面，endpoint 也必须包含该路径；否则签名路径和实际路由会不一致。

在新的多节点或负载均衡部署里，建议先跑只读 preflight，再执行写入示例：

```bash
cd SDKs/examples/typescript
npm install
npm run check:s3

dotnet run --project SDKs/examples/csharp-aws-sdk/Means.AwsSdkExamples.csproj -- check
```

设置 `MEANS_BUCKET` 后，preflight 会额外生成一个 GET 预签名 URL 并检查 origin/path 是否保留 endpoint 的 `/s3/` 等前缀；该 URL 只生成不访问，不要求对象真实存在。可用 `MEANS_PRESIGN_KEY` 指定要检查的 object key。

## 多节点与负载均衡清单

- SDK 流量应指向稳定的 S3 数据面 VIP 或负载均衡地址，不要指向内部 shard RPC 节点。
- 本地、path prefix 或负载均衡部署默认保持 path-style；只有配置好 bucket DNS/TLS 后再切 virtual-hosted-style。
- 如果网关把数据面挂在 `/s3/`，客户端、presigner 和反向代理外部地址都必须保留这个 path prefix。
- 反向代理需要保留 `Host`、path、method、query string 和 URL encoding，因为 SigV4 会签名这些值。
- 客户端和生成 presigned URL 的服务端使用同一个 signing region，通常为 `us-east-1`。
- 浏览器或外部系统使用 presigned URL 时，生成 URL 的 SDK endpoint 应是它们可访问的公网/内网负载均衡 origin。

## 浏览器：只执行 presigned URL

浏览器端不能持有 SecretKey。推荐流程：

1. 浏览器向业务后端请求上传授权。
2. 业务后端使用 C# SDK 或 Node SDK 生成 presigned PUT URL。
3. 浏览器用 `@means/sdk` 执行 PUT。
4. 业务后端保存 object key 或返回 presigned GET URL。

```ts
import { putObjectToUrl } from "@means/sdk";

await putObjectToUrl(presignedPutUrl, file, {
  contentType: file.type || "application/octet-stream",
});
```

## Versioning 与 Lifecycle

```ts
await client.setBucketVersioning({ bucket: "assets", status: "Enabled" });

const versions = await client.listObjectVersions({
  bucket: "assets",
  prefix: "app/",
});

await client.putBucketLifecycle({
  bucket: "assets",
  configuration: {
    rules: [
      {
        id: "expire-temp",
        status: "Enabled",
        prefix: "tmp/",
        expirationDays: 7,
        noncurrentVersionExpirationDays: 3,
        abortIncompleteMultipartUploadDays: 1,
      },
    ],
  },
});
```

Lifecycle day 值必须是正整数。删除所有规则使用 `deleteBucketLifecycle` / `DeleteBucketLifecycleAsync`。

## STS 临时凭证（AssumeRole / GetSessionToken + SessionToken）

> 提示：`/sts` 与 `/api/iam/...` 挂载在服务根路径（如 `http://localhost:5178/`）。若 S3 数据面使用同源 `/s3/` 前缀，请用服务根地址实例化 STS/IAM 客户端，再用返回的临时凭证配合 S3 数据面 endpoint 访问对象。

### C#（`Means.Client`）

```csharp
using Means;

using var adminClient = new MeansClient(new MeansClientOptions
{
    Endpoint = new Uri("http://localhost:5178/"),
    Credentials = new MeansCredentials("meansadmin", "meansadminsecret"),
    ForcePathStyle = true
});

// 1) AssumeRole 获取带会话裁剪策略的临时凭证
var assumed = await adminClient.AssumeRoleAsync(
    roleArn: "arn:aws:iam::means:role/photo-reader",
    roleSessionName: "worker-1",
    durationSeconds: 1800);

// 2) 或直接调用 GetSessionToken 获取短期会话凭证
var session = await adminClient.GetSessionTokenAsync(durationSeconds: 3600);

// 使用 SessionToken 访问 S3 数据面（自动附加 x-amz-security-token / X-Amz-Security-Token）
using var tempClient = new MeansClient(new MeansClientOptions
{
    Endpoint = new Uri("http://localhost:5178/s3/"),
    Credentials = assumed.Credentials.ToMeansCredentials(),
    // 等价于 new MeansCredentials(accessKeyId, secretAccessKey, sessionToken)
    ForcePathStyle = true
});

var listed = await tempClient.ListObjectsAsync("photos", prefix: "2026/");
var tempUrl = tempClient.CreatePresignedGetUrl("photos", "2026/image.jpg", TimeSpan.FromMinutes(10));
Console.WriteLine($"{listed.Objects.Count} objects, url={tempUrl.Url}");
```

### Node.js（`@means/sdk-node`）与 TypeScript（`@means/sdk`）

```ts
import { MeansNodeClient, fromStsCredentials } from "@means/sdk-node";

const stsClient = new MeansNodeClient({
  endpoint: "http://localhost:5178/",
  credentials: {
    accessKey: process.env.MEANS_ACCESS_KEY!,
    secretKey: process.env.MEANS_SECRET_KEY!,
  },
});

const assumed = await stsClient.assumeRole({
  roleArn: "arn:aws:iam::means:role/photo-reader",
  roleSessionName: "worker-1",
  durationSeconds: 1800,
});

// 或获取短期会话令牌：
const session = await stsClient.getSessionToken({ durationSeconds: 3600 });

// 用临时凭证构造数据面客户端（自动附加 x-amz-security-token）
const tempS3 = new MeansNodeClient({
  endpoint: "http://localhost:5178/s3/",
  addressingStyle: "path",
  credentials: fromStsCredentials(assumed.credentials),
  // 等价于 { accessKey, secretKey, sessionToken }
});

const objects = await tempS3.listObjects({ bucket: "photos", prefix: "2026/" });
console.log(objects.objects.length, session.credentials.expiration);
```

`@means/sdk`（浏览器安全共享包）同时导出 `MeansClient` 及全部 STS/IAM/Object Lock 类型与方法，可搭配自定义 `signer` 在受控环境使用；浏览器端不应内嵌永久或高权限 `secretKey`。

## IAM 管理与 AccessKey 轮换（RotateAccessKey）

### C#（`Means.Client`）

```csharp
var readOnlyPolicy = """
{
  "Version": "2012-10-17",
  "Statement": [
    { "Effect": "Allow", "Action": ["s3:ListBucket", "s3:GetObject"], "Resource": ["arn:aws:s3:::photos", "arn:aws:s3:::photos/*"] }
  ]
}
""";

var trustPolicy = """
{
  "Version": "2012-10-17",
  "Statement": [
    { "Effect": "Allow", "Principal": { "AWS": "*" }, "Action": "sts:AssumeRole" }
  ]
}
""";

await adminClient.PutIamPolicyAsync("photos-readonly", readOnlyPolicy, description: "Read-only access to photos");

await adminClient.CreateIamUserAsync(new CreateIamUserOptions
{
    UserName = "alice",
    TenantId = "tenant-a",
    Policies = new[] { "photos-readonly" }
});

await adminClient.CreateIamRoleAsync(new CreateIamRoleOptions
{
    RoleName = "photo-reader",
    TenantId = "tenant-a",
    AssumeRolePolicyDocument = trustPolicy,
    Policies = new[] { "photos-readonly" },
    MaxSessionDurationSeconds = 3600
});

// 轮换已有 AccessKey（默认立即停用旧密钥；设 DeactivateOldKey = false 可先保留过渡）
var rotated = await adminClient.RotateAccessKeyAsync(
    "AKIAOLDKEYEXAMPLE",
    new RotateAccessKeyOptions { DeactivateOldKey = true });

Console.WriteLine($"New key: {rotated.AccessKey} (previous: {rotated.PreviousAccessKey})");
```

### TypeScript / Node.js（`@means/sdk` / `@means/sdk-node`）

```ts
await stsClient.putIamPolicy({
  policyName: "photos-readonly",
  description: "Read-only access to photos",
  document: JSON.stringify({
    Version: "2012-10-17",
    Statement: [
      {
        Effect: "Allow",
        Action: ["s3:ListBucket", "s3:GetObject"],
        Resource: ["arn:aws:s3:::photos", "arn:aws:s3:::photos/*"],
      },
    ],
  }),
});

await stsClient.createIamUser({
  userName: "alice",
  tenantId: "tenant-a",
  policies: ["photos-readonly"],
});

await stsClient.createIamRole({
  roleName: "photo-reader",
  tenantId: "tenant-a",
  assumeRolePolicyDocument: JSON.stringify({
    Version: "2012-10-17",
    Statement: [{ Effect: "Allow", Principal: { AWS: "*" }, Action: "sts:AssumeRole" }],
  }),
  policies: ["photos-readonly"],
  maxSessionDurationSeconds: 3600,
});

const rotated = await stsClient.rotateAccessKey({
  accessKey: "AKIAOLDKEYEXAMPLE",
  deactivateOldKey: true,
});

console.log(rotated.accessKey, rotated.secretKey);
```

## Object Lock（默认保留策略、对象 Retention 与 Legal Hold）

### C#（`Means.Client`）

```csharp
// 1) 创建启用 Object Lock 的 bucket
await client.CreateBucketAsync("compliance-archive", objectLockEnabledForBucket: true);

// 2) 配置 bucket 级默认保留策略
await client.PutObjectLockConfigurationAsync(
    "compliance-archive",
    new ObjectLockConfiguration
    {
        ObjectLockEnabled = "Enabled",
        Rule = new ObjectLockRule
        {
            DefaultRetention = new ObjectLockDefaultRetention
            {
                Mode = "GOVERNANCE",
                Days = 30
            }
        }
    });

// 3) 上传对象并单独设置 Retention 与 Legal Hold
using var stream = new MemoryStream("immutable-record"u8.ToArray());
var uploaded = await client.PutObjectAsync("compliance-archive", "audit/2026.txt", stream, "text/plain");

await client.PutObjectRetentionAsync(
    "compliance-archive",
    "audit/2026.txt",
    new ObjectRetention
    {
        Mode = "GOVERNANCE",
        RetainUntilDate = DateTimeOffset.UtcNow.AddDays(90)
    },
    versionId: uploaded.VersionId);

await client.PutObjectLegalHoldAsync(
    "compliance-archive",
    "audit/2026.txt",
    status: "ON",
    versionId: uploaded.VersionId);
```

### TypeScript / Node.js（`@means/sdk` / `@means/sdk-node`）

```ts
await client.createBucket({
  bucket: "compliance-archive",
  objectLockEnabledForBucket: true,
});

await client.putObjectLockConfiguration({
  bucket: "compliance-archive",
  configuration: {
    objectLockEnabled: "Enabled",
    rule: {
      defaultRetention: {
        mode: "GOVERNANCE",
        days: 30,
      },
    },
  },
});

const uploaded = await client.putObject({
  bucket: "compliance-archive",
  key: "audit/2026.txt",
  body: "immutable-record",
  contentType: "text/plain",
});

await client.putObjectRetention({
  bucket: "compliance-archive",
  key: "audit/2026.txt",
  versionId: uploaded.versionId,
  retention: {
    mode: "GOVERNANCE",
    retainUntilDate: new Date(Date.now() + 90 * 24 * 60 * 60 * 1000),
  },
});

await client.putObjectLegalHold({
  bucket: "compliance-archive",
  key: "audit/2026.txt",
  versionId: uploaded.versionId,
  status: "ON",
});
```

## 常见 SDK 排查

| 问题 | 检查项 |
| --- | --- |
| `SignatureDoesNotMatch` | endpoint host/path、请求方法、query、region、service、系统时间 |
| `ExpiredToken` / `InvalidToken` | STS 临时凭证是否过期；请求是否携带了对应的 `sessionToken`（永久凭证不能带 token） |
| STS/IAM 请求返回 404 | `assumeRole`/`getSessionToken`/IAM API 需指向根地址（如 `http://host:5178/`），不含 `/s3/` 后缀 |
| presigned PUT 返回 404 | endpoint 是否包含真实 S3 数据面路径，例如 `/s3/` |
| presigned URL 在负载均衡后失败 | presigner 是否使用外部可达 origin，代理是否保留 host/path/query |
| 浏览器上传 403 | presigned URL 是否过期，method 是否为 PUT，bucket policy 是否允许 |
| CORS preflight 失败 | bucket CORS 是否包含来源、方法、header |
| Multipart complete 失败 | part 顺序、ETag、非最终 part 是否至少 5 MiB |
| 删除受保护对象返回 403 | 对象是否处于 Legal Hold `ON` 或有效 `GOVERNANCE`/`COMPLIANCE` 保留期内 |
