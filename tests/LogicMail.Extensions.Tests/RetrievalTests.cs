using LogicMail.Extensions.Core;
using Newtonsoft.Json.Linq;
using Xunit;

namespace LogicMail.Extensions.Tests;

public sealed class RetrievalTests
{
    private const string Mailbox = "finance@example.test";
    private const string Root = "/users/finance%40example.test";
    private const string Messages = Root + "/mailFolders/inbox/messages";
    private const string Base = "https://graph.microsoft.com/v1.0";

    [Fact]
    public async Task UsesMetadataFirstAndOnlyReturnsEligibleMessages()
    {
        var graph = new FakeGraph();
        graph.Pages.Enqueue(Page(Message("m1"), Message("m2", "no"), Message("m3", sender: "other"), Message("m4")));
        graph.Read = url =>
        {
            if (url.EndsWith("/a1", StringComparison.Ordinal)) return Ok(FileItem("a1", content: "QQ=="));
            Assert.Contains("$select=id,name,size,isInline", url);
            Assert.DoesNotContain("contentBytes", url);
            if (url.Contains("/m4/")) return Ok(Page());
            Assert.Contains("/m1/", url);
            return Ok(Page(FileItem("a1"), FileItem("a2", name: "other.txt"), FileItem("a3", inline: true),
                new JObject { ["@odata.type"] = "#microsoft.graph.itemAttachment" },
                new JObject { ["@odata.type"] = "#microsoft.graph.referenceAttachment" }));
        };
        var result = await Run(graph, new JObject
        {
            ["allowedExtensions"] = new JArray(".CSV"), ["senders"] = new JArray("SUPPLIER@EXAMPLE.TEST"),
            ["subjectContains"] = "report"
        });

        var query = Uri.UnescapeDataString(Assert.Single(graph.Gets));
        Assert.Contains("$filter=hasAttachments eq true and isRead eq false", query);
        Assert.Contains("$top=25", query);
        Assert.Equal(4, result["messagesScanned"]);
        Assert.False((bool)result["hasMoreMessages"]!);
        Assert.Equal("m1", (string?)Assert.Single(result["messageIds"]!));
        Assert.Equal("QQ==", (string?)Assert.Single(result["attachments"]!)["contentBytes"]);
        Assert.Equal(1, result["totalBytes"]);
        Assert.Equal(new[] { 2, 1 }, graph.BatchSizes);
    }

    [Fact]
    public async Task PagesBothCollectionsAndCapsMessageScan()
    {
        var graph = new FakeGraph();
        var folder = Root + "/mailFolders/f%2F1/messages";
        graph.Pages.Enqueue(Next(Page(Message("m1")), folder));
        graph.Pages.Enqueue(Next(Page(Message("m2")), folder));
        graph.Pages.Enqueue(Page(FileItem("inline", inline: true)));
        graph.Read = url => Ok(url switch
        {
            Root + "/messages/m1/attachments/inline" => FileItem("inline", inline: true, content: "QQ=="),
            _ when url.Contains("/m1/") => Next(Page(), Root + "/messages/m1/attachments"),
            _ => Page()
        });
        var result = await Run(graph, new JObject
        {
            ["maxMessages"] = 2, ["pageSize"] = 1, ["folderId"] = "f/1",
            ["excludeInline"] = false, ["unreadOnly"] = false
        });

        Assert.Equal(folder + "?$skiptoken=a%2Bb", graph.Gets[1]);
        Assert.Equal(Root + "/messages/m1/attachments?$skiptoken=a%2Bb", graph.Gets[2]);
        Assert.DoesNotContain("$filter", graph.Gets[0]);
        Assert.True((bool)result["hasMoreMessages"]!);
        Assert.Equal("m1", (string?)Assert.Single(result["messageIds"]!));
    }

    [Theory]
    [InlineData("https://attacker.example/v1.0" + Messages)]
    [InlineData("https://graph.microsoft.com@attacker.example/v1.0" + Messages)]
    [InlineData("http://graph.microsoft.com/v1.0" + Messages)]
    [InlineData(Base + "/users/different/mailFolders/inbox/messages")]
    [InlineData(Base + Messages + "/attachments")]
    public async Task RejectsOtherPagingTargets(string target)
    {
        var graph = new FakeGraph();
        graph.Pages.Enqueue(new JObject { ["value"] = new JArray(), ["@odata.nextLink"] = target + "?$skip=1" });
        var error = await Assert.ThrowsAsync<MailException>(() => Run(graph));
        Assert.Equal("InvalidGraphResponse", error.Code);
        Assert.Single(graph.Gets);
    }

    [Theory]
    [InlineData("{pageSize:0}")]
    [InlineData("{maxMessages:101}")]
    [InlineData("{maxAttachments:501}")]
    [InlineData("{batchSize:21}")]
    [InlineData("{maxTotalBytes:10485761}")]
    [InlineData("{folderId:'..'}")]
    [InlineData("{unreadOnly:'true'}")]
    [InlineData("{allowedExtensions:['csv']}")]
    [InlineData("{senders:[null]}")]
    public async Task InvalidOptionsFailBeforeReading(string input)
    {
        var graph = new FakeGraph();
        var error = await Assert.ThrowsAsync<MailException>(() => Run(graph, JObject.Parse(input)));
        Assert.Equal("InvalidInput", error.Code);
        Assert.Empty(graph.Gets);
    }

