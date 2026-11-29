import {
  MeansClient,
  buildMeansObjectUrl,
  type AddressingStyle,
  type BodyPayload,
  type BuildMeansUrlOptions,
  type BuildObjectUrlOptions,
  type CompleteMultipartUploadResult,
  type MeansClientOptions,
  type MeansHttpRequest,
  type MeansRequestOptions,
  type MeansRequestSigner,
  type PutObjectInput,
  type PutObjectResult,
  type StsCredentials,
  type UploadObjectMultipartInput
} from "@means/sdk";
import { createHash, createHmac } from "node:crypto";
import { createReadStream } from "node:fs";
import { stat as statFile } from "node:fs/promises";
import type { Readable } from "node:stream";

export * from "@means/sdk";

export interface MeansCredentials {
  accessKey: string;
  secretKey: string;
  sessionToken?: string;
}

export interface SigV4SignerOptions {
  credentials: MeansCredentials;
  region?: string;
  service?: string;
  now?: () => Date;
}

export interface MeansNodeClientOptions extends Omit<MeansClientOptions, "signer"> {
  credentials: MeansCredentials;
  region?: string;
  service?: string;
  now?: () => Date;
}

export type NodeBodyPayload = BodyPayload | Readable | AsyncIterable<Uint8Array>;

export interface NodePutObjectInput extends Omit<PutObjectInput, "body"> {
  body: NodeBodyPayload;
}

export interface PresignedResponseOverrides {
  /** Overrides response Content-Type via response-content-type. */
  responseContentType?: string;
  /** Overrides response Content-Language via response-content-language. */
  responseContentLanguage?: string;
  /** Overrides response Expires via response-expires. */
  responseExpires?: string;
  /** Overrides response Cache-Control via response-cache-control. */
  responseCacheControl?: string;
  /**
   * Overrides response Content-Disposition via response-content-disposition.
   * Use this to customize the download filename, e.g. `attachment; filename="report.pdf"`.
   * Must be included when creating the presigned URL; appending after signing causes SignatureDoesNotMatch.
   */
  responseContentDisposition?: string;
  /** Overrides response Content-Encoding via response-content-encoding. */
  responseContentEncoding?: string;
}

export interface PresignedObjectInput extends PresignedResponseOverrides {
  bucket: string;
  key: string;
  versionId?: string;
  expiresIn?: number;
}

export interface PresignedUploadPartInput extends PresignedObjectInput {
  uploadId: string;
  partNumber: number;
}

export interface NodeUploadFileMultipartInput extends Omit<UploadObjectMultipartInput, "body"> {
  filePath: string;
}

export interface CreatePresignedObjectUrlOptions extends BuildObjectUrlOptions, PresignedResponseOverrides {
  credentials: MeansCredentials;
  region?: string;
  service?: string;
  versionId?: string;
  expiresIn?: number;
  now?: () => Date;
}

export interface CreatePresignedUploadPartUrlOptions extends CreatePresignedObjectUrlOptions {
  uploadId: string;
  partNumber: number;
}

export class MeansNodeClient extends MeansClient {
  private readonly sigV4Signer: SigV4Signer;

  constructor(options: MeansNodeClientOptions) {
    const sigV4Signer = new SigV4Signer({
      credentials: options.credentials,
      region: options.region,
      service: options.service,
      now: options.now
    });

    super({
      ...options,
      signer: sigV4Signer
    });

    this.sigV4Signer = sigV4Signer;
  }

  putObject(input: NodePutObjectInput, options?: MeansRequestOptions): Promise<PutObjectResult>;
  putObject(input: PutObjectInput, options?: MeansRequestOptions): Promise<PutObjectResult>;
  putObject(input: NodePutObjectInput | PutObjectInput, options: MeansRequestOptions = {}): Promise<PutObjectResult> {
    return super.putObject(input as PutObjectInput, options);
  }

  createPresignedGetUrl(input: PresignedObjectInput): string {
    const url = this.objectUrl(input.bucket, input.key);
    appendOptionalQuery(url, "versionId", input.versionId);
    appendResponseOverrides(url, input);
    return this.sigV4Signer.presign(url, "GET", input.expiresIn).toString();
  }

