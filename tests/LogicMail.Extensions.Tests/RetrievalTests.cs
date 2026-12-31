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
            ["subjectContains"] = "report", ["maxTotalBytes"] = 1, ["maxAttachments"] = 1
        });

        var query = Uri.UnescapeDataString(Assert.Single(graph.Gets));
        Assert.Contains("$orderby=receivedDateTime asc", query);
        Assert.Contains("$filter=receivedDateTime ", query);
        Assert.Contains(" and hasAttachments eq true and isRead eq false", query);
        Assert.Contains("$top=25", query);
        Assert.Equal(4, result["messagesScanned"]);
        Assert.False((bool)result["hasMoreMessages"]!);
        Assert.False((bool)result["scanLimitReached"]!);
        Assert.False((bool)result["capacityReached"]!);
        Assert.Empty(result["deferredMessages"]!);
        Assert.Equal("m1", (string?)Assert.Single(result["messageIds"]!));
        Assert.Equal("QQ==", (string?)Assert.Single(result["attachments"]!)["contentBytes"]);
        Assert.Equal(1, result["totalBytes"]);
        Assert.Equal(new[] { 2, 1 }, graph.BatchSizes);
    }

    [Fact]
    public async Task SubjectFilterPreservesSpacesAtBothBoundaries()
    {
        var graph = new FakeGraph();
        graph.Pages.Enqueue(Page(Message("prefix", "ProInvoice 42"), Message("suffix", "New InvoiceSummary"),
            Message("match", "New INVOICE 42")));
        graph.Read = url => Ok(url.Contains('?') ? Page(FileItem("a")) : FileItem("a", content: "QQ=="));

        var body = await Run(graph, new JObject { ["subjectContains"] = " Invoice " });

        Assert.Equal(3, body["messagesScanned"]);
        Assert.Equal("match", (string?)Assert.Single(body["attachments"]!)["messageId"]);
        Assert.Equal("match", (string?)Assert.Single(body["messageIds"]!));
        Assert.Equal(new[] { 1, 1 }, graph.BatchSizes);
    }

    [Fact]
    public async Task SubjectLengthIncludesBoundarySpaces()
    {
        var graph = new FakeGraph();
        var filter = new string('x', 255) + " ";
        var error = await Assert.ThrowsAsync<MailException>(() =>
            Run(graph, new JObject { ["subjectContains"] = filter + " " }));
        Assert.Equal("InvalidInput", error.Code);
        Assert.Empty(graph.Gets);

        graph.Pages.Enqueue(Page());
        await Run(graph, new JObject { ["subjectContains"] = filter });
        Assert.Single(graph.Gets);
    }

    [Fact]
    public async Task RejectsAnEmptyMessagePageThatLinksToItselfBeforeRepeatingTheGet()
    {
        var graph = new FakeGraph();
        graph.Pages.Enqueue(Next(Page(), Messages, "same"));
        graph.Pages.Enqueue(Next(Page(), Messages, "same"));

        var error = await Assert.ThrowsAsync<MailException>(() => Run(graph));

        Assert.Equal("InvalidGraphResponse", error.Code);
        Assert.Equal("InvalidPageLink", error.Reason);
        Assert.Equal(2, graph.Gets.Count);
        Assert.Equal(Messages + "?$skiptoken=same", graph.Gets[1]);
        Assert.Empty(graph.BatchSizes);
    }

    [Fact]
    public async Task RejectsACycleAcrossMessagePagesEvenWhenTheyRepeatASourceMessage()
    {
        var graph = new FakeGraph();
        graph.Pages.Enqueue(Next(Page(Message("m1")), Messages, "a"));
        graph.Pages.Enqueue(Next(Page(Message("m2")), Messages, "b"));
        graph.Pages.Enqueue(Next(Page(Message("m1")), Messages, "a"));

        var error = await Assert.ThrowsAsync<MailException>(() => Run(graph));

        Assert.Equal("InvalidGraphResponse", error.Code);
        Assert.Equal("InvalidPageLink", error.Reason);
        Assert.Equal(3, graph.Gets.Count);
        Assert.Equal(Messages + "?$skiptoken=a", graph.Gets[1]);
        Assert.Equal(Messages + "?$skiptoken=b", graph.Gets[2]);
        Assert.Empty(graph.BatchSizes);
    }

    [Fact]
    public async Task FollowsDistinctMessagePageLinksAcrossAnEmptyIntermediatePage()
    {
        var graph = new FakeGraph();
        graph.Pages.Enqueue(Next(Page(Message("m1")), Messages, "a"));
        graph.Pages.Enqueue(Next(Page(), Messages, "b"));
        graph.Pages.Enqueue(Page(Message("m2")));
        graph.Read = url => Ok(url.Contains('?') ? Page(FileItem("a")) : FileItem("a", content: "QQ=="));

        var result = await Run(graph);

        Assert.Equal(3, graph.Gets.Count);
        Assert.Equal(2, result["messagesScanned"]);
        Assert.Equal(new[] { "m1", "m2" }, result["messageIds"]!.Values<string>());
        Assert.False((bool)result["scanLimitReached"]!);
        Assert.False((bool)result["hasMoreMessages"]!);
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
        Assert.Contains("$orderby=receivedDateTime asc", Uri.UnescapeDataString(graph.Gets[0]));
        Assert.True((bool)result["hasMoreMessages"]!);
        Assert.True((bool)result["scanLimitReached"]!);
        Assert.False((bool)result["capacityReached"]!);
        Assert.Empty(result["deferredMessages"]!); // Unseen mail is not counted as known deferred work.
        Assert.Equal("m1", (string?)Assert.Single(result["messageIds"]!));
    }

    [Fact]
    public async Task AcceptsWellKnownFolderAliasesRegardlessOfCase()
    {
        var graph = new FakeGraph();
        graph.Pages.Enqueue(Next(Page(), Root + "/mailFolders('SentItems')/messages"));
        graph.Pages.Enqueue(Page());
        await Run(graph, new JObject { ["folderId"] = "sentitems" });
        Assert.Equal(2, graph.Gets.Count);
    }

    [Fact]
    public async Task AcceptsQuotedKeysForTheSameFolderAndAttachmentCollection()
    {
        const string folder = "/users%28%27finance%40example.test%27%29/mailFolders('f%2F1')/messages";
        const string files = Root + "/messages('A%2BB%2FC%3D')/attachments";
        var graph = new FakeGraph();
        graph.Pages.Enqueue(Next(Page(), folder));
        graph.Pages.Enqueue(Page(Message("A+B/C=")));
        graph.Pages.Enqueue(Page(FileItem("a")));
        graph.Read = url => Ok(url.Contains('?') ? Next(Page(), files) : FileItem("a", content: "YQ=="));
        var result = await Run(graph, new JObject { ["folderId"] = "f/1" });
        Assert.Equal(folder + "?$skiptoken=a%2Bb", graph.Gets[1]);
        Assert.Equal(files + "?$skiptoken=a%2Bb", graph.Gets[2]);
        Assert.Equal("A+B/C=", (string?)Assert.Single(result["messageIds"]!));
    }

    [Theory]
    [InlineData("https://attacker.example/v1.0" + Messages)]
    [InlineData("https://graph.microsoft.com@attacker.example/v1.0" + Messages)]
    [InlineData("http://graph.microsoft.com/v1.0" + Messages)]
    [InlineData(Base + "/users/different/mailFolders/inbox/messages")]
    [InlineData(Base + Messages + "/attachments")]
    [InlineData("https://graph.microsoft.com:8443/v1.0" + Messages)]
    [InlineData("https://user@graph.microsoft.com/v1.0" + Messages)]
    [InlineData("https://graph.microsoft.com/beta" + Messages)]
    [InlineData(Base + "/users('finance%40example.test')/mailFolders('archive')/messages")]
    [InlineData(Base + "/users('finance%40example.test')/mailFolders('inbox')/messages/extra")]
    [InlineData(Base + "/users('finance%40example.test')/mailFolders('inbox')/messages#fragment")]
    [InlineData(Base + "/users('finance%40example.test')/mailFolders('inbox)/messages")]
    [InlineData(Base + Root + "/mailFolders('inbox%2Fmessages')/messages")]
    public async Task RejectsOtherPagingTargets(string target)
    {
        var graph = new FakeGraph();
        graph.Pages.Enqueue(new JObject { ["value"] = new JArray(), ["@odata.nextLink"] = target + "?$skip=1" });
        var error = await Assert.ThrowsAsync<MailException>(() => Run(graph));
        Assert.Equal("InvalidGraphResponse", error.Code);
        Assert.Equal("InvalidPageLink", error.Reason);
        Assert.Single(graph.Gets);
    }

    [Fact]
    public async Task RejectsQuotedAttachmentLinkWithDifferentCaseSensitiveMessageId()
    {
        var graph = new FakeGraph();
        graph.Pages.Enqueue(Page(Message("XyZ")));
        graph.Read = _ => Ok(Next(Page(), Root + "/messages('xyz')/attachments"));
        var error = await Assert.ThrowsAsync<MailException>(() => Run(graph));
        Assert.Equal("InvalidPageLink", error.Reason);
        Assert.Single(graph.Gets);
    }

    [Theory]
    [InlineData("{pageSize:0}")]
    [InlineData("{pageSize:101}")]
    [InlineData("{maxMessages:501}")]
    [InlineData("{maxAttachments:0}")]
    [InlineData("{maxAttachments:501}")]
    [InlineData("{batchSize:21}")]
    [InlineData("{maxTotalBytes:50000001}")]
    [InlineData("{maxTotalBytes:0}")]
    [InlineData("{maxTotalSizeMB:51}")]
    [InlineData("{maxTotalSizeMB:0}")]
    [InlineData("{maxTotalSizeMB:1,maxTotalBytes:1000000}")]
    [InlineData("{folderId:'..'}")]
    [InlineData("{unreadOnly:'true'}")]
    [InlineData("{allowOutOfOrder:'false'}")]
    [InlineData("{allowedExtensions:['csv']}")]
    [InlineData("{allowedExtensions:['*','.csv']}")]
    [InlineData("{allowedExtensions:['.csv','*']}")]
    [InlineData("{allowedExtensions:['*','*']}")]
    [InlineData("{allowedExtensions:['*.csv']}")]
    [InlineData("{allowedExtensions:['.*']}")]
    [InlineData("{allowedExtensions:['.c*']}")]
    [InlineData("{allowedExtensions:[null]}")]
    [InlineData("{allowedExtensions:['.csv',null]}")]
    [InlineData("{allowedExtensions:['*',null]}")]
    [InlineData("{subjectContains:'   '}")]
    [InlineData("{subjectContains:'Invoice\\n'}")]
    [InlineData("{senders:[null]}")]
    public async Task InvalidOptionsFailBeforeReading(string input)
    {
        var graph = new FakeGraph();
        var error = await Assert.ThrowsAsync<MailException>(() => Run(graph, JObject.Parse(input)));
        Assert.Equal("InvalidInput", error.Code);
        Assert.Empty(graph.Gets);
    }

    [Theory]
    [InlineData("{maxTotalSizeMB:3}")]
    [InlineData("{maxTotalBytes:2000001}")]
    public async Task NeitherSizeOptionCanExceedTheConnectionLimit(string input)
    {
        var graph = new FakeGraph();
        var error = await Assert.ThrowsAsync<MailException>(() =>
            Retrieval.RunAsync(graph, Mailbox, JObject.Parse(input), default, connectionMB: 2));
        Assert.Equal("InvalidInput", error.Code);
        Assert.Empty(graph.Gets);
    }

    [Theory]
    [InlineData(168, 168, "MTIzNDU2Nzg5", 9)]
    [InlineData(168, 168, "", 0)]
    [InlineData(2, 2, "QQ==", 1)]
    public async Task UsesDecodedSizeWhenMetadataIncludesOverhead(int reported, int limit, string content, int actual)
    {
        var graph = new FakeGraph();
        graph.Pages.Enqueue(Page(Message("m1")));
        graph.Read = url => url.Contains('?') ? Ok(Page(FileItem("a", size: reported))) :
            Ok(FileItem("a", size: reported, content: content));
        var body = await Run(graph, new JObject { ["maxTotalBytes"] = limit });
        var file = Assert.Single(body["attachments"]!);
        Assert.Equal(actual, file["size"]);
        Assert.Equal(content, (string?)file["contentBytes"]);
        Assert.Equal(actual, body["totalBytes"]);
        Assert.Equal("m1", (string?)Assert.Single(body["messageIds"]!));
        Assert.Empty(body["deferredMessages"]!);
    }

    [Theory]
    [InlineData(2, 8, "QQ==", 200, "InvalidGraphResponse")]
    [InlineData(1, 1, "QUE=", 200, "InvalidGraphResponse")]
    [InlineData(1, 8, "QUE=", 200, "InvalidGraphResponse")]
    [InlineData(1, 8, "QQ==    ", 200, "InvalidGraphResponse")]
    [InlineData(1, 8, "bad", 200, "InvalidGraphResponse")]
    [InlineData(1, 8, null, 200, "InvalidGraphResponse")]
    [InlineData(1, 8, null, 404, "GraphReadFailed")]
    public async Task AbortOnChangedOrIncompleteDownloads(int declared, int max, string? content, int status, string code)
    {
        var graph = new FakeGraph();
        graph.Pages.Enqueue(Page(Message("m1")));
        graph.Read = url => url.Contains('?') ? Ok(Page(FileItem("a", size: declared))) :
            new GraphResult(status, FileItem("a", content: content));
        var error = await Assert.ThrowsAsync<MailException>(() => Run(graph, new JObject { ["maxTotalBytes"] = max }));
        Assert.Equal(code, error.Code);
    }

    [Theory]
    [InlineData("maxAttachments", "TooManyAttachments")]
    [InlineData("maxTotalBytes", "MessageTooLarge")]
    public async Task OversizedMessageAloneSucceedsWithoutDownloadingOrAcknowledgingAnyFiles(string limit, string reason)
    {
        var graph = new FakeGraph();
        graph.Pages.Enqueue(Page(Message("m1")));
        graph.Read = _ => Ok(Page(FileItem("a"), FileItem("b")));
        var body = await Run(graph, new JObject { [limit] = 1 });
        Assert.Empty(body["attachments"]!);
        Assert.Empty(body["messageIds"]!);
        Assert.Equal(0, body["totalBytes"]);
        Assert.Equal(2, body["attachmentsDeferred"]);
        Assert.True((bool)body["hasMoreMessages"]!);
        Assert.False((bool)body["scanLimitReached"]!);
        Assert.True((bool)body["capacityReached"]!);
        var deferred = Assert.Single(body["deferredMessages"]!);
        Assert.Equal("m1", (string?)deferred["messageId"]);
        Assert.Equal(reason, (string?)deferred["reason"]);
        Assert.Single(graph.BatchSizes);
    }

    [Theory]
    [InlineData("maxAttachments", "AttachmentLimit", null)]
    [InlineData("maxTotalBytes", "ByteLimit", null)]
    [InlineData("maxTotalBytes", "ByteLimit", false)]
    [InlineData("maxAttachments", "AttachmentLimit", true)]
    [InlineData("maxTotalBytes", "ByteLimit", true)]
    public async Task OnlyExplicitOptInLetsLaterMailPassAWholeDeferredMessageAcrossMetadataPages(
        string limit, string reason, bool? allowOutOfOrder)
    {
        var graph = new FakeGraph();
        graph.Pages.Enqueue(Next(Page(Message("first"), Message("middle")), Messages));
        graph.Pages.Enqueue(Page(Message("last")));
        graph.Pages.Enqueue(Page(FileItem("b2")));
        var middle = Root + "/messages/middle/attachments";
        graph.Read = url =>
        {
            if (url.StartsWith(middle + "?", StringComparison.Ordinal))
                return Ok(Next(Page(FileItem("b1")), middle));
            Assert.DoesNotContain("/middle/", url); // Neither b1 nor b2 may be downloaded.
            if (allowOutOfOrder != true && !url.Contains('?')) Assert.DoesNotContain("/last/", url);
            return Ok(url.Contains('?') ? Page(FileItem("x")) : FileItem("x", content: "QQ=="));
        };
        var options = new JObject { [limit] = 2, ["pageSize"] = 2 };
        if (allowOutOfOrder.HasValue) options["allowOutOfOrder"] = allowOutOfOrder.Value;
        var body = await Run(graph, options);

        var expected = allowOutOfOrder == true ? new[] { "first", "last" } : new[] { "first" };
        Assert.Equal(expected, body["messageIds"]!.Values<string>());
        Assert.Equal(expected, body["attachments"]!.Select(a => (string?)a["messageId"]));
        Assert.Equal(expected.Length, body["totalBytes"]);
        Assert.Equal(2, body["attachmentsDeferred"]);
        var deferred = Assert.Single(body["deferredMessages"]!);
        Assert.Equal("middle", (string?)deferred["messageId"]);
        Assert.Equal(2, deferred["attachmentCount"]);
        Assert.Equal(2, deferred["totalBytes"]);
        Assert.Equal(reason, (string?)deferred["reason"]);
        Assert.True((bool)body["hasMoreMessages"]!);
        Assert.True((bool)body["capacityReached"]!);
    }

    [Theory]
    [InlineData("maxAttachments", "TooManyAttachments")]
    [InlineData("maxTotalBytes", "MessageTooLarge")]
    public async Task DefaultOrderStopsBeforeTheNextBatchWhenTheOldestMessageCannotFit(string limit, string reason)
    {
        var graph = new FakeGraph();
        graph.Pages.Enqueue(Page(Message("oldest"), Message("newest")));
        graph.Read = url =>
        {
            Assert.Contains("/oldest/attachments?", url);
            return Ok(Page(FileItem("a"), FileItem("b")));
        };
        var result = await Run(graph, new JObject { [limit] = 1, ["batchSize"] = 1 });
        Assert.Empty(result["messageIds"]!);
        Assert.Empty(result["attachments"]!);
        Assert.True((bool)result["hasMoreMessages"]!);
        var deferred = Assert.Single(result["deferredMessages"]!);
        Assert.Equal("oldest", (string?)deferred["messageId"]);
        Assert.Equal(reason, (string?)deferred["reason"]);
        Assert.Equal(2, result["attachmentsDeferred"]);
    }

    [Fact]
    public async Task DefaultSizeLimitAllowsFiftyDecimalMegabytesOnAFreshPage()
    {
        var graph = new FakeGraph();
        graph.Pages.Enqueue(Page(Message("first"), Message("second")));
        graph.Read = url =>
        {
            if (url.Contains("/second/")) return Ok(Page(FileItem("b", size: 50_000_000)));
            return Ok(url.Contains('?') ? Page(FileItem("a")) : FileItem("a", content: "QQ=="));
        };
        var result = await Run(graph);
        Assert.Equal("first", (string?)Assert.Single(result["messageIds"]!));
        Assert.Equal("ByteLimit", (string?)Assert.Single(result["deferredMessages"]!)["reason"]);
    }

    [Theory]
    [InlineData("{maxTotalSizeMB:1}", 1_000_001, 50)]
    [InlineData("{}", 2_000_001, 2)]
    [InlineData("{}", 50_000_001, 50)]
    [InlineData("{maxTotalSizeMB:50,maxMessages:500}", 50_000_001, 50)]
    [InlineData("{maxTotalBytes:50000000}", 50_000_001, 50)]
    public async Task OptInLetsLaterMailPassAnOversizedMessage(string options, int size, int connectionMB)
    {
        var graph = new FakeGraph();
        graph.Pages.Enqueue(Page(Message("large"), Message("small")));
        graph.Read = url =>
        {
            if (url.Contains("/large/"))
            {
                Assert.Contains("$select", url);
                return Ok(Page(FileItem("a", size: size)));
            }
            return Ok(url.Contains('?') ? Page(FileItem("b")) : FileItem("b", content: "YQ=="));
        };
        var inputs = JObject.Parse(options);
        inputs["allowOutOfOrder"] = true;
        var result = await Retrieval.RunAsync(graph, Mailbox, inputs, default, connectionMB);
        Assert.Equal("small", (string?)Assert.Single(result["messageIds"]!));
        Assert.Equal(1, result["totalBytes"]);
        Assert.Equal("MessageTooLarge", (string?)Assert.Single(result["deferredMessages"]!)["reason"]);
    }

    [Fact]
    public async Task SmallPagesCanExceedOneHundredRequestsWithoutLosingTheLastMatch()
    {
        var graph = new FakeGraph();
        for (int i = 0; i < 100; i++)
            graph.Pages.Enqueue(Next(Page(Message($"m{i}", "Ignore")), Messages, i.ToString()));
        graph.Pages.Enqueue(Page(Message("last")));
        graph.Read = url => Ok(url.Contains('?') ? Page(FileItem("a")) : FileItem("a", content: "QQ=="));

        var body = await Run(graph, new JObject
        {
            ["pageSize"] = 1, ["maxMessages"] = 101, ["subjectContains"] = "Report"
        });
        Assert.Equal(101, body["messagesScanned"]);
        Assert.Equal("last", (string?)Assert.Single(body["messageIds"]!));
        Assert.False((bool)body["hasMoreMessages"]!);
    }

    [Fact]
    public async Task OneAttachmentPerMetadataPageCanFillAnEntireMessage()
    {
        const int count = 500;
        var graph = new FakeGraph();
        graph.Pages.Enqueue(Page(Message("one")));
        var path = Root + "/messages/one/attachments";
        graph.Read = url => Ok(url.Contains('?')
            ? Next(Page(FileItem("a0")), path, "1")
            : FileItem(url.Split('/').Last(), content: "QQ=="));
        for (int i = 1; i < count; i++)
        {
            var page = Page(FileItem($"a{i}"));
            graph.Pages.Enqueue(i == count - 1 ? page : Next(page, path, (i + 1).ToString()));
        }
        var result = await Run(graph, new JObject { ["maxAttachments"] = count });
        Assert.Equal("one", (string?)Assert.Single(result["messageIds"]!));
        Assert.Equal(count, result["attachments"]!.Count());
        Assert.False((bool)result["capacityReached"]!);
    }

    [Fact]
    public async Task RepeatedAttachmentPageNeverProducesAPartialCompletionId()
    {
        var graph = new FakeGraph();
        graph.Pages.Enqueue(Page(Message("one")));
        var path = Root + "/messages/one/attachments";
        graph.Read = url => Ok(Next(Page(FileItem("first")), path));
        graph.Pages.Enqueue(Next(Page(), path));
        var error = await Assert.ThrowsAsync<MailException>(() => Run(graph));
        Assert.Equal("InvalidGraphResponse", error.Code);
        Assert.Single(graph.BatchSizes);
        Assert.Equal(2, graph.Gets.Count);
    }

    [Fact]
    public async Task TwoFilesFromOneEmailProduceOneCompletionIdAndLeaveTheDeferredEmailAlone()
    {
        var marked = new List<string>();
        var graph = new FakeGraph
        {
            Read = url => url.Contains('?')
                ? Ok(url.Contains("/first/") ? Page(FileItem("a"), FileItem("b")) : Page(FileItem("c")))
                : Ok(FileItem(url.Split('/').Last(), content: "QQ==")),
            MarkRead = marked.Add
        };
        graph.Pages.Enqueue(Page(Message("first"), Message("later")));
        var result = await Run(graph, new JObject { ["maxAttachments"] = 2 });
        Assert.Equal(new[] { "a", "b" }, result["attachments"]!.Select(file => (string?)file["attachmentId"]));
        Assert.Equal("first", (string?)Assert.Single(result["messageIds"]!));
        Assert.Equal("later", (string?)Assert.Single(result["deferredMessages"]!)["messageId"]);
        Assert.Empty(marked);

        await Completion.RunAsync(graph, Mailbox, new JObject
        {
            ["messageIds"] = result["messageIds"], ["markAsRead"] = true
        }, default);
        Assert.Equal("first", Assert.Single(marked));
    }

    [Fact]
    public async Task FailedUploadsRemainEligibleAndSuccessfulRecurrencesDrainTenUnreadMessages()
    {
        var unread = Enumerable.Range(0, 10).Select(n => $"m{n}").ToList();
        var graph = new FakeGraph
        {
            Read = url => Ok(url.Contains('?') ? Page(FileItem("a")) : FileItem("a", content: "QQ==")),
            MarkRead = id => Assert.True(unread.Remove(id))
        };
        var options = new JObject { ["maxTotalBytes"] = 3 };
        async Task<JObject> Poll()
        {
            graph.Pages.Enqueue(Page(unread.Select(id => Message(id)).ToArray()));
            var result = await Run(graph, options);
            Assert.Contains("isRead eq false", Uri.UnescapeDataString(graph.Gets.Last()));
            return result;
        }

        var failedUpload = await Poll(); // The destination failed. Do not call completion.
        Assert.Equal(unread.Take(3), failedUpload["messageIds"]!.Values<string>());
        foreach (int count in new[] { 3, 3, 3, 1 })
        {
            var result = await Poll();
            var selected = result["messageIds"]!;
            Assert.Equal(count, result["attachments"]!.Count());
            Assert.Equal(unread.Take(count), selected.Values<string>());
            Assert.Equal(unread.Count > count ? 1 : 0, (int)result["attachmentsDeferred"]!);
            Assert.Equal(unread.Skip(count).Take(1), result["deferredMessages"]!.Select(m => (string?)m["messageId"]));
            Assert.Equal(unread.Count > count, (bool)result["hasMoreMessages"]!);
            var completed = await Completion.RunAsync(graph, Mailbox, new JObject
            {
                ["messageIds"] = selected, ["markAsRead"] = true
            }, default);
            Assert.True((bool)completed["allSucceeded"]!);
        }
        Assert.Empty(unread);
        Assert.Empty((await Poll())["attachments"]!);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{allowedExtensions:[]}")]
    [InlineData("{allowedExtensions:['*']}")]
    [InlineData("{allowedExtensions:[' * ']}")]
    public async Task UnrestrictedExtensionsIncludeExtensionlessFilesAndStillSkipInline(string input)
    {
        var graph = new FakeGraph();
        graph.Pages.Enqueue(Page(Message("m1")));
        graph.Read = url => url.Contains('?')
            ? Ok(Page(FileItem("a", name: "README"), FileItem("b", name: "report.pdf"), FileItem("c", inline: true)))
            : url.EndsWith("/a", StringComparison.Ordinal)
                ? Ok(FileItem("a", name: "README", content: "QQ=="))
                : Ok(FileItem("b", name: "report.pdf", content: "Qg=="));

        var result = await Run(graph, JObject.Parse(input));
        Assert.Equal(2, result["attachments"]!.Count());
        Assert.Equal("m1", (string?)Assert.Single(result["messageIds"]!));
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
        public Action<string>? MarkRead { get; init; }

        public Task<JObject> GetAsync(string url, CancellationToken ct)
        {
            Gets.Add(url);
            return Task.FromResult(Pages.Dequeue());
        }

        public Task<IReadOnlyList<GraphResult>> BatchAsync(IReadOnlyList<GraphRequest> requests, CancellationToken ct)
        {
            Assert.InRange(requests.Count, 1, 20);
            BatchSizes.Add(requests.Count);
            if (MarkRead != null && requests[0].Method == "PATCH")
            {
                foreach (var request in requests)
                {
                    Assert.Equal("PATCH", request.Method);
                    Assert.True((bool)request.Body!["isRead"]!);
                    MarkRead(request.Url.Split('/').Last());
                }
                return Task.FromResult<IReadOnlyList<GraphResult>>(requests.Select(_ => Ok(new JObject())).ToArray());
            }
            Assert.All(requests, r => Assert.Equal("GET", r.Method));
            return Task.FromResult<IReadOnlyList<GraphResult>>(requests.Select(r => Read(r.Url)).ToArray());
        }
    }
}
