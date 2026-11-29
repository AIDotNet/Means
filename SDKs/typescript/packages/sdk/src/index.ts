export type AddressingStyle = "path" | "virtualHosted";

export type FetchLike = (input: string | URL | Request, init?: RequestInit) => Promise<Response>;

export type BodyPayload = BodyInit | null | undefined;

export type ObjectMetadata = Record<string, string>;

const MIN_MULTIPART_PART_SIZE = 5 * 1024 * 1024;
const DEFAULT_MULTIPART_PART_SIZE = 16 * 1024 * 1024;

export interface MeansClientOptions {
  endpoint: string | URL;
  addressingStyle?: AddressingStyle;
  domainSuffix?: string;
  fetch?: FetchLike;
  headers?: HeadersInit;
  signer?: MeansRequestSigner;
}

export interface MeansRequestOptions {
  signal?: AbortSignal;
  headers?: HeadersInit;
}

export interface MeansHttpRequest {
  method: string;
  url: URL;
  headers: Headers;
  body?: BodyPayload;
}

export interface MeansRequestSigner {
  sign(request: MeansHttpRequest): MeansHttpRequest | void | Promise<MeansHttpRequest | void>;
}

export interface BuildMeansUrlOptions {
  endpoint: string | URL;
  addressingStyle?: AddressingStyle;
  domainSuffix?: string;
}

export interface BuildBucketUrlOptions extends BuildMeansUrlOptions {
  bucket: string;
}

export interface BuildObjectUrlOptions extends BuildBucketUrlOptions {
  key: string;
}

export interface BucketInput {
  bucket: string;
}

export interface CreateBucketInput extends BucketInput {
  objectLockEnabledForBucket?: boolean;
}

export interface ObjectInput extends BucketInput {
  key: string;
}

export interface ObjectVersionInput extends ObjectInput {
  versionId?: string;
}

export interface DeleteObjectInput extends ObjectVersionInput {
  bypassGovernanceRetention?: boolean;
}

export type ObjectLockMode = "GOVERNANCE" | "COMPLIANCE";

export type ObjectLockLegalHoldStatus = "ON" | "OFF";

export interface ObjectLockDefaultRetention {
  mode: ObjectLockMode;
  days?: number;
  years?: number;
}

export interface ObjectLockRule {
  defaultRetention?: ObjectLockDefaultRetention;
}

export interface ObjectLockConfiguration {
  objectLockEnabled?: "Enabled";
  rule?: ObjectLockRule;
}

export interface PutObjectLockConfigurationInput extends BucketInput {
  configuration: ObjectLockConfiguration;
}

export interface ObjectRetention {
  mode: ObjectLockMode;
  retainUntilDate: Date | string;
}

export interface PutObjectRetentionInput extends ObjectVersionInput {
  retention: ObjectRetention;
  bypassGovernanceRetention?: boolean;
}

export interface PutObjectLegalHoldInput extends ObjectVersionInput {
  status: ObjectLockLegalHoldStatus;
}

export interface StsCredentials {
  accessKeyId: string;
  secretAccessKey: string;
  sessionToken: string;
  expiration?: Date;
}

export interface AssumedRoleUser {
  assumedRoleId: string;
  arn: string;
}

export interface AssumeRoleInput {
  roleArn: string;
  roleSessionName: string;
  durationSeconds?: number;
  policy?: string;
}

export interface GetSessionTokenInput {
  durationSeconds?: number;
}

export interface ListIamInput {
  tenantId?: string;
}

export interface IamUser {
  userName: string;
  tenantId?: string;
  arn?: string;
  enabled: boolean;
  policies: string[];
  groups: string[];
  createdAt?: Date;
  updatedAt?: Date;
}

export interface CreateIamUserInput {
  userName: string;
  tenantId?: string;
  enabled?: boolean;
  policies?: string[];
  groups?: string[];
}

export interface IamUserInput {
  userName: string;
}

export interface IamRole {
  roleName: string;
  tenantId?: string;
  arn?: string;
  assumeRolePolicyDocument?: string;
  policies: string[];
  maxSessionDurationSeconds?: number;
  description?: string;
  createdAt?: Date;
  updatedAt?: Date;
}

export interface CreateIamRoleInput {
  roleName: string;
  tenantId?: string;
  assumeRolePolicyDocument?: string;
  policies?: string[];
  maxSessionDurationSeconds?: number;
  description?: string;
}

export interface IamRoleInput {
  roleName: string;
}

export interface IamPolicy {
  policyName: string;
  tenantId?: string;
  arn?: string;
  document: string;
  description?: string;
  createdAt?: Date;
  updatedAt?: Date;
}

export interface PutIamPolicyInput {
  policyName: string;
  document: string;
  description?: string;
  tenantId?: string;
}

export interface IamPolicyInput {
  policyName: string;
}

export interface RotateAccessKeyInput {
  accessKey: string;
  gracePeriodSeconds?: number;
  deactivateOldKey?: boolean;
  description?: string;
}

export interface ListObjectsInput extends BucketInput {
  prefix?: string;
  delimiter?: string;
  continuationToken?: string;
  maxKeys?: number;
}

export type BucketVersioningStatus = "Off" | "Enabled" | "Suspended";

export interface ListObjectVersionsInput extends BucketInput {
  prefix?: string;
  delimiter?: string;
  keyMarker?: string;
  versionIdMarker?: string;
  maxKeys?: number;
}

export interface PutObjectInput extends ObjectInput {
  body: BodyPayload;
  contentType?: string;
  metadata?: ObjectMetadata;
  cacheControl?: string;
  contentDisposition?: string;
  objectLockMode?: ObjectLockMode;
  objectLockRetainUntilDate?: Date | string;
  objectLockLegalHoldStatus?: ObjectLockLegalHoldStatus;
}

export interface CopyObjectInput extends ObjectInput {
  sourceBucket: string;
  sourceKey: string;
  sourceVersionId?: string;
  metadata?: ObjectMetadata;
  metadataDirective?: "COPY" | "REPLACE";
  contentType?: string;
  cacheControl?: string;
  contentDisposition?: string;
}

export interface InitiateMultipartUploadInput extends ObjectInput {
  contentType?: string;
  metadata?: ObjectMetadata;
  cacheControl?: string;
  contentDisposition?: string;
}

export interface UploadPartInput extends ObjectInput {
  uploadId: string;
  partNumber: number;
  body: BodyPayload;
  contentType?: string;
}

export interface UploadPartCopyInput extends ObjectInput {
  uploadId: string;
  partNumber: number;
  sourceBucket: string;
  sourceKey: string;
  sourceVersionId?: string;
  copySourceRange?: string;
}

export interface CompletedMultipartPart {
  partNumber: number;
  etag: string;
}

export interface CompleteMultipartUploadInput extends ObjectInput {
  uploadId: string;
  parts: CompletedMultipartPart[];
}

export interface AbortMultipartUploadInput extends ObjectInput {
  uploadId: string;
}

export interface ListPartsInput extends ObjectInput {
  uploadId: string;
  partNumberMarker?: number;
  maxParts?: number;
}

export interface ListMultipartUploadsInput extends BucketInput {
  prefix?: string;
  delimiter?: string;
  keyMarker?: string;
  uploadIdMarker?: string;
  maxUploads?: number;
}

export type MultipartUploadBody = Blob | ArrayBuffer | Uint8Array;

export interface UploadObjectMultipartInput extends ObjectInput {
  body: MultipartUploadBody;
  contentType?: string;
  metadata?: ObjectMetadata;
  cacheControl?: string;
  contentDisposition?: string;
  partSize?: number;
  concurrency?: number;
}

export interface PresignedPutOptions extends MeansRequestOptions {
  contentType?: string;
  metadata?: ObjectMetadata;
  cacheControl?: string;
  contentDisposition?: string;
}

export interface BucketInfo {
  name: string;
  creationDate?: Date;
}

export interface ListedObject {
  key: string;
  etag?: string;
  size: number;
  lastModified?: Date;
  contentType?: string;
  storageClass?: string;
}

export interface ListBucketsResult {
  buckets: BucketInfo[];
  response: Response;
  requestId?: string;
}

export interface ListObjectsResult {
  bucket: string;
  prefix?: string;
  delimiter?: string;
  keyCount: number;
  isTruncated: boolean;
  nextContinuationToken?: string;
  objects: ListedObject[];
  commonPrefixes: string[];
  response: Response;
  requestId?: string;
}

export interface BucketVersioningResult extends OperationResult {
  bucket: string;
  status: BucketVersioningStatus;
}

export interface ObjectVersion {
  key: string;
  versionId: string;
  isLatest: boolean;
  isDeleteMarker: boolean;
  etag?: string;
  size: number;
  lastModified?: Date;
}

export interface ListObjectVersionsResult extends OperationResult {
  bucket: string;
  prefix?: string;
  delimiter?: string;
  isTruncated: boolean;
  nextKeyMarker?: string;
  nextVersionIdMarker?: string;
  versions: ObjectVersion[];
  commonPrefixes: string[];
}

export interface LifecycleRule {
  id: string;
  status: "Enabled" | "Disabled";
  prefix?: string;
  expirationDays?: number;
  noncurrentVersionExpirationDays?: number;
  abortIncompleteMultipartUploadDays?: number;
}

export interface BucketLifecycleConfiguration {
  rules: LifecycleRule[];
}

export interface BucketLifecycleResult extends OperationResult {
  bucket: string;
  configuration: BucketLifecycleConfiguration;
}

export type ObjectTags = Record<string, string>;

export interface ObjectTaggingResult extends OperationResult {
  bucket: string;
  key: string;
  versionId?: string;
  tags: ObjectTags;
}

export interface BucketXmlConfigurationResult extends OperationResult {
  bucket: string;
  xml: string;
}

export interface OperationResult {
  response: Response;
  requestId?: string;
}

export interface BucketOperationResult extends OperationResult {
  bucket: string;
}

export interface ObjectHeaders {
  etag?: string;
  versionId?: string;
  lastModified?: Date;
  contentLength?: number;
  contentType?: string;
  cacheControl?: string;
  contentDisposition?: string;
  contentEncoding?: string;
  acceptRanges?: string;
  objectLockMode?: ObjectLockMode;
  objectLockRetainUntilDate?: Date;
  objectLockLegalHoldStatus?: ObjectLockLegalHoldStatus;
  metadata: ObjectMetadata;
  requestId?: string;
}

export interface DeleteObjectResult extends OperationResult {
  bucket: string;
  key: string;
  versionId?: string;
  deleteMarker: boolean;
}

export interface ObjectLockConfigurationResult extends OperationResult {
  bucket: string;
  configuration: ObjectLockConfiguration;
}

export interface ObjectRetentionResult extends OperationResult {
  bucket: string;
  key: string;
  versionId?: string;
  mode?: ObjectLockMode;
  retainUntilDate?: Date;
}

export interface ObjectLegalHoldResult extends OperationResult {
  bucket: string;
  key: string;
  versionId?: string;
  status: ObjectLockLegalHoldStatus;
}

export interface AssumeRoleResult extends OperationResult {
  credentials: StsCredentials;
  assumedRoleUser: AssumedRoleUser;
}

export interface GetSessionTokenResult extends OperationResult {
  credentials: StsCredentials;
}

export interface IamUserResult extends OperationResult {
  user: IamUser;
}

export interface ListIamUsersResult extends OperationResult {
  users: IamUser[];
}

export interface IamRoleResult extends OperationResult {
  role: IamRole;
}

export interface ListIamRolesResult extends OperationResult {
  roles: IamRole[];
}

export interface IamPolicyResult extends OperationResult {
  policy: IamPolicy;
}

export interface ListIamPoliciesResult extends OperationResult {
  policies: IamPolicy[];
}

export interface RotateAccessKeyResult extends OperationResult {
  accessKey: string;
  secretKey: string;
  previousAccessKey?: string;
  gracePeriodExpiresAt?: Date;
  createdAt?: Date;
}

