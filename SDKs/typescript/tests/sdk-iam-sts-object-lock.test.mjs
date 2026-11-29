import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { resolve, dirname } from "node:path";
import { fileURLToPath } from "node:url";
import {
  MeansNodeClient,
  SigV4Signer,
  createPresignedGetUrl,
  fromStsCredentials
} from "../packages/sdk-node/dist/esm/index.mjs";

const __dirname = dirname(fileURLToPath(import.meta.url));
const fixturesDir = resolve(__dirname, "../../spec/fixtures");

function readFixture(name) {
  return readFileSync(resolve(fixturesDir, name), "utf8");
}

test("SigV4Signer sends x-amz-security-token header and X-Amz-Security-Token query param", () => {
  const credentials = {
    accessKey: "ASIAEXAMPLE123",
    secretKey: "secret-key",
    sessionToken: "FwoGZXIvYXdzTOKEN=="
  };
  const signer = new SigV4Signer({
    credentials,
    region: "us-east-1",
    service: "s3",
    now: () => new Date("2026-05-08T00:00:00.000Z")
  });

  const signed = signer.sign({
    method: "GET",
    url: new URL("https://api.means.local/photos/cat.jpg"),
    headers: new Headers()
  });

  assert.equal(signed.headers.get("x-amz-security-token"), "FwoGZXIvYXdzTOKEN==");
  const auth = signed.headers.get("authorization") ?? "";
  assert.match(auth, /SignedHeaders=.*x-amz-security-token/);

  const presigned = createPresignedGetUrl({
    endpoint: "https://api.means.local",
    bucket: "photos",
    key: "cat.jpg",
    credentials,
    expiresIn: 900,
    now: () => new Date("2026-05-08T00:00:00.000Z")
  });
  const parsedUrl = new URL(presigned);
  assert.equal(parsedUrl.searchParams.get("X-Amz-Security-Token"), "FwoGZXIvYXdzTOKEN==");
  assert.ok(parsedUrl.searchParams.get("X-Amz-Signature"));
});

test("MeansNodeClient STS assumeRole and getSessionToken parse golden fixtures", async () => {
  const requests = [];
  const client = new MeansNodeClient({
    endpoint: "https://api.means.local",
    credentials: { accessKey: "AKIAKEY", secretKey: "SECRET" },
    fetch: async (input, init) => {
      const url = new URL(input.toString());
      const body = typeof init?.body === "string" ? init.body : "";
      const headers = new Headers(init?.headers);
      requests.push({ method: init?.method, url, headers, body });

      const fixture = body.includes("Action=AssumeRole")
        ? "sts-assume-role.xml"
        : "sts-get-session-token.xml";
      return new Response(readFixture(fixture), {
        status: 200,
        headers: { "content-type": "application/xml" }
      });
    }
  });

  const assumed = await client.assumeRole({
    roleArn: "arn:aws:iam::means:role/readonly-role",
    roleSessionName: "analytics-session",
    durationSeconds: 3600,
    policy: "{\"Version\":\"2012-10-17\",\"Statement\":[]}"
  });

  assert.equal(assumed.credentials.accessKeyId, "ASIAEXAMPLE123456789");
  assert.equal(assumed.credentials.secretAccessKey, "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY");
  assert.equal(assumed.credentials.sessionToken, "FwoGZXIvYXdzEBYaDEXAMPLETOKEN==");
  assert.equal(assumed.credentials.expiration?.toISOString(), "2026-05-08T01:00:00.000Z");
  assert.equal(assumed.assumedRoleUser.assumedRoleId, "AROAEXAMPLE123456:analytics-session");
  assert.equal(assumed.assumedRoleUser.arn, "arn:aws:sts::means:assumed-role/readonly-role/analytics-session");
  assert.equal(assumed.requestId, "00000000-0000-0000-0000-000000000001");

  const session = await client.getSessionToken({ durationSeconds: 1800 });
  assert.equal(session.credentials.accessKeyId, "ASIAEXAMPLE987654321");
  assert.equal(session.credentials.sessionToken, "FwoGZXIvYXdzEBYaDEXAMPLESESSIONTOKEN==");
  assert.deepEqual(fromStsCredentials(session.credentials), {
    accessKey: "ASIAEXAMPLE987654321",
    secretKey: "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLESESSION",
    sessionToken: "FwoGZXIvYXdzEBYaDEXAMPLESESSIONTOKEN=="
  });

  assert.equal(requests.length, 2);
  assert.equal(requests[0].method, "POST");
  assert.equal(requests[0].url.pathname, "/sts");
  assert.equal(requests[0].headers.get("content-type"), "application/x-www-form-urlencoded");
  assert.match(requests[0].body, /Action=AssumeRole/);
  assert.match(requests[0].body, /Version=2011-06-15/);
  assert.match(requests[1].body, /Action=GetSessionToken/);
});