  createPresignedPutUrl(input: PresignedObjectInput): string {
    return this.sigV4Signer.presign(this.objectUrl(input.bucket, input.key), "PUT", input.expiresIn).toString();
  }

  createPresignedUploadPartUrl(input: PresignedUploadPartInput): string {
    const url = this.objectUrl(input.bucket, input.key);
    url.searchParams.set("partNumber", input.partNumber.toString());
    url.searchParams.set("uploadId", input.uploadId);
    return this.sigV4Signer.presign(url, "PUT", input.expiresIn).toString();
  }

  uploadBufferMultipart(
    input: UploadObjectMultipartInput,
    options?: MeansRequestOptions
  ): Promise<CompleteMultipartUploadResult> {
    return super.uploadObjectMultipart(input, options);
  }

  async uploadFileMultipart(
    input: NodeUploadFileMultipartInput,
    options: MeansRequestOptions = {}
  ): Promise<CompleteMultipartUploadResult> {
    const partSize = input.partSize ?? 16 * 1024 * 1024;
    if (partSize < 5 * 1024 * 1024) {
      throw new RangeError("Multipart part size must be at least 5 MiB.");
    }

    const concurrency = normalizeMultipartConcurrency(input.concurrency);
    const upload = await this.initiateMultipartUpload(input, options);
    const parts: Array<{ partNumber: number; etag: string }> = [];
    try {
      const fileInfo = await statFile(input.filePath);
      const partCount = Math.ceil(fileInfo.size / partSize);
      const completed = new Array<{ partNumber: number; etag: string }>(partCount);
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
          const start = partIndex * partSize;
          const end = Math.min(start + partSize, fileInfo.size) - 1;
          const part = await this.uploadPart({
            bucket: input.bucket,
            key: input.key,
            uploadId: upload.uploadId,
            partNumber,
            body: createReadStream(input.filePath, { start, end }) as unknown as BodyPayload,
            contentType: input.contentType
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
          body: Buffer.alloc(0),
          contentType: input.contentType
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
}

export class SigV4Signer implements MeansRequestSigner {
  private readonly credentials: MeansCredentials;
  private readonly region: string;
  private readonly service: string;
  private readonly now: () => Date;

  constructor(options: SigV4SignerOptions) {
    this.credentials = options.credentials;
    this.region = options.region ?? "us-east-1";
    this.service = options.service ?? "s3";
    this.now = options.now ?? (() => new Date());
  }

  sign(request: MeansHttpRequest): MeansHttpRequest {
    const timestamp = this.now();
    const amzDate = formatAmzDate(timestamp);
    const shortDate = formatShortDate(timestamp);
    const headers = new Headers(request.headers);
    headers.set("x-amz-date", amzDate);
    headers.set("x-amz-content-sha256", "UNSIGNED-PAYLOAD");
    if (this.credentials.sessionToken) {
      headers.set("x-amz-security-token", this.credentials.sessionToken);
    }

    const headerLookup = buildHeaderLookup(request.url, headers);
    const signedHeaders = Object.keys(headerLookup)
      .filter((name) => name === "host" || name.startsWith("x-amz-"))
      .sort()
      .join(";");
    const canonicalRequest = buildCanonicalRequest({
      method: request.method,
      pathname: request.url.pathname,
      searchParams: request.url.searchParams,
      headers: headerLookup,
      signedHeaders,
      payloadHash: "UNSIGNED-PAYLOAD",
      includeSignature: true
    });

    const signature = computeSignature({
      secretKey: this.credentials.secretKey,
      accessKey: this.credentials.accessKey,
      date: shortDate,
      region: this.region,
      service: this.service,
      amzDate,
      canonicalRequest
    });

    headers.set(
      "authorization",
      `AWS4-HMAC-SHA256 Credential=${this.credentials.accessKey}/${shortDate}/${this.region}/${this.service}/aws4_request, SignedHeaders=${signedHeaders}, Signature=${signature}`
    );

    return {
      ...request,
      headers
    };
  }

  presign(url: URL, method: "GET" | "PUT", expiresIn = 900): URL {
    const expiresSeconds = normalizeExpires(expiresIn);
    const timestamp = this.now();
    const amzDate = formatAmzDate(timestamp);
    const shortDate = formatShortDate(timestamp);
    const presignedUrl = new URL(url.toString());
    const query = presignedUrl.searchParams;
    query.set("X-Amz-Algorithm", "AWS4-HMAC-SHA256");
    query.set("X-Amz-Credential", `${this.credentials.accessKey}/${shortDate}/${this.region}/${this.service}/aws4_request`);
    query.set("X-Amz-Date", amzDate);
    query.set("X-Amz-Expires", expiresSeconds.toString());
    query.set("X-Amz-SignedHeaders", "host");
    if (this.credentials.sessionToken) {
      query.set("X-Amz-Security-Token", this.credentials.sessionToken);
    }

    const canonicalRequest = buildCanonicalRequest({
      method,
      pathname: presignedUrl.pathname,
      searchParams: query,
      headers: {
        host: presignedUrl.host.toLowerCase()
      },
      signedHeaders: "host",
      payloadHash: "UNSIGNED-PAYLOAD",
      includeSignature: false
    });

    const signature = computeSignature({
      secretKey: this.credentials.secretKey,
      accessKey: this.credentials.accessKey,
      date: shortDate,
      region: this.region,
      service: this.service,
      amzDate,
      canonicalRequest
    });

    query.set("X-Amz-Signature", signature);
    presignedUrl.search = canonicalQueryString(query, true);
    return presignedUrl;
  }
}

export function createPresignedGetUrl(options: CreatePresignedObjectUrlOptions): string {
  return createPresignedObjectUrl("GET", options);
}

export function createPresignedPutUrl(options: CreatePresignedObjectUrlOptions): string {
  return createPresignedObjectUrl("PUT", options);
}

export function createPresignedUploadPartUrl(options: CreatePresignedUploadPartUrlOptions): string {
  const signer = new SigV4Signer({
    credentials: options.credentials,
    region: options.region,
    service: options.service,
    now: options.now
  });

  const url = buildMeansObjectUrl(options);
  url.searchParams.set("partNumber", options.partNumber.toString());
  url.searchParams.set("uploadId", options.uploadId);
  return signer.presign(url, "PUT", options.expiresIn).toString();
}

export function createSigV4Signer(options: SigV4SignerOptions): SigV4Signer {
  return new SigV4Signer(options);
}

export function createMeansNodeClient(options: MeansNodeClientOptions): MeansNodeClient {
  return new MeansNodeClient(options);
}

export function fromStsCredentials(credentials: StsCredentials): MeansCredentials {
  return {
    accessKey: credentials.accessKeyId,
    secretKey: credentials.secretAccessKey,
    sessionToken: credentials.sessionToken
  };
}

export function buildSignedObjectUrl(options: BuildObjectUrlOptions): URL {
  return buildMeansObjectUrl(options);
}

export type NodeAddressingOptions = BuildMeansUrlOptions & {
  addressingStyle?: AddressingStyle;
};

function createPresignedObjectUrl(method: "GET" | "PUT", options: CreatePresignedObjectUrlOptions): string {
  const signer = new SigV4Signer({
    credentials: options.credentials,
    region: options.region,
    service: options.service,
    now: options.now
  });

  const url = buildMeansObjectUrl(options);
  appendOptionalQuery(url, "versionId", method === "GET" ? options.versionId : undefined);
  if (method === "GET") {
    appendResponseOverrides(url, options);
  }
  return signer.presign(url, method, options.expiresIn).toString();
}

function appendOptionalQuery(url: URL, key: string, value: string | undefined): void {
  if (value != null && value.length > 0) {
    url.searchParams.set(key, value);
  }
}

function appendResponseOverrides(url: URL, overrides: PresignedResponseOverrides): void {
  appendOptionalQuery(url, "response-content-type", overrides.responseContentType);
  appendOptionalQuery(url, "response-content-language", overrides.responseContentLanguage);
  appendOptionalQuery(url, "response-expires", overrides.responseExpires);
  appendOptionalQuery(url, "response-cache-control", overrides.responseCacheControl);
  appendOptionalQuery(url, "response-content-disposition", overrides.responseContentDisposition);
  appendOptionalQuery(url, "response-content-encoding", overrides.responseContentEncoding);
}

function buildCanonicalRequest(input: {
  method: string;
  pathname: string;
  searchParams: URLSearchParams;
  headers: Record<string, string>;
  signedHeaders: string;
  payloadHash: string;
  includeSignature: boolean;
}): string {
  const signedHeaderNames = input.signedHeaders
    .split(";")
    .map((header) => header.trim().toLowerCase())
    .filter((header) => header.length > 0)
    .sort();

  const canonicalHeaders = signedHeaderNames
    .map((header) => `${header}:${normalizeHeaderValue(input.headers[header] ?? "")}\n`)
    .join("");

  return [
    input.method.toUpperCase(),
    canonicalUri(input.pathname),
    canonicalQueryString(input.searchParams, input.includeSignature),
    canonicalHeaders,
    signedHeaderNames.join(";"),
    input.payloadHash
  ].join("\n");
}

function canonicalUri(pathname: string): string {
  if (!pathname) {
    return "/";
  }

  return pathname.split("/").map(awsEncode).join("/");
}

function canonicalQueryString(searchParams: URLSearchParams, includeSignature: boolean): string {
  const pairs: Array<[string, string]> = [];
  searchParams.forEach((value, key) => {
    if (!includeSignature && key === "X-Amz-Signature") {
      return;
    }

    pairs.push([awsEncode(key), awsEncode(value)]);
  });

  return pairs
    .sort(([leftKey, leftValue], [rightKey, rightValue]) => {
      if (leftKey === rightKey) {
        return ordinalCompare(leftValue, rightValue);
      }

      return ordinalCompare(leftKey, rightKey);
    })
    .map(([key, value]) => `${key}=${value}`)
    .join("&");
}

function ordinalCompare(left: string, right: string): number {
  if (left === right) {
    return 0;
  }

  return left < right ? -1 : 1;
}

function buildHeaderLookup(url: URL, headers: Headers): Record<string, string> {
  const lookup: Record<string, string> = {
    host: url.host.toLowerCase()
  };

  headers.forEach((value, key) => {
    lookup[key.toLowerCase()] = value
      .split(",")
      .map((part) => part.trim())
      .filter((part) => part.length > 0)
      .join(",");
  });

  return lookup;
}

function normalizeHeaderValue(value: string): string {
  return value.split(/\s+/g).filter((part) => part.length > 0).join(" ");
}

function computeSignature(input: {
  secretKey: string;
  accessKey: string;
  date: string;
  region: string;
  service: string;
  amzDate: string;
  canonicalRequest: string;
}): string {
  const scope = `${input.date}/${input.region}/${input.service}/aws4_request`;
  const stringToSign = [
    "AWS4-HMAC-SHA256",
    input.amzDate,
    scope,
    sha256Hex(input.canonicalRequest)
  ].join("\n");
  const signingKey = deriveSigningKey(input.secretKey, input.date, input.region, input.service);
  return hmacHex(signingKey, stringToSign);
}

function deriveSigningKey(secretKey: string, date: string, region: string, service: string): Buffer {
  const dateKey = hmac(Buffer.from(`AWS4${secretKey}`, "utf8"), date);
  const regionKey = hmac(dateKey, region);
  const serviceKey = hmac(regionKey, service);
  return hmac(serviceKey, "aws4_request");
}

function sha256Hex(value: string): string {
  return createHash("sha256").update(value, "utf8").digest("hex");
}

function hmac(key: Buffer, value: string): Buffer {
  return createHmac("sha256", key).update(value, "utf8").digest();
}

function hmacHex(key: Buffer, value: string): string {
  return createHmac("sha256", key).update(value, "utf8").digest("hex");
}

function awsEncode(value: string): string {
  return encodeURIComponent(value)
    .replace(/[!'()*]/g, (character) => `%${character.charCodeAt(0).toString(16).toUpperCase()}`)
    .replace(/%7E/g, "~");
}

function formatAmzDate(date: Date): string {
  return date.toISOString().replace(/[:-]|\.\d{3}/g, "");
}

function formatShortDate(date: Date): string {
  return formatAmzDate(date).slice(0, 8);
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

function normalizeExpires(expiresIn: number): number {
  if (!Number.isFinite(expiresIn) || expiresIn <= 0) {
    throw new RangeError("Presigned URL expiration must be a positive number of seconds.");
  }

  return Math.floor(expiresIn);
}