export interface GetObjectResult extends ObjectHeaders {
  response: Response;
  body: ReadableStream<Uint8Array> | null;
}

export interface HeadObjectResult extends ObjectHeaders {
  response: Response;
}

export interface PutObjectResult extends OperationResult {
  bucket?: string;
  key?: string;
  etag?: string;
  versionId?: string;
}

export interface CopyObjectResult extends OperationResult {
  bucket: string;
  key: string;
  sourceBucket: string;
  sourceKey: string;
  sourceVersionId?: string;
  etag?: string;
  lastModified?: Date;
  versionId?: string;
}

export interface MultipartUploadResult extends OperationResult {
  bucket: string;
  key: string;
  uploadId: string;
}

export interface UploadPartResult extends OperationResult {
  bucket: string;
  key: string;
  uploadId: string;
  partNumber: number;
  etag?: string;
}

export interface CopyPartResult extends OperationResult {
  bucket: string;
  key: string;
  uploadId: string;
  partNumber: number;
  sourceBucket: string;
  sourceKey: string;
  sourceVersionId?: string;
  etag?: string;
  lastModified?: Date;
}

export interface CompleteMultipartUploadResult extends OperationResult {
  bucket: string;
  key: string;
  location?: string;
  etag?: string;
}

export interface MultipartPart {
  partNumber: number;
  etag?: string;
  size: number;
  lastModified?: Date;
}

export interface ListPartsResult extends OperationResult {
  bucket: string;
  key: string;
  uploadId: string;
  initiated?: Date;
  partNumberMarker: number;
  nextPartNumberMarker: number;
  maxParts: number;
  isTruncated: boolean;
  parts: MultipartPart[];
}

export interface MultipartUploadSummary {
  key: string;
  uploadId: string;
  initiated?: Date;
}

export interface ListMultipartUploadsResult extends OperationResult {
  bucket: string;
  prefix?: string;
  delimiter?: string;
  keyMarker?: string;
  uploadIdMarker?: string;
  maxUploads: number;
  isTruncated: boolean;
  nextKeyMarker?: string;
  nextUploadIdMarker?: string;
  uploads: MultipartUploadSummary[];
  commonPrefixes: string[];
}

export interface MeansSdkErrorOptions {
  statusCode: number;
  code?: string;
  requestId?: string;
  resource?: string;
  response: Response;
  body?: string;
}

export class MeansSdkError extends Error {
  readonly statusCode: number;
  readonly code?: string;
  readonly requestId?: string;
  readonly resource?: string;
  readonly response: Response;
  readonly body?: string;

  constructor(message: string, options: MeansSdkErrorOptions) {
    super(message);
    this.name = "MeansSdkError";
    this.statusCode = options.statusCode;
    this.code = options.code;
    this.requestId = options.requestId;
    this.resource = options.resource;
    this.response = options.response;
    this.body = options.body;
  }
}

export class MeansClient {
  private readonly endpoint: URL;
  private readonly addressingStyle: AddressingStyle;
  private readonly domainSuffix?: string;
  private readonly fetchImpl: FetchLike;
  private readonly defaultHeaders: Headers;
  private readonly signer?: MeansRequestSigner;

  constructor(options: MeansClientOptions) {
    this.endpoint = normalizeEndpoint(options.endpoint);
    this.addressingStyle = options.addressingStyle ?? "path";
    this.domainSuffix = options.domainSuffix;
    this.defaultHeaders = new Headers(options.headers);
    this.signer = options.signer;

    const fetchImpl = options.fetch ?? globalThis.fetch?.bind(globalThis);
    if (!fetchImpl) {
      throw new Error("A fetch implementation is required in this runtime.");
    }

    this.fetchImpl = fetchImpl;
  }

  async listBuckets(options: MeansRequestOptions = {}): Promise<ListBucketsResult> {
    const response = await this.execute("GET", this.serviceUrl(), { options });
    const xml = await response.text();
    return {
      buckets: parseListBuckets(xml),
      response,
      requestId: getRequestId(response)
    };
  }

  async createBucket(input: CreateBucketInput, options: MeansRequestOptions = {}): Promise<BucketOperationResult> {
    assertBucket(input.bucket);
    const headers = new Headers();
    if (input.objectLockEnabledForBucket) {
      headers.set("x-amz-bucket-object-lock-enabled", "true");
    }

    const response = await this.execute("PUT", this.bucketUrl(input.bucket), { headers, options });
    return {
      bucket: input.bucket,
      response,
      requestId: getRequestId(response)
    };
  }

  async headBucket(input: BucketInput, options: MeansRequestOptions = {}): Promise<BucketOperationResult> {
    assertBucket(input.bucket);
    const response = await this.execute("HEAD", this.bucketUrl(input.bucket), { options });
    return {
      bucket: input.bucket,
      response,
      requestId: getRequestId(response)
    };
  }

  async deleteBucket(input: BucketInput, options: MeansRequestOptions = {}): Promise<BucketOperationResult> {
    assertBucket(input.bucket);
    const response = await this.execute("DELETE", this.bucketUrl(input.bucket), { options });
    return {
      bucket: input.bucket,
      response,
      requestId: getRequestId(response)
    };
  }

  async listObjects(input: ListObjectsInput, options: MeansRequestOptions = {}): Promise<ListObjectsResult> {
    assertBucket(input.bucket);
    const url = this.bucketUrl(input.bucket);
    url.searchParams.set("list-type", "2");
    appendQuery(url, "prefix", input.prefix);
    appendQuery(url, "delimiter", input.delimiter);
    appendQuery(url, "continuation-token", input.continuationToken);
    appendQuery(url, "max-keys", input.maxKeys?.toString());

    const response = await this.execute("GET", url, { options });
    const xml = await response.text();
    return {
      ...parseListObjects(xml, input.bucket),
      response,
      requestId: getRequestId(response)
    };
  }

  async getBucketVersioning(input: BucketInput, options: MeansRequestOptions = {}): Promise<BucketVersioningResult> {
    assertBucket(input.bucket);
    const url = this.bucketUrl(input.bucket);
    url.searchParams.set("versioning", "");
    const response = await this.execute("GET", url, { options });
    const xml = await response.text();
    return {
      bucket: input.bucket,
      status: (readXmlTag(xml, "Status") as BucketVersioningStatus | undefined) ?? "Off",
      response,
      requestId: getRequestId(response)
    };
  }

  async setBucketVersioning(
    input: BucketInput & { status: BucketVersioningStatus },
    options: MeansRequestOptions = {}
  ): Promise<BucketOperationResult> {
    assertBucket(input.bucket);
    assertVersioningStatus(input.status);
    const url = this.bucketUrl(input.bucket);
    url.searchParams.set("versioning", "");
    const response = await this.execute("PUT", url, {
      body: bucketVersioningXml(input.status),
      headers: { "content-type": "application/xml" },
      options
    });
    return {
      bucket: input.bucket,
      response,
      requestId: getRequestId(response)
    };
  }

  async listObjectVersions(
    input: ListObjectVersionsInput,
    options: MeansRequestOptions = {}
  ): Promise<ListObjectVersionsResult> {
    assertBucket(input.bucket);
    const url = this.bucketUrl(input.bucket);
    url.searchParams.set("versions", "");
    appendQuery(url, "prefix", input.prefix);
    appendQuery(url, "delimiter", input.delimiter);
    appendQuery(url, "key-marker", input.keyMarker);
    appendQuery(url, "version-id-marker", input.versionIdMarker);
    appendQuery(url, "max-keys", input.maxKeys?.toString());
    const response = await this.execute("GET", url, { options });
    const xml = await response.text();
    return {
      ...parseObjectVersions(xml, input.bucket),
      response,
      requestId: getRequestId(response)
    };
  }

  async getBucketLifecycle(input: BucketInput, options: MeansRequestOptions = {}): Promise<BucketLifecycleResult> {
    assertBucket(input.bucket);
    const url = this.bucketUrl(input.bucket);
    url.searchParams.set("lifecycle", "");
    const response = await this.execute("GET", url, { options });
    const xml = await response.text();
    return {
      bucket: input.bucket,
      configuration: parseBucketLifecycle(xml),
      response,
      requestId: getRequestId(response)
    };
  }

  async putBucketLifecycle(
    input: BucketInput & { configuration: BucketLifecycleConfiguration },
    options: MeansRequestOptions = {}
  ): Promise<BucketOperationResult> {
    assertBucket(input.bucket);
    assertLifecycleConfiguration(input.configuration);
    const url = this.bucketUrl(input.bucket);
    url.searchParams.set("lifecycle", "");
    const response = await this.execute("PUT", url, {
      body: bucketLifecycleXml(input.configuration),
      headers: { "content-type": "application/xml" },
      options
    });
    return {
      bucket: input.bucket,
      response,
      requestId: getRequestId(response)
    };
  }

  async deleteBucketLifecycle(input: BucketInput, options: MeansRequestOptions = {}): Promise<BucketOperationResult> {
    assertBucket(input.bucket);
    const url = this.bucketUrl(input.bucket);
    url.searchParams.set("lifecycle", "");
    const response = await this.execute("DELETE", url, { options });
    return {
      bucket: input.bucket,
      response,
      requestId: getRequestId(response)
    };
  }

  async getBucketCors(input: BucketInput, options: MeansRequestOptions = {}): Promise<BucketXmlConfigurationResult> {
    return this.getBucketXmlConfiguration(input, "cors", options);
  }

  async putBucketCors(
    input: BucketInput & { xml: string },
    options: MeansRequestOptions = {}
  ): Promise<BucketOperationResult> {
    return this.putBucketXmlConfiguration(input, "cors", "CORSConfiguration", options);
  }

  async deleteBucketCors(input: BucketInput, options: MeansRequestOptions = {}): Promise<BucketOperationResult> {
    return this.deleteBucketXmlConfiguration(input, "cors", options);
  }

  async getBucketNotification(input: BucketInput, options: MeansRequestOptions = {}): Promise<BucketXmlConfigurationResult> {
    return this.getBucketXmlConfiguration(input, "notification", options);
  }

  async putBucketNotification(
    input: BucketInput & { xml: string },
    options: MeansRequestOptions = {}
  ): Promise<BucketOperationResult> {
    return this.putBucketXmlConfiguration(input, "notification", "NotificationConfiguration", options);
  }

  async deleteBucketNotification(input: BucketInput, options: MeansRequestOptions = {}): Promise<BucketOperationResult> {
    return this.deleteBucketXmlConfiguration(input, "notification", options);
  }

  async getObjectLockConfiguration(
    input: BucketInput,
    options: MeansRequestOptions = {}
  ): Promise<ObjectLockConfigurationResult> {
    assertBucket(input.bucket);
    const url = this.bucketUrl(input.bucket);
    url.searchParams.set("object-lock", "");
    const response = await this.execute("GET", url, { options });
    const xml = await response.text();
    return {
      bucket: input.bucket,
      configuration: parseObjectLockConfiguration(xml),
      response,
      requestId: getRequestId(response)
    };
  }

  async putObjectLockConfiguration(
    input: PutObjectLockConfigurationInput,
    options: MeansRequestOptions = {}
  ): Promise<BucketOperationResult> {
    assertBucket(input.bucket);
    assertObjectLockConfiguration(input.configuration);
    const url = this.bucketUrl(input.bucket);
    url.searchParams.set("object-lock", "");
    const response = await this.execute("PUT", url, {
      body: objectLockConfigurationXml(input.configuration),
      headers: { "content-type": "application/xml" },
      options
    });
    return {
      bucket: input.bucket,
      response,
      requestId: getRequestId(response)
    };
  }

