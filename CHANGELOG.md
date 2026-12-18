# Changelog

## Unreleased

## 1.0.2002 - 2026-12-18

### Fixes & Data Safety

- Scoped `XlFsStore` intra-store shard placement, full-copy/erasure target planning, and background `RebalanceObjectReplicasAsync` strictly to the local storage pool (`SelfPoolId`) in multi-pool clusters, preventing non-system pool nodes from placing or ping-ponging shards onto another pool's disks.
- Disambiguated local vs. remote disk resolution by `NodeId` when nodes across pools share identical `DiskId` values (such as `disk-00`), while keeping cross-pool read fallback in `TryFindRemoteNodeForDiskAsync` so legacy stranded shards remain readable and are automatically migrated back to their owning pool during rebalance.
- Protected remote-written cluster shards (`rcf:` tracking in `MeansLogDb`), foreign-pool multipart directories (`multipart-<poolId>~`), and foreign-pool `xl.meta` manifests/shards from deletion during `CollectStorageGarbageAsync`.
- Added pre-delete destination shard verification (`VerifyAllManifestShardsAvailableAsync`) in `TryRebalanceFullCopyObjectAsync` and `TryRebalanceReedSolomonObjectAsync` before removing superseded shard copies.
- Exempted `/api/internal/cluster/*` peer-to-peer RPC endpoints from public S3 API rate limiting (`ApiRateLimitMiddleware`), preventing spurious `429` responses during shard sync and maintenance.
- Fixed `LocalClusterNodeHeartbeatService.ReadFormattedDiskId` to read both PascalCase `"DiskId"` and camelCase `"diskId"` from `format.json`.
- Added unit tests (`MultiPoolShardIsolationTests`) verifying multi-pool shard isolation, automatic migration of legacy cross-pool stranded shards back to their owning pool, and GC protection for remote/foreign-pool files.

## 1.0.2001 - 2026-12-10

### Distributed Multi-Pool Storage

- Added peer-to-peer multi-pool cluster support (`Means:Cluster:Pools`), enabling heterogeneous nodes and storage capacities (for example, Server A 1 TB + Server B 2 TB) to aggregate into a single shared S3 namespace with any node serving S3 and Console traffic.
- Added `FreeSpaceWeightedPoolPlanner` to distribute writes proportionately to each active pool's effective available capacity (accounting for per-pool `FullCopy` / `ErasureCoding` overhead and write watermarks) while skipping `Draining`, `Drained`, and `Offline` pools.
- Added dual-plane metadata separation and ordered control-plane replication (`MeansLogDb` mutation interceptor, monotonic `ControlRevision` log `clog:*`, follower-to-leader forwarding, revision gap detection with automatic leader catch-up sync, read-only anti-split-brain safeguard when the system pool leader is unreachable, and 128-bit `HlcTimestamp` causal ordering).
- Added `ClusterRoutingObjectStore` and `/api/internal/cluster/*` pool-scoped HTTP/2 RPC endpoints (query-parameter key encoding for lossless arbitrary S3 keys, pool-id ownership validation, cross-pool Range GET and `UploadPartCopy` on non-seekable streams, delimiter pushdown with interleaved K-way merge listing, pool-encoded O(1) multipart upload routing, and in-place unversioned overwrite with stale-copy cleanup).
- Added online pool lifecycle management (`Active` / `Draining` / `Drained` / `Offline`), `PoolDrainMigrationService` (cursor-based migration preserving Object Lock retention/legal hold with integrity verification and cross-pool rebalance), and manual `pool-drain-migration` background-task execution.
- Fixed single-replica full-copy target planning (`TryPlanFullCopyTargetsAsync`) to honor configured `ReplicaCount`.

### Console, Metrics & Operations

