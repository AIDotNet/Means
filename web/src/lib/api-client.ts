import i18n from "@/i18n"

export type ConsoleUserRole = "Admin" | "Operator" | "Auditor" | "ReadOnly"

export type Session = {
  authenticated: boolean
  userName: string
  role?: ConsoleUserRole | string
}

export type BucketUsage = {
  bucketName: string
  createdAt: string
  objectCount: number
  totalBytes: number
}

export type BucketConsoleSummary = {
  bucketName: string
  createdAt: string
  objectCount: number
  totalBytes: number
  requestCount: number
  errorCount: number
  ingressBytes: number
  egressBytes: number
  putCount: number
  getCount: number
  deleteCount: number
  headCount: number
  listCount: number
  lastActivityAt: string | null
}

export type BucketSummary = {
  hours: number
  startUtc: string
  endUtc: string
  summary: BucketConsoleSummary
}

export type BucketSettings = {
  bucketName: string
  defaultResponseHeaders: Record<string, string>
  defaultMetadata: Record<string, string>
  updatedAt: string | null
}

export type Overview = {
  bucketCount: number
  objectCount: number
  totalBytes: number
  metadataPath: string
  objectsPath: string
  serviceHost: string
  domainSuffix: string
  aliasPrefix: string
  version: string
  topBuckets: BucketUsage[]
}

export type DashboardStats = {
  range: {
    hours: number
    startUtc: string
    endUtc: string
  }
  capacity: {
    totalBytes: number
    usedBytes: number
    freeBytes: number
    objectBytes: number
    usedPercent: number
  }
  summary: {
    bucketCount: number
    objectCount: number
    totalBytes: number
    requestCount: number
    errorCount: number
    version: string
  }
  nodes: {
    serversOnline: number
    serversOffline: number
    drivesOnline: number
    drivesOffline: number
    metadataPath: string
    objectsPath: string
    serviceHost: string
    domainSuffix: string
    aliasPrefix: string
    paths: DashboardPathStatus[]
  }
  hourly: DashboardHourlyMetric[]
  recentBuckets: DashboardRecentBucket[]
  pools: DashboardPool[]
}

export type DashboardPathStatus = {
  name: string
  path: string
  online: boolean
}

export type DashboardHourlyMetric = {
  hourUtc: string
  requestCount: number
  errorCount: number
  ingressBytes: number
  egressBytes: number
  putCount: number
  getCount: number
  deleteCount: number
  headCount: number
  listCount: number
}

export type DashboardRecentBucket = {
  bucketName: string
  requestCount: number
  errorCount: number
  ingressBytes: number
  egressBytes: number
  objectCount: number
  totalBytes: number
  lastActivityAt: string | null
}

export type DashboardPool = {
  name: string
  totalBytes: number
  usedBytes: number
  freeBytes: number
  objectBytes: number
  driveCount: number
  onlineDrives: number
  offlineDrives: number
}

export type StorageClusterInfo = {
  clusterId: string
  name: string
  createdAt: string
}

export type PoolStoragePolicy = {
  mode: "FullCopy" | "ErasureCoding" | string
  replicaCount: number
  erasureDataShards: number
  erasureParityShards: number
  writeQuorum: number
  readQuorum: number
}

export type PoolDrainProgress = {
  migratedObjects: number
  failedObjects: number
  remainingObjects: number
  migratedBytes: number
  startedAt: string | null
  updatedAt: string | null
  lastError: string | null
}

export type PoolDrainStatusResponse = {
  poolId: string
  state: string
  progress: PoolDrainProgress | null
}

export type StoragePoolInfo = {
  poolId: string
  clusterId: string
  name: string
  createdAt: string
  nodeCount: number
  diskCount: number
  totalBytes: number
  availableBytes: number
  state?: "Active" | "Draining" | "Drained" | "Offline" | string
  storagePolicy?: PoolStoragePolicy | null
  writeWeight?: number
  drainProgress?: PoolDrainProgress | null
}

export type StorageDiskInfo = {
  diskId: string
  nodeId: string
  poolId: string
  mountPath: string
  totalBytes: number
  availableBytes: number
  status: "Online" | "Offline" | string
  lastSeenAt: string
}