    [Theory]
    [InlineData(2, 1, "QQ==", 200, "LimitExceeded")]
    [InlineData(1, 1, "QUE=", 200, "LimitExceeded")]
    [InlineData(1, 8, "bad", 200, "InvalidGraphResponse")]
    [InlineData(1, 8, null, 200, "InvalidGraphResponse")]
    [InlineData(1, 8, null, 404, "GraphReadFailed")]
    public async Task AbortOnLimitsAndIncompleteDownloads(int declared, int max, string? content, int status, string code)
    {
        var graph = new FakeGraph();
        graph.Pages.Enqueue(Page(Message("m1")));
        graph.Read = url => url.Contains('?') ? Ok(Page(FileItem("a", size: declared))) :
            new GraphResult(status, FileItem("a", content: content));
        var error = await Assert.ThrowsAsync<MailException>(() => Run(graph, new JObject { ["maxTotalBytes"] = max }));
        Assert.Equal(code, error.Code);
        if (declared > max) Assert.Single(graph.BatchSizes);
    }

    [Fact]
    public async Task NeverReturnsPartialMessageAtAttachmentLimit()
    {
        var graph = new FakeGraph();
        graph.Pages.Enqueue(Page(Message("m1")));
        graph.Read = _ => Ok(Page(FileItem("a"), FileItem("b")));
        var error = await Assert.ThrowsAsync<MailException>(() => Run(graph, new JObject { ["maxAttachments"] = 1 }));
        Assert.Equal("LimitExceeded", error.Code);
        Assert.Single(graph.BatchSizes);
    }

    [Fact]
    public async Task DuplicatedMessagesAndNonMatchingFilesProduceNoCompletionIds()
    {
        var graph = new FakeGraph();
        graph.Pages.Enqueue(Page(Message("m1"), Message("m1")));
        graph.Read = _ => Ok(Page(FileItem("a", name: "report.pdf")));
        var result = await Run(graph, new JObject { ["allowedExtensions"] = new JArray(".csv") });
        Assert.Empty(result["messageIds"]!);
        Assert.Empty(result["attachments"]!);
        Assert.Equal(1, Assert.Single(graph.BatchSizes));
    }

    [Fact]
    public async Task RejectsContentReturnedForAnotherAttachment()
    {
        var graph = new FakeGraph();
        graph.Pages.Enqueue(Page(Message("m1")));
        graph.Read = url => Ok(url.Contains('?') ? Page(FileItem("a")) : FileItem("b", content: "QQ=="));
        var error = await Assert.ThrowsAsync<MailException>(() => Run(graph));
        Assert.Equal("InvalidGraphResponse", error.Code);
    }

    [Fact]
    public async Task CountsSyntheticRequestsForOneHundredMessagesWithFiveFilesEach()
    {
        var graph = new FakeGraph();
        for (int page = 0; page < 4; page++)
        {
            var messages = Page(Enumerable.Range(page * 25, 25).Select(i => Message("m" + i)).ToArray());
            graph.Pages.Enqueue(page < 3 ? Next(messages, Messages, page.ToString()) : messages);
        }
        graph.Read = url => Ok(url.Contains('?')
            ? Page(Enumerable.Range(0, 5).Select(i => FileItem("a" + i)).ToArray())
            : FileItem(url.Split('/').Last(), content: "QQ=="));
        var body = await Run(graph, new JObject { ["batchSize"] = 20, ["maxMessages"] = 100, ["maxAttachments"] = 500 });
        Assert.Equal(100, body["messageIds"]!.Count());
        Assert.Equal(500, body["attachments"]!.Count());
        Assert.Equal(500, body["totalBytes"]);
        Assert.Equal(4, graph.Gets.Count);
        Assert.Equal(30, graph.BatchSizes.Count); // 5 metadata batches plus 25 content batches
        Assert.Equal(600, graph.BatchSizes.Sum());
    }

    private static Task<JObject> Run(FakeGraph graph, JObject? inputs = null) =>
        Retrieval.RunAsync(graph, Mailbox, inputs ?? new JObject(), CancellationToken.None);

    private static GraphResult Ok(JObject body) => new(200, body);
    private static JObject Page(params JObject[] items) => new() { ["value"] = new JArray(items) };

    private static JObject Next(JObject body, string path, string token = "a%2Bb")
    {
        body["@odata.nextLink"] = Base + path + "?$skiptoken=" + token;
        return body;
    }

    private static JObject Message(string id, string subject = "Report", string sender = "supplier@example.test") =>
        new()
        {
            ["id"] = id,
            ["subject"] = subject,
            ["from"] = new JObject { ["emailAddress"] = new JObject { ["address"] = sender } }
        };

    private static JObject FileItem(string id, string name = "report.csv", bool inline = false,
        int size = 1, string? content = null) => new()
    {
        ["@odata.type"] = "#microsoft.graph.fileAttachment",
        ["id"] = id, ["name"] = name, ["isInline"] = inline, ["size"] = size, ["contentBytes"] = content
    };

    private sealed class FakeGraph : IGraph
    {
        public Queue<JObject> Pages { get; } = new();
        public List<string> Gets { get; } = [];
        public List<int> BatchSizes { get; } = [];
        public Func<string, GraphResult> Read { get; set; } = _ => throw new InvalidOperationException();

        public Task<JObject> GetAsync(string url, CancellationToken ct)
        {
            Gets.Add(url);
            return Task.FromResult(Pages.Dequeue());
        }

        public Task<IReadOnlyList<GraphResult>> BatchAsync(IReadOnlyList<GraphRequest> requests, CancellationToken ct)
        {
            Assert.InRange(requests.Count, 1, 20);
            BatchSizes.Add(requests.Count);
            Assert.All(requests, r => Assert.Equal("GET", r.Method));
            return Task.FromResult<IReadOnlyList<GraphResult>>(requests.Select(r => Read(r.Url)).ToArray());
        }
    }
}