- Added Console APIs for pool drain, resume, drain status, and cross-pool rebalance (`/api/console/cluster/pools/{poolId}/drain|resume|drain-status` and `/api/console/cluster/rebalance`), with aggregated multi-pool bucket usage in overview/dashboard/buckets responses.
- Updated Web Console `ClusterPage` to display pool states, storage policies, proportionate write weights, drain progress, and interactive Drain / Resume / Rebalance controls.
- Extended Prometheus `/metrics` with `means_cluster_control_revision`, `means_cluster_pool_total_bytes`, `means_cluster_pool_available_bytes`, `means_cluster_pool_write_weight`, `means_cluster_pool_draining`, and `means_cluster_drain_remaining_objects`, and updated `means_metadata_shared_namespace` to reflect multi-pool cluster state.
- Updated `compose.multinode.yaml` to a working peer-to-peer multi-pool cluster example and documented the architecture in `docs/architecture/multi-pool-cluster-design.md`.
- Added unit and two-node in-memory integration test suites covering free-space weighted placement, HLC ordering, control-plane replication & gap recovery, cross-pool S3 operations, Range GET, special-character keys, delimiter pagination, drain migration, and leader-outage fail-closed protection.

### CI & Docker Release

- Added native multi-architecture Docker release image publishing workflow (`docker-release.yml`) for `linux/amd64` and `linux/arm64`.
- Fixed GHCR image namespace and made `latest` tag updates explicit with updated Docker release verification documentation.

## 1.0.2000 - 2026-12-05

### Platform & Language

- Upgraded the server, core libraries, test projects, Docker build image, and GitHub Actions workflows from .NET 10 to .NET 11, adopting C# 15 language features across the data plane.
- Updated English and Chinese architecture documentation for the `net11.0` host runtime.

### S3 Protocol & Request Handling

- Reworked S3 request classification into a closed operation hierarchy, unifying routing, listing metrics, structured request logging, and operation-specific pattern matching.
- Modernized SigV4 canonical-request and authorization-header processing, upload body framing, checksum calculation, and streaming request handling.
- Improved S3 XML serialization and parsing with lower-allocation buffer sizing, XML element scanning, escaping, and typed encryption-spec parsing.
- Added S3 request context extensions and simplified endpoint response writing and authorization flow.

### Storage Engine & Data Protection

- Added an explicit XlFs storage-layout model and expanded MeansLogDb with batched mutation types, typed JSON caching, key/prefix existence probes, and typed prefix scans.
- Refactored object I/O, multipart upload, cluster shard maintenance, encryption, replication, placement, quota, and storage-class internals around stronger domain types and exhaustive pattern matching.
- Added a shared object-write request abstraction and updated encryption/KMS, placement, and replication contracts for more consistent behavior across storage paths.

### SDK & Operations

- Added `IMeansResponse` HTTP metadata support and shared response-population/error extension helpers to the C# SDK.
- Modernized C# SDK XML parsing, IAM JSON serialization, signing, models, and error handling.
- Simplified background-task, cluster transport, rate-limit, login-tracking, and concurrency-limit implementations, with matching unit and integration test updates.

## 1.0.0001 - 2026-12-03

### Security & Access Control

- Implemented IAM and STS support with IAM-style policy conditions, tenancy isolation, access-key rotation, immutable audit records, and Console RBAC enforcement.
- Added IAM, STS, and Object Lock APIs to the SDK contract fixtures and client surface.

### Data Protection & Governance

- Implemented SSE-S3 and SSE-KMS server-side encryption for object storage.
- Implemented Object Lock retention and legal hold, bucket/object quotas, and storage-class support.
- Implemented cross-bucket and cross-cluster replication with retry tracking and replication task monitoring.

### Storage Engine & Observability

- Added structured logging across storage and control-plane operations.
- Verified Reed-Solomon erasure coding and rebalance behavior with dedicated distributed tests.

### Console, SDKs & Documentation

- Added Console UI for IAM, encryption, quotas, replication, key rotation, audit verification, and related governance controls.
- Documented IAM/STS, SSE, Object Lock, quotas, replication, RBAC, and structured logging.
- Added cross-track end-to-end coverage plus an official AWSSDK.S3 and AWS SDK for JavaScript v3 compatibility matrix; marked the M7 S3 compatibility-matrix milestone verified.

## 1.0.0000 - 2026-11-29

First official `1.0.0000` release of Means, adopting the `x.x.xxxx` release versioning scheme across the server, Web Console, documentation site, and C# / TypeScript SDKs.

### Security