export type ClusterNodeInfo = {
  nodeId: string
  clusterId: string
  hostName: string
  endpoint: string
  status: "Online" | "Offline" | string
  registeredAt: string
  lastHeartbeatAt: string
  disks: StorageDiskInfo[]
  faultDomain: string
}

export type ClusterTopology = {
  cluster: StorageClusterInfo
  nodes: ClusterNodeInfo[]
  pools: StoragePoolInfo[]
}

export type ObjectReplicaDiagnostics = {
  desiredReplicaCount: number
  objectCount: number
  replicaRecordCount: number
  committedReplicaRecordCount: number
  existingReplicaFileCount: number
  missingReplicaFileCount: number
  missingReplicaObjectCount: number
  underReplicatedObjectCount: number
  objectsWithoutReplicaManifestCount: number
  degradedObjectCount: number
  recoverableDegradedObjectCount: number
  unrecoverableObjectCount: number
  readQuorumLostObjectCount: number
  writeQuorumLostObjectCount: number
}

export type ReplicaRepairQueueStatusDiagnostics = {
  status: string
  count: number
}

export type ReplicaRepairQueueItemDiagnostics = {
  bucketName: string
  key: string
  objectId: string
  reason: string
  status: string
  attemptCount: number
  queuedAt: string
  updatedAt: string
  lastAttemptAt: string | null
  nextAttemptAt: string | null
  lastError: string | null
}

export type ReplicaRepairQueueDiagnostics = {
  totalCount: number
  pendingCount: number
  completedCount: number
  failedCount: number
  retryableFailedCount: number
  maxAttemptsReachedCount: number
  oldestPendingAt: string | null
  lastUpdatedAt: string | null
  statuses: ReplicaRepairQueueStatusDiagnostics[]
  items: ReplicaRepairQueueItemDiagnostics[]
}

export type ErasureCodingDiagnostics = {
  profileCount: number
  enabledProfileCount: number
  disabledProfileCount: number
}

export type MetadataDiagnostics = {
  pendingCommitCount: number
  orphanedReplicaRecordCount: number
  syncMode: string
  durableWriteSync: boolean
  sharedNamespace: boolean
  multiNodeWriteRisk: boolean
  walBytes: number
  keyCount: number
}

export type ClusterInternalTransportDiagnostics = {
  shardRpcEnabled: boolean
  maxShardTransferBytes: number
  shardRpcMaxConnectionsPerNode: number
  shardRpcRequestTimeoutSeconds: number
  shardRpcPooledConnectionLifetimeSeconds: number
}

export type CapacityAdmissionDiagnostics = {
  enabled: boolean
  minimumDiskAvailableBytesAfterWrite: number
  minimumDiskAvailablePercentAfterWrite: number
  writableDiskCount: number
  lowWatermarkDiskCount: number
  writablePoolCount: number
  lowWatermarkPoolCount: number
  largestWritableObjectBytes: number
}

export type PlacementPolicyDiagnostics = {
  minimumFaultDomains: number
  onlineFaultDomainCount: number
  writableFaultDomainCount: number
  poolsMeetingFaultDomainPolicy: number
  poolsBelowFaultDomainPolicy: number
}

export type ClusterDiagnosticsSummary = {
  bucketCount: number
  objectCount: number
  totalObjectBytes: number
  nodeCount: number
  onlineNodeCount: number
  offlineNodeCount: number
  poolCount: number
  diskCount: number
  onlineDiskCount: number
  offlineDiskCount: number
  totalCapacityBytes: number
  availableCapacityBytes: number
  usedCapacityBytes: number
}

export type BackgroundTaskSnapshot = {
  taskId: string
  name: string
  category: string
  intervalSeconds: number
  manualRunSupported: boolean
  status: "NeverRun" | "Running" | "Succeeded" | "Failed" | "Cancelled" | string
  successCount: number
  failureCount: number
  lastStartedAt: string | null
  lastCompletedAt: string | null
  lastDurationMilliseconds: number | null
  lastResult: string | null
  lastError: string | null
}

