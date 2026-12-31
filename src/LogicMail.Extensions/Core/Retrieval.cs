using System.Buffers.Text;
using Newtonsoft.Json.Linq;

namespace LogicMail.Extensions.Core;

internal static class Retrieval
{
    private sealed record File(string MessageId, string AttachmentId, string Name, string Url, int ReportedSize);

    // Keep small JSON batches comfortably below the response limit after Base64 expansion.
    private const int JsonBatchBytes = 2_000_000;

    private sealed class Selection(RetrievalLimits limits)
    {
        internal List<File> Files { get; } = [];
        internal JArray Deferred { get; } = new();
        private int reservedBytes;
        internal int DeferredCount { get; private set; }

        internal bool TryAdd(string messageId, List<File> candidates)
        {
            if (candidates.Count == 0) return true;
            // Graph's attachment size can include property storage. Reserve the
            // full estimate before downloading to keep each message together.
            long bytes = candidates.Sum(f => (long)f.ReportedSize);
            // Distinguish a message which needs a higher limit from one that can fit next time.
            string? reason = candidates.Count > limits.MaxAttachments ? "TooManyAttachments"
                : bytes > limits.MaxBytes ? "MessageTooLarge"
                : candidates.Count > limits.MaxAttachments - Files.Count ? "AttachmentLimit"
                : bytes > limits.MaxBytes - reservedBytes ? "ByteLimit"
                : null;
            if (reason == null)
            {
                Files.AddRange(candidates);
                reservedBytes += (int)bytes;
                return true;
            }

            DeferredCount += candidates.Count;
            Deferred.Add(new JObject
            {
                ["messageId"] = messageId, ["attachmentCount"] = candidates.Count,
                ["totalBytes"] = bytes, ["reason"] = reason
            });
            return false;
        }
    }

    internal static async Task<JObject> RunAsync(IGraph graph, string mailbox, JObject inputs, CancellationToken ct,
        int connectionMB = RetrievalLimits.MaxPayloadMB)
    {
        var folder = Text(inputs, "folderId", 1024, "inbox");
        if (!GraphId.IsValid(folder))
            throw new MailException("InvalidInput");

        bool unread = Flag(inputs, "unreadOnly");
        bool excludeInline = Flag(inputs, "excludeInline");
        bool allowOutOfOrder = Flag(inputs, "allowOutOfOrder", fallback: false);
        var extensions = Strings(inputs, "allowedExtensions", 64);
        // Check the original count because Strings deduplicates entries.
        if (inputs["allowedExtensions"] is JArray { Count: 1 } && extensions.Contains("*"))
            extensions.Clear();

        if (extensions.Any(s => s.Length < 2 || s[0] != '.' || s.IndexOfAny(['/', '\\', '*']) >= 0))
            throw new MailException("InvalidInput");

        var senders = Strings(inputs, "senders", 320);
        // Boundary spaces are part of the literal filter. Dropping them can select unrelated mail.
        var subject = Text(inputs, "subjectContains", 256, "", trim: false);
        var limits = RetrievalLimits.Parse(inputs, connectionMB);

        var user = "/users/" + Uri.EscapeDataString(mailbox);
        var messages = $"{user}/mailFolders/{Uri.EscapeDataString(folder)}/messages";

        var (ids, scanned, more) = await ScanAsync(graph, messages, unread, excludeInline, senders,
            subject, limits.PageSize, limits.MaxMessages, ct);
        var selected = await DiscoverAsync(graph, user, ids, excludeInline, extensions, limits, allowOutOfOrder, ct);
        var (output, totalBytes) = await DownloadAsync(graph, selected.Files, excludeInline, limits.BatchSize, ct);

        return new JObject
        {
            ["attachments"] = output,
            ["messageIds"] = new JArray(selected.Files.Select(f => f.MessageId).Distinct(StringComparer.Ordinal)),
            ["messagesScanned"] = scanned,
            ["scanLimitReached"] = more,
            ["capacityReached"] = selected.Deferred.Count > 0,
            ["hasMoreMessages"] = more || selected.Deferred.Count > 0,
            ["deferredMessages"] = selected.Deferred,
            ["attachmentsDeferred"] = selected.DeferredCount,
            ["totalBytes"] = totalBytes
        };
    }