test("MeansNodeClient Object Lock operations match wire contract and golden fixtures", async () => {
  const requests = [];
  const client = new MeansNodeClient({
    endpoint: "https://api.means.local",
    credentials: { accessKey: "AKIAKEY", secretKey: "SECRET" },
    fetch: async (input, init) => {
      const url = new URL(input.toString());
      const body = typeof init?.body === "string" ? init.body : "";
      const headers = new Headers(init?.headers);
      requests.push({ method: init?.method, url, headers, body });

      if (init?.method === "GET" && url.searchParams.has("object-lock")) {
        return new Response(readFixture("object-lock-configuration.xml"), { status: 200 });
      }
      if (init?.method === "GET" && url.searchParams.has("retention")) {
        return new Response(readFixture("object-retention.xml"), { status: 200 });
      }
      if (init?.method === "GET" && url.searchParams.has("legal-hold")) {
        return new Response(readFixture("object-legal-hold.xml"), { status: 200 });
      }
      return new Response("", { status: 200 });
    }
  });

  await client.createBucket({ bucket: "worm-bucket", objectLockEnabledForBucket: true });
  assert.equal(requests.at(-1).headers.get("x-amz-bucket-object-lock-enabled"), "true");

  const config = await client.getObjectLockConfiguration({ bucket: "worm-bucket" });
  assert.equal(config.configuration.objectLockEnabled, "Enabled");
  assert.equal(config.configuration.rule?.defaultRetention?.mode, "GOVERNANCE");
  assert.equal(config.configuration.rule?.defaultRetention?.days, 30);

  await client.putObjectLockConfiguration({ bucket: "worm-bucket", configuration: config.configuration });
  assert.match(requests.at(-1).body, /<ObjectLockConfiguration xmlns="http:\/\/s3\.amazonaws\.com\/doc\/2006-03-01\/">/);
  assert.ok(requests.at(-1).url.searchParams.has("object-lock"));

  await client.putObject({
    bucket: "worm-bucket",
    key: "docs/audit.log",
    body: "immutable",
    contentType: "text/plain",
    objectLockMode: "GOVERNANCE",
    objectLockRetainUntilDate: new Date("2026-06-07T00:00:00.000Z"),
    objectLockLegalHoldStatus: "ON"
  });
  assert.equal(requests.at(-1).headers.get("x-amz-object-lock-mode"), "GOVERNANCE");
  assert.equal(requests.at(-1).headers.get("x-amz-object-lock-retain-until-date"), "2026-06-07T00:00:00.000Z");
  assert.equal(requests.at(-1).headers.get("x-amz-object-lock-legal-hold"), "ON");

  const retention = await client.getObjectRetention({ bucket: "worm-bucket", key: "docs/audit.log", versionId: "v1" });
  assert.equal(retention.mode, "GOVERNANCE");
  assert.equal(retention.retainUntilDate?.toISOString(), "2026-06-07T00:00:00.000Z");

  await client.putObjectRetention({
    bucket: "worm-bucket",
    key: "docs/audit.log",
    versionId: "v1",
    bypassGovernanceRetention: true,
    retention: { mode: "COMPLIANCE", retainUntilDate: "2026-06-07T00:00:00.000Z" }
  });
  assert.equal(requests.at(-1).headers.get("x-amz-bypass-governance-retention"), "true");
  assert.match(requests.at(-1).body, /<Retention xmlns="http:\/\/s3\.amazonaws\.com\/doc\/2006-03-01\/">/);

  const hold = await client.getObjectLegalHold({ bucket: "worm-bucket", key: "docs/audit.log", versionId: "v1" });
  assert.equal(hold.status, "ON");

  await client.putObjectLegalHold({ bucket: "worm-bucket", key: "docs/audit.log", versionId: "v1", status: "OFF" });
  assert.match(requests.at(-1).body, /<LegalHold xmlns="http:\/\/s3\.amazonaws\.com\/doc\/2006-03-01\/"><Status>OFF<\/Status><\/LegalHold>/);

  await client.deleteObject({ bucket: "worm-bucket", key: "docs/audit.log", versionId: "v1", bypassGovernanceRetention: true });
  assert.equal(requests.at(-1).headers.get("x-amz-bypass-governance-retention"), "true");
  assert.equal(requests.at(-1).url.searchParams.get("versionId"), "v1");
});