export type BackgroundTaskRunRecord = {
  taskId: string
  name: string
  category: string
  status: "NeverRun" | "Running" | "Succeeded" | "Failed" | "Cancelled" | string
  startedAt: string
  completedAt: string
  durationMilliseconds: number
  result: string | null
  error: string | null
}

export type BackgroundTaskGroup = {
  category: string
  name: string
  tasks: BackgroundTaskSnapshot[]
}

export type BackgroundTaskManagement = {
  groups: BackgroundTaskGroup[]
  tasks: BackgroundTaskSnapshot[]
  history: BackgroundTaskRunRecord[]
}

export type ClusterDiagnostics = {
  generatedAt: string
  summary: ClusterDiagnosticsSummary
  topology: ClusterTopology
  objectReplicas: ObjectReplicaDiagnostics
  repairQueue: ReplicaRepairQueueDiagnostics
  metadata: MetadataDiagnostics
  erasureCoding: ErasureCodingDiagnostics
  internalTransport: ClusterInternalTransportDiagnostics
  capacityAdmission: CapacityAdmissionDiagnostics
  placementPolicy: PlacementPolicyDiagnostics
  backgroundTasks: BackgroundTaskSnapshot[]
}

export type ListedObject = {
  key: string
  eTag: string
  size: number
  lastModified: string
  contentType: string
}

export type ListObjectsResult = {
  bucketName: string
  prefix: string | null
  delimiter: string | null
  keyCount: number
  isTruncated: boolean
  nextContinuationToken: string | null
  objects: ListedObject[]
  commonPrefixes: string[]
}

export type ObjectInfo = {
  bucketName: string
  key: string
  objectId: string
  eTag: string
  contentLength: number
  contentType: string
  lastModified: string
  metadata: Record<string, string>
  cacheControl: string | null
  contentDisposition: string | null
}

export type BucketVersioningStatus = "Off" | "Enabled" | "Suspended"

export type BucketVersioning = {
  bucketName: string
  status: BucketVersioningStatus
}

export type ObjectVersion = {
  key: string
  versionId: string
  isLatest: boolean
  isDeleteMarker: boolean
  eTag: string
  size: number
  lastModified: string
}

export type ListObjectVersionsResult = {
  bucketName: string
  prefix: string | null
  delimiter: string | null
  keyMarker: string | null
  versionIdMarker: string | null
  maxKeys: number
  isTruncated: boolean
  nextKeyMarker: string | null
  nextVersionIdMarker: string | null
  versions: ObjectVersion[]
  commonPrefixes: string[]
}

export type LifecycleRule = {
  id: string
  status: "Enabled" | "Disabled"
  prefix: string
  expirationDays: number | null
  noncurrentVersionExpirationDays: number | null
  abortIncompleteMultipartUploadDays: number | null
}

export type BucketLifecycle = {
  rules: LifecycleRule[]
}

export type PolicyResponse = {
  policy: string
}

export type AccessKeyInfo = {
  accessKey: string
  enabled: boolean
  createdAt: string
  hasPolicy: boolean
  tenantId?: string | null
  userName?: string | null
}

export type AccessKeySecretResult = AccessKeyInfo & {
  secretKey: string
}

export type AccessKeyRotationResult = {
  previousAccessKey: string
  previousKeyDisabled: boolean
  newKey: AccessKeySecretResult
  rotatedAt: string
}

export type AuditEntry = {
  id: number
  occurredAt: string
  actor: string
  action: string
  resource: string
  status: string
  message: string | null
  sequenceNumber?: number
  previousHash?: string | null
  entryHash?: string | null
}

export type AuditChainVerificationResult = {
  isValid: boolean
  totalEntries: number
  verifiedEntries: number
  firstBrokenSequence: number | null
  firstBrokenReason: string | null
  latestEntryHash: string | null
}

export type IamUser = {
  userName: string
  arn: string
  enabled: boolean
  createdAt: string
  tenantId: string | null
  attachedPolicies: string[]
  inlinePolicyJson: string | null
  accessKeys: string[]
  consoleRole: ConsoleUserRole | null
}

export type CreateIamUserRequest = {
  userName: string
  tenantId?: string | null
  attachedPolicies?: string[] | null
  inlinePolicyJson?: string | null
  consoleRole?: ConsoleUserRole | null
  consolePassword?: string | null
}