  async getObjectRetention(
    input: ObjectVersionInput,
    options: MeansRequestOptions = {}
  ): Promise<ObjectRetentionResult> {
    assertBucket(input.bucket);
    assertKey(input.key);
    const url = this.objectUrl(input.bucket, input.key);
    url.searchParams.set("retention", "");
    appendQuery(url, "versionId", input.versionId);
    const response = await this.execute("GET", url, { options });
    const xml = await response.text();
    const parsed = parseObjectRetention(xml);
    return {
      bucket: input.bucket,
      key: input.key,
      versionId: input.versionId,
      mode: parsed.mode,
      retainUntilDate: parsed.retainUntilDate,
      response,
      requestId: getRequestId(response)
    };
  }

  async putObjectRetention(
    input: PutObjectRetentionInput,
    options: MeansRequestOptions = {}
  ): Promise<OperationResult> {
    assertBucket(input.bucket);
    assertKey(input.key);
    assertObjectRetention(input.retention);
    const url = this.objectUrl(input.bucket, input.key);
    url.searchParams.set("retention", "");
    appendQuery(url, "versionId", input.versionId);
    const headers = new Headers({ "content-type": "application/xml" });
    if (input.bypassGovernanceRetention) {
      headers.set("x-amz-bypass-governance-retention", "true");
    }

    const response = await this.execute("PUT", url, {
      body: objectRetentionXml(input.retention),
      headers,
      options
    });
    return {
      response,
      requestId: getRequestId(response)
    };
  }

  async getObjectLegalHold(
    input: ObjectVersionInput,
    options: MeansRequestOptions = {}
  ): Promise<ObjectLegalHoldResult> {
    assertBucket(input.bucket);
    assertKey(input.key);
    const url = this.objectUrl(input.bucket, input.key);
    url.searchParams.set("legal-hold", "");
    appendQuery(url, "versionId", input.versionId);
    const response = await this.execute("GET", url, { options });
    const xml = await response.text();
    return {
      bucket: input.bucket,
      key: input.key,
      versionId: input.versionId,
      status: parseObjectLegalHold(xml),
      response,
      requestId: getRequestId(response)
    };
  }

  async putObjectLegalHold(
    input: PutObjectLegalHoldInput,
    options: MeansRequestOptions = {}
  ): Promise<OperationResult> {
    assertBucket(input.bucket);
    assertKey(input.key);
    const status = normalizeLegalHoldStatus(input.status);
    const url = this.objectUrl(input.bucket, input.key);
    url.searchParams.set("legal-hold", "");
    appendQuery(url, "versionId", input.versionId);
    const response = await this.execute("PUT", url, {
      body: objectLegalHoldXml(status),
      headers: { "content-type": "application/xml" },
      options
    });
    return {
      response,
      requestId: getRequestId(response)
    };
  }

  async putObject(input: PutObjectInput, options: MeansRequestOptions = {}): Promise<PutObjectResult> {
    assertBucket(input.bucket);
    assertKey(input.key);

    const headers = objectWriteHeaders(input);
    const response = await this.execute("PUT", this.objectUrl(input.bucket, input.key), {
      body: input.body,
      headers,
      options
    });

    return {
      bucket: input.bucket,
      key: input.key,
      etag: cleanEtag(response.headers.get("etag") ?? undefined),
      versionId: response.headers.get("x-amz-version-id") ?? undefined,
      response,
      requestId: getRequestId(response)
    };
  }

  async getObject(input: ObjectVersionInput, options: MeansRequestOptions = {}): Promise<GetObjectResult> {
    assertBucket(input.bucket);
    assertKey(input.key);
    const url = this.objectUrl(input.bucket, input.key);
    appendQuery(url, "versionId", input.versionId);
    const response = await this.execute("GET", url, { options });
    return objectResult(response);
  }

  async headObject(input: ObjectVersionInput, options: MeansRequestOptions = {}): Promise<HeadObjectResult> {
    assertBucket(input.bucket);
    assertKey(input.key);
    const url = this.objectUrl(input.bucket, input.key);
    appendQuery(url, "versionId", input.versionId);
    const response = await this.execute("HEAD", url, { options });
    return {
      ...parseObjectHeaders(response),
      response
    };
  }

  async deleteObject(input: DeleteObjectInput, options: MeansRequestOptions = {}): Promise<DeleteObjectResult> {
    assertBucket(input.bucket);
    assertKey(input.key);
    const url = this.objectUrl(input.bucket, input.key);
    appendQuery(url, "versionId", input.versionId);
    const headers = new Headers();
    if (input.bypassGovernanceRetention) {
      headers.set("x-amz-bypass-governance-retention", "true");
    }

    const response = await this.execute("DELETE", url, { headers, options });
    return {
      bucket: input.bucket,
      key: input.key,
      versionId: response.headers.get("x-amz-version-id") ?? undefined,
      deleteMarker: (response.headers.get("x-amz-delete-marker") ?? "false").toLowerCase() === "true",
      response,
      requestId: getRequestId(response)
    };
  }

  async copyObject(input: CopyObjectInput, options: MeansRequestOptions = {}): Promise<CopyObjectResult> {
    assertBucket(input.bucket);
    assertKey(input.key);
    assertBucket(input.sourceBucket);
    assertKey(input.sourceKey);

    const headers = objectWriteHeaders(input);
    headers.set("x-amz-copy-source", copySourceHeader(input.sourceBucket, input.sourceKey, input.sourceVersionId));
    headers.set("x-amz-metadata-directive", normalizeMetadataDirective(input.metadataDirective, hasCopyOverrides(input)));

    const response = await this.execute("PUT", this.objectUrl(input.bucket, input.key), {
      headers,
      options
    });
    const xml = await response.text();

    return {
      bucket: input.bucket,
      key: input.key,
      sourceBucket: input.sourceBucket,
      sourceKey: input.sourceKey,
      sourceVersionId: input.sourceVersionId,
      etag: cleanEtag(readXmlTag(xml, "ETag") ?? response.headers.get("etag") ?? undefined),
      lastModified: parseDate(readXmlTag(xml, "LastModified")),
      versionId: response.headers.get("x-amz-version-id") ?? undefined,
      response,
      requestId: getRequestId(response)
    };
  }

  async getObjectTagging(input: ObjectVersionInput, options: MeansRequestOptions = {}): Promise<ObjectTaggingResult> {
    assertBucket(input.bucket);
    assertKey(input.key);
    const url = this.objectUrl(input.bucket, input.key);
    url.searchParams.set("tagging", "");
    appendQuery(url, "versionId", input.versionId);
    const response = await this.execute("GET", url, { options });
    const xml = await response.text();
    return {
      bucket: input.bucket,
      key: input.key,
      versionId: input.versionId,
      tags: parseObjectTagging(xml),
      response,
      requestId: getRequestId(response)
    };
  }

  async putObjectTagging(
    input: ObjectVersionInput & { tags: ObjectTags },
    options: MeansRequestOptions = {}
  ): Promise<OperationResult> {
    assertBucket(input.bucket);
    assertKey(input.key);
    assertTags(input.tags);
    const url = this.objectUrl(input.bucket, input.key);
    url.searchParams.set("tagging", "");
    appendQuery(url, "versionId", input.versionId);
    const response = await this.execute("PUT", url, {
      body: objectTaggingXml(input.tags),
      headers: { "content-type": "application/xml" },
      options
    });
    return {
      response,
      requestId: getRequestId(response)
    };
  }

  async deleteObjectTagging(input: ObjectVersionInput, options: MeansRequestOptions = {}): Promise<OperationResult> {
    assertBucket(input.bucket);
    assertKey(input.key);
    const url = this.objectUrl(input.bucket, input.key);
    url.searchParams.set("tagging", "");
    appendQuery(url, "versionId", input.versionId);
    const response = await this.execute("DELETE", url, { options });
    return {
      response,
      requestId: getRequestId(response)
    };
  }

  async initiateMultipartUpload(
    input: InitiateMultipartUploadInput,
    options: MeansRequestOptions = {}
  ): Promise<MultipartUploadResult> {
    assertBucket(input.bucket);
    assertKey(input.key);
    const url = this.objectUrl(input.bucket, input.key);
    url.searchParams.set("uploads", "");
    const response = await this.execute("POST", url, {
      body: "",
      headers: objectWriteHeaders(input),
      options
    });
    const xml = await response.text();
    return {
      bucket: readXmlTag(xml, "Bucket") ?? input.bucket,
      key: readXmlTag(xml, "Key") ?? input.key,
      uploadId: readXmlTag(xml, "UploadId") ?? "",
      response,
      requestId: getRequestId(response)
    };
  }

  async uploadPart(input: UploadPartInput, options: MeansRequestOptions = {}): Promise<UploadPartResult> {
    assertBucket(input.bucket);
    assertKey(input.key);
    assertUploadId(input.uploadId);
    assertPartNumber(input.partNumber);
    const url = this.objectUrl(input.bucket, input.key);
    url.searchParams.set("partNumber", input.partNumber.toString());
    url.searchParams.set("uploadId", input.uploadId);
    const headers = new Headers();
    if (input.contentType) {
      headers.set("content-type", input.contentType);
    }

    const response = await this.execute("PUT", url, {
      body: input.body,
      headers,
      options
    });

    return {
      bucket: input.bucket,
      key: input.key,
      uploadId: input.uploadId,
      partNumber: input.partNumber,
      etag: cleanEtag(response.headers.get("etag") ?? undefined),
      response,
      requestId: getRequestId(response)
    };
  }

  async uploadPartCopy(input: UploadPartCopyInput, options: MeansRequestOptions = {}): Promise<CopyPartResult> {
    assertBucket(input.bucket);
    assertKey(input.key);
    assertUploadId(input.uploadId);
    assertPartNumber(input.partNumber);
    assertBucket(input.sourceBucket);
    assertKey(input.sourceKey);
    const url = this.objectUrl(input.bucket, input.key);
    url.searchParams.set("partNumber", input.partNumber.toString());
    url.searchParams.set("uploadId", input.uploadId);
    const headers = new Headers();
    headers.set("x-amz-copy-source", copySourceHeader(input.sourceBucket, input.sourceKey, input.sourceVersionId));
    if (input.copySourceRange) {
      headers.set("x-amz-copy-source-range", input.copySourceRange);
    }

    const response = await this.execute("PUT", url, {
      headers,
      options
    });
    const xml = await response.text();
    return {
      bucket: input.bucket,
      key: input.key,
      uploadId: input.uploadId,
      partNumber: input.partNumber,
      sourceBucket: input.sourceBucket,
      sourceKey: input.sourceKey,
      sourceVersionId: input.sourceVersionId,
      etag: cleanEtag(readXmlTag(xml, "ETag") ?? response.headers.get("etag") ?? undefined),
      lastModified: parseDate(readXmlTag(xml, "LastModified")),
      response,
      requestId: getRequestId(response)
    };
  }

  async completeMultipartUpload(
    input: CompleteMultipartUploadInput,
    options: MeansRequestOptions = {}
  ): Promise<CompleteMultipartUploadResult> {
    assertBucket(input.bucket);
    assertKey(input.key);
    assertUploadId(input.uploadId);
    assertCompletedParts(input.parts);
    const url = this.objectUrl(input.bucket, input.key);
    url.searchParams.set("uploadId", input.uploadId);
    const response = await this.execute("POST", url, {
      body: completeMultipartXml(input.parts),
      headers: { "content-type": "application/xml" },
      options
    });
    const xml = await response.text();
    return {
      bucket: readXmlTag(xml, "Bucket") ?? input.bucket,
      key: readXmlTag(xml, "Key") ?? input.key,
      location: readXmlTag(xml, "Location") ?? undefined,
      etag: cleanEtag(readXmlTag(xml, "ETag") ?? response.headers.get("etag") ?? undefined),
      response,
      requestId: getRequestId(response)
    };
  }

