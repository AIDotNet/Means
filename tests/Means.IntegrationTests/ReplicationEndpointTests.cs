using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Means.Core;
using Means.Protocol.S3;
using Means.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Means.IntegrationTests;

public sealed class ReplicationEndpointTests
{
    private static readonly SigV4SigningCredentials Credentials = new("meansadmin", "meansadminsecret");

    [Fact]
    public async Task S3ReplicationSubresourceRequiresVersioningAndRoundTripsXml()
    {
        await using var factory = new ReplicationWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/src-xml"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/dst-xml"))).StatusCode);

        // GET before configuration returns 404 ReplicationConfigurationNotFoundError.
        var notFound = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/src-xml?replication"));
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
        Assert.Contains("<Code>ReplicationConfigurationNotFoundError</Code>", await notFound.Content.ReadAsStringAsync());

        const string replicationXml = """
            <ReplicationConfiguration xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
              <Role>arn:aws:iam::123456789012:role/replication</Role>
              <Rule>
                <ID>replicate-logs</ID>
                <Priority>1</Priority>
                <Status>Enabled</Status>
                <Filter>
                  <Prefix>logs/</Prefix>
                </Filter>
                <DeleteMarkerReplication>
                  <Status>Enabled</Status>
                </DeleteMarkerReplication>
                <Destination>
                  <Bucket>arn:aws:s3:::dst-xml</Bucket>
                  <StorageClass>STANDARD</StorageClass>
                </Destination>
              </Rule>
            </ReplicationConfiguration>
            """;

        // PUT without versioning returns 400 InvalidRequest.
        var putBeforeVersioning = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/src-xml?replication")
        {
            Content = new StringContent(replicationXml, Encoding.UTF8, "application/xml")
        };
        var rejected = await SendSignedAsync(client, putBeforeVersioning);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains("<Code>InvalidRequest</Code>", await rejected.Content.ReadAsStringAsync());

        // Enable versioning, then PUT succeeds.
        await EnableVersioningAsync(client, "src-xml");
        var putAfterVersioning = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/src-xml?replication")
        {
            Content = new StringContent(replicationXml, Encoding.UTF8, "application/xml")
        };
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, putAfterVersioning)).StatusCode);

        // GET returns valid S3 XML with the stored rule.
        var getResponse = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/src-xml?replication"));
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        var getBody = await getResponse.Content.ReadAsStringAsync();
        Assert.Contains("xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\"", getBody);
        Assert.Contains("<ID>replicate-logs</ID>", getBody);
        Assert.Contains("<Bucket>arn:aws:s3:::dst-xml</Bucket>", getBody);
        Assert.Contains("<Prefix>logs/</Prefix>", getBody);

        // DELETE removes configuration.
        var deleteResponse = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Delete, "https://api.means.local/src-xml?replication"));
        Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);

        var afterDelete = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/src-xml?replication"));
        Assert.Equal(HttpStatusCode.NotFound, afterDelete.StatusCode);
    }

    [Fact]
    public async Task CrossBucketReplicationTransitionsStatusViaBackgroundTaskAndPreventsLoops()
    {
        await using var factory = new ReplicationWebApplicationFactory();
        using var s3Client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });
        using var consoleClient = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = true
        });
        await LoginConsoleAsync(consoleClient);

        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/source-bkt"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/replica-bkt"))).StatusCode);
        await EnableVersioningAsync(s3Client, "source-bkt");
        await EnableVersioningAsync(s3Client, "replica-bkt");

        // Configure bidirectional replication between source-bkt and replica-bkt via S3 XML API.
        const string sourceConfig = """
            <ReplicationConfiguration xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
              <Role>arn:aws:iam::123456789012:role/source</Role>
              <Rule>
                <ID>src-to-rep</ID>
                <Priority>1</Priority>
                <Status>Enabled</Status>
                <Filter>
                  <Prefix>events/</Prefix>
                </Filter>
                <DeleteMarkerReplication>
                  <Status>Enabled</Status>
                </DeleteMarkerReplication>
                <Destination>
                  <Bucket>arn:aws:s3:::replica-bkt</Bucket>
                </Destination>
              </Rule>
            </ReplicationConfiguration>
            """;
        const string reverseConfig = """
            <ReplicationConfiguration xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
              <Role>arn:aws:iam::123456789012:role/replica</Role>
              <Rule>
                <ID>rep-to-src</ID>
                <Priority>1</Priority>
                <Status>Enabled</Status>
                <Filter>
                  <Prefix>events/</Prefix>
                </Filter>
                <DeleteMarkerReplication>
                  <Status>Enabled</Status>
                </DeleteMarkerReplication>
                <Destination>
                  <Bucket>arn:aws:s3:::source-bkt</Bucket>
                </Destination>
              </Rule>
            </ReplicationConfiguration>
            """;

        Assert.Equal(
            HttpStatusCode.OK,
            (await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/source-bkt?replication")
            {
                Content = new StringContent(sourceConfig, Encoding.UTF8, "application/xml")
            })).StatusCode);
        Assert.Equal(
            HttpStatusCode.OK,
            (await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/replica-bkt?replication")
            {
                Content = new StringContent(reverseConfig, Encoding.UTF8, "application/xml")
            })).StatusCode);

        // Upload object with metadata and tagging.
        var putObject = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/source-bkt/events/order-1.json")
        {
            Content = new StringContent("{\"id\":1}", Encoding.UTF8, "application/json")
        };
        putObject.Headers.TryAddWithoutValidation("x-amz-meta-trace", "t-123");
        putObject.Headers.TryAddWithoutValidation("x-amz-tagging", "env=prod&team=payments");
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(s3Client, putObject)).StatusCode);

        // Before worker runs, source HEAD and GET report x-amz-replication-status: PENDING.
        var headPending = await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Head, "https://api.means.local/source-bkt/events/order-1.json"));
        Assert.Equal(HttpStatusCode.OK, headPending.StatusCode);
        Assert.Equal(ObjectReplicationStatuses.Pending, headPending.Headers.GetValues("x-amz-replication-status").Single());

        var getPending = await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/source-bkt/events/order-1.json"));
        Assert.Equal(HttpStatusCode.OK, getPending.StatusCode);
        Assert.Equal(ObjectReplicationStatuses.Pending, getPending.Headers.GetValues("x-amz-replication-status").Single());

        // Trigger background replication worker via Console API.
        var trigger = await consoleClient.PostAsync("/api/console/background-tasks/replication-worker/run", null);
        Assert.Equal(HttpStatusCode.OK, trigger.StatusCode);
        using (var doc = JsonDocument.Parse(await trigger.Content.ReadAsStringAsync()))
        {
            Assert.Equal(BackgroundTaskStatuses.Succeeded, doc.RootElement.GetProperty("status").GetString());
            Assert.Contains("replicated=1", doc.RootElement.GetProperty("lastResult").GetString(), StringComparison.Ordinal);
        }

        // Source HEAD and GET now report COMPLETED.
        var headCompleted = await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Head, "https://api.means.local/source-bkt/events/order-1.json"));
        Assert.Equal(ObjectReplicationStatuses.Completed, headCompleted.Headers.GetValues("x-amz-replication-status").Single());

        var getCompleted = await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/source-bkt/events/order-1.json"));
        Assert.Equal(ObjectReplicationStatuses.Completed, getCompleted.Headers.GetValues("x-amz-replication-status").Single());

        // Target object exists with matching payload, metadata, tags, and REPLICA header.
        var getReplica = await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/replica-bkt/events/order-1.json"));
        Assert.Equal(HttpStatusCode.OK, getReplica.StatusCode);
        Assert.Equal("{\"id\":1}", await getReplica.Content.ReadAsStringAsync());
        Assert.Equal("t-123", getReplica.Headers.GetValues("x-amz-meta-trace").Single());
        Assert.Equal(ObjectReplicationStatuses.Replica, getReplica.Headers.GetValues("x-amz-replication-status").Single());

        var replicaTags = await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/replica-bkt/events/order-1.json?tagging"));
        Assert.Equal(HttpStatusCode.OK, replicaTags.StatusCode);
        var replicaTagsXml = await replicaTags.Content.ReadAsStringAsync();
        Assert.Contains("<Key>env</Key><Value>prod</Value>", replicaTagsXml);
        Assert.Contains("<Key>team</Key><Value>payments</Value>", replicaTagsXml);

        // Verify no reverse task was queued by replica-bkt's bidirectional rule.
        var tasksResponse = await consoleClient.GetAsync("/api/console/replication/tasks");
        Assert.Equal(HttpStatusCode.OK, tasksResponse.StatusCode);
        using (var tasksDoc = JsonDocument.Parse(await tasksResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal(0, tasksDoc.RootElement.GetProperty("pendingCount").GetInt32());
            Assert.Equal(1, tasksDoc.RootElement.GetProperty("completedCount").GetInt32());
            Assert.Equal(0, tasksDoc.RootElement.GetProperty("failedCount").GetInt32());
        }

        // Delete object on source -> creates delete marker -> replicate delete marker to target.
        var deleteSource = await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Delete, "https://api.means.local/source-bkt/events/order-1.json"));
        Assert.Equal(HttpStatusCode.NoContent, deleteSource.StatusCode);

        var triggerDelete = await consoleClient.PostAsync("/api/console/background-tasks/replication-worker/run", null);
        Assert.Equal(HttpStatusCode.OK, triggerDelete.StatusCode);

        var getDeletedReplica = await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/replica-bkt/events/order-1.json"));
        Assert.Equal(HttpStatusCode.NotFound, getDeletedReplica.StatusCode);
    }

    [Fact]
    public async Task ConsoleApiManagesReplicationConfigTasksAndFailedTaskRetry()
    {
        await using var factory = new ReplicationWebApplicationFactory(new Dictionary<string, string?>
        {
            ["Means:Storage:ReplicationMaxAttempts"] = "1"
        });
        using var s3Client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });
        using var consoleClient = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = true
        });
        await LoginConsoleAsync(consoleClient);

        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/console-src"))).StatusCode);
        await EnableVersioningAsync(s3Client, "console-src");

        // GET empty config via Console API.
        var emptyGet = await consoleClient.GetAsync("/api/console/buckets/console-src/replication");
        Assert.Equal(HttpStatusCode.OK, emptyGet.StatusCode);
        using (var doc = JsonDocument.Parse(await emptyGet.Content.ReadAsStringAsync()))
        {
            Assert.Empty(doc.RootElement.GetProperty("rules").EnumerateArray());
        }

        // PUT config targeting a bucket that does not exist yet ("console-late-dst").
        var putPayload = new
        {
            role = "arn:aws:iam::123456789012:role/console",
            rules = new[]
            {
                new
                {
                    id = "late-rule",
                    priority = 1,
                    status = "Enabled",
                    prefix = "",
                    deleteMarkerReplicationStatus = "Disabled",
                    destination = new
                    {
                        bucket = "arn:aws:s3:::console-late-dst"
                    }
                }
            }
        };
        var putResponse = await consoleClient.PutAsJsonAsync("/api/console/buckets/console-src/replication", putPayload);
        Assert.Equal(HttpStatusCode.OK, putResponse.StatusCode);

        // Upload object and run replication worker -> fails immediately (MaxAttempts=1).
        var putObject = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/console-src/fail-first.txt")
        {
            Content = new StringContent("recover-after-retry", Encoding.UTF8, "text/plain")
        };
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(s3Client, putObject)).StatusCode);

        var firstRun = await consoleClient.PostAsync("/api/console/background-tasks/replication-worker/run", null);
        Assert.Equal(HttpStatusCode.OK, firstRun.StatusCode);

        var headFailed = await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Head, "https://api.means.local/console-src/fail-first.txt"));
        Assert.Equal(ObjectReplicationStatuses.Failed, headFailed.Headers.GetValues("x-amz-replication-status").Single());

        string failedTaskId;
        var summaryResponse = await consoleClient.GetAsync("/api/console/replication/tasks");
        Assert.Equal(HttpStatusCode.OK, summaryResponse.StatusCode);
        using (var doc = JsonDocument.Parse(await summaryResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("pendingCount").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("completedCount").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("failedCount").GetInt32());
            var task = Assert.Single(doc.RootElement.GetProperty("tasks").EnumerateArray());
            Assert.Equal(ReplicationTaskStatuses.Failed, task.GetProperty("status").GetString());
            failedTaskId = task.GetProperty("taskId").GetString()!;
        }

        // Create the destination bucket and trigger Console API retry endpoint.
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/console-late-dst"))).StatusCode);

        var retryResponse = await consoleClient.PostAsync($"/api/console/replication/tasks/{failedTaskId}/retry", null);
        Assert.Equal(HttpStatusCode.OK, retryResponse.StatusCode);
        using (var doc = JsonDocument.Parse(await retryResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal(ReplicationTaskStatuses.Pending, doc.RootElement.GetProperty("status").GetString());
            Assert.Equal(0, doc.RootElement.GetProperty("attemptCount").GetInt32());
        }

        // Run replication worker again -> succeeds!
        var secondRun = await consoleClient.PostAsync("/api/console/background-tasks/replication-worker/run", null);
        Assert.Equal(HttpStatusCode.OK, secondRun.StatusCode);

        var headCompleted = await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Head, "https://api.means.local/console-src/fail-first.txt"));
        Assert.Equal(ObjectReplicationStatuses.Completed, headCompleted.Headers.GetValues("x-amz-replication-status").Single());

        var getReplica = await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/console-late-dst/fail-first.txt"));
        Assert.Equal(HttpStatusCode.OK, getReplica.StatusCode);
        Assert.Equal("recover-after-retry", await getReplica.Content.ReadAsStringAsync());
        Assert.Equal(ObjectReplicationStatuses.Replica, getReplica.Headers.GetValues("x-amz-replication-status").Single());

        // DELETE replication config via Console API.
        var deleteConfig = await consoleClient.DeleteAsync("/api/console/buckets/console-src/replication");
        Assert.Equal(HttpStatusCode.NoContent, deleteConfig.StatusCode);
    }

    [Fact]
    public async Task CrossClusterHttpReplicationReplicatesObjectsAndDeletesToSecondTestServer()
    {
        // Cluster B (remote target test server).
        await using var clusterB = new ReplicationWebApplicationFactory();
        using var clusterBClient = clusterB.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });
        using var clusterBConsole = clusterB.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = true
        });
        await LoginConsoleAsync(clusterBConsole);

        // Cluster A (source test server) wired with real HttpObjectReplicationClient targeting Cluster B's TestServer.
        await using var clusterA = new ReplicationWebApplicationFactory(
            configureServices: services =>
            {
                services.RemoveAll<IObjectReplicationClient>();
                services.AddSingleton<IObjectReplicationClient>(
                    _ => new HttpObjectReplicationClient(clusterBClient, ownsClient: false));
            });
        using var clusterAClient = clusterA.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });
        using var clusterAConsole = clusterA.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = true
        });
        await LoginConsoleAsync(clusterAConsole);

        // Provision buckets + versioning on both clusters.
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(clusterAClient, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/primary-cluster-bucket"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(clusterBClient, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/dr-cluster-bucket"))).StatusCode);
        await EnableVersioningAsync(clusterAClient, "primary-cluster-bucket");
        await EnableVersioningAsync(clusterBClient, "dr-cluster-bucket");

        // Configure Cluster A -> Cluster B remote HTTP replication (with SigV4 credentials).
        const string clusterAReplicationXml = """
            <ReplicationConfiguration xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
              <Role>arn:aws:iam::123456789012:role/cross-cluster</Role>
              <Rule>
                <ID>crr-a-to-b</ID>
                <Priority>1</Priority>
                <Status>Enabled</Status>
                <Filter>
                  <Prefix>critical/</Prefix>
                </Filter>
                <DeleteMarkerReplication>
                  <Status>Enabled</Status>
                </DeleteMarkerReplication>
                <Destination>
                  <Bucket>arn:aws:s3:::dr-cluster-bucket</Bucket>
                  <StorageClass>STANDARD</StorageClass>
                  <Endpoint>https://api.means.local</Endpoint>
                  <Region>us-east-1</Region>
                  <AccessKey>meansadmin</AccessKey>
                  <SecretKey>meansadminsecret</SecretKey>
                </Destination>
              </Rule>
            </ReplicationConfiguration>
            """;
        Assert.Equal(
            HttpStatusCode.OK,
            (await SendSignedAsync(clusterAClient, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/primary-cluster-bucket?replication")
            {
                Content = new StringContent(clusterAReplicationXml, Encoding.UTF8, "application/xml")
            })).StatusCode);

        // Also configure bidirectional replication on Cluster B back to Cluster A to prove HTTP REPLICA header prevents loops!
        const string clusterBReplicationXml = """
            <ReplicationConfiguration xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
              <Role>arn:aws:iam::123456789012:role/cross-cluster-reverse</Role>
              <Rule>
                <ID>crr-b-to-a</ID>
                <Priority>1</Priority>
                <Status>Enabled</Status>
                <Filter>
                  <Prefix>critical/</Prefix>
                </Filter>
                <DeleteMarkerReplication>
                  <Status>Enabled</Status>
                </DeleteMarkerReplication>
                <Destination>
                  <Bucket>arn:aws:s3:::primary-cluster-bucket</Bucket>
                  <Endpoint>https://api.means.local</Endpoint>
                  <Region>us-east-1</Region>
                  <AccessKey>meansadmin</AccessKey>
                  <SecretKey>meansadminsecret</SecretKey>
                </Destination>
              </Rule>
            </ReplicationConfiguration>
            """;
        Assert.Equal(
            HttpStatusCode.OK,
            (await SendSignedAsync(clusterBClient, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/dr-cluster-bucket?replication")
            {
                Content = new StringContent(clusterBReplicationXml, Encoding.UTF8, "application/xml")
            })).StatusCode);

        // Put object on Cluster A.
        var putReq = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/primary-cluster-bucket/critical/ledger.txt")
        {
            Content = new StringContent("cross-cluster-body-v1", Encoding.UTF8, "text/plain")
        };
        putReq.Headers.TryAddWithoutValidation("x-amz-meta-origin", "cluster-a");
        putReq.Headers.TryAddWithoutValidation("x-amz-tagging", "classification=secret");
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(clusterAClient, putReq)).StatusCode);

        // Verify PENDING on Cluster A before worker runs.
        var headA = await SendSignedAsync(clusterAClient, new HttpRequestMessage(HttpMethod.Head, "https://api.means.local/primary-cluster-bucket/critical/ledger.txt"));
        Assert.Equal(ObjectReplicationStatuses.Pending, headA.Headers.GetValues("x-amz-replication-status").Single());

        // Trigger Cluster A replication worker.
        var runA = await clusterAConsole.PostAsync("/api/console/background-tasks/replication-worker/run", null);
        Assert.Equal(HttpStatusCode.OK, runA.StatusCode);

        // Cluster A source object transitions to COMPLETED.
        var headAAfter = await SendSignedAsync(clusterAClient, new HttpRequestMessage(HttpMethod.Head, "https://api.means.local/primary-cluster-bucket/critical/ledger.txt"));
        Assert.Equal(ObjectReplicationStatuses.Completed, headAAfter.Headers.GetValues("x-amz-replication-status").Single());

        // Cluster B now serves the replicated object with REPLICA status, metadata, and tags.
        var getB = await SendSignedAsync(clusterBClient, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/dr-cluster-bucket/critical/ledger.txt"));
        Assert.Equal(HttpStatusCode.OK, getB.StatusCode);
        Assert.Equal("cross-cluster-body-v1", await getB.Content.ReadAsStringAsync());
        Assert.Equal("cluster-a", getB.Headers.GetValues("x-amz-meta-origin").Single());
        Assert.Equal(ObjectReplicationStatuses.Replica, getB.Headers.GetValues("x-amz-replication-status").Single());

        var getBTags = await SendSignedAsync(clusterBClient, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/dr-cluster-bucket/critical/ledger.txt?tagging"));
        Assert.Contains("<Key>classification</Key><Value>secret</Value>", await getBTags.Content.ReadAsStringAsync());

        // Cluster B must have 0 queued replication tasks (no infinite ping-pong loop).
        var clusterBTasks = await clusterBConsole.GetAsync("/api/console/replication/tasks");
        using (var doc = JsonDocument.Parse(await clusterBTasks.Content.ReadAsStringAsync()))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("pendingCount").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("failedCount").GetInt32());
        }

        // Delete object on Cluster A -> replicate delete marker over HTTP to Cluster B.
        var delA = await SendSignedAsync(clusterAClient, new HttpRequestMessage(HttpMethod.Delete, "https://api.means.local/primary-cluster-bucket/critical/ledger.txt"));
        Assert.Equal(HttpStatusCode.NoContent, delA.StatusCode);

        var runADelete = await clusterAConsole.PostAsync("/api/console/background-tasks/replication-worker/run", null);
        Assert.Equal(HttpStatusCode.OK, runADelete.StatusCode);

        var getBAfterDelete = await SendSignedAsync(clusterBClient, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/dr-cluster-bucket/critical/ledger.txt"));
        Assert.Equal(HttpStatusCode.NotFound, getBAfterDelete.StatusCode);

        // Cluster B still has 0 queued replication tasks after replica delete marker.
        var clusterBTasksAfterDelete = await clusterBConsole.GetAsync("/api/console/replication/tasks");
        using (var doc = JsonDocument.Parse(await clusterBTasksAfterDelete.Content.ReadAsStringAsync()))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("pendingCount").GetInt32());
        }
    }

    private static async Task EnableVersioningAsync(HttpClient client, string bucketName)
    {
        var req = new HttpRequestMessage(HttpMethod.Put, $"https://api.means.local/{bucketName}?versioning")
        {
            Content = new StringContent(
                "<VersioningConfiguration xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\"><Status>Enabled</Status></VersioningConfiguration>",
                Encoding.UTF8,
                "application/xml")
        };
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, req)).StatusCode);
    }

    private static async Task LoginConsoleAsync(HttpClient consoleClient)
    {
        var login = await consoleClient.PostAsJsonAsync(
            "/api/console/auth/login",
            new { userName = "admin", password = "change-me-dev-password" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }

    private static Task<HttpResponseMessage> SendSignedAsync(HttpClient client, HttpRequestMessage request)
    {
        SigV4RequestSigner.Sign(request, Credentials);
        return client.SendAsync(request);
    }

    private sealed class ReplicationWebApplicationFactory(
        IReadOnlyDictionary<string, string?>? overrides = null,
        Action<IServiceCollection>? configureServices = null)
        : WebApplicationFactory<Program>
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "means-repl-int-tests", Guid.NewGuid().ToString("N"));

        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureAppConfiguration(configuration =>
            {
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Means:Storage:ObjectsPath"] = Path.Combine(_root, "objects"),
                    ["Means:Storage:Disks:0"] = Path.Combine(_root, "disk1"),
                    ["Means:Storage:Disks:1"] = Path.Combine(_root, "disk2"),
                    ["Means:Storage:Disks:2"] = Path.Combine(_root, "disk3"),
                    ["Means:Storage:Disks:3"] = Path.Combine(_root, "disk4"),
                    ["Means:Storage:DeploymentId"] = "repl-int-" + Guid.NewGuid().ToString("N"),
                    ["Means:Storage:SetId"] = "set-1",
                    ["Means:Storage:DefaultAccessKey"] = "meansadmin",
                    ["Means:Storage:DefaultSecretKey"] = "meansadminsecret",
                    ["Means:Storage:ReplicationIntervalSeconds"] = "3600",
                    ["Means:S3:ServiceHost"] = "api.means.local",
                    ["Means:S3:DomainSuffix"] = "means.local",
                    ["Means:Console:AdminUser"] = "admin",
                    ["Means:Console:AdminPassword"] = "change-me-dev-password"
                });

                if (overrides is not null)
                {
                    configuration.AddInMemoryCollection(overrides);
                }
            });

            if (configureServices is not null)
            {
                builder.ConfigureServices(configureServices);
            }

            return base.CreateHost(builder);
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            try
            {
                if (Directory.Exists(_root))
                {
                    Directory.Delete(_root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
