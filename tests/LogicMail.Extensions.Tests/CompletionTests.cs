using LogicMail.Extensions.Core;
using Newtonsoft.Json.Linq;
using Xunit;

namespace LogicMail.Extensions.Tests;

public sealed class CompletionTests
{
    private const string Mailbox = "ingest@example.com";

    [Fact]
    public async Task DeduplicatesExactIdsAndMovesOnlyMessagesMarkedSuccessfully()
    {
        var graph = new FakeGraph((batch, _) => batch switch
        {
            1 => [new(200, null), new(403, null), new(400, null), new(200, null)],
            2 => [new(201, new JObject { ["id"] = "newId" }), new(404, null)],
            _ => throw new InvalidOperationException()
        });
        var results = await Completion.RunAsync(graph, Mailbox, new JObject
        {
            ["markAsRead"] = true,
            ["destinationFolderId"] = "archive",
            ["messageIds"] = new JArray("AA+/=", "aa+/=", "AA+/=", "bb", "cc")
        }, default);

        Assert.Equal(2, graph.Batches.Count);
        Assert.All(graph.Batches[0], req =>
        {
            Assert.Equal("PATCH", req.Method);
            Assert.True(JToken.DeepEquals(new JObject { ["isRead"] = true }, req.Body));
        });
        Assert.Equal("/users/ingest%40example.com/messages/AA%2B%2F%3D", graph.Batches[0][0].Url);
        Assert.All(graph.Batches[1], req =>
        {
            Assert.Equal("POST", req.Method);
            Assert.True(JToken.DeepEquals(new JObject { ["destinationId"] = "archive" }, req.Body));
        });
        Assert.Equal(graph.Batches[0][0].Url + "/move", graph.Batches[1][0].Url);
        Assert.Equal(graph.Batches[0][3].Url + "/move", graph.Batches[1][1].Url);
        Assert.False((bool)results["allSucceeded"]!);
        Assert.Equal(1, (int)results["successful"]!);
        Assert.Equal(3, (int)results["failed"]!);
        var rows = (JArray)results["results"]!;
        Assert.Equal("newId", (string?)rows[0]["movedMessageId"]);
        Assert.Equal("aa+/=", (string?)rows[1]["messageId"]);
        Assert.Equal("Failed", (string?)rows[1]["markStatus"]);
        Assert.Equal("NotAttempted", (string?)rows[1]["moveStatus"]);
        Assert.Equal(400, (int)rows[2]["markHttpStatus"]!);
        Assert.Equal("Succeeded", (string?)rows[3]["markStatus"]);
        Assert.Equal("Failed", (string?)rows[3]["moveStatus"]);
        Assert.Equal(404, (int)rows[3]["moveHttpStatus"]!);
    }

    [Fact]
    public async Task ExhaustedThrottleStopsTheNextMoveBatchWithoutLosingSuccessfulRows()
    {
        var graph = new FakeGraph((_, requests) => requests.Select((_, i) => i == 0
            ? new GraphResult(429, null)
            : new GraphResult(201, new JObject { ["id"] = "moved" + i })).ToArray());
        var result = await Completion.RunAsync(graph, Mailbox, new JObject
        {
            ["destinationFolderId"] = "archive", ["messageIds"] = Ids(21)
        }, default);

        Assert.Single(graph.Batches);
        Assert.Equal(19, (int)result["successful"]!);
        Assert.Equal(2, (int)result["failed"]!);
        var rows = (JArray)result["results"]!;
        Assert.Equal(429, (int)rows[0]!["moveHttpStatus"]!);
        Assert.Equal("Failed", (string?)rows[0]!["moveStatus"]);
        Assert.Equal("moved19", (string?)rows[19]!["movedMessageId"]);
        Assert.Equal("NotAttempted", (string?)rows[20]!["moveStatus"]);
    }

    [Fact]
    public async Task TokenFailureBeforeSendingLeavesUnsentMessagesNotAttempted()
    {
        var graph = new FakeGraph((batch, requests) => batch == 1
            ? requests.Select(_ => new GraphResult(200, null)).ToArray()
            : throw new MailException("IdentityUnavailable", 502));
        var result = await Completion.RunAsync(graph, Mailbox, new JObject
        {
            ["messageIds"] = Ids(41), ["markAsRead"] = true
        }, default);

        Assert.Equal(2, graph.Batches.Count);
        Assert.Equal(20, (int)result["successful"]!);
        Assert.Equal(21, (int)result["failed"]!);
        Assert.All(result["results"]!.Skip(20), row =>
        {
            Assert.Equal("NotAttempted", (string?)row["markStatus"]);
            Assert.Null((int?)row["markHttpStatus"]);
        });
    }