  async abortMultipartUpload(input: AbortMultipartUploadInput, options: MeansRequestOptions = {}): Promise<OperationResult> {
    assertBucket(input.bucket);
    assertKey(input.key);
    assertUploadId(input.uploadId);
    const url = this.objectUrl(input.bucket, input.key);
    url.searchParams.set("uploadId", input.uploadId);
    const response = await this.execute("DELETE", url, { options });
    return {
      response,
      requestId: getRequestId(response)
    };
  }

  async listParts(input: ListPartsInput, options: MeansRequestOptions = {}): Promise<ListPartsResult> {
    assertBucket(input.bucket);
    assertKey(input.key);
    assertUploadId(input.uploadId);
    const url = this.objectUrl(input.bucket, input.key);
    url.searchParams.set("uploadId", input.uploadId);
    appendQuery(url, "part-number-marker", input.partNumberMarker?.toString());
    appendQuery(url, "max-parts", input.maxParts?.toString());
    const response = await this.execute("GET", url, { options });
    const xml = await response.text();
    return {
      bucket: readXmlTag(xml, "Bucket") ?? input.bucket,
      key: readXmlTag(xml, "Key") ?? input.key,
      uploadId: readXmlTag(xml, "UploadId") ?? input.uploadId,
      initiated: parseDate(readXmlTag(xml, "Initiated")),
      partNumberMarker: parseInteger(readXmlTag(xml, "PartNumberMarker")) ?? 0,
      nextPartNumberMarker: parseInteger(readXmlTag(xml, "NextPartNumberMarker")) ?? 0,
      maxParts: parseInteger(readXmlTag(xml, "MaxParts")) ?? 0,
      isTruncated: (readXmlTag(xml, "IsTruncated") ?? "false").toLowerCase() === "true",
      parts: parseMultipartParts(xml),
      response,
      requestId: getRequestId(response)
    };
  }

  async listMultipartUploads(
    input: ListMultipartUploadsInput,
    options: MeansRequestOptions = {}
  ): Promise<ListMultipartUploadsResult> {
    assertBucket(input.bucket);
    const url = this.bucketUrl(input.bucket);
    url.searchParams.set("uploads", "");
    appendQuery(url, "prefix", input.prefix);
    appendQuery(url, "delimiter", input.delimiter);
    appendQuery(url, "key-marker", input.keyMarker);
    appendQuery(url, "upload-id-marker", input.uploadIdMarker);
    appendQuery(url, "max-uploads", input.maxUploads?.toString());
    const response = await this.execute("GET", url, { options });
    const xml = await response.text();
    return {
      bucket: readXmlTag(xml, "Bucket") ?? input.bucket,
      prefix: readXmlTag(xml, "Prefix") ?? undefined,
      delimiter: readXmlTag(xml, "Delimiter") ?? undefined,
      keyMarker: readXmlTag(xml, "KeyMarker") ?? undefined,
      uploadIdMarker: readXmlTag(xml, "UploadIdMarker") ?? undefined,
      maxUploads: parseInteger(readXmlTag(xml, "MaxUploads")) ?? 0,
      isTruncated: (readXmlTag(xml, "IsTruncated") ?? "false").toLowerCase() === "true",
      nextKeyMarker: readXmlTag(xml, "NextKeyMarker") ?? undefined,
      nextUploadIdMarker: readXmlTag(xml, "NextUploadIdMarker") ?? undefined,
      uploads: parseMultipartUploads(xml),
      commonPrefixes: parseCommonPrefixes(xml),
      response,
      requestId: getRequestId(response)
    };
  }

  async uploadObjectMultipart(
    input: UploadObjectMultipartInput,
    options: MeansRequestOptions = {}
  ): Promise<CompleteMultipartUploadResult> {
    assertBucket(input.bucket);
    assertKey(input.key);
    const partSize = input.partSize ?? DEFAULT_MULTIPART_PART_SIZE;
    if (partSize < MIN_MULTIPART_PART_SIZE) {
      throw new RangeError("Multipart part size must be at least 5 MiB.");
    }

    const concurrency = normalizeMultipartConcurrency(input.concurrency);
    const upload = await this.initiateMultipartUpload({
      bucket: input.bucket,
      key: input.key,
      contentType: input.contentType ?? multipartBodyContentType(input.body),
      metadata: input.metadata,
      cacheControl: input.cacheControl,
      contentDisposition: input.contentDisposition
    }, options);
    const parts: CompletedMultipartPart[] = [];
    try {
      const size = multipartBodySize(input.body);
      const partCount = Math.ceil(size / partSize);
      const completed = new Array<CompletedMultipartPart>(partCount);
      let nextPartIndex = 0;
      let failed = false;
      const worker = async () => {
        while (!failed) {
          const partIndex = nextPartIndex;
          nextPartIndex += 1;
          if (partIndex >= partCount) {
            return;
          }

          const partNumber = partIndex + 1;
          const offset = partIndex * partSize;
          const part = await this.uploadPart({
            bucket: input.bucket,
            key: input.key,
            uploadId: upload.uploadId,
            partNumber,
            body: multipartBodySlice(input.body, offset, Math.min(offset + partSize, size)),
            contentType: input.contentType ?? multipartBodyContentType(input.body)
          }, options).catch((error) => {
            failed = true;
            throw error;
          });
          completed[partIndex] = { partNumber, etag: part.etag ?? "" };
        }
      };

      if (partCount > 0) {
        await Promise.all(Array.from({ length: Math.min(concurrency, partCount) }, () => worker()));
        parts.push(...completed);
      }

      if (parts.length === 0) {
        const part = await this.uploadPart({
          bucket: input.bucket,
          key: input.key,
          uploadId: upload.uploadId,
          partNumber: 1,
          body: new Uint8Array(),
          contentType: input.contentType ?? multipartBodyContentType(input.body)
        }, options);
        parts.push({ partNumber: 1, etag: part.etag ?? "" });
      }

      return await this.completeMultipartUpload({
        bucket: input.bucket,
        key: input.key,
        uploadId: upload.uploadId,
        parts
      }, options);
    } catch (error) {
      await this.abortMultipartUpload({
        bucket: input.bucket,
        key: input.key,
        uploadId: upload.uploadId
      }, options).catch(() => undefined);
      throw error;
    }
  }

  async getObjectFromUrl(url: string | URL, options: MeansRequestOptions = {}): Promise<GetObjectResult> {
    const response = await this.execute("GET", new URL(url.toString()), { options, sign: false });
    return objectResult(response);
  }

  async headObjectFromUrl(url: string | URL, options: MeansRequestOptions = {}): Promise<HeadObjectResult> {
    const response = await this.execute("HEAD", new URL(url.toString()), { options, sign: false });
    return {
      ...parseObjectHeaders(response),
      response
    };
  }

  async putObjectToUrl(
    url: string | URL,
    body: BodyPayload,
    options: PresignedPutOptions = {}
  ): Promise<PutObjectResult> {
    const { contentType, metadata, cacheControl, contentDisposition, ...requestOptions } = options;
    const headers = objectWriteHeaders({
      contentType,
      metadata,
      cacheControl,
      contentDisposition
    });

    const response = await this.execute("PUT", new URL(url.toString()), {
      body,
      headers,
      options: requestOptions,
      sign: false
    });

    return {
      etag: cleanEtag(response.headers.get("etag") ?? undefined),
      versionId: response.headers.get("x-amz-version-id") ?? undefined,
      response,
      requestId: getRequestId(response)
    };
  }

  async assumeRole(input: AssumeRoleInput, options: MeansRequestOptions = {}): Promise<AssumeRoleResult> {
    assertNonEmpty(input.roleArn, "Role ARN is required.");
    assertNonEmpty(input.roleSessionName, "Role session name is required.");
    assertPositiveInteger(input.durationSeconds, "durationSeconds");
    const params = new URLSearchParams();
    params.set("Action", "AssumeRole");
    params.set("Version", "2011-06-15");
    params.set("RoleArn", input.roleArn);
    params.set("RoleSessionName", input.roleSessionName);
    if (input.durationSeconds != null) {
      params.set("DurationSeconds", input.durationSeconds.toString());
    }

    if (input.policy) {
      params.set("Policy", input.policy);
    }

    const response = await this.execute("POST", this.endpointUrl("/sts"), {
      body: params.toString(),
      headers: { "content-type": "application/x-www-form-urlencoded" },
      options
    });
    const xml = await response.text();
    const parsed = parseAssumeRole(xml);
    return {
      credentials: parsed.credentials,
      assumedRoleUser: parsed.assumedRoleUser,
      response,
      requestId: parsed.requestId ?? getRequestId(response)
    };
  }

  async getSessionToken(input: GetSessionTokenInput = {}, options: MeansRequestOptions = {}): Promise<GetSessionTokenResult> {
    assertPositiveInteger(input.durationSeconds, "durationSeconds");
    const params = new URLSearchParams();
    params.set("Action", "GetSessionToken");
    params.set("Version", "2011-06-15");
    if (input.durationSeconds != null) {
      params.set("DurationSeconds", input.durationSeconds.toString());
    }

    const response = await this.execute("POST", this.endpointUrl("/sts"), {
      body: params.toString(),
      headers: { "content-type": "application/x-www-form-urlencoded" },
      options
    });
    const xml = await response.text();
    const parsed = parseGetSessionToken(xml);
    return {
      credentials: parsed.credentials,
      response,
      requestId: parsed.requestId ?? getRequestId(response)
    };
  }

  async listIamUsers(input: ListIamInput = {}, options: MeansRequestOptions = {}): Promise<ListIamUsersResult> {
    const url = this.endpointUrl("/api/iam/users");
    appendQuery(url, "tenantId", input.tenantId);
    const response = await this.execute("GET", url, { options });
    const text = await response.text();
    return {
      users: parseIamUsersJson(text),
      response,
      requestId: getRequestId(response)
    };
  }

  async createIamUser(input: CreateIamUserInput, options: MeansRequestOptions = {}): Promise<IamUserResult> {
    assertNonEmpty(input.userName, "IAM user name is required.");
    const payload: Record<string, unknown> = {
      userName: input.userName,
      enabled: input.enabled ?? true
    };
    if (input.tenantId) {
      payload.tenantId = input.tenantId;
    }

    if (input.policies) {
      payload.policies = input.policies;
    }

    if (input.groups) {
      payload.groups = input.groups;
    }

    const response = await this.execute("POST", this.endpointUrl("/api/iam/users"), {
      body: JSON.stringify(payload),
      headers: { "content-type": "application/json" },
      options
    });
    const text = await response.text();
    return {
      user: parseIamUserJson(text, input.userName),
      response,
      requestId: getRequestId(response)
    };
  }

  async getIamUser(input: IamUserInput, options: MeansRequestOptions = {}): Promise<IamUserResult> {
    assertNonEmpty(input.userName, "IAM user name is required.");
    const response = await this.execute("GET", this.endpointUrl(`/api/iam/users/${encodePathSegment(input.userName)}`), { options });
    const text = await response.text();
    return {
      user: parseIamUserJson(text, input.userName),
      response,
      requestId: getRequestId(response)
    };
  }

  async deleteIamUser(input: IamUserInput, options: MeansRequestOptions = {}): Promise<OperationResult> {
    assertNonEmpty(input.userName, "IAM user name is required.");
    const response = await this.execute("DELETE", this.endpointUrl(`/api/iam/users/${encodePathSegment(input.userName)}`), { options });
    return {
      response,
      requestId: getRequestId(response)
    };
  }

  async listIamRoles(input: ListIamInput = {}, options: MeansRequestOptions = {}): Promise<ListIamRolesResult> {
    const url = this.endpointUrl("/api/iam/roles");
    appendQuery(url, "tenantId", input.tenantId);
    const response = await this.execute("GET", url, { options });
    const text = await response.text();
    return {
      roles: parseIamRolesJson(text),
      response,
      requestId: getRequestId(response)
    };
  }

