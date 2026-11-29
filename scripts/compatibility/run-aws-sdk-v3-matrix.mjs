#!/usr/bin/env node
/**
 * Comprehensive AWS SDK for JavaScript v3 (@aws-sdk/client-s3 + @aws-sdk/s3-request-presigner)
 * S3 compatibility matrix runner for Means.
 *
 * Usage:
 *   node scripts/compatibility/run-aws-sdk-v3-matrix.mjs \
 *     --endpoint http://127.0.0.1:5000/s3 \
 *     --access-key meansadmin \
 *     --secret-key meansadminsecret \
 *     --region us-east-1
 */

import assert from "node:assert/strict";
import crypto from "node:crypto";
import { createRequire } from "node:module";
import path from "node:path";
import { Readable } from "node:stream";
import { fileURLToPath, pathToFileURL } from "node:url";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(__dirname, "..", "..");

async function loadSdkModules() {
  const candidateDirs = [
    process.cwd(),
    __dirname,
    path.join(repoRoot, "SDKs", "examples", "typescript"),
  ];

  for (const dir of candidateDirs) {
    try {
      const req = createRequire(path.join(dir, "package.json"));
      const clientS3Path = req.resolve("@aws-sdk/client-s3");
      const presignerPath = req.resolve("@aws-sdk/s3-request-presigner");
      const clientS3 = await import(pathToFileURL(clientS3Path).href);
      const presigner = await import(pathToFileURL(presignerPath).href);
      return { clientS3, presigner };
    } catch {
      // Try next candidate resolution directory.
    }
  }

  throw new Error(
    "Unable to resolve '@aws-sdk/client-s3' and '@aws-sdk/s3-request-presigner'. " +
      "Run `npm ci` in `SDKs/examples/typescript` (or install both packages in your Node path).",
  );
}

function parseArgs(argv) {
  const options = {
    endpoint: process.env.MEANS_ENDPOINT ?? "http://127.0.0.1:5000/s3",
    accessKey: process.env.MEANS_ACCESS_KEY ?? process.env.AWS_ACCESS_KEY_ID ?? "meansadmin",
    secretKey: process.env.MEANS_SECRET_KEY ?? process.env.AWS_SECRET_ACCESS_KEY ?? "meansadminsecret",
    region: process.env.AWS_REGION ?? process.env.AWS_DEFAULT_REGION ?? "us-east-1",
    bucketPrefix: process.env.MEANS_BUCKET_PREFIX ?? "jsv3",
    json: false,
  };

  for (let i = 0; i < argv.length; i += 1) {
    const arg = argv[i];
    if (arg === "--endpoint" && argv[i + 1]) {
      options.endpoint = argv[++i];
    } else if (arg.startsWith("--endpoint=")) {
      options.endpoint = arg.slice("--endpoint=".length);
    } else if (arg === "--access-key" && argv[i + 1]) {
      options.accessKey = argv[++i];
    } else if (arg.startsWith("--access-key=")) {
      options.accessKey = arg.slice("--access-key=".length);
    } else if (arg === "--secret-key" && argv[i + 1]) {
      options.secretKey = argv[++i];
    } else if (arg.startsWith("--secret-key=")) {
      options.secretKey = arg.slice("--secret-key=".length);
    } else if (arg === "--region" && argv[i + 1]) {
      options.region = argv[++i];
    } else if (arg.startsWith("--region=")) {
      options.region = arg.slice("--region=".length);
    } else if (arg === "--bucket-prefix" && argv[i + 1]) {
      options.bucketPrefix = argv[++i];
    } else if (arg.startsWith("--bucket-prefix=")) {
      options.bucketPrefix = arg.slice("--bucket-prefix=".length);
    } else if (arg === "--json") {
      options.json = true;
    } else if (arg === "--help" || arg === "-h") {
      console.log(
        "Usage: node run-aws-sdk-v3-matrix.mjs [--endpoint URL] [--access-key KEY] [--secret-key SECRET] [--region REGION] [--bucket-prefix PREFIX] [--json]",
      );
      process.exit(0);
    }
  }

  return options;
}

function md5Hex(buffer) {
  return crypto.createHash("md5").update(buffer).digest("hex");
}

async function bodyToBuffer(body) {
  if (!body) {
    return Buffer.alloc(0);
  }
  if (typeof body.transformToByteArray === "function") {
    return Buffer.from(await body.transformToByteArray());
  }
  const chunks = [];
  for await (const chunk of body) {
    chunks.push(Buffer.isBuffer(chunk) ? chunk : Buffer.from(chunk));
  }
  return Buffer.concat(chunks);
}

async function expectS3Status(promise, expectedStatus) {
  let caught = null;
  try {
    await promise;
  } catch (error) {
    caught = error;
  }
  assert.ok(caught, `Expected S3 error with HTTP status ${expectedStatus}, but call succeeded.`);
  const actualStatus = caught?.$metadata?.httpStatusCode;
  assert.equal(
    actualStatus,
    expectedStatus,
    `Expected HTTP ${expectedStatus} but got ${actualStatus} (${caught?.name}: ${caught?.message})`,
  );
  return caught;
}