test("MeansNodeClient IAM management APIs sign JSON requests to /api/iam/...", async () => {
  const requests = [];
  const client = new MeansNodeClient({
    endpoint: "https://api.means.local",
    credentials: { accessKey: "AKIAADMIN", secretKey: "SECRET", sessionToken: "STSTOKEN" },
    fetch: async (input, init) => {
      const url = new URL(input.toString());
      const body = typeof init?.body === "string" ? init.body : "";
      const headers = new Headers(init?.headers);
      requests.push({ method: init?.method, path: url.pathname, headers, body });

      const key = `${init?.method} ${url.pathname}`;
      const payloads = {
        "GET /api/iam/users": { users: [{ userName: "alice", tenantId: "t1", enabled: true, policies: ["readonly"] }] },
        "POST /api/iam/users": { userName: "alice", tenantId: "t1", enabled: true, policies: ["readonly"] },
        "GET /api/iam/users/alice": { userName: "alice", tenantId: "t1", enabled: true, policies: ["readonly"] },
        "GET /api/iam/roles": [{ roleName: "reader", assumeRolePolicyDocument: "{}", policies: ["readonly"] }],
        "POST /api/iam/roles": { roleName: "reader", assumeRolePolicyDocument: "{}", policies: ["readonly"] },
        "GET /api/iam/roles/reader": { roleName: "reader", assumeRolePolicyDocument: "{}", policies: ["readonly"] },
        "GET /api/iam/policies": { policies: [{ policyName: "readonly", document: "{\"Version\":\"2012-10-17\"}" }] },
        "GET /api/iam/policies/readonly": { policyName: "readonly", document: "{\"Version\":\"2012-10-17\"}" },
        "PUT /api/iam/policies/readonly": { policyName: "readonly", document: "{\"Version\":\"2012-10-17\"}" },
        "POST /api/iam/access-keys/AKIAOLD/rotate": {
          accessKey: "AKIANEW",
          secretKey: "SECRETNEW",
          previousAccessKey: "AKIAOLD",
          gracePeriodExpiresAt: "2026-05-09T00:00:00.000Z"
        }
      };

      const payload = payloads[key];
      return new Response(payload ? JSON.stringify(payload) : "", {
        status: 200,
        headers: { "content-type": "application/json" }
      });
    }
  });

  const user = await client.createIamUser({ userName: "alice", tenantId: "t1", policies: ["readonly"] });
  assert.equal(user.user.userName, "alice");
  assert.equal((await client.listIamUsers()).users.length, 1);
  assert.equal((await client.getIamUser({ userName: "alice" })).user.userName, "alice");
  await client.deleteIamUser({ userName: "alice" });

  const role = await client.createIamRole({ roleName: "reader", assumeRolePolicyDocument: "{}" });
  assert.equal(role.role.roleName, "reader");
  assert.equal((await client.listIamRoles()).roles.length, 1);
  assert.equal((await client.getIamRole({ roleName: "reader" })).role.roleName, "reader");
  await client.deleteIamRole({ roleName: "reader" });

  const policy = await client.putIamPolicy({ policyName: "readonly", document: "{\"Version\":\"2012-10-17\"}" });
  assert.equal(policy.policy.policyName, "readonly");
  assert.equal((await client.listIamPolicies()).policies.length, 1);
  assert.equal((await client.getIamPolicy({ policyName: "readonly" })).policy.policyName, "readonly");
  await client.deleteIamPolicy({ policyName: "readonly" });

  const rotated = await client.rotateAccessKey({ accessKey: "AKIAOLD", gracePeriodSeconds: 3600 });
  assert.equal(rotated.accessKey, "AKIANEW");
  assert.equal(rotated.secretKey, "SECRETNEW");
  assert.equal(rotated.previousAccessKey, "AKIAOLD");
  assert.equal(rotated.gracePeriodExpiresAt?.toISOString(), "2026-05-09T00:00:00.000Z");

  assert.equal(requests.length, 13);
  for (const req of requests) {
    assert.match(req.headers.get("authorization") ?? "", /^AWS4-HMAC-SHA256 /);
    assert.equal(req.headers.get("x-amz-security-token"), "STSTOKEN");
  }
});