  async createIamRole(input: CreateIamRoleInput, options: MeansRequestOptions = {}): Promise<IamRoleResult> {
    assertNonEmpty(input.roleName, "IAM role name is required.");
    const payload: Record<string, unknown> = {
      roleName: input.roleName
    };
    if (input.tenantId) {
      payload.tenantId = input.tenantId;
    }

    if (input.assumeRolePolicyDocument) {
      payload.assumeRolePolicyDocument = input.assumeRolePolicyDocument;
    }

    if (input.policies) {
      payload.policies = input.policies;
    }

    if (input.maxSessionDurationSeconds != null) {
      payload.maxSessionDurationSeconds = input.maxSessionDurationSeconds;
    }

    if (input.description) {
      payload.description = input.description;
    }

    const response = await this.execute("POST", this.endpointUrl("/api/iam/roles"), {
      body: JSON.stringify(payload),
      headers: { "content-type": "application/json" },
      options
    });
    const text = await response.text();
    return {
      role: parseIamRoleJson(text, input.roleName),
      response,
      requestId: getRequestId(response)
    };
  }

  async getIamRole(input: IamRoleInput, options: MeansRequestOptions = {}): Promise<IamRoleResult> {
    assertNonEmpty(input.roleName, "IAM role name is required.");
    const response = await this.execute("GET", this.endpointUrl(`/api/iam/roles/${encodePathSegment(input.roleName)}`), { options });
    const text = await response.text();
    return {
      role: parseIamRoleJson(text, input.roleName),
      response,
      requestId: getRequestId(response)
    };
  }

  async deleteIamRole(input: IamRoleInput, options: MeansRequestOptions = {}): Promise<OperationResult> {
    assertNonEmpty(input.roleName, "IAM role name is required.");
    const response = await this.execute("DELETE", this.endpointUrl(`/api/iam/roles/${encodePathSegment(input.roleName)}`), { options });
    return {
      response,
      requestId: getRequestId(response)
    };
  }

  async listIamPolicies(input: ListIamInput = {}, options: MeansRequestOptions = {}): Promise<ListIamPoliciesResult> {
    const url = this.endpointUrl("/api/iam/policies");
    appendQuery(url, "tenantId", input.tenantId);
    const response = await this.execute("GET", url, { options });
    const text = await response.text();
    return {
      policies: parseIamPoliciesJson(text),
      response,
      requestId: getRequestId(response)
    };
  }

  async getIamPolicy(input: IamPolicyInput, options: MeansRequestOptions = {}): Promise<IamPolicyResult> {
    assertNonEmpty(input.policyName, "IAM policy name is required.");
    const response = await this.execute("GET", this.endpointUrl(`/api/iam/policies/${encodePathSegment(input.policyName)}`), { options });
    const text = await response.text();
    return {
      policy: parseIamPolicyJson(text, input.policyName),
      response,
      requestId: getRequestId(response)
    };
  }

  async putIamPolicy(input: PutIamPolicyInput, options: MeansRequestOptions = {}): Promise<IamPolicyResult> {
    assertNonEmpty(input.policyName, "IAM policy name is required.");
    assertNonEmpty(input.document, "IAM policy document is required.");
    const payload: Record<string, unknown> = {
      policyName: input.policyName,
      document: input.document
    };
    if (input.description) {
      payload.description = input.description;
    }

    if (input.tenantId) {
      payload.tenantId = input.tenantId;
    }

    const response = await this.execute("PUT", this.endpointUrl(`/api/iam/policies/${encodePathSegment(input.policyName)}`), {
      body: JSON.stringify(payload),
      headers: { "content-type": "application/json" },
      options
    });
    const text = await response.text();
    return {
      policy: parseIamPolicyJson(text, input.policyName, input.document),
      response,
      requestId: getRequestId(response)
    };
  }

  async deleteIamPolicy(input: IamPolicyInput, options: MeansRequestOptions = {}): Promise<OperationResult> {
    assertNonEmpty(input.policyName, "IAM policy name is required.");
    const response = await this.execute("DELETE", this.endpointUrl(`/api/iam/policies/${encodePathSegment(input.policyName)}`), { options });
    return {
      response,
      requestId: getRequestId(response)
    };
  }

  async rotateAccessKey(input: RotateAccessKeyInput, options: MeansRequestOptions = {}): Promise<RotateAccessKeyResult> {
    assertNonEmpty(input.accessKey, "Access key is required.");
    if (input.gracePeriodSeconds != null && (!Number.isInteger(input.gracePeriodSeconds) || input.gracePeriodSeconds < 0)) {
      throw new RangeError("gracePeriodSeconds must be a non-negative integer.");
    }

    const payload: Record<string, unknown> = {};
    if (input.gracePeriodSeconds != null) {
      payload.gracePeriodSeconds = input.gracePeriodSeconds;
    }

    if (input.deactivateOldKey != null) {
      payload.deactivateOldKey = input.deactivateOldKey;
    }

    if (input.description) {
      payload.description = input.description;
    }

    const response = await this.execute("POST", this.endpointUrl(`/api/iam/access-keys/${encodePathSegment(input.accessKey)}/rotate`), {
      body: JSON.stringify(payload),
      headers: { "content-type": "application/json" },
      options
    });
    const text = await response.text();
    const parsed = parseRotateAccessKeyJson(text, input.accessKey);
    return {
      ...parsed,
      response,
      requestId: getRequestId(response)
    };
  }

  protected serviceUrl(): URL {
    return buildMeansServiceUrl({ endpoint: this.endpoint });
  }

  protected endpointUrl(relativePath: string): URL {
    const url = buildMeansServiceUrl({ endpoint: this.endpoint });
    url.pathname = joinUrlPath(url.pathname, relativePath.replace(/^\/+/, ""));
    return url;
  }

  protected bucketUrl(bucket: string): URL {
    return buildMeansBucketUrl({
      endpoint: this.endpoint,
      addressingStyle: this.addressingStyle,
      domainSuffix: this.domainSuffix,
      bucket
    });
  }

  protected objectUrl(bucket: string, key: string): URL {
    return buildMeansObjectUrl({
      endpoint: this.endpoint,
      addressingStyle: this.addressingStyle,
      domainSuffix: this.domainSuffix,
      bucket,
      key
    });
  }

  private async getBucketXmlConfiguration(
    input: BucketInput,
    subresource: string,
    options: MeansRequestOptions
  ): Promise<BucketXmlConfigurationResult> {
    assertBucket(input.bucket);
    const url = this.bucketUrl(input.bucket);
    url.searchParams.set(subresource, "");
    const response = await this.execute("GET", url, { options });
    return {
      bucket: input.bucket,
      xml: await response.text(),
      response,
      requestId: getRequestId(response)
    };
  }

  private async putBucketXmlConfiguration(
    input: BucketInput & { xml: string },
    subresource: string,
    expectedRootName: string,
    options: MeansRequestOptions
  ): Promise<BucketOperationResult> {
    assertBucket(input.bucket);
    assertXmlRoot(input.xml, expectedRootName);
    const url = this.bucketUrl(input.bucket);
    url.searchParams.set(subresource, "");
    const response = await this.execute("PUT", url, {
      body: input.xml,
      headers: { "content-type": "application/xml" },
      options
    });
    return {
      bucket: input.bucket,
      response,
      requestId: getRequestId(response)
    };
  }

  private async deleteBucketXmlConfiguration(
    input: BucketInput,
    subresource: string,
    options: MeansRequestOptions
  ): Promise<BucketOperationResult> {
    assertBucket(input.bucket);
    const url = this.bucketUrl(input.bucket);
    url.searchParams.set(subresource, "");
    const response = await this.execute("DELETE", url, { options });
    return {
      bucket: input.bucket,
      response,
      requestId: getRequestId(response)
    };
  }

  private async execute(
    method: string,
    url: URL,
    request: {
      body?: BodyPayload;
      headers?: HeadersInit;
      options?: MeansRequestOptions;
      sign?: boolean;
    } = {}
  ): Promise<Response> {
    const headers = new Headers(this.defaultHeaders);
    mergeHeaders(headers, request.headers);
    mergeHeaders(headers, request.options?.headers);

    const baseRequest: MeansHttpRequest = {
      method,
      url: new URL(url.toString()),
      headers,
      body: request.body
    };

    const signedRequest = request.sign === false || !this.signer
      ? baseRequest
      : (await this.signer.sign(baseRequest)) ?? baseRequest;

    const init: RequestInit & { duplex?: "half" } = {
      method: signedRequest.method,
      headers: signedRequest.headers,
      body: signedRequest.body == null ? undefined : signedRequest.body,
      signal: request.options?.signal
    };

    if (requiresDuplex(signedRequest.body)) {
      init.duplex = "half";
    }

    const response = await this.fetchImpl(signedRequest.url, init);
    if (!response.ok) {
      await throwSdkError(response);
    }

    return response;
  }
}

export function buildMeansServiceUrl(options: { endpoint: string | URL }): URL {
  const url = normalizeEndpoint(options.endpoint);
  url.search = "";
  url.hash = "";
  return url;
}

export function buildMeansBucketUrl(options: BuildBucketUrlOptions): URL {
  assertBucket(options.bucket);
  const url = normalizeEndpoint(options.endpoint);
  url.search = "";
  url.hash = "";

  if ((options.addressingStyle ?? "path") === "virtualHosted") {
    applyVirtualHost(url, options.bucket, options.domainSuffix);
    url.pathname = normalizeBasePath(url.pathname);
    return url;
  }

  url.pathname = joinUrlPath(url.pathname, encodePathSegment(options.bucket));
  return url;
}

export function buildMeansObjectUrl(options: BuildObjectUrlOptions): URL {
  assertBucket(options.bucket);
  assertKey(options.key);
  const url = normalizeEndpoint(options.endpoint);
  url.search = "";
  url.hash = "";

  if ((options.addressingStyle ?? "path") === "virtualHosted") {
    applyVirtualHost(url, options.bucket, options.domainSuffix);
    url.pathname = joinUrlPath(url.pathname, encodeObjectKey(options.key));
    return url;
  }

  url.pathname = joinUrlPath(url.pathname, encodePathSegment(options.bucket), encodeObjectKey(options.key));
  return url;
}

export async function getObjectFromUrl(
  url: string | URL,
  options: MeansRequestOptions = {}
): Promise<GetObjectResult> {
  const client = clientForPresignedUrl(url);
  return client.getObjectFromUrl(url, options);
}

export async function headObjectFromUrl(
  url: string | URL,
  options: MeansRequestOptions = {}
): Promise<HeadObjectResult> {
  const client = clientForPresignedUrl(url);
  return client.headObjectFromUrl(url, options);
}

export async function putObjectToUrl(
  url: string | URL,
  body: BodyPayload,
  options: PresignedPutOptions = {}
): Promise<PutObjectResult> {
  const client = clientForPresignedUrl(url);
  return client.putObjectToUrl(url, body, options);
}

export function encodePathSegment(value: string): string {
  return encodeRfc3986(value);
}

export function encodeObjectKey(key: string): string {
  return key.split("/").map(encodePathSegment).join("/");
}

function clientForPresignedUrl(url: string | URL): MeansClient {
  const endpoint = new URL(url.toString());
  endpoint.pathname = "/";
  endpoint.search = "";
  endpoint.hash = "";
  return new MeansClient({ endpoint });
}

function objectResult(response: Response): GetObjectResult {
  return {
    ...parseObjectHeaders(response),
    response,
    body: response.body
  };
}

