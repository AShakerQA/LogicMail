using System.Net;
using System.Reflection;
using Azure.Core;
using LogicMail.Extensions.Core;
using Microsoft.Azure.WebJobs;
using Microsoft.Azure.WebJobs.Host.Config;
using Microsoft.Azure.WebJobs.Hosting;
using Microsoft.Azure.Workflows.ServiceProviders.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.WindowsAzure.ResourceStack.Common.Collections;
using Microsoft.WindowsAzure.ResourceStack.Common.Swagger.Entities;
using Newtonsoft.Json.Linq;
using Xunit;

namespace LogicMail.Extensions.Tests;

public sealed class ProviderTests
{
    private const string Mailbox = "inbox@example.test";
    private static InsensitiveDictionary<JToken> Connection() => new() { ["mailbox"] = Mailbox };

    [Fact]
    public void StartupRegistersJustTheTwoExpectedActionsWithTypedOutputs()
    {
        Assert.Contains(typeof(LogicMailStartup).Assembly.GetCustomAttributes<WebJobsStartupAttribute>(),
            descriptor => descriptor.WebJobsStartupType == typeof(LogicMailStartup));
        var builder = new Builder();
        builder.Services.AddSingleton<ServiceOperationsProvider>();
        new LogicMailStartup().Configure(builder);
        using var services = builder.Services.BuildServiceProvider();
        Assert.Single(services.GetServices<IExtensionConfigProvider>().OfType<LogicMailExtension>());
        var registry = services.GetRequiredService<ServiceOperationsProvider>();
        var provider = Assert.IsType<LogicMailServiceOperationsProvider>(
            registry.LoadServiceOperationsProvider("/serviceProviders/logicMail"));
        var api = provider.GetService();
        Assert.Equal("LogicMail", api.Properties.DisplayName);
        Assert.Equal("data", api.Properties.IconUri.Scheme);
        Assert.Contains(ApiCapability.SupportsUserAssignedIdentity, api.Properties.Capabilities);
        Assert.Equal(2, provider.GetOperations(false).Count());
        var read = registry.GetServiceOperationUsingOperationId(api.Id, "retrieveMailboxAttachments", true).Properties.Manifest;
        var write = registry.GetServiceOperationUsingOperationId(api.Id, "completeMailboxProcessing", true).Properties.Manifest;
        Assert.Equal(SwaggerSchemaType.Array, read.Inputs.Properties["senders"].Type);
        Assert.Equal(false, read.Inputs.Properties["allowOutOfOrder"].Default);
        Assert.Null(read.Inputs.Properties["maxTotalSizeMB"].Default);
        Assert.Null(read.Inputs.Properties["maxTotalBytes"].Default);
        Assert.Equal(SwaggerSchemaType.Integer, read.Inputs.Properties["maxTotalSizeMB"].Type);
        var fields = read.Outputs.Properties["body"].Properties;
        Assert.Equal(SwaggerSchemaType.Boolean, fields["capacityReached"].Type);
        Assert.Equal(SwaggerSchemaType.Boolean, fields["scanLimitReached"].Type);
        Assert.Equal(SwaggerSchemaType.Integer, fields["attachmentsDeferred"].Type);
        Assert.Equal(SwaggerSchemaType.String, fields["deferredMessages"].Items.Properties["reason"].Type);
        var attachments = fields["attachments"];
        Assert.Equal(SwaggerSchemaType.String, attachments.Items.Properties["contentBytes"].Type);
        Assert.Equal("messageIds", Assert.Single(write.Inputs.Required));
        Assert.Equal(SwaggerSchemaType.Boolean, write.Outputs.Properties["body"].Properties["allSucceeded"].Type);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("../me")]
    [InlineData("a@b/c")]
    [InlineData("x@b?token")]
    public async Task InvalidMailboxesFailBeforeAcquiringCredentials(string mailbox)
    {
        var provider = new LogicMailServiceOperationsProvider(_ => throw new InvalidOperationException());
        using var response = await provider.InvokeOperation("retrieveMailboxAttachments", new() { ["mailbox"] = mailbox }, new Request());
        Assert.Equal(HttpStatusCode.BadRequest, response.HttpStatus);
        Assert.Equal("InvalidConnection", (string?)response.Body["error"]!["code"]);
    }