- Hardened console login against brute-force attacks: per-IP and per-user sliding-window lockouts with exponential backoff, constant-time credential comparison, configurable failed-attempt delay, and `Retry-After` responses (lockout state is process-local).
- Console sessions now carry a security stamp derived from the configured credentials, so changing the administrator password immediately invalidates existing cookies.
- Fixed `X-Forwarded-*` spoofing: forwarded headers are now opt-in via `Means:Network:TrustedProxies` / `TrustedNetworks` (or `TrustAllProxies`), preventing clients from forging their source address to bypass login rate limits and lockouts.
- Added security response headers (`X-Content-Type-Options`, `X-Frame-Options`, `Referrer-Policy`) and `Cache-Control: no-store` for console API responses.
- Production startup now rejects console passwords shorter than 12 characters or equal to the admin user name.
- Removed the prefilled default password from the console login page and added a lockout countdown plus proper autocomplete attributes.
- Hardened S3 authentication and added access-key-level IAM-style policy support for S3 authorization, Console management APIs, and console UI.

### S3 Protocol & Compatibility

- Added S3 `ListObjects` (v1) so clients that do not send `list-type=2` (including `s3fs-fuse` and older SDKs) can list buckets; truncated pages return `NextMarker`, and markers naming a `CommonPrefix` resume after that prefix.
- Added `GetBucketLocation`, the `x-amz-bucket-region` response header, and the `Means:S3:Region` setting so clients can discover the signing region.
- Added `DeleteObjects` (`POST /{bucket}?delete`) with per-key authorization so denied keys are reported as entry-level errors while remaining keys are deleted.
- Added bucket and object `?acl` support: reads report the deployment owner plus policy-derived public-read grants, and writes accept owner-only canned ACLs; non-owner grants on `?acl`, `PutObject`, `CopyObject`, and multipart initiate now return `NotImplemented`.
- Added `start-after` to `ListObjectsV2`, `encoding-type=url` to both listing generations, and fixed `MaxKeys` to echo the requested limit.
- Added support for `response-*` query overrides (such as `response-content-disposition`) on presigned GET URLs.
- Fixed AWS S3 SDK `PutObject`/`UploadPart` compatibility by decoding SigV4 `aws-chunked` streaming uploads and validating `x-amz-decoded-content-length` against truncated frames (`IncompleteBody`).
- Added upload integrity verification for `PutObject`/`UploadPart` (`x-amz-checksum-crc32`, `crc32c`, `crc64nvme`, `sha1`, `sha256`, and `Content-MD5`) with response checksum echoing.
- Fixed AWS S3 SDK `PutBucket` against path-style endpoints with trailing slashes (`PUT /bucket/`, `PUT /s3//bucket/`).
- Unimplemented S3 subresources (`?website`, `?logging`, `?replication`, `?torrent`, etc.) now return `NotImplemented` for authenticated callers instead of falling through.

### Storage Engine, Performance & Reliability

- Added WAL group commit, batched metrics recording, HEAD fast path, and erasure-coding read optimizations.
- Fixed LogDb and GC data-loss bugs and improved storage I/O efficiency.
- Added `MetadataStoreWarmupService` to initialize the local metadata store on host startup and enhanced LogDb exception handling.
- Fixed XlFs disk discovery and capacity reporting, and hardened Unix WAL exclusive locking.

### Console, Operations & Tooling

- Added batch delete for bucket objects in the Console API and Web UI, raised Console listing and batch-delete limits to 10,000 items, and refreshed bucket statistics after deletion.
- Fixed Docker Compose bootstrap credential handling: configured `DefaultSecretKey` is reapplied on startup without wiping volumes, and the Console can disable/delete the bootstrap AccessKey once another enabled key exists.
- Fixed missing source-generated JSON context registrations (`BatchDeleteObjectsRequest`, `SetAccessKeyStatusRequest`) in `MeansJsonContext`.
- Added Chinese README documentation (`README.zh.md`) and documented access-key policy evaluation order in the SDK contract.
- Standardized the release workflow (`.agents/skills/release`) with centralized `.NET` version reporting (`Directory.Build.props` and `MeansVersion`), and bumped all packages and SDKs to `1.0.0000`.

## 0.1.2 - 2026-06-05

- Bumped the C# and TypeScript SDK package versions to `0.1.2`.
- Added cluster diagnostics, metrics, and console UI updates.

## 0.1.1 - 2026-06-05

- Bumped the C# and TypeScript SDK package versions to `0.1.1`.
- Added cluster shard transport and internal cluster endpoint support.
- Added C# and TypeScript SDK examples for S3 compatibility checks.
- Expanded docs for cluster topology, configuration, troubleshooting, and SDK usage.