function objectWriteHeaders(input: {
  contentType?: string;
  metadata?: ObjectMetadata;
  cacheControl?: string;
  contentDisposition?: string;
  objectLockMode?: ObjectLockMode;
  objectLockRetainUntilDate?: Date | string;
  objectLockLegalHoldStatus?: ObjectLockLegalHoldStatus;
}): Headers {
  const headers = new Headers();
  if (input.contentType) {
    headers.set("content-type", input.contentType);
  }

  if (input.cacheControl) {
    headers.set("cache-control", input.cacheControl);
  }

  if (input.contentDisposition) {
    headers.set("content-disposition", input.contentDisposition);
  }

  if (input.objectLockMode) {
    headers.set("x-amz-object-lock-mode", normalizeObjectLockMode(input.objectLockMode));
  }

  if (input.objectLockRetainUntilDate != null) {
    headers.set("x-amz-object-lock-retain-until-date", formatIso8601Utc(input.objectLockRetainUntilDate));
  }

  if (input.objectLockLegalHoldStatus) {
    headers.set("x-amz-object-lock-legal-hold", normalizeLegalHoldStatus(input.objectLockLegalHoldStatus));
  }

  for (const [rawName, value] of Object.entries(input.metadata ?? {})) {
    const name = rawName.toLowerCase().startsWith("x-amz-meta-")
      ? rawName.slice("x-amz-meta-".length)
      : rawName;
    headers.set(`x-amz-meta-${name}`, value);
  }

  return headers;
}

function parseObjectHeaders(response: Response): ObjectHeaders {
  const metadata: ObjectMetadata = {};
  response.headers.forEach((value, key) => {
    if (key.toLowerCase().startsWith("x-amz-meta-")) {
      metadata[key.slice("x-amz-meta-".length)] = value;
    }
  });

  return {
    etag: cleanEtag(response.headers.get("etag") ?? undefined),
    versionId: response.headers.get("x-amz-version-id") ?? undefined,
    lastModified: parseDate(response.headers.get("last-modified") ?? undefined),
    contentLength: parseInteger(response.headers.get("content-length") ?? undefined),
    contentType: response.headers.get("content-type") ?? undefined,
    cacheControl: response.headers.get("cache-control") ?? undefined,
    contentDisposition: response.headers.get("content-disposition") ?? undefined,
    contentEncoding: response.headers.get("content-encoding") ?? undefined,
    acceptRanges: response.headers.get("accept-ranges") ?? undefined,
    objectLockMode: (response.headers.get("x-amz-object-lock-mode") as ObjectLockMode | null) ?? undefined,
    objectLockRetainUntilDate: parseDate(response.headers.get("x-amz-object-lock-retain-until-date") ?? undefined),
    objectLockLegalHoldStatus: (response.headers.get("x-amz-object-lock-legal-hold") as ObjectLockLegalHoldStatus | null) ?? undefined,
    metadata,
    requestId: getRequestId(response)
  };
}

function parseListBuckets(xml: string): BucketInfo[] {
  return findXmlElements(xml, "Bucket").map((bucketXml) => ({
    name: readXmlTag(bucketXml, "Name") ?? "",
    creationDate: parseDate(readXmlTag(bucketXml, "CreationDate"))
  })).filter((bucket) => bucket.name.length > 0);
}

function parseListObjects(xml: string, fallbackBucket: string): Omit<ListObjectsResult, "response" | "requestId"> {
  const objects = findXmlElements(xml, "Contents").map((contentsXml) => ({
    key: readXmlTag(contentsXml, "Key") ?? "",
    etag: cleanEtag(readXmlTag(contentsXml, "ETag")),
    size: parseInteger(readXmlTag(contentsXml, "Size")) ?? 0,
    lastModified: parseDate(readXmlTag(contentsXml, "LastModified")),
    storageClass: readXmlTag(contentsXml, "StorageClass") ?? undefined
  })).filter((object) => object.key.length > 0);

  const commonPrefixes = findXmlElements(xml, "CommonPrefixes")
    .map((prefixXml) => readXmlTag(prefixXml, "Prefix") ?? "")
    .filter((prefix) => prefix.length > 0);

  return {
    bucket: readXmlTag(xml, "Name") ?? fallbackBucket,
    prefix: readXmlTag(xml, "Prefix") ?? undefined,
    delimiter: readXmlTag(xml, "Delimiter") ?? undefined,
    keyCount: parseInteger(readXmlTag(xml, "KeyCount")) ?? objects.length + commonPrefixes.length,
    isTruncated: (readXmlTag(xml, "IsTruncated") ?? "false").toLowerCase() === "true",
    nextContinuationToken: readXmlTag(xml, "NextContinuationToken") ?? undefined,
    objects,
    commonPrefixes
  };
}

function parseObjectVersions(xml: string, fallbackBucket: string): Omit<ListObjectVersionsResult, "response" | "requestId"> {
  const versions = [
    ...findXmlElements(xml, "Version").map((versionXml) => parseObjectVersion(versionXml, false)),
    ...findXmlElements(xml, "DeleteMarker").map((versionXml) => parseObjectVersion(versionXml, true))
  ].filter((version) => version.key.length > 0 && version.versionId.length > 0);

  const commonPrefixes = parseCommonPrefixes(xml);

  return {
    bucket: readXmlTag(xml, "Name") ?? fallbackBucket,
    prefix: readXmlTag(xml, "Prefix") ?? undefined,
    delimiter: readXmlTag(xml, "Delimiter") ?? undefined,
    isTruncated: (readXmlTag(xml, "IsTruncated") ?? "false").toLowerCase() === "true",
    nextKeyMarker: readXmlTag(xml, "NextKeyMarker") ?? undefined,
    nextVersionIdMarker: readXmlTag(xml, "NextVersionIdMarker") ?? undefined,
    versions,
    commonPrefixes
  };
}

function parseObjectTagging(xml: string): ObjectTags {
  const tags: ObjectTags = {};
  for (const tagXml of findXmlElements(xml, "Tag")) {
    const key = readXmlTag(tagXml, "Key");
    if (key) {
      tags[key] = readXmlTag(tagXml, "Value") ?? "";
    }
  }

  return tags;
}

function parseObjectVersion(xml: string, isDeleteMarker: boolean): ObjectVersion {
  return {
    key: readXmlTag(xml, "Key") ?? "",
    versionId: readXmlTag(xml, "VersionId") ?? "",
    isLatest: (readXmlTag(xml, "IsLatest") ?? "false").toLowerCase() === "true",
    isDeleteMarker,
    etag: cleanEtag(readXmlTag(xml, "ETag")),
    size: parseInteger(readXmlTag(xml, "Size")) ?? 0,
    lastModified: parseDate(readXmlTag(xml, "LastModified"))
  };
}

function parseBucketLifecycle(xml: string): BucketLifecycleConfiguration {
  return {
    rules: findXmlElements(xml, "Rule").map((ruleXml) => ({
      id: readXmlTag(ruleXml, "ID") ?? "",
      status: ((readXmlTag(ruleXml, "Status") as "Enabled" | "Disabled" | undefined) ?? "Disabled"),
      prefix: readXmlTag(ruleXml, "Prefix") ?? "",
      expirationDays: parseInteger(readXmlTag(findXmlElements(ruleXml, "Expiration")[0] ?? "", "Days")),
      noncurrentVersionExpirationDays: parseInteger(readXmlTag(findXmlElements(ruleXml, "NoncurrentVersionExpiration")[0] ?? "", "NoncurrentDays")),
      abortIncompleteMultipartUploadDays: parseInteger(readXmlTag(findXmlElements(ruleXml, "AbortIncompleteMultipartUpload")[0] ?? "", "DaysAfterInitiation"))
    }))
  };
}

function parseMultipartParts(xml: string): MultipartPart[] {
  return findXmlElements(xml, "Part").map((partXml) => ({
    partNumber: parseInteger(readXmlTag(partXml, "PartNumber")) ?? 0,
    etag: cleanEtag(readXmlTag(partXml, "ETag")),
    size: parseInteger(readXmlTag(partXml, "Size")) ?? 0,
    lastModified: parseDate(readXmlTag(partXml, "LastModified"))
  })).filter((part) => part.partNumber > 0);
}

function parseMultipartUploads(xml: string): MultipartUploadSummary[] {
  return findXmlElements(xml, "Upload").map((uploadXml) => ({
    key: readXmlTag(uploadXml, "Key") ?? "",
    uploadId: readXmlTag(uploadXml, "UploadId") ?? "",
    initiated: parseDate(readXmlTag(uploadXml, "Initiated"))
  })).filter((upload) => upload.key.length > 0 && upload.uploadId.length > 0);
}

function parseCommonPrefixes(xml: string): string[] {
  return findXmlElements(xml, "CommonPrefixes")
    .map((prefixXml) => readXmlTag(prefixXml, "Prefix") ?? "")
    .filter((prefix) => prefix.length > 0);
}

function completeMultipartXml(parts: CompletedMultipartPart[]): string {
  return `<CompleteMultipartUpload>${parts.map((part) =>
    `<Part><PartNumber>${part.partNumber}</PartNumber><ETag>&quot;${escapeXml(cleanEtag(part.etag) ?? part.etag)}&quot;</ETag></Part>`
  ).join("")}</CompleteMultipartUpload>`;
}

function objectTaggingXml(tags: ObjectTags): string {
  return `<Tagging><TagSet>${Object.entries(tags).map(([key, value]) =>
    `<Tag><Key>${escapeXml(key)}</Key><Value>${escapeXml(value ?? "")}</Value></Tag>`
  ).join("")}</TagSet></Tagging>`;
}

function bucketVersioningXml(status: BucketVersioningStatus): string {
  return status === "Off"
    ? "<VersioningConfiguration />"
    : `<VersioningConfiguration><Status>${escapeXml(status)}</Status></VersioningConfiguration>`;
}

function bucketLifecycleXml(configuration: BucketLifecycleConfiguration): string {
  return `<LifecycleConfiguration>${configuration.rules.map((rule) =>
    `<Rule><ID>${escapeXml(rule.id)}</ID><Status>${escapeXml(rule.status)}</Status><Filter><Prefix>${escapeXml(rule.prefix ?? "")}</Prefix></Filter>${rule.expirationDays == null ? "" : `<Expiration><Days>${rule.expirationDays}</Days></Expiration>`}${rule.noncurrentVersionExpirationDays == null ? "" : `<NoncurrentVersionExpiration><NoncurrentDays>${rule.noncurrentVersionExpirationDays}</NoncurrentDays></NoncurrentVersionExpiration>`}${rule.abortIncompleteMultipartUploadDays == null ? "" : `<AbortIncompleteMultipartUpload><DaysAfterInitiation>${rule.abortIncompleteMultipartUploadDays}</DaysAfterInitiation></AbortIncompleteMultipartUpload>`}</Rule>`
  ).join("")}</LifecycleConfiguration>`;
}

function parseObjectLockConfiguration(xml: string): ObjectLockConfiguration {
  const objectLockEnabled = (readXmlTag(xml, "ObjectLockEnabled") as "Enabled" | undefined) ?? "Enabled";
  const defaultRetentionXml = findXmlElements(xml, "DefaultRetention")[0];
  if (!defaultRetentionXml) {
    return { objectLockEnabled };
  }

  return {
    objectLockEnabled,
    rule: {
      defaultRetention: {
        mode: (readXmlTag(defaultRetentionXml, "Mode") as ObjectLockMode | undefined) ?? "GOVERNANCE",
        days: parseInteger(readXmlTag(defaultRetentionXml, "Days")),
        years: parseInteger(readXmlTag(defaultRetentionXml, "Years"))
      }
    }
  };
}

function objectLockConfigurationXml(configuration: ObjectLockConfiguration): string {
  const retention = configuration.rule?.defaultRetention;
  const ruleXml = retention
    ? `<Rule><DefaultRetention><Mode>${normalizeObjectLockMode(retention.mode)}</Mode>${retention.days != null ? `<Days>${retention.days}</Days>` : `<Years>${retention.years}</Years>`}</DefaultRetention></Rule>`
    : "";
  return `<ObjectLockConfiguration xmlns="http://s3.amazonaws.com/doc/2006-03-01/"><ObjectLockEnabled>Enabled</ObjectLockEnabled>${ruleXml}</ObjectLockConfiguration>`;
}