    [Fact]
    public async Task InvalidIdentityDoesNotFallBackAndMisspelledFiltersAreNotIgnored()
    {
        var provider = new LogicMailServiceOperationsProvider(_ => throw new InvalidOperationException());
        var connection = Connection();
        connection["managedIdentityClientId"] = "no";
        using var badId = await provider.InvokeOperation("retrieveMailboxAttachments", connection, new Request());
        Assert.Equal("InvalidConnection", (string?)badId.Body["error"]!["code"]);
        using var typo = await provider.InvokeOperation("retrieveMailboxAttachments", Connection(),
            new Request { Parameters = new() { ["sender"] = "unexpected" } });
        Assert.Equal("InvalidInput", (string?)typo.Body["error"]!["code"]);
        using var other = await provider.InvokeOperation("sendMail", Connection(), new Request());
        Assert.Equal("OperationNotSupported", (string?)other.Body["error"]!["code"]);
    }

    private const string IdentityPath = "/subscriptions/12345678-1111-2222-3333-123456789abc/resourceGroups/dev/providers/" +
        "Microsoft.ManagedIdentity/userAssignedIdentities/mail-reader";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetrieveAndCompleteUseTheSamePickerSelection(bool userAssigned)
    {
        var connection = Connection();
        if (userAssigned) connection["managedIdentityResourceId"] = IdentityPath;
        using var http = new HttpClient(new Handler(_ => Json("""{"value":[]}""")));
        var selections = new List<MailIdentity>();
        var provider = new LogicMailServiceOperationsProvider(id =>
        {
            selections.Add(id);
            return new GraphClient(http, new Credential());
        });
        using var read = await provider.InvokeOperation("retrieveMailboxAttachments", connection, new Request());
        using var write = await provider.InvokeOperation("completeMailboxProcessing", connection, new Request
        {
            Parameters = new() { ["markAsRead"] = true, ["messageIds"] = new JArray() }
        });
        Assert.Equal(HttpStatusCode.OK, read.HttpStatus);
        Assert.Equal(HttpStatusCode.OK, write.HttpStatus);
        Assert.Equal(2, selections.Count);
        Assert.Equal(selections[0], selections[1]);
        Assert.All(selections, id =>
        {
            Assert.Null(id.ClientId);
            Assert.Equal(userAssigned ? IdentityPath : null, id.ResourceId?.ToString());
            if (userAssigned) Assert.Contains(IdentityPath, id.ToCredentialId().ToString());
            else Assert.Equal(Azure.Identity.ManagedIdentityId.SystemAssigned.ToString(), id.ToCredentialId().ToString());
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("null")]
    [InlineData("12345678-1111-2222-3333-123456789abc")]
    [InlineData("/subscriptions/not-a-guid/resourceGroups/rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/id")]
    [InlineData("/subscriptions/12345678-1111-2222-3333-123456789abc/resourceGroups/dev/providers/Microsoft.Web/sites/app")]
    [InlineData(IdentityPath + "/child")]
    [InlineData(IdentityPath + "?option=invalid")]
    [InlineData(IdentityPath + "#fragment")]
    [InlineData(IdentityPath + "%2Fextra")]
    [InlineData(IdentityPath + " ")]
    public async Task InvalidPickerSelectionCannotFallBackToSystemAssigned(string? resourceId)
    {
        var provider = new LogicMailServiceOperationsProvider(_ => throw new InvalidOperationException());
        var connection = Connection();
        connection["managedIdentityResourceId"] = resourceId == null ? JValue.CreateNull() : new JValue(resourceId);
        using var response = await provider.InvokeOperation("retrieveMailboxAttachments", connection, new Request());
        Assert.Equal(HttpStatusCode.BadRequest, response.HttpStatus);
        Assert.Equal("InvalidManagedIdentity", (string?)response.Body["error"]!["code"]);
        Assert.DoesNotContain("12345678-", response.Body.ToString());
    }

    [Fact]
    public async Task ConflictingOrNonStringSelectionsFailBeforeOpeningGraph()
    {
        var provider = new LogicMailServiceOperationsProvider(_ => throw new InvalidOperationException());
        var connection = Connection();
        connection["managedIdentityResourceId"] = new JObject { ["id"] = IdentityPath };
        using var wrongType = await provider.InvokeOperation("retrieveMailboxAttachments", connection, new Request());
        Assert.Equal("InvalidManagedIdentity", (string?)wrongType.Body["error"]!["code"]);
        connection["managedIdentityResourceId"] = IdentityPath;
        connection["managedIdentityClientId"] = Guid.NewGuid().ToString();
        using var conflict = await provider.InvokeOperation("completeMailboxProcessing", connection, new Request());
        Assert.Equal("InvalidManagedIdentity", (string?)conflict.Body["error"]!["code"]);
    }

    [Fact]
    public void CredentialCacheSeparatesSystemAndUserIdentitiesEvenWhenTheNamesMatch()
    {
        var first = MailIdentity.Parse(new() { ["managedIdentityResourceId"] = IdentityPath });
        var second = MailIdentity.Parse(new() { ["managedIdentityResourceId"] = IdentityPath.Replace("/dev/", "/test/") });
        var legacy = MailIdentity.Parse(new() { ["managedIdentityClientId"] = Guid.NewGuid().ToString() });
        var system = MailIdentity.Parse(new());
        var keys = new HashSet<MailIdentity> { first, second, legacy, system };
        Assert.Equal(4, keys.Count);
        Assert.Contains(MailIdentity.Parse(new() { ["managedIdentityResourceId"] = IdentityPath.ToLowerInvariant() }), keys);
    }

    [Fact]
    public async Task ProviderThroughMockHttpReadsContentThenCompletesOnce()
    {
        var clientId = Guid.NewGuid();
        var connection = Connection();
        connection["managedIdentityClientId"] = clientId.ToString();
        var replies = new Queue<string>([
            """{"value":[{"id":"msg"}]}""",
            """{"responses":[{"id":"0","status":200,"body":{"value":[{"@odata.type":"#microsoft.graph.fileAttachment","id":"a","name":"file.csv","isInline":false,"size":1}]}}]}""",
            """{"responses":[{"id":"0","status":200,"body":{"@odata.type":"#microsoft.graph.fileAttachment","id":"a","name":"file.csv","isInline":false,"contentBytes":"YQ=="}}]}""",
            """{"responses":[{"id":"0","status":200,"body":{"isRead":true}}]}""",
            """{"responses":[{"id":"0","status":201,"body":{"id":"new-id"}}]}"""
        ]);
        using var http = new HttpClient(new Handler(_ => Json(replies.Dequeue())));
        var provider = new LogicMailServiceOperationsProvider(id =>
        {
            Assert.Equal(clientId, id.ClientId);
            Assert.Contains(clientId.ToString(), id.ToCredentialId().ToString());
            Assert.Null(id.ResourceId);
            return new GraphClient(http, new Credential());
        });

        using var read = await provider.InvokeOperation("retrieveMailboxAttachments", connection, new Request());
        Assert.Equal(HttpStatusCode.OK, read.HttpStatus);
        Assert.Equal("YQ==", (string?)read.Body["attachments"]![0]!["contentBytes"]);
        using var write = await provider.InvokeOperation("completeMailboxProcessing", connection, new Request
        {
            Parameters = new()
            {
                ["markAsRead"] = true, ["destinationFolderId"] = "archive",
                ["messageIds"] = read.Body["messageIds"]!
            }
        });
        Assert.Equal(HttpStatusCode.OK, write.HttpStatus);
        Assert.True((bool)write.Body["allSucceeded"]!);
        Assert.Equal("new-id", (string?)write.Body["results"]![0]!["movedMessageId"]);
        Assert.Equal(3, (int)read.Body["graphHttpAttempts"]!);
        Assert.Equal(2, (int)write.Body["graphOperationAttempts"]!);
        Assert.Empty(replies);
    }

    [Fact]
    public async Task FollowsOutlookPageLinksAcrossFiveEmailsWithoutSplittingOrRepeatingFiles()
    {
        const string first = "/v1.0/users/inbox%40example.test/mailFolders/inbox/messages";
        const string second = "/v1.0/users('inbox%40example.test')/mailFolders('Inbox')/messages?%24top=2&%24skip=2";
        const string third = "/v1.0/users/inbox@example.test/mailFolders(%27inbox%27)/messages?%24skiptoken=a%2Bb%2Fc%3D";
        var paths = new Queue<string>([first, second, third]);
        using var http = new HttpClient(new Handler(request =>
        {
            if (!request.StartsWith('{'))
            {
                var path = paths.Dequeue();
                if (path == first) Assert.StartsWith(first + "?$top=2&", request);
                else Assert.Equal(path, request);
                int start = (2 - paths.Count) * 2;
                var page = new JObject
                {
                    ["value"] = new JArray(Enumerable.Range(start, Math.Min(5 - start, 2))
                        .Select(n => new JObject { ["id"] = $"m{n}" }))
                };
                if (paths.TryPeek(out var next))
                    page["@odata.nextLink"] = "https://graph.microsoft.com" + next;
                return Json(page.ToString());
            }

            var responses = new JArray();
            foreach (var op in JObject.Parse(request)["requests"]!)
            {
                var path = op["url"]!.ToString().Split('?')[0].Split('/');
                var message = path[4];
                JObject FileItem(string id) => new()
                {
                    ["@odata.type"] = "#microsoft.graph.fileAttachment", ["id"] = id,
                    ["name"] = $"{message}-{id}.csv", ["isInline"] = false, ["size"] = 1
                };
                var body = path[^1] == "attachments"
                    ? new JObject { ["value"] = new JArray(Enumerable.Range(0, 4).Select(n => FileItem($"a{n}"))) }
                    : FileItem(path[^1]);
                if (path[^1] != "attachments") body["contentBytes"] = "YQ==";
                responses.AddFirst(new JObject { ["id"] = op["id"], ["status"] = 200, ["body"] = body });
            }
            return Json(new JObject { ["responses"] = responses }.ToString());
        }, includeQuery: true));
        var provider = new LogicMailServiceOperationsProvider(_ => new GraphClient(http, new Credential()));
        using var result = await provider.InvokeOperation("retrieveMailboxAttachments", Connection(),
            new Request { Parameters = new() { ["pageSize"] = 2, ["batchSize"] = 20 } });
        Assert.True(result.HttpStatus == HttpStatusCode.OK, result.Body["error"]?.ToString());
        Assert.Empty(paths);
        Assert.Equal(5, (int)result.Body["messagesScanned"]!);
        Assert.Equal(new[] { "m0", "m1", "m2", "m3", "m4" }, result.Body["messageIds"]!.Values<string>());
        Assert.Equal(20, result.Body["attachments"]!.Select(a => a["fileName"]!.ToString()).Distinct().Count());
        Assert.Equal(20, (int)result.Body["totalBytes"]!);
        Assert.Equal(5, (int)result.Body["graphHttpAttempts"]!);
        Assert.Equal(28, (int)result.Body["graphOperationAttempts"]!);
    }

    [Fact]
    public async Task PageFailureReportsReasonWithoutExposingMailboxOrPagingToken()
    {
        using var http = new HttpClient(new Handler(_ => Json("""
            {"value":[],"@odata.nextLink":"https://graph.microsoft.com/v1.0/users('someone@example.test')/mailFolders('Inbox')/messages?$skiptoken=private"}
            """)));
        var provider = new LogicMailServiceOperationsProvider(_ => new GraphClient(http, new Credential()));
        using var result = await provider.InvokeOperation("retrieveMailboxAttachments", Connection(), new Request());
        Assert.Equal(HttpStatusCode.BadGateway, result.HttpStatus);
        Assert.Equal("InvalidGraphResponse", (string?)result.Body["error"]!["code"]);
        Assert.Equal("InvalidPageLink", (string?)result.Body["error"]!["reason"]);
        Assert.DoesNotContain("example.test", result.Body.ToString());
        Assert.DoesNotContain("private", result.Body.ToString());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("51")]
    [InlineData("true")]
    [InlineData("1.5")]
    [InlineData("'5 MB'")]
    [InlineData("null")]
    public async Task InvalidConnectionLimitsFailBeforeOpeningGraph(string value)
    {
        var provider = new LogicMailServiceOperationsProvider(_ => throw new InvalidOperationException());
        var connection = Connection();
        connection["maxPayloadMB"] = JToken.Parse(value);
        using var response = await provider.InvokeOperation("retrieveMailboxAttachments", connection, new Request());
        Assert.Equal(HttpStatusCode.BadRequest, response.HttpStatus);
        Assert.Equal("InvalidConnection", (string?)response.Body["error"]!["code"]);
    }

    [Fact]
    public async Task FiveAttachmentsFitExactlyAt25MBAndTheNextEmailIsLeftAlone()
    {
        const int size = 5_000_000;
        var connection = Connection();
        connection["maxPayloadMB"] = "25";
        var attachments = new JArray(Enumerable.Range(0, 5).Select(i => new JObject
        {
            ["@odata.type"] = "#microsoft.graph.fileAttachment", ["name"] = $"{i}.csv",
            ["id"] = $"a{i}", ["size"] = size, ["isInline"] = false
        }));
        int downloads = 0;
        var bytes = new byte[size];
        using var http = new HttpClient(new Handler(request =>
        {
            if (request.EndsWith("/messages", StringComparison.Ordinal))
                return Json("""{"value":[{"id":"oldest"},{"id":"later"}]}""");
            if (request.StartsWith('{'))
            {
                var requests = (JArray)JObject.Parse(request)["requests"]!;
                Assert.Equal(2, requests.Count);
                return Json(new JObject
                {
                    ["responses"] = new JArray(
                        new JObject { ["id"] = "1", ["status"] = 200, ["body"] = new JObject { ["value"] = new JArray(attachments[0]) } },
                        new JObject { ["id"] = "0", ["status"] = 200, ["body"] = new JObject { ["value"] = attachments } })
                }.ToString());
            }
            Assert.EndsWith($"/messages/oldest/attachments/a{downloads}/$value", request);
            bytes[0] = (byte)++downloads;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        }));
        var provider = new LogicMailServiceOperationsProvider(_ => new GraphClient(http, new Credential()));
        using var response = await provider.InvokeOperation("retrieveMailboxAttachments", connection, new Request
        {
            Parameters = new() { ["maxTotalSizeMB"] = 25, ["allowOutOfOrder"] = false }
        });
        Assert.Equal(HttpStatusCode.OK, response.HttpStatus);
        var body = response.Body;
        Assert.Equal(5, downloads);
        Assert.Equal(25_000_000, (int)body["totalBytes"]!);
        Assert.Equal("oldest", (string?)Assert.Single(body["messageIds"]!));
        Assert.Equal("ByteLimit", (string?)Assert.Single(body["deferredMessages"]!)["reason"]);
        Assert.Equal(7, (int)body["graphHttpAttempts"]!);
        int sequence = 0;
        foreach (var file in body["attachments"]!)
        {
            var content = (string)file["contentBytes"]!;
            Assert.Equal(4 * ((size + 2) / 3), content.Length);
            Assert.Equal(++sequence, Convert.FromBase64String(content[..4])[0]);
        }
        Assert.Equal(5, sequence);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2_000_169, 4)]
    public async Task ReservesGraphEstimatesButCountsOnlyDeliveredBytesAcrossBothDownloadPaths(int limit, int calls)
    {
        var replies = new Queue<HttpResponseMessage>([
            Json("""{"value":[{"id":"msg"}]}"""),
            Json("""
                {"responses":[{"id":"0","status":200,"body":{"value":[
                {"@odata.type":"#microsoft.graph.fileAttachment","id":"a","name":"one.txt","isInline":false,"size":168},
                {"@odata.type":"#microsoft.graph.fileAttachment","id":"b","name":"two.csv","isInline":false,"size":2000001}
                ]}}]}
                """),
            Json("""{"responses":[{"id":"0","status":200,"body":{"@odata.type":"#microsoft.graph.fileAttachment","id":"a","name":"one.txt","isInline":false,"size":168,"contentBytes":"MTIzNDU2Nzg5"}}]}"""),
            new(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[2_000_000]) }
        ]);
        using var http = new HttpClient(new Handler(_ => replies.Dequeue()));
        var provider = new LogicMailServiceOperationsProvider(_ => new GraphClient(http, new Credential()));
        using var response = await provider.InvokeOperation("retrieveMailboxAttachments", Connection(),
            new Request { Parameters = new() { ["maxTotalBytes"] = limit } });
        Assert.Equal(HttpStatusCode.OK, response.HttpStatus);
        var body = response.Body;
        Assert.Equal(calls, (int)body["graphHttpAttempts"]!);
        if (limit == 1)
        {
            Assert.Empty(body["attachments"]!);
            Assert.Empty(body["messageIds"]!);
            Assert.Equal(0, (int)body["totalBytes"]!);
            var deferred = Assert.Single(body["deferredMessages"]!);
            Assert.Equal(2_000_169, (int)deferred["totalBytes"]!);
            Assert.Equal("MessageTooLarge", (string?)deferred["reason"]);
            return;
        }
        Assert.Equal("msg", (string?)Assert.Single(body["messageIds"]!));
        Assert.Equal(2_000_009, (int)body["totalBytes"]!);
        Assert.Equal(9, (int)body["attachments"]![0]!["size"]!);
        Assert.Equal(2_000_000, (int)body["attachments"]![1]!["size"]!);
        Assert.Empty(body["deferredMessages"]!);
    }