async function main() {
  const options = parseArgs(process.argv.slice(2));
  const { clientS3, presigner } = await loadSdkModules();

  const {
    AbortMultipartUploadCommand,
    CompleteMultipartUploadCommand,
    CopyObjectCommand,
    CreateBucketCommand,
    CreateMultipartUploadCommand,
    DeleteBucketCommand,
    DeleteBucketCorsCommand,
    DeleteBucketEncryptionCommand,
    DeleteBucketLifecycleCommand,
    DeleteBucketPolicyCommand,
    DeleteBucketReplicationCommand,
    DeleteObjectCommand,
    DeleteObjectsCommand,
    DeleteObjectTaggingCommand,
    GetBucketAclCommand,
    GetBucketCorsCommand,
    GetBucketEncryptionCommand,
    GetBucketLifecycleConfigurationCommand,
    GetBucketLocationCommand,
    GetBucketPolicyCommand,
    GetBucketReplicationCommand,
    GetBucketVersioningCommand,
    GetObjectCommand,
    GetObjectLegalHoldCommand,
    GetObjectLockConfigurationCommand,
    GetObjectRetentionCommand,
    GetObjectTaggingCommand,
    HeadBucketCommand,
    HeadObjectCommand,
    ListBucketsCommand,
    ListMultipartUploadsCommand,
    ListObjectsCommand,
    ListObjectsV2Command,
    ListObjectVersionsCommand,
    ListPartsCommand,
    PutBucketCorsCommand,
    PutBucketEncryptionCommand,
    PutBucketLifecycleConfigurationCommand,
    PutBucketPolicyCommand,
    PutBucketReplicationCommand,
    PutBucketVersioningCommand,
    PutObjectCommand,
    PutObjectLegalHoldCommand,
    PutObjectLockConfigurationCommand,
    PutObjectTaggingCommand,
    S3Client,
    UploadPartCommand,
    UploadPartCopyCommand,
  } = clientS3;
  const { getSignedUrl } = presigner;

  const client = new S3Client({
    endpoint: options.endpoint,
    region: options.region,
    forcePathStyle: true,
    credentials: {
      accessKeyId: options.accessKey,
      secretAccessKey: options.secretKey,
    },
  });

  const createdBuckets = [];
  const newBucket = (tag) => {
    const suffix = crypto.randomBytes(4).toString("hex");
    const name = `${options.bucketPrefix}-${tag}-${suffix}`.toLowerCase().replace(/[^a-z0-9-]/g, "-");
    createdBuckets.push(name);
    return name;
  };

  async function cleanupBucket(bucket) {
    try {
      const uploads = await client.send(new ListMultipartUploadsCommand({ Bucket: bucket }));
      for (const upload of uploads.Uploads ?? []) {
        await client
          .send(new AbortMultipartUploadCommand({ Bucket: bucket, Key: upload.Key, UploadId: upload.UploadId }))
          .catch(() => {});
      }
    } catch {
      // Ignore cleanup errors.
    }

    try {
      const versions = await client.send(new ListObjectVersionsCommand({ Bucket: bucket }));
      for (const ver of versions.Versions ?? []) {
        await client
          .send(
            new DeleteObjectCommand({
              Bucket: bucket,
              Key: ver.Key,
              VersionId: ver.VersionId,
              BypassGovernanceRetention: true,
            }),
          )
          .catch(() => {});
      }
      for (const marker of versions.DeleteMarkers ?? []) {
        await client
          .send(new DeleteObjectCommand({ Bucket: bucket, Key: marker.Key, VersionId: marker.VersionId }))
          .catch(() => {});
      }
    } catch {
      // Ignore cleanup errors.
    }

    try {
      const listed = await client.send(new ListObjectsV2Command({ Bucket: bucket }));
      for (const obj of listed.Contents ?? []) {
        await client.send(new DeleteObjectCommand({ Bucket: bucket, Key: obj.Key })).catch(() => {});
      }
    } catch {
      // Ignore cleanup errors.
    }

    await client.send(new DeleteBucketCommand({ Bucket: bucket })).catch(() => {});
  }

  const cases = [
    {
      name: "bucket-lifecycle",
      fn: async () => {
        const bucket = newBucket("lifecycle");
        await client.send(new CreateBucketCommand({ Bucket: bucket }));
        await client.send(new HeadBucketCommand({ Bucket: bucket }));

        const loc = await client.send(new GetBucketLocationCommand({ Bucket: bucket }));
        assert.equal(loc.$metadata.httpStatusCode, 200);

        const buckets = await client.send(new ListBucketsCommand({}));
        assert.ok((buckets.Buckets ?? []).some((b) => b.Name === bucket));

        const acl = await client.send(new GetBucketAclCommand({ Bucket: bucket }));
        assert.ok(acl.Owner?.ID);

        await client.send(new DeleteBucketCommand({ Bucket: bucket }));
        await expectS3Status(client.send(new HeadBucketCommand({ Bucket: bucket })), 404);
      },
    },
    {
      name: "object-crud-streaming-range-conditionals-copy",
      fn: async () => {
        const bucket = newBucket("crud");
        await client.send(new CreateBucketCommand({ Bucket: bucket }));

        // Small text with metadata
        const smallText = "Hello from official AWS SDK for JS v3!";
        const putSmall = await client.send(
          new PutObjectCommand({
            Bucket: bucket,
            Key: "docs/small.txt",
            Body: smallText,
            ContentType: "text/plain; charset=utf-8",
            Metadata: { author: "means-jsv3", suite: "compat-matrix" },
          }),
        );
        assert.ok(putSmall.ETag);

        const headSmall = await client.send(new HeadObjectCommand({ Bucket: bucket, Key: "docs/small.txt" }));
        assert.equal(headSmall.ContentLength, Buffer.byteLength(smallText));
        assert.equal(headSmall.Metadata?.author, "means-jsv3");
        assert.equal(headSmall.ETag, putSmall.ETag);

        const getSmall = await client.send(new GetObjectCommand({ Bucket: bucket, Key: "docs/small.txt" }));
        assert.equal((await bodyToBuffer(getSmall.Body)).toString("utf8"), smallText);

        // Empty object
        await client.send(new PutObjectCommand({ Bucket: bucket, Key: "empty.bin", Body: Buffer.alloc(0) }));
        const getEmpty = await client.send(new GetObjectCommand({ Bucket: bucket, Key: "empty.bin" }));
        assert.equal((await bodyToBuffer(getEmpty.Body)).length, 0);

        // Large binary > 256 KiB
        const largeBuf = crypto.randomBytes(384 * 1024 + 97);
        const putLarge = await client.send(
          new PutObjectCommand({
            Bucket: bucket,
            Key: "large/blob.bin",
            Body: largeBuf,
            ContentType: "application/octet-stream",
          }),
        );
        assert.equal(putLarge.ETag, `"${md5Hex(largeBuf)}"`);

        const getLarge = await client.send(new GetObjectCommand({ Bucket: bucket, Key: "large/blob.bin" }));
        assert.deepEqual(await bodyToBuffer(getLarge.Body), largeBuf);

        // Range GET
        const rangeRes = await client.send(
          new GetObjectCommand({ Bucket: bucket, Key: "large/blob.bin", Range: "bytes=1000-2023" }),
        );
        assert.equal(rangeRes.$metadata.httpStatusCode, 206);
        assert.deepEqual(await bodyToBuffer(rangeRes.Body), largeBuf.subarray(1000, 2024));

        // Conditional If-Match / If-None-Match
        const matchOk = await client.send(
          new GetObjectCommand({ Bucket: bucket, Key: "docs/small.txt", IfMatch: putSmall.ETag }),
        );
        assert.equal((await bodyToBuffer(matchOk.Body)).toString("utf8"), smallText);

        await expectS3Status(
          client.send(
            new GetObjectCommand({
              Bucket: bucket,
              Key: "docs/small.txt",
              IfMatch: '"00000000000000000000000000000000"',
            }),
          ),
          412,
        );

        await expectS3Status(
          client.send(new GetObjectCommand({ Bucket: bucket, Key: "docs/small.txt", IfNoneMatch: putSmall.ETag })),
          304,
        );

        // CopyObject COPY & REPLACE
        await client.send(
          new CopyObjectCommand({
            Bucket: bucket,
            Key: "copies/preserved.txt",
            CopySource: `${bucket}/docs/small.txt`,
            MetadataDirective: "COPY",
          }),
        );
        const preservedHead = await client.send(new HeadObjectCommand({ Bucket: bucket, Key: "copies/preserved.txt" }));
        assert.equal(preservedHead.Metadata?.author, "means-jsv3");

        await client.send(
          new CopyObjectCommand({
            Bucket: bucket,
            Key: "copies/replaced.json",
            CopySource: `${bucket}/docs/small.txt`,
            MetadataDirective: "REPLACE",
            ContentType: "application/json",
            Metadata: { replaced: "true" },
          }),
        );
        const replacedHead = await client.send(new HeadObjectCommand({ Bucket: bucket, Key: "copies/replaced.json" }));
        assert.equal(replacedHead.ContentType, "application/json");
        assert.equal(replacedHead.Metadata?.replaced, "true");
        assert.equal(replacedHead.Metadata?.author, undefined);
      },
    },
    {
      name: "listings-v1-v2-pagination-versions",
      fn: async () => {
        const bucket = newBucket("list");
        await client.send(new CreateBucketCommand({ Bucket: bucket }));
        await client.send(
          new PutBucketVersioningCommand({
            Bucket: bucket,
            VersioningConfiguration: { Status: "Enabled" },
          }),
        );

        for (const key of ["a/1.txt", "a/2.txt", "a/sub/3.txt", "b/1.txt", "root-1.txt", "root-2.txt"]) {
          await client.send(new PutObjectCommand({ Bucket: bucket, Key: key, Body: key }));
        }
        await client.send(new PutObjectCommand({ Bucket: bucket, Key: "root-1.txt", Body: "root-1-v2" }));
        await client.send(new DeleteObjectCommand({ Bucket: bucket, Key: "root-2.txt" }));

        // ListObjects v1 with delimiter
        const v1 = await client.send(new ListObjectsCommand({ Bucket: bucket, Delimiter: "/" }));
        assert.ok((v1.CommonPrefixes ?? []).some((p) => p.Prefix === "a/"));
        assert.ok((v1.CommonPrefixes ?? []).some((p) => p.Prefix === "b/"));

        // ListObjects v1 with marker pagination
        const v1p1 = await client.send(new ListObjectsCommand({ Bucket: bucket, Prefix: "a/", MaxKeys: 2 }));
        assert.equal(v1p1.Contents?.length, 2);
        assert.equal(v1p1.IsTruncated, true);
        const marker = v1p1.NextMarker ?? v1p1.Contents[v1p1.Contents.length - 1].Key;
        const v1p2 = await client.send(
          new ListObjectsCommand({ Bucket: bucket, Prefix: "a/", Marker: marker, MaxKeys: 2 }),
        );
        assert.equal(v1p2.Contents?.length, 1);
        assert.equal(v1p2.Contents[0].Key, "a/sub/3.txt");

        // ListObjectsV2 pagination & StartAfter
        const allKeys = [];
        let token;
        do {
          const page = await client.send(
            new ListObjectsV2Command({ Bucket: bucket, MaxKeys: 2, ContinuationToken: token }),
          );
          for (const item of page.Contents ?? []) {
            allKeys.push(item.Key);
          }
          token = page.IsTruncated ? page.NextContinuationToken : undefined;
        } while (token);
        assert.deepEqual(allKeys, ["a/1.txt", "a/2.txt", "a/sub/3.txt", "b/1.txt", "root-1.txt"]);

        const startAfter = await client.send(new ListObjectsV2Command({ Bucket: bucket, StartAfter: "b/1.txt" }));
        assert.deepEqual(
          (startAfter.Contents ?? []).map((o) => o.Key),
          ["root-1.txt"],
        );

        // ListObjectVersions
        const versions = await client.send(new ListObjectVersionsCommand({ Bucket: bucket, Prefix: "root-" }));
        assert.equal((versions.Versions ?? []).filter((v) => v.Key === "root-1.txt").length, 2);
        assert.equal((versions.DeleteMarkers ?? []).filter((m) => m.Key === "root-2.txt").length, 1);
      },
    },
    {
      name: "multipart-upload-copy-part-list-complete-abort",
      fn: async () => {
        const bucket = newBucket("mpu");
        await client.send(new CreateBucketCommand({ Bucket: bucket }));

        const seedData = Buffer.from("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz", "utf8");
        await client.send(new PutObjectCommand({ Bucket: bucket, Key: "seed/source.bin", Body: seedData }));

        const created = await client.send(
          new CreateMultipartUploadCommand({
            Bucket: bucket,
            Key: "assembled/file.bin",
            ContentType: "application/octet-stream",
            Metadata: { flow: "jsv3-mpu" },
          }),
        );
        assert.ok(created.UploadId);

        // Part 1 >= 5 MiB (S3 minimum non-last part size)
        const part1Buf = crypto.randomBytes(5 * 1024 * 1024);
        const part1 = await client.send(
          new UploadPartCommand({
            Bucket: bucket,
            Key: "assembled/file.bin",
            UploadId: created.UploadId,
            PartNumber: 1,
            Body: part1Buf,
          }),
        );
        assert.ok(part1.ETag);

        // Part 2 via UploadPartCopy with range
        const part2 = await client.send(
          new UploadPartCopyCommand({
            Bucket: bucket,
            Key: "assembled/file.bin",
            UploadId: created.UploadId,
            PartNumber: 2,
            CopySource: `${bucket}/seed/source.bin`,
            CopySourceRange: "bytes=10-35",
          }),
        );
        assert.ok(part2.CopyPartResult?.ETag);

        const parts = await client.send(
          new ListPartsCommand({ Bucket: bucket, Key: "assembled/file.bin", UploadId: created.UploadId }),
        );
        assert.equal(parts.Parts?.length, 2);
        assert.equal(parts.Parts[1].Size, 26);

        const uploads = await client.send(new ListMultipartUploadsCommand({ Bucket: bucket }));
        assert.ok((uploads.Uploads ?? []).some((u) => u.UploadId === created.UploadId));

        await client.send(
          new CompleteMultipartUploadCommand({
            Bucket: bucket,
            Key: "assembled/file.bin",
            UploadId: created.UploadId,
            MultipartUpload: {
              Parts: [
                { PartNumber: 1, ETag: part1.ETag },
                { PartNumber: 2, ETag: part2.CopyPartResult.ETag },
              ],
            },
          }),
        );

        const assembled = await client.send(new GetObjectCommand({ Bucket: bucket, Key: "assembled/file.bin" }));
        const expected = Buffer.concat([part1Buf, seedData.subarray(10, 36)]);
        assert.deepEqual(await bodyToBuffer(assembled.Body), expected);
        assert.equal(assembled.Metadata?.flow, "jsv3-mpu");

        // Abort flow
        const toAbort = await client.send(
          new CreateMultipartUploadCommand({ Bucket: bucket, Key: "assembled/aborted.bin" }),
        );
        await client.send(
          new UploadPartCommand({
            Bucket: bucket,
            Key: "assembled/aborted.bin",
            UploadId: toAbort.UploadId,
            PartNumber: 1,
            Body: Buffer.from("discard"),
          }),
        );
        await client.send(
          new AbortMultipartUploadCommand({
            Bucket: bucket,
            Key: "assembled/aborted.bin",
            UploadId: toAbort.UploadId,
          }),
        );
        const remainingUploads = await client.send(new ListMultipartUploadsCommand({ Bucket: bucket }));
        assert.ok(!(remainingUploads.Uploads ?? []).some((u) => u.UploadId === toAbort.UploadId));
      },
    },
    {
      name: "batch-delete-quiet-false-and-true",
      fn: async () => {
        const bucket = newBucket("bdel");
        await client.send(new CreateBucketCommand({ Bucket: bucket }));
        for (const key of ["k1.txt", "k2.txt", "k3.txt", "k4.txt"]) {
          await client.send(new PutObjectCommand({ Bucket: bucket, Key: key, Body: key }));
        }

        const verbose = await client.send(
          new DeleteObjectsCommand({
            Bucket: bucket,
            Delete: { Quiet: false, Objects: [{ Key: "k1.txt" }, { Key: "k2.txt" }] },
          }),
        );
        assert.equal(verbose.Deleted?.length, 2);

        const quiet = await client.send(
          new DeleteObjectsCommand({
            Bucket: bucket,
            Delete: { Quiet: true, Objects: [{ Key: "k3.txt" }, { Key: "k4.txt" }] },
          }),
        );
        assert.equal((quiet.Deleted ?? []).length, 0);

        const listed = await client.send(new ListObjectsV2Command({ Bucket: bucket }));
        assert.equal((listed.Contents ?? []).length, 0);
      },
    },
    {
      name: "versioning-and-delete-markers",
      fn: async () => {
        const bucket = newBucket("ver");
        await client.send(new CreateBucketCommand({ Bucket: bucket }));
        await client.send(
          new PutBucketVersioningCommand({
            Bucket: bucket,
            VersioningConfiguration: { Status: "Enabled" },
          }),
        );

        const verStatus = await client.send(new GetBucketVersioningCommand({ Bucket: bucket }));
        assert.equal(verStatus.Status, "Enabled");

        const v1 = await client.send(new PutObjectCommand({ Bucket: bucket, Key: "doc.txt", Body: "v1" }));
        const v2 = await client.send(new PutObjectCommand({ Bucket: bucket, Key: "doc.txt", Body: "v2" }));
        assert.ok(v1.VersionId && v2.VersionId && v1.VersionId !== v2.VersionId);

        const delMarker = await client.send(new DeleteObjectCommand({ Bucket: bucket, Key: "doc.txt" }));
        assert.equal(delMarker.DeleteMarker, true);
        assert.ok(delMarker.VersionId);

        await expectS3Status(client.send(new GetObjectCommand({ Bucket: bucket, Key: "doc.txt" })), 404);

        const gotV1 = await client.send(
          new GetObjectCommand({ Bucket: bucket, Key: "doc.txt", VersionId: v1.VersionId }),
        );
        assert.equal((await bodyToBuffer(gotV1.Body)).toString("utf8"), "v1");

        await client.send(new DeleteObjectCommand({ Bucket: bucket, Key: "doc.txt", VersionId: delMarker.VersionId }));
        const restored = await client.send(new GetObjectCommand({ Bucket: bucket, Key: "doc.txt" }));
        assert.equal((await bodyToBuffer(restored.Body)).toString("utf8"), "v2");
      },
    },
    {
      name: "tagging-policy-lifecycle-cors",
      fn: async () => {
        const bucket = newBucket("cfg");
        await client.send(new CreateBucketCommand({ Bucket: bucket }));
        await client.send(new PutObjectCommand({ Bucket: bucket, Key: "tagged.txt", Body: "tags" }));

        // Object tagging
        await client.send(
          new PutObjectTaggingCommand({
            Bucket: bucket,
            Key: "tagged.txt",
            Tagging: {
              TagSet: [
                { Key: "env", Value: "ci" },
                { Key: "sdk", Value: "js-v3" },
              ],
            },
          }),
        );
        const tags = await client.send(new GetObjectTaggingCommand({ Bucket: bucket, Key: "tagged.txt" }));
        assert.equal(tags.TagSet?.length, 2);
        await client.send(new DeleteObjectTaggingCommand({ Bucket: bucket, Key: "tagged.txt" }));
        const clearedTags = await client.send(new GetObjectTaggingCommand({ Bucket: bucket, Key: "tagged.txt" }));
        assert.equal((clearedTags.TagSet ?? []).length, 0);

        // Bucket policy
        const policyDoc = JSON.stringify({
          Version: "2012-10-17",
          Statement: [
            {
              Sid: "PublicRead",
              Effect: "Allow",
              Principal: "*",
              Action: ["s3:GetObject"],
              Resource: [`arn:aws:s3:::${bucket}/public/*`],
            },
          ],
        });
        await client.send(new PutBucketPolicyCommand({ Bucket: bucket, Policy: policyDoc }));
        const gotPolicy = await client.send(new GetBucketPolicyCommand({ Bucket: bucket }));
        assert.ok(gotPolicy.Policy?.includes("PublicRead"));
        await client.send(new DeleteBucketPolicyCommand({ Bucket: bucket }));
        await expectS3Status(client.send(new GetBucketPolicyCommand({ Bucket: bucket })), 404);

        // Lifecycle
        await client.send(
          new PutBucketLifecycleConfigurationCommand({
            Bucket: bucket,
            LifecycleConfiguration: {
              Rules: [
                {
                  ID: "expire-tmp",
                  Status: "Enabled",
                  Filter: { Prefix: "tmp/" },
                  Expiration: { Days: 7 },
                },
              ],
            },
          }),
        );
        const lc = await client.send(new GetBucketLifecycleConfigurationCommand({ Bucket: bucket }));
        assert.equal(lc.Rules?.[0]?.ID, "expire-tmp");
        assert.equal(lc.Rules?.[0]?.Expiration?.Days, 7);
        await client.send(new DeleteBucketLifecycleCommand({ Bucket: bucket }));
        await expectS3Status(client.send(new GetBucketLifecycleConfigurationCommand({ Bucket: bucket })), 404);

        // CORS
        await client.send(
          new PutBucketCorsCommand({
            Bucket: bucket,
            CORSConfiguration: {
              CORSRules: [
                {
                  ID: "web",
                  AllowedOrigins: ["https://app.example.com"],
                  AllowedMethods: ["GET", "PUT"],
                  AllowedHeaders: ["*"],
                  ExposeHeaders: ["ETag"],
                  MaxAgeSeconds: 600,
                },
              ],
            },
          }),
        );
        const cors = await client.send(new GetBucketCorsCommand({ Bucket: bucket }));
        assert.equal(cors.CORSRules?.[0]?.MaxAgeSeconds, 600);
        await client.send(new DeleteBucketCorsCommand({ Bucket: bucket }));
        await expectS3Status(client.send(new GetBucketCorsCommand({ Bucket: bucket })), 404);
      },
    },
    {
      name: "server-side-encryption-aes256-and-kms",
      fn: async () => {
        const bucket = newBucket("sse");
        await client.send(new CreateBucketCommand({ Bucket: bucket }));

        await client.send(
          new PutBucketEncryptionCommand({
            Bucket: bucket,
            ServerSideEncryptionConfiguration: {
              Rules: [{ ApplyServerSideEncryptionByDefault: { SSEAlgorithm: "AES256" } }],
            },
          }),
        );
        const enc = await client.send(new GetBucketEncryptionCommand({ Bucket: bucket }));
        assert.equal(enc.ServerSideEncryptionConfiguration?.Rules?.[0]?.ApplyServerSideEncryptionByDefault?.SSEAlgorithm, "AES256");

        await client.send(new DeleteBucketEncryptionCommand({ Bucket: bucket }));
        await expectS3Status(client.send(new GetBucketEncryptionCommand({ Bucket: bucket })), 404);

        const aesText = "SSE-S3 AES256 plaintext via JS v3";
        const aesPut = await client.send(
          new PutObjectCommand({
            Bucket: bucket,
            Key: "secrets/aes.txt",
            Body: aesText,
            ServerSideEncryption: "AES256",
          }),
        );
        assert.equal(aesPut.ServerSideEncryption, "AES256");
        const aesGet = await client.send(new GetObjectCommand({ Bucket: bucket, Key: "secrets/aes.txt" }));
        assert.equal(aesGet.ServerSideEncryption, "AES256");
        assert.equal((await bodyToBuffer(aesGet.Body)).toString("utf8"), aesText);

        const kmsText = "SSE-KMS plaintext via JS v3";
        const kmsKeyId = "arn:aws:kms:us-east-1:123456789012:key/js-v3-matrix";
        const kmsPut = await client.send(
          new PutObjectCommand({
            Bucket: bucket,
            Key: "secrets/kms.txt",
            Body: kmsText,
            ServerSideEncryption: "aws:kms",
            SSEKMSKeyId: kmsKeyId,
          }),
        );
        assert.equal(kmsPut.ServerSideEncryption, "aws:kms");
        assert.equal(kmsPut.SSEKMSKeyId, kmsKeyId);
        const kmsHead = await client.send(new HeadObjectCommand({ Bucket: bucket, Key: "secrets/kms.txt" }));
        assert.equal(kmsHead.ServerSideEncryption, "aws:kms");
        assert.equal(kmsHead.SSEKMSKeyId, kmsKeyId);
        const kmsGet = await client.send(new GetObjectCommand({ Bucket: bucket, Key: "secrets/kms.txt" }));
        assert.equal((await bodyToBuffer(kmsGet.Body)).toString("utf8"), kmsText);
      },
    },
    {
      name: "object-lock-retention-legal-hold-bypass",
      fn: async () => {
        const bucket = newBucket("lock");
        await client.send(new CreateBucketCommand({ Bucket: bucket, ObjectLockEnabledForBucket: true }));

        await client.send(
          new PutObjectLockConfigurationCommand({
            Bucket: bucket,
            ObjectLockConfiguration: {
              ObjectLockEnabled: "Enabled",
              Rule: { DefaultRetention: { Mode: "GOVERNANCE", Days: 3 } },
            },
          }),
        );
        const lockCfg = await client.send(new GetObjectLockConfigurationCommand({ Bucket: bucket }));
        assert.equal(lockCfg.ObjectLockConfiguration?.ObjectLockEnabled, "Enabled");
        assert.equal(lockCfg.ObjectLockConfiguration?.Rule?.DefaultRetention?.Mode, "GOVERNANCE");

        const retainUntil = new Date(Date.now() + 5 * 24 * 60 * 60 * 1000);
        const put = await client.send(
          new PutObjectCommand({
            Bucket: bucket,
            Key: "worm/record.txt",
            Body: "worm-protected",
            ObjectLockMode: "GOVERNANCE",
            ObjectLockRetainUntilDate: retainUntil,
            ObjectLockLegalHoldStatus: "ON",
          }),
        );
        assert.ok(put.VersionId);

        const ret = await client.send(
          new GetObjectRetentionCommand({ Bucket: bucket, Key: "worm/record.txt", VersionId: put.VersionId }),
        );
        assert.equal(ret.Retention?.Mode, "GOVERNANCE");

        const hold = await client.send(
          new GetObjectLegalHoldCommand({ Bucket: bucket, Key: "worm/record.txt", VersionId: put.VersionId }),
        );
        assert.equal(hold.LegalHold?.Status, "ON");

        // Blocked without bypass
        await expectS3Status(
          client.send(new DeleteObjectCommand({ Bucket: bucket, Key: "worm/record.txt", VersionId: put.VersionId })),
          403,
        );

        // Turn Legal Hold OFF
        await client.send(
          new PutObjectLegalHoldCommand({
            Bucket: bucket,
            Key: "worm/record.txt",
            VersionId: put.VersionId,
            LegalHold: { Status: "OFF" },
          }),
        );

        // Delete with Governance bypass succeeds
        await client.send(
          new DeleteObjectCommand({
            Bucket: bucket,
            Key: "worm/record.txt",
            VersionId: put.VersionId,
            BypassGovernanceRetention: true,
          }),
        );
      },
    },
    {
      name: "storage-class",
      fn: async () => {
        const bucket = newBucket("sc");
        await client.send(new CreateBucketCommand({ Bucket: bucket }));
        await client.send(
          new PutObjectCommand({
            Bucket: bucket,
            Key: "archive/cold.txt",
            Body: "cold-data",
            StorageClass: "STANDARD_IA",
          }),
        );

        const head = await client.send(new HeadObjectCommand({ Bucket: bucket, Key: "archive/cold.txt" }));
        assert.equal(head.StorageClass, "STANDARD_IA");

        const listed = await client.send(new ListObjectsV2Command({ Bucket: bucket, Prefix: "archive/" }));
        assert.equal(listed.Contents?.[0]?.StorageClass, "STANDARD_IA");
      },
    },
    {
      name: "bucket-replication",
      fn: async () => {
        const src = newBucket("repsrc");
        const dst = newBucket("repdst");
        await client.send(new CreateBucketCommand({ Bucket: src }));
        await client.send(new CreateBucketCommand({ Bucket: dst }));
        await client.send(
          new PutBucketVersioningCommand({ Bucket: src, VersioningConfiguration: { Status: "Enabled" } }),
        );
        await client.send(
          new PutBucketVersioningCommand({ Bucket: dst, VersioningConfiguration: { Status: "Enabled" } }),
        );

        await client.send(
          new PutBucketReplicationCommand({
            Bucket: src,
            ReplicationConfiguration: {
              Role: "arn:aws:iam::123456789012:role/means-replication",
              Rules: [
                {
                  ID: "rep-events",
                  Priority: 1,
                  Status: "Enabled",
                  Filter: { Prefix: "events/" },
                  DeleteMarkerReplication: { Status: "Enabled" },
                  Destination: { Bucket: `arn:aws:s3:::${dst}`, StorageClass: "STANDARD" },
                },
              ],
            },
          }),
        );

        const got = await client.send(new GetBucketReplicationCommand({ Bucket: src }));
        assert.equal(got.ReplicationConfiguration?.Rules?.[0]?.ID, "rep-events");

        await client.send(new DeleteBucketReplicationCommand({ Bucket: src }));
        await expectS3Status(client.send(new GetBucketReplicationCommand({ Bucket: src })), 404);
      },
    },
    {
      name: "presigned-put-and-get",
      fn: async () => {
        const bucket = newBucket("presign");
        await client.send(new CreateBucketCommand({ Bucket: bucket }));

        const key = "uploads/presigned + file (中文).txt";
        const payload = "Presigned PUT + GET payload from AWS SDK JS v3!";

        const putUrl = await getSignedUrl(
          client,
          new PutObjectCommand({ Bucket: bucket, Key: key, ContentType: "text/plain" }),
          { expiresIn: 300 },
        );
        const putRes = await fetch(putUrl, {
          method: "PUT",
          headers: { "Content-Type": "text/plain" },
          body: payload,
        });
        assert.equal(putRes.status, 200, `Presigned PUT failed with ${putRes.status}: ${await putRes.text()}`);

        const getUrl = await getSignedUrl(client, new GetObjectCommand({ Bucket: bucket, Key: key }), {
          expiresIn: 300,
        });
        const getRes = await fetch(getUrl);
        assert.equal(getRes.status, 200, `Presigned GET failed with ${getRes.status}`);
        assert.equal(await getRes.text(), payload);
      },
    },
    {
      name: "streaming-body-and-special-character-keys",
      fn: async () => {
        const bucket = newBucket("stream");
        await client.send(new CreateBucketCommand({ Bucket: bucket }));

        // Upload a Node.js Readable stream (> 128 KiB) with known ContentLength so JS SDK v3
        // exercises streaming/chunked + CRC32 flexible checksums over HTTP.
        const streamPayload = crypto.randomBytes(192 * 1024 + 31);
        const key = "folder with spaces/stream + 100% (中文).bin";
        await client.send(
          new PutObjectCommand({
            Bucket: bucket,
            Key: key,
            Body: Readable.from([
              streamPayload.subarray(0, 64 * 1024),
              streamPayload.subarray(64 * 1024, 128 * 1024),
              streamPayload.subarray(128 * 1024),
            ]),
            ContentLength: streamPayload.length,
            ContentType: "application/octet-stream",
            ChecksumAlgorithm: "SHA256",
          }),
        );

        const got = await client.send(new GetObjectCommand({ Bucket: bucket, Key: key }));
        assert.deepEqual(await bodyToBuffer(got.Body), streamPayload);

        // CopyObject with URL-encoded special characters in CopySource.
        const copiedKey = "folder with spaces/copied + 100% (中文).bin";
        const encodedSource = `${bucket}/${key
          .split("/")
          .map((segment) => encodeURIComponent(segment))
          .join("/")}`;
        await client.send(
          new CopyObjectCommand({
            Bucket: bucket,
            Key: copiedKey,
            CopySource: encodedSource,
          }),
        );
        const gotCopy = await client.send(new GetObjectCommand({ Bucket: bucket, Key: copiedKey }));
        assert.deepEqual(await bodyToBuffer(gotCopy.Body), streamPayload);
      },
    },
  ];

  const results = [];
  let failed = 0;

  try {
    for (const testCase of cases) {
      const started = Date.now();
      try {
        await testCase.fn();
        const durationMs = Date.now() - started;
        results.push({ name: testCase.name, status: "passed", durationMs });
        if (!options.json) {
          console.log(`PASS  ${testCase.name} (${durationMs} ms)`);
        }
      } catch (error) {
        failed += 1;
        const durationMs = Date.now() - started;
        const message = error instanceof Error ? error.message : String(error);
        results.push({ name: testCase.name, status: "failed", durationMs, error: message });
        if (!options.json) {
          console.error(`FAIL  ${testCase.name} (${durationMs} ms): ${message}`);
        }
      }
    }
  } finally {
    for (const bucket of createdBuckets) {
      await cleanupBucket(bucket);
    }
    client.destroy();
  }

  const summary = {
    endpoint: options.endpoint,
    region: options.region,
    total: results.length,
    passed: results.length - failed,
    failed,
    cases: results,
  };

  if (options.json) {
    console.log(JSON.stringify(summary, null, 2));
  } else {
    console.log(`\nAWS SDK JS v3 S3 Matrix: ${summary.passed}/${summary.total} passed, ${summary.failed} failed.`);
  }

  if (failed > 0) {
    process.exitCode = 1;
  }
}

await main();