function parseObjectRetention(xml: string): { mode?: ObjectLockMode; retainUntilDate?: Date } {
  const mode = readXmlTag(xml, "Mode") as ObjectLockMode | undefined;
  const retainUntilDate = parseDate(readXmlTag(xml, "RetainUntilDate"));
  return { mode, retainUntilDate };
}

function objectRetentionXml(retention: ObjectRetention): string {
  return `<Retention xmlns="http://s3.amazonaws.com/doc/2006-03-01/"><Mode>${normalizeObjectLockMode(retention.mode)}</Mode><RetainUntilDate>${escapeXml(formatIso8601Utc(retention.retainUntilDate))}</RetainUntilDate></Retention>`;
}

function parseObjectLegalHold(xml: string): ObjectLockLegalHoldStatus {
  const status = readXmlTag(xml, "Status");
  return status?.toUpperCase() === "ON" ? "ON" : "OFF";
}

function objectLegalHoldXml(status: ObjectLockLegalHoldStatus): string {
  return `<LegalHold xmlns="http://s3.amazonaws.com/doc/2006-03-01/"><Status>${normalizeLegalHoldStatus(status)}</Status></LegalHold>`;
}

function parseAssumeRole(xml: string): { credentials: StsCredentials; assumedRoleUser: AssumedRoleUser; requestId?: string } {
  const credentialsXml = findXmlElements(xml, "Credentials")[0] ?? "";
  const userXml = findXmlElements(xml, "AssumedRoleUser")[0] ?? "";
  const metadataXml = findXmlElements(xml, "ResponseMetadata")[0] ?? "";
  return {
    credentials: parseStsCredentials(credentialsXml),
    assumedRoleUser: {
      assumedRoleId: readXmlTag(userXml, "AssumedRoleId") ?? "",
      arn: readXmlTag(userXml, "Arn") ?? ""
    },
    requestId: readXmlTag(metadataXml, "RequestId")
  };
}

function parseGetSessionToken(xml: string): { credentials: StsCredentials; requestId?: string } {
  const credentialsXml = findXmlElements(xml, "Credentials")[0] ?? "";
  const metadataXml = findXmlElements(xml, "ResponseMetadata")[0] ?? "";
  return {
    credentials: parseStsCredentials(credentialsXml),
    requestId: readXmlTag(metadataXml, "RequestId")
  };
}

function parseStsCredentials(xml: string): StsCredentials {
  return {
    accessKeyId: readXmlTag(xml, "AccessKeyId") ?? "",
    secretAccessKey: readXmlTag(xml, "SecretAccessKey") ?? "",
    sessionToken: readXmlTag(xml, "SessionToken") ?? "",
    expiration: parseDate(readXmlTag(xml, "Expiration"))
  };
}

function parseIamUsersJson(text: string): IamUser[] {
  const parsed = safeJsonParse(text);
  const items = extractJsonArray(parsed, "users", "items");
  return items.filter(isJsonObject).map((item) => mapIamUser(item));
}

function parseIamUserJson(text: string, fallbackUserName?: string): IamUser {
  const parsed = safeJsonParse(text);
  const obj = unwrapJsonObject(parsed, "user");
  const user = mapIamUser(obj);
  if (!user.userName && fallbackUserName) {
    user.userName = fallbackUserName;
  }

  return user;
}

function parseIamRolesJson(text: string): IamRole[] {
  const parsed = safeJsonParse(text);
  const items = extractJsonArray(parsed, "roles", "items");
  return items.filter(isJsonObject).map((item) => mapIamRole(item));
}

function parseIamRoleJson(text: string, fallbackRoleName?: string): IamRole {
  const parsed = safeJsonParse(text);
  const obj = unwrapJsonObject(parsed, "role");
  const role = mapIamRole(obj);
  if (!role.roleName && fallbackRoleName) {
    role.roleName = fallbackRoleName;
  }

  return role;
}

function parseIamPoliciesJson(text: string): IamPolicy[] {
  const parsed = safeJsonParse(text);
  const items = extractJsonArray(parsed, "policies", "items");
  return items.filter(isJsonObject).map((item) => mapIamPolicy(item));
}

function parseIamPolicyJson(text: string, fallbackPolicyName?: string, fallbackDocument?: string): IamPolicy {
  const parsed = safeJsonParse(text);
  const obj = unwrapJsonObject(parsed, "policy");
  const policy = mapIamPolicy(obj);
  if (!policy.policyName && fallbackPolicyName) {
    policy.policyName = fallbackPolicyName;
  }

  if (!policy.document && fallbackDocument) {
    policy.document = fallbackDocument;
  }

  return policy;
}

function parseRotateAccessKeyJson(
  text: string,
  previousAccessKey: string
): Omit<RotateAccessKeyResult, "response" | "requestId"> {
  const parsed = safeJsonParse(text);
  const obj = isJsonObject(parsed) ? parsed : {};
  const newKey = isJsonObject(obj.newKey) ? obj.newKey : undefined;
  return {
    accessKey: readJsonString(obj, "accessKey")
      ?? readJsonString(obj, "newAccessKey")
      ?? readJsonString(obj, "accessKeyId")
      ?? (newKey ? readJsonString(newKey, "accessKey") ?? readJsonString(newKey, "accessKeyId") : undefined)
      ?? "",
    secretKey: readJsonString(obj, "secretKey")
      ?? readJsonString(obj, "newSecretKey")
      ?? readJsonString(obj, "secretAccessKey")
      ?? (newKey ? readJsonString(newKey, "secretKey") ?? readJsonString(newKey, "secretAccessKey") : undefined)
      ?? "",
    previousAccessKey: readJsonString(obj, "previousAccessKey")
      ?? readJsonString(obj, "oldAccessKey")
      ?? previousAccessKey,
    gracePeriodExpiresAt: parseDate(readJsonString(obj, "gracePeriodExpiresAt") ?? readJsonString(obj, "oldKeyExpiresAt")),
    createdAt: parseDate(
      readJsonString(obj, "createdAt")
      ?? readJsonString(obj, "rotatedAt")
      ?? (newKey ? readJsonString(newKey, "createdAt") : undefined))
  };
}

function mapIamUser(obj: Record<string, unknown>): IamUser {
  return {
    userName: readJsonString(obj, "userName") ?? readJsonString(obj, "name") ?? "",
    tenantId: readJsonString(obj, "tenantId"),
    arn: readJsonString(obj, "arn"),
    enabled: readJsonBool(obj, "enabled") ?? true,
    policies: readJsonStringArray(obj, "policies") ?? readJsonStringArray(obj, "attachedPolicies") ?? [],
    groups: readJsonStringArray(obj, "groups") ?? [],
    createdAt: parseDate(readJsonString(obj, "createdAt")),
    updatedAt: parseDate(readJsonString(obj, "updatedAt"))
  };
}

function mapIamRole(obj: Record<string, unknown>): IamRole {
  return {
    roleName: readJsonString(obj, "roleName") ?? readJsonString(obj, "name") ?? "",
    tenantId: readJsonString(obj, "tenantId"),
    arn: readJsonString(obj, "arn"),
    assumeRolePolicyDocument: readJsonStringOrJson(obj, "assumeRolePolicyDocument")
      ?? readJsonStringOrJson(obj, "assumeRolePolicyJson")
      ?? readJsonStringOrJson(obj, "trustPolicyJson")
      ?? readJsonStringOrJson(obj, "trustPolicy"),
    policies: readJsonStringArray(obj, "policies") ?? readJsonStringArray(obj, "attachedPolicies") ?? [],
    maxSessionDurationSeconds: readJsonNumber(obj, "maxSessionDurationSeconds") ?? readJsonNumber(obj, "maxSessionDuration"),
    description: readJsonString(obj, "description"),
    createdAt: parseDate(readJsonString(obj, "createdAt")),
    updatedAt: parseDate(readJsonString(obj, "updatedAt"))
  };
}

function mapIamPolicy(obj: Record<string, unknown>): IamPolicy {
  return {
    policyName: readJsonString(obj, "policyName") ?? readJsonString(obj, "name") ?? "",
    tenantId: readJsonString(obj, "tenantId"),
    arn: readJsonString(obj, "arn"),
    document: readJsonStringOrJson(obj, "document")
      ?? readJsonStringOrJson(obj, "policyDocument")
      ?? readJsonStringOrJson(obj, "policyJson")
      ?? "",
    description: readJsonString(obj, "description"),
    createdAt: parseDate(readJsonString(obj, "createdAt")),
    updatedAt: parseDate(readJsonString(obj, "updatedAt"))
  };
}

function safeJsonParse(text: string): unknown {
  if (!text || text.trim().length === 0) {
    return undefined;
  }

  return JSON.parse(text);
}

function isJsonObject(value: unknown): value is Record<string, unknown> {
  return value != null && typeof value === "object" && !Array.isArray(value);
}

function extractJsonArray(value: unknown, primaryKey: string, secondaryKey: string): unknown[] {
  if (Array.isArray(value)) {
    return value;
  }

  if (isJsonObject(value)) {
    const primary = value[primaryKey];
    if (Array.isArray(primary)) {
      return primary;
    }

    const secondary = value[secondaryKey];
    if (Array.isArray(secondary)) {
      return secondary;
    }
  }

  return [];
}

function unwrapJsonObject(value: unknown, wrapperKey: string): Record<string, unknown> {
  if (isJsonObject(value)) {
    const wrapped = value[wrapperKey];
    if (isJsonObject(wrapped)) {
      return wrapped;
    }

    return value;
  }

  return {};
}

function readJsonString(obj: Record<string, unknown>, key: string): string | undefined {
  const value = obj[key];
  return typeof value === "string" ? value : undefined;
}

function readJsonStringOrJson(obj: Record<string, unknown>, key: string): string | undefined {
  const value = obj[key];
  if (typeof value === "string") {
    return value;
  }

  if (value != null && typeof value === "object") {
    return JSON.stringify(value);
  }

  return undefined;
}

function readJsonBool(obj: Record<string, unknown>, key: string): boolean | undefined {
  const value = obj[key];
  return typeof value === "boolean" ? value : undefined;
}

function readJsonNumber(obj: Record<string, unknown>, key: string): number | undefined {
  const value = obj[key];
  return typeof value === "number" && Number.isFinite(value) ? value : undefined;
}

function readJsonStringArray(obj: Record<string, unknown>, key: string): string[] | undefined {
  const value = obj[key];
  if (!Array.isArray(value)) {
    return undefined;
  }

  return value.filter((item): item is string => typeof item === "string" && item.length > 0);
}

function formatIso8601Utc(value: Date | string): string {
  if (value instanceof Date) {
    if (Number.isNaN(value.getTime())) {
      throw new TypeError("Invalid date value.");
    }

    return value.toISOString();
  }

  const parsed = new Date(value);
  if (Number.isNaN(parsed.getTime())) {
    throw new TypeError("Invalid date string.");
  }

  return parsed.toISOString();
}

function assertNonEmpty(value: string | undefined, message: string): void {
  if (!value || value.trim().length === 0) {
    throw new TypeError(message);
  }
}

function normalizeObjectLockMode(mode: ObjectLockMode): ObjectLockMode {
  const normalized = mode?.toUpperCase();
  if (normalized === "GOVERNANCE" || normalized === "COMPLIANCE") {
    return normalized;
  }

  throw new TypeError("Object Lock mode must be GOVERNANCE or COMPLIANCE.");
}

function normalizeLegalHoldStatus(status: ObjectLockLegalHoldStatus): ObjectLockLegalHoldStatus {
  const normalized = status?.toUpperCase();
  if (normalized === "ON" || normalized === "OFF") {
    return normalized;
  }

  throw new TypeError("Object legal hold status must be ON or OFF.");
}