    private static async Task<(List<string>, int, bool)> ScanAsync(
        IGraph graph, string messages, bool unread, bool excludeInline, HashSet<string> senders,
        string subject, int pageSize, int maxMessages, CancellationToken ct)
    {
        // Graph does not count inline-only messages in hasAttachments.
        var filters = new List<string>();
        if (excludeInline) filters.Add("hasAttachments eq true");
        if (unread) filters.Add("isRead eq false");
        var query = $"?$top={Math.Min(pageSize, maxMessages)}&$select=id,subject,from,receivedDateTime" +
                    "&$orderby=receivedDateTime%20asc";
        if (filters.Count > 0)
        {
            // Outlook requires the sort property to be the first filter. Bound the scan
            // to the start of this poll and preserve Graph's opaque continuation links.
            var asOf = DateTimeOffset.UtcNow.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            filters.Insert(0, "receivedDateTime le " + asOf);
            query += "&$filter=" + Uri.EscapeDataString(string.Join(" and ", filters));
        }

        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var visitedPages = new HashSet<string>(StringComparer.Ordinal);
        int scanned = 0;
        bool more = false;
        string? url = messages + query;
        for (int page = 0; url != null; page++)
        {
            // Empty pages can be valid. Refuse to request the same continuation twice.
            if (!visitedPages.Add(url))
                throw new MailException("InvalidGraphResponse", 502, "InvalidPageLink");
            if (page >= RetrievalLimits.MessageCeiling)
            {
                more = true;
                break;
            }
            var body = await graph.GetAsync(url, ct);
            foreach (var token in Page(body))
            {
                if (scanned == maxMessages)
                {
                    more = true;
                    break;
                }

                scanned++;
                if (token is not JObject message) throw InvalidResponse();
                var id = Id(message);
                if (!seen.Add(id)) continue;
                if (senders.Count > 0 &&
                    !senders.Contains((string?)message.SelectToken("from.emailAddress.address") ?? "")) continue;
                if (!string.IsNullOrEmpty(subject) &&
                    !((string?)message["subject"] ?? "").Contains(subject, StringComparison.OrdinalIgnoreCase)) continue;
                ids.Add(id);
            }

            url = Next(body, messages);
            if (scanned == maxMessages)
            {
                more |= url != null;
                break;
            }
        }

        return (ids, scanned, more);
    }

    private static async Task<Selection> DiscoverAsync(
        IGraph graph, string user, List<string> ids, bool excludeInline, HashSet<string> extensions,
        RetrievalLimits limits, bool allowOutOfOrder, CancellationToken ct)
    {
        // Discover all qualifying files before downloading any content. Never expose
        // completion IDs for only a subset of a message's eligible attachments.
        var selection = new Selection(limits);
        foreach (var group in ids.Chunk(limits.BatchSize))
        {
            var paths = group.Select(id => $"{user}/messages/{Uri.EscapeDataString(id)}/attachments").ToArray();
            var pages = await ReadBatch(graph, paths.Select(p => p + "?$select=id,name,size,isInline"), ct);
            for (int i = 0; i < group.Length; i++)
            {
                var body = pages[i];
                var candidates = new List<File>();
                var attachmentIds = new HashSet<string>(StringComparer.Ordinal);
                var continuations = new HashSet<string>(StringComparer.Ordinal);
                for (int page = 1; ; page++)
                {
                    foreach (var token in Page(body))
                    {
                        if (token is not JObject item) throw InvalidResponse();
                        var type = Required(item, "@odata.type");
                        if (type is "#microsoft.graph.itemAttachment" or "#microsoft.graph.referenceAttachment") continue;
                        if (type != "#microsoft.graph.fileAttachment") throw InvalidResponse();
                        if (excludeInline && IsInline(item)) continue;
                        var name = Required(item, "name");
                        if (extensions.Count > 0 &&
                            !extensions.Any(ext => name.EndsWith(ext, StringComparison.OrdinalIgnoreCase))) continue;

                        var id = Id(item);
                        if (!attachmentIds.Add(id)) throw InvalidResponse();
                        candidates.Add(new File(group[i], id, name, paths[i] + "/" + Uri.EscapeDataString(id),
                            ReportedSize(item["size"])));
                    }

                    var next = Next(body, paths[i]);
                    if (next == null) break;
                    // One attachment per page must still allow the full file limit.
                    if (!continuations.Add(next)) throw InvalidResponse();
                    if (page >= RetrievalLimits.FileCeiling) throw new MailException("LimitExceeded");
                    body = await graph.GetAsync(next, ct);
                }
                if (!selection.TryAdd(group[i], candidates) && !allowOutOfOrder) return selection;
            }
        }

        return selection;
    }