export type IamRole = {
  roleName: string
  arn: string
  assumeRolePolicyJson: string
  enabled: boolean
  createdAt: string
  tenantId: string | null
  attachedPolicies: string[] | null
  inlinePolicyJson: string | null
  maxSessionDurationSeconds: number
}

export type CreateIamRoleRequest = {
  roleName: string
  assumeRolePolicyJson: string
  tenantId?: string | null
  attachedPolicies?: string[] | null
  inlinePolicyJson?: string | null
  maxSessionDurationSeconds?: number | null
}

export type IamPolicy = {
  policyName: string
  arn: string
  policyJson: string
  createdAt: string
  updatedAt: string
  tenantId: string | null
  description: string | null
}

export type PutIamPolicyRequest = {
  policyJson: string
  tenantId?: string | null
  description?: string | null
}

export type IamTenant = {
  tenantId: string
  name: string
  enabled: boolean
  createdAt: string
  updatedAt: string | null
  description: string | null
}

export type CreateIamTenantRequest = {
  tenantId: string
  name: string
  description?: string | null
}

export type QuotaMode = "Hard" | "Soft"

export type QuotaUsage = {
  usedBytes: number
  usedObjects: number
}

export type BucketQuota = {
  maxBytes: number | null
  maxObjects: number | null
  mode: QuotaMode | string
}

export type BucketQuotaResponse = {
  bucketName: string
  quota: BucketQuota | null
  usage: QuotaUsage
}

export type TenantQuota = {
  tenantId: string
  maxBytes: number | null
  maxObjects: number | null
  mode: QuotaMode | string
}

export type TenantQuotaResponse = {
  tenantId: string
  quota: TenantQuota | null
  usage: QuotaUsage
}

export type QuotaRequest = {
  maxBytes: number | null
  maxObjects: number | null
  mode: QuotaMode
}

export type BucketEncryptionAlgorithm = "AES256" | "aws:kms"

export type BucketEncryption = {
  enabled: boolean
  sseAlgorithm: BucketEncryptionAlgorithm | string | null
  kmsMasterKeyId: string | null
  bucketKeyEnabled: boolean
}

export type BucketEncryptionRequest = {
  sseAlgorithm: BucketEncryptionAlgorithm | string
  kmsMasterKeyId?: string | null
  bucketKeyEnabled: boolean
}

export type ReplicationDestination = {
  bucket: string
  storageClass?: string | null
  endpoint?: string | null
  region?: string | null
  accessKey?: string | null
  secretKey?: string | null
}

export type BucketReplicationRule = {
  id: string
  priority: number
  status: "Enabled" | "Disabled" | string
  prefix: string
  tags?: Record<string, string> | null
  deleteMarkerReplicationStatus: "Enabled" | "Disabled" | string
  destination: ReplicationDestination
}

export type BucketReplicationConfiguration = {
  role: string
  rules: BucketReplicationRule[]
}

export type ReplicationTaskRecord = {
  taskId: string
  sourceBucket: string
  key: string
  versionId: string | null
  ruleId: string
  destinationBucket: string
  destinationEndpoint: string | null
  isDeleteMarker: boolean
  status: "PENDING" | "COMPLETED" | "FAILED" | string
  attemptCount: number
  maxAttempts: number
  createdAt: string
  updatedAt: string
  nextAttemptAt: string | null
  lastError: string | null
}

export type ReplicationSummary = {
  pendingCount: number
  completedCount: number
  failedCount: number
  tasks: ReplicationTaskRecord[]
}

export type StorageClassProfile = {
  name: string
  tier: string
  defaultCompression: boolean
  erasureProfileId: string | null
  description: string
}

export type PresignedTransfer = {
  method: "GET" | "PUT"
  url: string
  expiresSeconds: number
}

export type BatchDeleteObjectItem = {
  key: string
  versionId?: string | null
}

export type BatchDeleteResult = {
  bucketName: string
  deleted: Array<{
    bucketName: string
    key: string
    versionId: string | null
    deleteMarker: boolean
  }>
  errors: Array<{
    key: string
    versionId: string | null
    code: string
    message: string
  }>
}