function assertObjectLockConfiguration(configuration: ObjectLockConfiguration): void {
  if (!configuration || typeof configuration !== "object") {
    throw new TypeError("Object Lock configuration is required.");
  }

  if (configuration.objectLockEnabled != null && configuration.objectLockEnabled !== "Enabled") {
    throw new TypeError("objectLockEnabled must be Enabled.");
  }

  const retention = configuration.rule?.defaultRetention;
  if (!retention) {
    return;
  }

  normalizeObjectLockMode(retention.mode);
  if (retention.days != null && retention.years != null) {
    throw new TypeError("DefaultRetention cannot specify both days and years.");
  }

  if (retention.days == null && retention.years == null) {
    throw new TypeError("DefaultRetention must specify either days or years.");
  }

  assertPositiveInteger(retention.days, "days");
  assertPositiveInteger(retention.years, "years");
}

function assertObjectRetention(retention: ObjectRetention): void {
  if (!retention || typeof retention !== "object") {
    throw new TypeError("Object retention is required.");
  }

  normalizeObjectLockMode(retention.mode);
  if (retention.retainUntilDate == null) {
    throw new TypeError("retainUntilDate is required.");
  }

  formatIso8601Utc(retention.retainUntilDate);
}

function copySourceHeader(bucket: string, key: string, versionId?: string): string {
  const value = `/${encodePathSegment(bucket)}/${encodeObjectKey(key)}`;
  return versionId ? `${value}?versionId=${encodeRfc3986(versionId)}` : value;
}

function hasCopyOverrides(input: CopyObjectInput): boolean {
  return input.metadata != null
    || input.contentType != null
    || input.cacheControl != null
    || input.contentDisposition != null;
}

function normalizeMetadataDirective(value: "COPY" | "REPLACE" | undefined, hasOverrides: boolean): "COPY" | "REPLACE" {
  return value ?? (hasOverrides ? "REPLACE" : "COPY");
}

function readXmlTag(xml: string, tag: string): string | undefined {
  const match = new RegExp(`<(?:[\\w.-]+:)?${tag}(?:\\s[^>]*)?>([\\s\\S]*?)<\\/(?:[\\w.-]+:)?${tag}>`, "i")
    .exec(xml);
  return match?.[1] == null ? undefined : decodeXml(match[1]);
}

function findXmlElements(xml: string, tag: string): string[] {
  const matches: string[] = [];
  const pattern = new RegExp(`<(?:[\\w.-]+:)?${tag}(?:\\s[^>]*)?>([\\s\\S]*?)<\\/(?:[\\w.-]+:)?${tag}>`, "gi");
  for (let match = pattern.exec(xml); match; match = pattern.exec(xml)) {
    matches.push(match[1] ?? "");
  }

  return matches;
}

function decodeXml(value: string): string {
  return value
    .replace(/<!\[CDATA\[([\s\S]*?)]]>/g, "$1")
    .replace(/&lt;/g, "<")
    .replace(/&gt;/g, ">")
    .replace(/&quot;/g, "\"")
    .replace(/&apos;/g, "'")
    .replace(/&#x([0-9a-f]+);/gi, (_, code: string) => String.fromCodePoint(Number.parseInt(code, 16)))
    .replace(/&#([0-9]+);/g, (_, code: string) => String.fromCodePoint(Number.parseInt(code, 10)))
    .replace(/&amp;/g, "&");
}

function escapeXml(value: string): string {
  return value
    .replace(/&/g, "&amp;")
    .replace(/</g, "&lt;")
    .replace(/>/g, "&gt;")
    .replace(/"/g, "&quot;")
    .replace(/'/g, "&apos;");
}

function normalizeEndpoint(endpoint: string | URL): URL {
  const url = new URL(endpoint.toString());
  if (!url.pathname.endsWith("/")) {
    url.pathname += "/";
  }

  return url;
}

function applyVirtualHost(url: URL, bucket: string, domainSuffix?: string): void {
  const suffix = domainSuffix ?? inferDomainSuffix(url.hostname);
  url.hostname = `${bucket}.${suffix}`;
}

function inferDomainSuffix(hostname: string): string {
  return hostname.toLowerCase().startsWith("api.")
    ? hostname.slice(4)
    : hostname;
}

function joinUrlPath(basePath: string, ...segments: string[]): string {
  const base = normalizeBasePath(basePath);
  const suffix = segments.filter((segment) => segment.length > 0).join("/");
  return suffix.length === 0 ? base : `${base === "/" ? "" : base}/${suffix}`;
}

function normalizeBasePath(pathname: string): string {
  const trimmed = pathname.replace(/\/+$/g, "");
  return trimmed.length === 0 ? "/" : trimmed;
}

function appendQuery(url: URL, key: string, value: string | undefined): void {
  if (value != null && value.length > 0) {
    url.searchParams.set(key, value);
  }
}

function mergeHeaders(target: Headers, source?: HeadersInit): void {
  if (!source) {
    return;
  }

  new Headers(source).forEach((value, key) => target.set(key, value));
}

function getRequestId(response: Response): string | undefined {
  return response.headers.get("x-amz-request-id")
    ?? response.headers.get("x-amz-id-2")
    ?? undefined;
}

function cleanEtag(value: string | undefined): string | undefined {
  if (!value) {
    return undefined;
  }

  return value.replace(/^"+|"+$/g, "");
}

function parseInteger(value: string | undefined): number | undefined {
  if (value == null || value.length === 0) {
    return undefined;
  }

  const parsed = Number.parseInt(value, 10);
  return Number.isFinite(parsed) ? parsed : undefined;
}

function parseDate(value: string | undefined): Date | undefined {
  if (!value) {
    return undefined;
  }

  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? undefined : date;
}

function assertBucket(bucket: string): void {
  if (!bucket || bucket.trim().length === 0) {
    throw new TypeError("Bucket name is required.");
  }
}

function assertKey(key: string): void {
  if (!key || key.length === 0) {
    throw new TypeError("Object key is required.");
  }
}

function assertUploadId(uploadId: string): void {
  if (!uploadId || uploadId.trim().length === 0) {
    throw new TypeError("Upload id is required.");
  }
}

function assertPartNumber(partNumber: number): void {
  if (!Number.isInteger(partNumber) || partNumber < 1 || partNumber > 10000) {
    throw new RangeError("Part number must be between 1 and 10000.");
  }
}

function assertVersioningStatus(status: BucketVersioningStatus): void {
  if (status !== "Off" && status !== "Enabled" && status !== "Suspended") {
    throw new TypeError("Versioning status must be Off, Enabled, or Suspended.");
  }
}

function assertLifecycleConfiguration(configuration: BucketLifecycleConfiguration): void {
  if (!configuration || !Array.isArray(configuration.rules)) {
    throw new TypeError("Lifecycle configuration requires a rules array.");
  }

  if (configuration.rules.length < 1 || configuration.rules.length > 1000) {
    throw new RangeError("Lifecycle configuration requires 1 to 1000 rules.");
  }

  for (const rule of configuration.rules) {
    if (!rule.id || rule.id.trim().length === 0) {
      throw new TypeError("Lifecycle rule IDs are required.");
    }

    if (rule.status !== "Enabled" && rule.status !== "Disabled") {
      throw new TypeError("Lifecycle rule status must be Enabled or Disabled.");
    }

    assertPositiveInteger(rule.expirationDays, "expirationDays");
    assertPositiveInteger(rule.noncurrentVersionExpirationDays, "noncurrentVersionExpirationDays");
    assertPositiveInteger(rule.abortIncompleteMultipartUploadDays, "abortIncompleteMultipartUploadDays");
  }
}

function assertTags(tags: ObjectTags): void {
  if (!tags || typeof tags !== "object" || Array.isArray(tags)) {
    throw new TypeError("Object tags must be a key/value object.");
  }

  for (const key of Object.keys(tags)) {
    if (key.trim().length === 0) {
      throw new TypeError("Object tag keys cannot be empty.");
    }
  }
}

function assertXmlRoot(xml: string, expectedRootName: string): void {
  if (!xml || xml.trim().length === 0) {
    throw new TypeError("Configuration XML is required.");
  }

  const match = /^<\?xml[\s\S]*?\?>\s*/i.exec(xml.trim());
  const withoutDeclaration = match ? xml.trim().slice(match[0].length).trimStart() : xml.trim();
  const root = /^<([A-Za-z_][\w.-]*:)?([A-Za-z_][\w.-]*)[\s>/]/.exec(withoutDeclaration)?.[2];
  if (root !== expectedRootName) {
    throw new TypeError(`Configuration XML root must be ${expectedRootName}.`);
  }
}

function assertPositiveInteger(value: number | undefined, name: string): void {
  if (value == null) {
    return;
  }

  if (!Number.isInteger(value) || value <= 0) {
    throw new RangeError(`${name} must be a positive integer.`);
  }
}

function assertCompletedParts(parts: CompletedMultipartPart[]): void {
  if (!Array.isArray(parts) || parts.length === 0) {
    throw new TypeError("At least one completed part is required.");
  }

  let previous = 0;
  for (const part of parts) {
    assertPartNumber(part.partNumber);
    if (part.partNumber <= previous) {
      throw new TypeError("Completed parts must be in ascending part number order.");
    }

    if (!part.etag || part.etag.trim().length === 0) {
      throw new TypeError("Completed part ETags are required.");
    }

    previous = part.partNumber;
  }
}

function multipartBodySize(body: MultipartUploadBody): number {
  if (typeof Blob !== "undefined" && body instanceof Blob) {
    return body.size;
  }

  if (body instanceof ArrayBuffer) {
    return body.byteLength;
  }

  return (body as Uint8Array).byteLength;
}

function multipartBodySlice(body: MultipartUploadBody, start: number, end: number): BodyPayload {
  if (typeof Blob !== "undefined" && body instanceof Blob) {
    return body.slice(start, end);
  }

  if (body instanceof ArrayBuffer) {
    return body.slice(start, end);
  }

  return body.slice(start, end);
}

function multipartBodyContentType(body: MultipartUploadBody): string | undefined {
  return typeof Blob !== "undefined" && body instanceof Blob && body.type.length > 0 ? body.type : undefined;
}

function normalizeMultipartConcurrency(value: number | undefined): number {
  if (value === undefined) {
    return 3;
  }

  if (!Number.isFinite(value) || value < 1) {
    throw new RangeError("Multipart concurrency must be at least 1.");
  }

  return Math.min(Math.floor(value), 16);
}

function encodeRfc3986(value: string): string {
  return encodeURIComponent(value)
    .replace(/[!'()*]/g, (character) => `%${character.charCodeAt(0).toString(16).toUpperCase()}`)
    .replace(/%7E/g, "~");
}

function requiresDuplex(body: BodyPayload): boolean {
  if (body == null || typeof body !== "object") {
    return false;
  }

  if (typeof ReadableStream !== "undefined" && body instanceof ReadableStream) {
    return false;
  }

  const candidate = body as { pipe?: unknown; [Symbol.asyncIterator]?: unknown };
  return typeof candidate.pipe === "function" || typeof candidate[Symbol.asyncIterator] === "function";
}

async function throwSdkError(response: Response): Promise<never> {
  const body = await response.text().catch(() => "");
  let code = readXmlTag(body, "Code");
  let message = readXmlTag(body, "Message");
  let requestId = readXmlTag(body, "RequestId") ?? getRequestId(response);
  let resource = readXmlTag(body, "Resource");

  if (!code && !message && body.trim().startsWith("{")) {
    try {
      const parsed = JSON.parse(body);
      if (isJsonObject(parsed)) {
        code = readJsonString(parsed, "code") ?? readJsonString(parsed, "error");
        message = readJsonString(parsed, "message") ?? readJsonString(parsed, "error");
        requestId = readJsonString(parsed, "requestId") ?? requestId;
        resource = readJsonString(parsed, "resource");
      }
    } catch {
      // Fall back to HTTP status text below.
    }
  }

  throw new MeansSdkError(
    message ?? response.statusText ?? `Means request failed with status ${response.status}.`,
    {
      statusCode: response.status,
      code,
      requestId,
      resource,
      response,
      body
    }
  );
}