    private static async Task<(JArray Attachments, int TotalBytes)> DownloadAsync(
        IGraph graph, List<File> files, bool excludeInline, int batchSize, CancellationToken ct)
    {
        var output = new JArray();
        int totalBytes = 0;
        void Add(File file, string content)
        {
            // Count decoded bytes without allocating a second copy of the file.
            // No download can consume more than its share of the run budget.
            if (!Base64.IsValid(content, out int length) || length > file.ReportedSize ||
                content.Length != 4 * ((length + 2) / 3))
                throw InvalidResponse();

            totalBytes += length;
            output.Add(new JObject
            {
                ["messageId"] = file.MessageId, ["attachmentId"] = file.AttachmentId,
                ["fileName"] = file.Name, ["contentBytes"] = content, ["size"] = length
            });
        }

        int offset = 0;
        while (offset < files.Count)
        {
            var first = files[offset];
            if (first.ReportedSize > JsonBatchBytes)
            {
                // Do not buffer a large attachment inside a Graph JSON batch.
                if (graph is not IRawGraph raw) throw InvalidResponse();
                var content = await raw.GetBase64Async(first.Url + "/$value", first.ReportedSize, ct);
                Add(first, content);
                offset++;
                continue;
            }

            int start = offset, bytes = 0;
            while (offset < files.Count && offset - start < batchSize &&
                files[offset].ReportedSize <= JsonBatchBytes - bytes)
            {
                bytes += files[offset++].ReportedSize;
            }

            var group = files.GetRange(start, offset - start);
            var bodies = await ReadBatch(graph, group.Select(f => f.Url), ct);
            for (int i = 0; i < group.Count; i++)
            {
                var file = group[i];
                var body = bodies[i];
                if (Id(body) != file.AttachmentId || Required(body, "name") != file.Name ||
                    Required(body, "@odata.type") != "#microsoft.graph.fileAttachment" ||
                    (body["size"] is { } size && ReportedSize(size) != file.ReportedSize) ||
                    (excludeInline && IsInline(body)) || body["contentBytes"]?.Type != JTokenType.String)
                    throw InvalidResponse();

                Add(file, (string?)body["contentBytes"] ?? throw InvalidResponse());
            }
        }

        return (output, totalBytes);
    }

    private static async Task<JObject[]> ReadBatch(IGraph graph, IEnumerable<string> urls, CancellationToken ct)
    {
        var requests = urls.Select(url => new GraphRequest("GET", url)).ToArray();
        var results = await graph.BatchAsync(requests, ct);
        if (results.Count != requests.Length) throw InvalidResponse();
        // A successful batch envelope can contain a permission error or throttled read.
        var rejection = results.FirstOrDefault(r => r.Status is 401 or 403 or 429);
        if (rejection != null)
            throw new MailException(rejection.BatchRejected ? "GraphRequestFailed" : "GraphReadFailed", rejection.Status);
        if (results.Any(r => r.Status != 200)) throw new MailException("GraphReadFailed", 502);
        return results.Select(r => r.Body ?? throw InvalidResponse()).ToArray();
    }

    private static string? Next(JObject body, string collection)
    {
        if (body["@odata.nextLink"] == null) return null;
        if (body["@odata.nextLink"] is not JValue { Value: string link } ||
            link.Contains('\\') || link.Contains('#') || link.Any(char.IsControl) ||
            !Uri.TryCreate(link, UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || uri.Host != "graph.microsoft.com" || !uri.IsDefaultPort ||
            uri.UserInfo.Length > 0 || uri.Query.Length <= 1 ||
            !SameCollection(uri.AbsolutePath, collection))
            throw new MailException("InvalidGraphResponse", 502, "InvalidPageLink");

        // GraphClient supplies the validated origin and v1.0 prefix. Keep the page
        // path and opaque query together, including any encoded skip tokens.
        return uri.PathAndQuery["/v1.0".Length..];
    }

    // https://learn.microsoft.com/graph/api/resources/mailfolder#well-known-folder-names
    private static readonly HashSet<string> FolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "archive", "clutter", "conflicts", "conversationhistory", "deleteditems", "drafts",
        "inbox", "junkemail", "localfailures", "msgfolderroot", "outbox", "recoverableitemsdeletions",
        "scheduled", "searchfolders", "sentitems", "serverfailures", "syncissues"
    };