export type MultipartUpload = {
  bucketName: string
  key: string
  uploadId: string
}

export type CompletedMultipartPart = {
  partNumber: number
  eTag: string
}

export type SystemSettings = {
  maxUploadSizeBytes: number
  minimumMaxUploadSizeBytes: number
  maximumMaxUploadSizeBytes: number
  publicOrigin: string | null
}

export class ApiError extends Error {
  readonly statusCode: number
  readonly code: string
  readonly retryAfterSeconds: number | null

  constructor(message: string, statusCode: number, code: string, retryAfterSeconds: number | null = null) {
    super(message)
    this.name = "ApiError"
    this.statusCode = statusCode
    this.code = code
    this.retryAfterSeconds = retryAfterSeconds
  }
}

function parseRetryAfter(value: string | null): number | null {
  if (!value) {
    return null
  }

  const seconds = Number.parseInt(value, 10)
  return Number.isFinite(seconds) && seconds > 0 ? seconds : null
}

type RequestOptions = Omit<RequestInit, "body"> & {
  body?: unknown
}

async function request<T>(path: string, options: RequestOptions = {}): Promise<T> {
  const headers = new Headers(options.headers)
  let body: BodyInit | undefined
  if (options.body !== undefined) {
    headers.set("Content-Type", "application/json")
    body = JSON.stringify(options.body)
  }

  const response = await fetch(path, {
    ...options,
    body,
    headers,
    credentials: "include",
  })

  if (!response.ok) {
    const fallback = response.statusText || i18n.t("api.requestFailed")
    const retryAfterSeconds = parseRetryAfter(response.headers.get("Retry-After"))
    try {
      const payload = (await response.json()) as {
        code?: string
        message?: string
        statusCode?: number
      }
      throw new ApiError(
        payload.message ?? fallback,
        payload.statusCode ?? response.status,
        payload.code ?? "HttpError",
        retryAfterSeconds
      )
    } catch (error) {
      if (error instanceof ApiError) {
        throw error
      }

      throw new ApiError(fallback, response.status, "HttpError", retryAfterSeconds)
    }
  }

  if (response.status === 204) {
    return undefined as T
  }

  return (await response.json()) as T
}