    [Fact]
    public async Task ContentBatchesRespectBytesEvenBelowTheRequestCountLimit()
    {
        var sizes = new[] { 0, 1_000_000, 1_000_000, 1 };
        var metadata = sizes.Select((size, i) => new JObject
        {
            ["@odata.type"] = "#microsoft.graph.fileAttachment", ["id"] = $"a{i}",
            ["name"] = $"{i}.csv", ["size"] = size, ["isInline"] = false
        }).ToArray();
        var batches = new List<int>();
        int index = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            if (!request.StartsWith('{')) return Json("""{"value":[{"id":"one"}]}""");
            var members = (JArray)JObject.Parse(request)["requests"]!;
            bool listing = ((string)members[0]!["url"]!).Contains("?$select");
            if (!listing) batches.Add(members.Count);
            var responses = new JArray();
            foreach (var member in members)
            {
                var result = listing ? new JObject { ["value"] = new JArray(metadata) } : (JObject)metadata[index].DeepClone();
                if (!listing) result["contentBytes"] = Convert.ToBase64String(new byte[sizes[index++]]);
                responses.Add(new JObject { ["id"] = member["id"], ["status"] = 200, ["body"] = result });
            }
            return Json(new JObject { ["responses"] = responses }.ToString());
        }));
        var provider = new LogicMailServiceOperationsProvider(_ => new GraphClient(http, new Credential()));
        using var response = await provider.InvokeOperation("retrieveMailboxAttachments", Connection(), new Request());
        Assert.Equal(HttpStatusCode.OK, response.HttpStatus);
        Assert.Equal(new[] { 3, 1 }, batches);
        Assert.Equal(2_000_001, (int)response.Body["totalBytes"]!);
        Assert.Equal("", (string?)response.Body["attachments"]![0]!["contentBytes"]);
    }

    [Theory]
    [InlineData(401, 1)]
    [InlineData(403, 1)]
    [InlineData(429, 3)]
    public async Task BatchedReadPreservesRejectionWithoutLeakingGraphBody(int status, int attempts)
    {
        int calls = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            if (++calls == 1) return Json("""{"value":[{"id":"m1"}]}""");
            Assert.Single((JArray)JObject.Parse(request)["requests"]!);
            return Json($$$"""
                {"responses":[{"id":"0","status":{{{status}}},"headers":{"Retry-After":"0"},"body":{"message":"private-detail"}}]}
                """);
        }));
        var provider = new LogicMailServiceOperationsProvider(_ => new GraphClient(http, new Credential()));
        using var response = await provider.InvokeOperation("retrieveMailboxAttachments", Connection(), new Request());
        Assert.Equal((HttpStatusCode)status, response.HttpStatus);
        Assert.Equal("GraphReadFailed", (string?)response.Body["error"]!["code"]);
        Assert.DoesNotContain("private-detail", response.Body.ToString());
        Assert.Equal(1 + attempts, calls);
    }

    [Theory]
    [InlineData(401, 1)]
    [InlineData(403, 1)]
    [InlineData(429, 3)]
    public async Task RejectedOuterBatchPreservesStatusAndStopsBeforeNextPage(int status, int attempts)
    {
        int calls = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            calls++;
            var batch = (JArray)JObject.Parse(request)["requests"]!;
            Assert.Equal(20, batch.Count);
            Assert.DoesNotContain("m21/move", request);
            var reply = Json("""{"error":{"message":"private-detail"}}""");
            reply.StatusCode = (HttpStatusCode)status;
            reply.Headers.RetryAfter = new(TimeSpan.Zero);
            return reply;
        }));
        var provider = new LogicMailServiceOperationsProvider(_ => new GraphClient(http, new Credential()));
        using var response = await provider.InvokeOperation("completeMailboxProcessing", Connection(), new Request
        {
            Parameters = new()
            {
                ["messageIds"] = new JArray(Enumerable.Range(1, 21).Select(i => $"m{i}")),
                ["destinationFolderId"] = "archive"
            }
        });
        Assert.Equal(HttpStatusCode.OK, response.HttpStatus);
        Assert.Equal(attempts, calls);
        Assert.False((bool)response.Body["allSucceeded"]!);
        Assert.DoesNotContain("private-detail", response.Body.ToString());
        var rows = (JArray)response.Body["results"]!;
        Assert.Equal(21, rows.Count);
        Assert.All(rows.Take(20), row =>
        {
            Assert.Equal("Failed", (string?)row["moveStatus"]);
            Assert.Equal(status, (int)row["moveHttpStatus"]!);
        });
        Assert.Equal("NotAttempted", (string?)rows[20]["moveStatus"]);
        Assert.Null((int?)rows[20]["moveHttpStatus"]);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(403)]
    [InlineData(503)]
    public async Task TerminalRetryKeepsKnownWritesAndStopsFurtherBatches(int lastStatus)
    {
        int sends = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            var batch = (JArray)JObject.Parse(request)["requests"]!;
            int attempt = ++sends;
            Assert.Equal(attempt == 1 ? 20 : 1, batch.Count);
            if (attempt > 1) Assert.Equal("0", (string?)batch[0]!["id"]);
            if (attempt == 3 && lastStatus != 429)
                return new HttpResponseMessage((HttpStatusCode)lastStatus);
            var responses = new JArray(batch.Select(row => (string?)row["id"] == "0"
                ? new JObject { ["id"] = "0", ["status"] = 429,
                    ["headers"] = new JObject { ["Retry-After"] = attempt == 3 ? "60" : "0" } }
                : new JObject { ["id"] = row["id"], ["status"] = 200 }));
            return Json(new JObject { ["responses"] = responses }.ToString());
        }));
        var graph = new GraphClient(http, new Credential());
        var result = await Completion.RunAsync(graph, Mailbox, new JObject
        {
            ["messageIds"] = new JArray(Enumerable.Range(1, 21).Select(i => $"m{i}")),
            ["markAsRead"] = true, ["destinationFolderId"] = "archive"
        }, default);
        Assert.Equal(3, sends);
        Assert.Equal(22, graph.OperationAttempts);
        var rows = (JArray)result["results"]!;
        Assert.Equal(lastStatus == 503 ? "Unknown" : "Failed", (string?)rows[0]!["markStatus"]);
        Assert.Equal(lastStatus == 503 ? (int?)null : lastStatus, (int?)rows[0]!["markHttpStatus"]);
        Assert.All(rows.Skip(1).Take(19), r => Assert.Equal("Succeeded", (string?)r["markStatus"]));
        Assert.Equal("NotAttempted", (string?)rows[20]!["markStatus"]);
        Assert.All(rows, r => Assert.Equal("NotAttempted", (string?)r["moveStatus"]));
        Assert.False((bool)result["allSucceeded"]!);
    }

    [Fact]
    public async Task CancellingDuringOuterThrottleDelayKeepsTheKnownRejection()
    {
        using var deadline = new CancellationTokenSource();
        using var http = new HttpClient(new Handler(_ =>
        {
            var reply = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            reply.Headers.RetryAfter = new(TimeSpan.FromMinutes(1));
            deadline.CancelAfter(TimeSpan.FromMilliseconds(100));
            return reply;
        }));
        var graph = new GraphClient(http, new Credential());
        var result = await Completion.RunAsync(graph, Mailbox, new JObject
        {
            ["messageIds"] = new JArray("m1"), ["markAsRead"] = true
        }, deadline.Token);

        Assert.Equal(1, graph.HttpAttempts);
        var row = Assert.Single(result["results"]!);
        Assert.Equal("Failed", (string?)row["markStatus"]);
        Assert.Equal(429, (int)row["markHttpStatus"]!);
    }

    [Fact]
    public async Task ShuffledBatchRetriesOnlyTheThrottledMember()
    {
        int count = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            var batch = (JArray)JObject.Parse(request)["requests"]!;
            Assert.All(batch, item => Assert.Equal("application/json", (string?)item["headers"]!["Content-Type"]));
            if (++count == 1)
            {
                Assert.Equal(3, batch.Count);
                return Json("""
                    {"responses":[{"id":"2","status":403},{"id":"1","status":429,"headers":{"retry-after":"0"}},{"id":"0","status":200}]}
                    """);
            }
            Assert.Equal("1", (string?)Assert.Single(batch)["id"]);
            return Json("""{"responses":[{"id":"1","status":200}]}""");
        }));
        var graph = new GraphClient(http, new Credential());
        var result = await Completion.RunAsync(graph, Mailbox, new JObject
        {
            ["messageIds"] = new JArray("a", "b", "c"), ["markAsRead"] = true
        }, default);
        Assert.Equal(2, count);
        Assert.Equal(2, graph.HttpAttempts);
        Assert.Equal(4, graph.OperationAttempts);
        Assert.Equal(2, (int)result["successful"]!);
        Assert.Equal("Failed", (string?)result["results"]![2]!["markStatus"]);
    }

    [Theory]
    [InlineData("""{"responses":[]}""")]
    [InlineData("""{"responses":[{"id":"0","status":201},{"id":"0","status":201}]}""")]
    [InlineData("""{"responses":[{"id":"x","status":201},{"id":"1","status":201}]}""")]
    public async Task MalformedMoveBatchNeverReplays(string payload)
    {
        int count = 0;
        using var http = new HttpClient(new Handler(_ => { count++; return Json(payload); }));
        var result = await Completion.RunAsync(new GraphClient(http, new Credential()), Mailbox, new JObject
        {
            ["messageIds"] = new JArray("a", "b"), ["destinationFolderId"] = "archive"
        }, default);
        Assert.Equal(1, count);
        Assert.False((bool)result["allSucceeded"]!);
        Assert.All(result["results"]!, r => Assert.Equal("Unknown", (string?)r["moveStatus"]));
    }

    [Fact]
    public async Task OuterThrottleStopsAfterTwoRetriesAndDoesNotExposeGraphBody()
    {
        int calls = 0;
        using var http = new HttpClient(new Handler(_ =>
        {
            calls++;
            var reply = Json("sensitive error detail");
            reply.StatusCode = HttpStatusCode.TooManyRequests;
            reply.Headers.RetryAfter = new(TimeSpan.Zero);
            return reply;
        }));
        var provider = new LogicMailServiceOperationsProvider(_ => new GraphClient(http, new Credential()));
        using var response = await provider.InvokeOperation("retrieveMailboxAttachments", Connection(), new Request());
        Assert.Equal(HttpStatusCode.TooManyRequests, response.HttpStatus);
        Assert.DoesNotContain("sensitive", response.Body.ToString());
        Assert.Equal(3, calls);
    }

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK) { Content = new StringContent(content) };

    private sealed class Handler(Func<string, HttpResponseMessage> respond, bool includeQuery = false) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("Bearer synthetic", request.Headers.Authorization!.ToString());
            Assert.Equal("graph.microsoft.com", request.RequestUri!.Host);
            if (request.Method == HttpMethod.Get)
                return respond(includeQuery ? request.RequestUri.PathAndQuery : request.RequestUri.AbsolutePath);
            Assert.Equal("https://graph.microsoft.com/v1.0/$batch", request.RequestUri.AbsoluteUri);
            return respond(await request.Content!.ReadAsStringAsync(ct));
        }
    }

    private sealed class Credential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext context, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext context, CancellationToken cancellationToken)
        {
            Assert.Equal("https://graph.microsoft.com/.default", Assert.Single(context.Scopes));
            return ValueTask.FromResult(new AccessToken("synthetic", DateTimeOffset.UtcNow.AddHours(1)));
        }
    }

    private sealed class Request : ServiceOperationRequest
    {
        public Request() => Parameters = new();
        public override Task<ServiceProviderAuthenticationToken> GetAuthenticationToken(string authenticationIdentifier) =>
            throw new NotSupportedException();
    }

    private sealed class Builder : IWebJobsBuilder
    {
        public IServiceCollection Services { get; } = new ServiceCollection();
    }
}