    private static bool SameCollection(string path, string collection)
    {
        // Both collections have two keyed resources: users/{mailbox}, then
        // mailFolders/{folder} or messages/{message}. Outlook can independently
        // change either key to OData syntax, e.g. mailFolders('Inbox').
        const string prefix = "/v1.0/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var expected = collection.Split('/');
        var parts = path[prefix.Length..].Split('/', 6);
        int index = 0;
        bool MatchKey(string resource, string escapedKey, StringComparison comparison)
        {
            if (index >= parts.Length) return false;
            var segment = Uri.UnescapeDataString(parts[index++]);
            var key = Uri.UnescapeDataString(escapedKey);
            if (segment.Equals(resource, StringComparison.OrdinalIgnoreCase))
                return index < parts.Length && Uri.UnescapeDataString(parts[index++]).Equals(key, comparison);

            return segment.StartsWith(resource + "('", StringComparison.OrdinalIgnoreCase) &&
                segment.EndsWith("')", StringComparison.Ordinal) &&
                segment.Length >= resource.Length + 4 &&
                segment[(resource.Length + 2)..^2].Equals(key.Replace("'", "''"), comparison);
        }

        // Split before decoding so an escaped slash inside an opaque ID stays
        // inside that ID. Only the mailbox and well-known folder names ignore case.
        return expected.Length == 6 &&
            MatchKey("users", expected[2], StringComparison.OrdinalIgnoreCase) &&
            MatchKey(expected[3], expected[4],
                expected[3] == "mailFolders" && FolderNames.Contains(expected[4])
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
            index == parts.Length - 1 && parts[index].Equals(expected[5], StringComparison.OrdinalIgnoreCase);
    }

    private static MailException InvalidResponse() => new("InvalidGraphResponse", 502);
    private static JArray Page(JObject body) => body["value"] as JArray ?? throw InvalidResponse();

    private static int ReportedSize(JToken? value) =>
        value?.Type == JTokenType.Integer && int.TryParse(value.ToString(), out int size) && size >= 0
            ? size : throw InvalidResponse();

    private static bool IsInline(JObject item) => item["isInline"]?.Type == JTokenType.Boolean
        ? (bool)item["isInline"]! : throw InvalidResponse();

    private static string Id(JObject item)
    {
        var id = Required(item, "id");
        if (!GraphId.IsValid(id)) throw InvalidResponse();
        return id;
    }

    private static string Required(JObject item, string key) =>
        item[key]?.Type == JTokenType.String && !string.IsNullOrWhiteSpace((string?)item[key])
            ? (string)item[key]! : throw InvalidResponse();

    private static bool Flag(JObject inputs, string key, bool fallback = true) => inputs[key]?.Type switch
    {
        null => fallback,
        JTokenType.Boolean => (bool)inputs[key]!,
        _ => throw new MailException("InvalidInput")
    };

    private static string Text(JObject inputs, string key, int max, string fallback, bool trim = true) =>
        inputs[key] == null ? fallback : Validate(inputs[key]!, max, trim);

    private static string Validate(JToken value, int max, bool trim = true)
    {
        if (value.Type != JTokenType.String || (string?)value is not { } text)
            throw new MailException("InvalidInput");
        if (trim) text = text.Trim();
        if (string.IsNullOrWhiteSpace(text) || text.Length > max || text.Any(char.IsControl))
            throw new MailException("InvalidInput");
        return text;
    }

    private static HashSet<string> Strings(JObject inputs, string key, int max)
    {
        if (inputs[key] == null) return new(StringComparer.OrdinalIgnoreCase);
        if (inputs[key] is not JArray { Count: <= 100 } array) throw new MailException("InvalidInput");
        return array.Select(x => Validate(x, max)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