export const api = {
  login: (userName: string, password: string) =>
    request<Session>("/api/console/auth/login", {
      method: "POST",
      body: { userName, password },
    }),
  logout: () =>
    request<void>("/api/console/auth/logout", {
      method: "POST",
    }),
  session: () => request<Session>("/api/console/auth/session"),
  overview: () => request<Overview>("/api/console/overview"),
  dashboardStats: (hours = 24) =>
    request<DashboardStats>(`/api/console/dashboard-stats?hours=${hours}`),
  cluster: () => request<ClusterTopology>("/api/console/cluster"),
  poolDrainStatus: (poolId: string) =>
    request<PoolDrainStatusResponse>(`/api/console/cluster/pools/${encodeURIComponent(poolId)}/drain-status`),
  drainPool: (poolId: string) =>
    request<PoolDrainStatusResponse>(`/api/console/cluster/pools/${encodeURIComponent(poolId)}/drain`, {
      method: "POST",
    }),
  resumePool: (poolId: string) =>
    request<PoolDrainStatusResponse>(`/api/console/cluster/pools/${encodeURIComponent(poolId)}/resume`, {
      method: "POST",
    }),
  rebalancePools: () =>
    request<PoolDrainStatusResponse>("/api/console/cluster/rebalance", {
      method: "POST",
    }),
  diagnostics: () => request<ClusterDiagnostics>("/api/console/diagnostics"),
  backgroundTasks: () => request<BackgroundTaskManagement>("/api/console/background-tasks"),
  runBackgroundTask: (taskId: string) =>
    request<BackgroundTaskSnapshot>(
      `/api/console/background-tasks/${encodeURIComponent(taskId)}/run`,
      { method: "POST" }
    ),
  buckets: () => request<BucketUsage[]>("/api/console/buckets"),
  createBucket: (bucketName: string) =>
    request<BucketUsage>("/api/console/buckets", {
      method: "POST",
      body: { bucketName },
    }),
  deleteBucket: (bucketName: string) =>
    request<void>(`/api/console/buckets/${encodeURIComponent(bucketName)}`, {
      method: "DELETE",
    }),
  bucketSummary: (bucketName: string, hours = 24) =>
    request<BucketSummary>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/summary?hours=${hours}`
    ),
  bucketSettings: (bucketName: string) =>
    request<BucketSettings>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/settings`
    ),
  updateBucketSettings: (
    bucketName: string,
    defaultResponseHeaders: Record<string, string>,
    defaultMetadata: Record<string, string>
  ) =>
    request<BucketSettings>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/settings`,
      {
        method: "PUT",
        body: { defaultResponseHeaders, defaultMetadata },
      }
    ),
  bucketVersioning: (bucketName: string) =>
    request<BucketVersioning>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/versioning`
    ),
  putBucketVersioning: (bucketName: string, status: BucketVersioningStatus) =>
    request<BucketVersioning>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/versioning`,
      {
        method: "PUT",
        body: { status },
      }
    ),
  bucketLifecycle: (bucketName: string) =>
    request<BucketLifecycle>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/lifecycle`
    ),
  putBucketLifecycle: (bucketName: string, rules: LifecycleRule[]) =>
    request<BucketLifecycle>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/lifecycle`,
      {
        method: "PUT",
        body: { rules },
      }
    ),
  deleteBucketLifecycle: (bucketName: string) =>
    request<void>(`/api/console/buckets/${encodeURIComponent(bucketName)}/lifecycle`, {
      method: "DELETE",
    }),
  policy: (bucketName: string) =>
    request<PolicyResponse>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/policy`
    ),
  putPolicy: (bucketName: string, policy: string) =>
    request<void>(`/api/console/buckets/${encodeURIComponent(bucketName)}/policy`, {
      method: "PUT",
      body: { policy },
    }),
  deletePolicy: (bucketName: string) =>
    request<void>(`/api/console/buckets/${encodeURIComponent(bucketName)}/policy`, {
      method: "DELETE",
    }),
  objects: (bucketName: string, params: URLSearchParams) =>
    request<ListObjectsResult>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/objects?${params}`
    ),
  objectVersions: (bucketName: string, params: URLSearchParams) =>
    request<ListObjectVersionsResult>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/objects/versions?${params}`
    ),
  objectDetail: (bucketName: string, key: string, versionId?: string) => {
    const params = new URLSearchParams({ key })
    if (versionId) {
      params.set("versionId", versionId)
    }
    return request<ObjectInfo>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/objects/detail?${params}`
    )
  },
  deleteObject: (bucketName: string, key: string, versionId?: string) => {
    const params = new URLSearchParams({ key })
    if (versionId) {
      params.set("versionId", versionId)
    }
    return request<void>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/objects?${params}`,
      { method: "DELETE" }
    )
  },
  batchDeleteObjects: (bucketName: string, objects: BatchDeleteObjectItem[]) =>
    request<BatchDeleteResult>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/objects/batch-delete`,
      {
        method: "POST",
        body: { objects },
      }
    ),
  copyObject: (bucketName: string, sourceBucket: string, sourceKey: string, destinationKey: string) =>
    request<ObjectInfo>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/objects/copy`,
      {
        method: "POST",
        body: { sourceBucket, sourceKey, destinationKey },
      }
    ),
  presignUpload: (bucketName: string, key: string) =>
    request<PresignedTransfer>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/objects/presign-upload`,
      {
        method: "POST",
        body: { key, expiresSeconds: 900 },
      }
    ),
  presignDownload: (bucketName: string, key: string, versionId?: string) =>
    request<PresignedTransfer>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/objects/presign-download`,
      {
        method: "POST",
        body: { key, expiresSeconds: 900, versionId: versionId ?? null },
      }
    ),
  initiateMultipartUpload: (bucketName: string, key: string, contentType: string) =>
    request<MultipartUpload>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/objects/multipart/initiate`,
      {
        method: "POST",
        body: {
          key,
          contentType,
          metadata: {},
          cacheControl: null,
          contentDisposition: null,
        },
      }
    ),
  presignMultipartPart: (bucketName: string, key: string, uploadId: string, partNumber: number) =>
    request<PresignedTransfer>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/objects/multipart/presign-part`,
      {
        method: "POST",
        body: { key, uploadId, partNumber, expiresSeconds: 900 },
      }
    ),
  completeMultipartUpload: (
    bucketName: string,
    key: string,
    uploadId: string,
    parts: CompletedMultipartPart[]
  ) =>
    request<ObjectInfo>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/objects/multipart/complete`,
      {
        method: "POST",
        body: { key, uploadId, parts },
      }
    ),
  abortMultipartUpload: (bucketName: string, key: string, uploadId: string) =>
    request<void>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/objects/multipart/abort`,
      {
        method: "POST",
        body: { key, uploadId },
      }
    ),
  accessKeys: () => request<AccessKeyInfo[]>("/api/console/access-keys"),
  createAccessKey: (accessKey?: string, policy?: string) =>
    request<AccessKeySecretResult>("/api/console/access-keys", {
      method: "POST",
      body: { accessKey: accessKey || null, policy: policy || null },
    }),
  deleteAccessKey: (accessKey: string) =>
    request<void>(`/api/console/access-keys/${encodeURIComponent(accessKey)}`, {
      method: "DELETE",
    }),
  setAccessKeyEnabled: (accessKey: string, enabled: boolean) =>
    request<void>(`/api/console/access-keys/${encodeURIComponent(accessKey)}/status`, {
      method: "PUT",
      body: { enabled },
    }),
  getAccessKeyPolicy: (accessKey: string) =>
    request<PolicyResponse>(
      `/api/console/access-keys/${encodeURIComponent(accessKey)}/policy`
    ),
  putAccessKeyPolicy: (accessKey: string, policy: string) =>
    request<void>(`/api/console/access-keys/${encodeURIComponent(accessKey)}/policy`, {
      method: "PUT",
      body: { policy },
    }),
  deleteAccessKeyPolicy: (accessKey: string) =>
    request<void>(`/api/console/access-keys/${encodeURIComponent(accessKey)}/policy`, {
      method: "DELETE",
    }),
  rotateAccessKey: (accessKey: string, disableOldKey = true) =>
    request<AccessKeyRotationResult>(
      `/api/console/access-keys/${encodeURIComponent(accessKey)}/rotate`,
      {
        method: "POST",
        body: { disableOldKey },
      }
    ),
  settings: () => request<SystemSettings>("/api/console/settings"),
  updateSettings: (maxUploadSizeBytes: number, publicOrigin?: string | null) =>
    request<SystemSettings>("/api/console/settings", {
      method: "PUT",
      body: { maxUploadSizeBytes, publicOrigin: publicOrigin || null },
    }),
  audit: () => request<AuditEntry[]>("/api/console/audit"),
  verifyAuditChain: () => request<AuditChainVerificationResult>("/api/console/audit/verify"),
  storageClasses: () => request<StorageClassProfile[]>("/api/console/storage-classes"),
  bucketEncryption: (bucketName: string) =>
    request<BucketEncryption>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/encryption`
    ),
  putBucketEncryption: (bucketName: string, payload: BucketEncryptionRequest) =>
    request<BucketEncryption>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/encryption`,
      {
        method: "PUT",
        body: payload,
      }
    ),
  deleteBucketEncryption: (bucketName: string) =>
    request<void>(`/api/console/buckets/${encodeURIComponent(bucketName)}/encryption`, {
      method: "DELETE",
    }),
  bucketQuota: (bucketName: string) =>
    request<BucketQuotaResponse>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/quota`
    ),
  putBucketQuota: (bucketName: string, payload: QuotaRequest) =>
    request<BucketQuotaResponse>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/quota`,
      {
        method: "PUT",
        body: payload,
      }
    ),
  deleteBucketQuota: (bucketName: string) =>
    request<void>(`/api/console/buckets/${encodeURIComponent(bucketName)}/quota`, {
      method: "DELETE",
    }),
  bucketReplication: (bucketName: string) =>
    request<BucketReplicationConfiguration>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/replication`
    ),
  putBucketReplication: (bucketName: string, payload: BucketReplicationConfiguration) =>
    request<BucketReplicationConfiguration>(
      `/api/console/buckets/${encodeURIComponent(bucketName)}/replication`,
      {
        method: "PUT",
        body: payload,
      }
    ),
  deleteBucketReplication: (bucketName: string) =>
    request<void>(`/api/console/buckets/${encodeURIComponent(bucketName)}/replication`, {
      method: "DELETE",
    }),
  replicationTasks: (status?: string, limit?: number) => {
    const params = new URLSearchParams()
    if (status) {
      params.set("status", status)
    }
    if (limit) {
      params.set("limit", String(limit))
    }
    const query = params.toString()
    return request<ReplicationSummary>(
      query ? `/api/console/replication/tasks?${query}` : "/api/console/replication/tasks"
    )
  },
  retryReplicationTask: (taskId: string) =>
    request<ReplicationTaskRecord>(
      `/api/console/replication/tasks/${encodeURIComponent(taskId)}/retry`,
      { method: "POST" }
    ),
  iamUsers: (tenantId?: string) =>
    request<IamUser[]>(
      tenantId
        ? `/api/console/iam/users?tenantId=${encodeURIComponent(tenantId)}`
        : "/api/console/iam/users"
    ),
  createIamUser: (payload: CreateIamUserRequest) =>
    request<IamUser>("/api/console/iam/users", {
      method: "POST",
      body: payload,
    }),
  deleteIamUser: (userName: string) =>
    request<void>(`/api/console/iam/users/${encodeURIComponent(userName)}`, {
      method: "DELETE",
    }),
  createIamUserAccessKey: (userName: string, accessKey?: string, policyJson?: string) =>
    request<AccessKeySecretResult>(
      `/api/console/iam/users/${encodeURIComponent(userName)}/access-keys`,
      {
        method: "POST",
        body: { accessKey: accessKey || null, policyJson: policyJson || null },
      }
    ),
  iamRoles: (tenantId?: string) =>
    request<IamRole[]>(
      tenantId
        ? `/api/console/iam/roles?tenantId=${encodeURIComponent(tenantId)}`
        : "/api/console/iam/roles"
    ),
  createIamRole: (payload: CreateIamRoleRequest) =>
    request<IamRole>("/api/console/iam/roles", {
      method: "POST",
      body: payload,
    }),
  deleteIamRole: (roleName: string) =>
    request<void>(`/api/console/iam/roles/${encodeURIComponent(roleName)}`, {
      method: "DELETE",
    }),
  iamPolicies: (tenantId?: string) =>
    request<IamPolicy[]>(
      tenantId
        ? `/api/console/iam/policies?tenantId=${encodeURIComponent(tenantId)}`
        : "/api/console/iam/policies"
    ),
  putIamPolicy: (policyName: string, payload: PutIamPolicyRequest) =>
    request<IamPolicy>(`/api/console/iam/policies/${encodeURIComponent(policyName)}`, {
      method: "PUT",
      body: payload,
    }),
  deleteIamPolicy: (policyName: string) =>
    request<void>(`/api/console/iam/policies/${encodeURIComponent(policyName)}`, {
      method: "DELETE",
    }),
  iamTenants: () => request<IamTenant[]>("/api/console/iam/tenants"),
  createIamTenant: (payload: CreateIamTenantRequest) =>
    request<IamTenant>("/api/console/iam/tenants", {
      method: "POST",
      body: payload,
    }),
  deleteIamTenant: (tenantId: string) =>
    request<void>(`/api/console/iam/tenants/${encodeURIComponent(tenantId)}`, {
      method: "DELETE",
    }),
  tenantQuota: (tenantId: string) =>
    request<TenantQuotaResponse>(
      `/api/console/tenants/${encodeURIComponent(tenantId)}/quota`
    ),
  putTenantQuota: (tenantId: string, payload: QuotaRequest) =>
    request<TenantQuotaResponse>(
      `/api/console/tenants/${encodeURIComponent(tenantId)}/quota`,
      {
        method: "PUT",
        body: payload,
      }
    ),
  deleteTenantQuota: (tenantId: string) =>
    request<void>(`/api/console/tenants/${encodeURIComponent(tenantId)}/quota`, {
      method: "DELETE",
    }),
}
