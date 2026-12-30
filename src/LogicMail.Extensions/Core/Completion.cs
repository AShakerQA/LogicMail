using Newtonsoft.Json.Linq;

namespace LogicMail.Extensions.Core;

internal static class Completion
{
    private const string Pending = "NotAttempted";
    private const string Skipped = "NotRequested";
    private const string Succeeded = "Succeeded";
    private const string Unknown = "Unknown";

    internal static async Task<JObject> RunAsync(IGraph graph, string mailbox, JObject inputs, CancellationToken ct)
    {
        var mark = inputs["markAsRead"];
        var folder = inputs["destinationFolderId"];
        if (inputs["messageIds"] is not JArray ids || ids.Count > RetrievalLimits.MessageCeiling ||
            ids.Any(id => !GraphId.IsValid(id)) ||
            mark is not null && mark.Type != JTokenType.Boolean ||
            folder is not null && !GraphId.IsValid(folder) ||
            (bool?)mark != true && folder is null)
        {
            throw new MailException("InvalidInput");
        }

        // Validate the entire collection before writing to the first message.
        var markRead = (bool?)mark == true;
        var destination = (string?)folder;
        var messages = ids.Select(id => (string)id!).Distinct(StringComparer.Ordinal)
            .Select(id => new JObject
            {
                ["messageId"] = id,
                ["markStatus"] = markRead ? Pending : Skipped,
                ["moveStatus"] = destination != null ? Pending : Skipped,
                ["markHttpStatus"] = null,
                ["moveHttpStatus"] = null,
                ["movedMessageId"] = null
            }).ToArray();

        var prefix = $"/users/{Uri.EscapeDataString(mailbox)}/messages/";
        foreach (var page in messages.Chunk(20))
        {
            if (markRead && !await SubmitAsync(graph, prefix, page, null, ct))
                break;

            // A move may change the ID. Only run it after the requested PATCH succeeded.
            if (destination != null)
            {
                var eligible = page.Where(m => Complete(m["markStatus"])).ToArray();
                if (eligible.Length > 0 && !await SubmitAsync(graph, prefix, eligible, destination, ct))
                    break;
            }
        }

        var successful = messages.Count(m => Complete(m["markStatus"]) && Complete(m["moveStatus"]));
        return new JObject
        {
            ["allSucceeded"] = successful == messages.Length,
            ["successful"] = successful,
            ["failed"] = messages.Length - successful,
            ["results"] = new JArray(messages)
        };
    }

    private static bool Complete(JToken? status) => (string?)status is Skipped or Succeeded;

    private static async Task<bool> SubmitAsync(
        IGraph graph, string prefix, JObject[] items, string? destination, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return false;

        var move = destination != null;
        var status = move ? "moveStatus" : "markStatus";
        var httpStatus = move ? "moveHttpStatus" : "markHttpStatus";
        var requests = items.Select(item =>
        {
            var path = prefix + Uri.EscapeDataString((string)item["messageId"]!);
            return move
                ? new GraphRequest("POST", path + "/move", new JObject { ["destinationId"] = destination })
                : new GraphRequest("PATCH", path, new JObject { ["isRead"] = true });
        }).ToArray();

        IReadOnlyList<GraphResult> replies;
        try
        {
            replies = await graph.BatchAsync(requests, ct);
        }
        catch (MailException e) when (e.Code == "IdentityUnavailable")
        {
            // No authenticated write was sent. Leave these and later rows as NotAttempted.
            return false;
        }
        catch (Exception e) when (e is MailException or OperationCanceledException or HttpRequestException)
        {
            // The server may already have applied mutations. Don't resubmit a lost response.
            foreach (var item in items)
                item[status] = Unknown;
            return false;
        }

        for (var i = 0; i < items.Length; i++)
        {
            var result = replies[i];
            var item = items[i];
            if (result.Status != 0) item[httpStatus] = result.Status;
            if (move && result.Status == 201 && GraphId.IsValid(result.Body?["id"]))
            {
                item["movedMessageId"] = (string?)result.Body!["id"];
                item[status] = Succeeded;
            }
            else if (!move && result.Status == 200)
            {
                item[status] = Succeeded;
            }
            else
            {
                item[status] = result.Status is >= 400 and < 500 and not 408 ? "Failed" : Unknown;
            }
        }
        // Preserve successful rows, but don't start a move or another batch after
        // exhausted throttling, an envelope rejection or a lost retry response.
        return !replies.Any(r => r.BatchRejected || r.Status is 429 or 0);
    }
}