    [Fact]
    public async Task LostMoveResponseDoesNotReplayTheRequestOrConcealEarlierOutcomes()
    {
        var graph = new FakeGraph((batch, requests) => batch switch
        {
            1 => requests.Select(_ => new GraphResult(201, new JObject { ["id"] = "moved" })).ToArray(),
            2 => throw new OperationCanceledException(),
            _ => throw new InvalidOperationException()
        });
        var results = await Completion.RunAsync(graph, Mailbox, new JObject
        {
            ["destinationFolderId"] = "archive",
            ["messageIds"] = Ids(41)
        }, default);

        Assert.Equal(2, graph.Batches.Count);
        Assert.All(graph.Batches, batch => Assert.Equal(20, batch.Count));
        Assert.Equal(20, (int)results["successful"]!);
        Assert.Equal(21, (int)results["failed"]!);
        var rows = (JArray)results["results"]!;
        Assert.Equal("NotRequested", (string?)rows[0]["markStatus"]);
        Assert.Equal("Succeeded", (string?)rows[19]["moveStatus"]);
        Assert.Equal("Unknown", (string?)rows[20]["moveStatus"]);
        Assert.Equal("NotAttempted", (string?)rows[40]["moveStatus"]);
    }

    [Fact]
    public async Task AmbiguousMovesAreNotReportedAsSuccessfulOrAutomaticallyRetried()
    {
        var graph = new FakeGraph((_, _) => [new(500, null), new(201, new JObject()), new(408, null)]);
        var result = await Completion.RunAsync(graph, Mailbox, new JObject
        {
            ["destinationFolderId"] = "archive",
            ["messageIds"] = Ids(3)
        }, default);
        Assert.Single(graph.Batches);
        Assert.All((JArray)result["results"]!, row => Assert.Equal("Unknown", (string?)row["moveStatus"]));
        Assert.Equal(3, (int)result["failed"]!);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(21, 2)]
    [InlineData(100, 5)]
    [InlineData(500, 25)]
    public async Task MarkOnlyRespectsBatchLimitIncludingEmptyInput(int count, int expectedBatches)
    {
        var graph = new FakeGraph((_, items) => items.Select(_ => new GraphResult(200, null)).ToArray());
        var results = await Completion.RunAsync(graph, Mailbox, new JObject
        {
            ["markAsRead"] = true,
            ["messageIds"] = Ids(count)
        }, default);
        Assert.True((bool)results["allSucceeded"]!);
        Assert.Equal(expectedBatches, graph.Batches.Count);
        Assert.Equal(count, (int)results["successful"]!);
        Assert.All((JArray)results["results"]!, row => Assert.Equal("NotRequested", (string?)row["moveStatus"]));
    }

    [Theory]
    [InlineData("{markAsRead:true}")]
    [InlineData("{messageIds:['1']}")]
    [InlineData("{messageIds:['1'],markAsRead:false}")]
    [InlineData("{messageIds:['1'],markAsRead:'true'}")]
    [InlineData("{messageIds:['1'],markAsRead:true,destinationFolderId:''}")]
    [InlineData("{messageIds:['1'],markAsRead:true,destinationFolderId:7}")]
    [InlineData("{messageIds:[['1','2']],markAsRead:true}")]
    [InlineData("{messageIds:['1','..'],markAsRead:true}")]
    [InlineData("{messageIds:['1',2],markAsRead:true}")]
    [InlineData("{messageIds:['1',null],markAsRead:true}")]
    public async Task RejectsInvalidInputsBeforeAnyWrites(string json)
    {
        var graph = new FakeGraph((_, _) => throw new InvalidOperationException());
        var error = await Assert.ThrowsAsync<MailException>(() =>
            Completion.RunAsync(graph, Mailbox, JObject.Parse(json), default));
        Assert.Equal("InvalidInput", error.Code);
        Assert.Empty(graph.Batches);
    }

    [Fact]
    public async Task RejectsMoreThan500IdsBeforeAnyWrites()
    {
        var graph = new FakeGraph((_, _) => throw new InvalidOperationException());
        await Assert.ThrowsAsync<MailException>(() => Completion.RunAsync(graph, Mailbox, new JObject
        {
            ["markAsRead"] = true,
            ["messageIds"] = Ids(501)
        }, default));
        Assert.Empty(graph.Batches);
    }

    private static JArray Ids(int count) => new(Enumerable.Range(0, count).Select(i => $"m{i}"));

    private sealed class FakeGraph(Func<int, IReadOnlyList<GraphRequest>, IReadOnlyList<GraphResult>> respond) : IGraph
    {
        internal List<IReadOnlyList<GraphRequest>> Batches { get; } = [];

        public Task<JObject> GetAsync(string url, CancellationToken ct) => throw new InvalidOperationException();

        public Task<IReadOnlyList<GraphResult>> BatchAsync(IReadOnlyList<GraphRequest> requests, CancellationToken ct)
        {
            Batches.Add(requests);
            return Task.FromResult(respond(Batches.Count, requests));
        }
    }
}
