using System.Buffers.Text;
using Newtonsoft.Json.Linq;

namespace LogicMail.Extensions.Core;

internal static class Retrieval
{
    private sealed record File(string MessageId, string AttachmentId, string Name, string Url);

    internal static async Task<JObject> RunAsync(IGraph graph, string mailbox, JObject inputs, CancellationToken ct)
    {
        var folder = Text(inputs, "folderId", 1024, "inbox");
        if (!GraphId.IsValid(folder))
            throw new MailException("InvalidInput");

        bool unread = Flag(inputs, "unreadOnly");
        bool excludeInline = Flag(inputs, "excludeInline");
        var extensions = Strings(inputs, "allowedExtensions", 64);
        if (extensions.Any(s => s.Length < 2 || s[0] != '.' || s.IndexOfAny(['/', '\\']) >= 0))
            throw new MailException("InvalidInput");

        var senders = Strings(inputs, "senders", 320);
        var subject = Text(inputs, "subjectContains", 256, "");
        int pageSize = Limit(inputs, "pageSize", 25, 100);
        int maxMessages = Limit(inputs, "maxMessages", 25, 100);
        int maxAttachments = Limit(inputs, "maxAttachments", 50, 500);
        const int byteCeiling = 10 * 1024 * 1024;
        int maxBytes = Limit(inputs, "maxTotalBytes", byteCeiling, byteCeiling);
        int batchSize = Limit(inputs, "batchSize", 10, 20);

        var user = "/users/" + Uri.EscapeDataString(mailbox);
        var messages = $"{user}/mailFolders/{Uri.EscapeDataString(folder)}/messages";

        var (ids, scanned, more) = await ScanAsync(graph, messages, unread, excludeInline, senders,
            subject, pageSize, maxMessages, ct);
        var files = await DiscoverAsync(graph, user, ids, excludeInline, extensions, batchSize,
            maxAttachments, maxBytes, ct);
        var (output, totalBytes) = await DownloadAsync(graph, files, excludeInline, maxBytes, batchSize, ct);

        return new JObject
        {
            ["attachments"] = output,
            ["messageIds"] = new JArray(files.Select(f => f.MessageId).Distinct(StringComparer.Ordinal)),
            ["messagesScanned"] = scanned,
            ["hasMoreMessages"] = more,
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
        var query = $"?$top={Math.Min(pageSize, maxMessages)}&$select=id,subject,from";
        if (filters.Count > 0) query += "&$filter=" + Uri.EscapeDataString(string.Join(" and ", filters));

        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int scanned = 0;
        bool more = false;
        string? url = messages + query;
        for (int page = 0; url != null; page++)
        {
            if (page >= 100) throw new MailException("LimitExceeded");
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

    private static async Task<List<File>> DiscoverAsync(
        IGraph graph, string user, List<string> ids, bool excludeInline, HashSet<string> extensions,
        int batchSize, int maxAttachments, int maxBytes, CancellationToken ct)
    {
        // Discover all qualifying files before downloading any content. Never expose
        // completion IDs for only a subset of a message's eligible attachments.
        var files = new List<File>();
        long declaredBytes = 0;
        foreach (var group in ids.Chunk(batchSize))
        {
            var paths = group.Select(id => $"{user}/messages/{Uri.EscapeDataString(id)}/attachments").ToArray();
            var pages = await ReadBatch(graph, paths.Select(p => p + "?$select=id,name,size,isInline"), ct);
            for (int i = 0; i < group.Length; i++)
            {
                var body = pages[i];
                var attachmentIds = new HashSet<string>(StringComparer.Ordinal);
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
                        if (item["size"]?.Type != JTokenType.Integer ||
                            !int.TryParse(item["size"]!.ToString(), out int size) || size < 0) throw InvalidResponse();
                        declaredBytes += size;
                        if (files.Count == maxAttachments || declaredBytes > maxBytes)
                            throw new MailException("LimitExceeded");
                        files.Add(new File(group[i], id, name, paths[i] + "/" + Uri.EscapeDataString(id)));
                    }

                    var next = Next(body, paths[i]);
                    if (next == null) break;
                    if (page >= 20) throw new MailException("LimitExceeded");
                    body = await graph.GetAsync(next, ct);
                }
            }
        }

        return files;
    }

    private static async Task<(JArray, int)> DownloadAsync(
        IGraph graph, List<File> files, bool excludeInline, int maxBytes, int batchSize, CancellationToken ct)
    {
        var output = new JArray();
        int totalBytes = 0;
        foreach (var group in files.Chunk(batchSize))
        {
            var bodies = await ReadBatch(graph, group.Select(f => f.Url), ct);
            for (int i = 0; i < group.Length; i++)
            {
                var file = group[i];
                var body = bodies[i];
                if (Id(body) != file.AttachmentId || Required(body, "name") != file.Name ||
                    Required(body, "@odata.type") != "#microsoft.graph.fileAttachment" ||
                    (excludeInline && IsInline(body)) || body["contentBytes"]?.Type != JTokenType.String)
                    throw InvalidResponse();

                var content = (string?)body["contentBytes"] ?? throw InvalidResponse();
                if (content.Length > 4 * ((maxBytes - totalBytes + 2) / 3))
                    throw new MailException("LimitExceeded");
                // Validate and count bytes without allocating another copy of the payload.
                if (!Base64.IsValid(content, out int length)) throw InvalidResponse();
                totalBytes += length;
                if (totalBytes > maxBytes) throw new MailException("LimitExceeded");

                output.Add(new JObject
                {
                    ["messageId"] = file.MessageId,
                    ["attachmentId"] = file.AttachmentId,
                    ["fileName"] = file.Name,
                    ["contentBytes"] = content,
                    ["size"] = length
                });
            }
        }

        return (output, totalBytes);
    }

    private static async Task<JObject[]> ReadBatch(IGraph graph, IEnumerable<string> urls, CancellationToken ct)
    {
        var requests = urls.Select(url => new GraphRequest("GET", url)).ToArray();
        var results = await graph.BatchAsync(requests, ct);
        if (results.Count != requests.Length) throw InvalidResponse();
        if (results.Any(r => r.Status != 200)) throw new MailException("GraphReadFailed", 502);
        return results.Select(r => r.Body ?? throw InvalidResponse()).ToArray();
    }

    private static string? Next(JObject body, string collection)
    {
        if (body["@odata.nextLink"] == null) return null;
        var link = Required(body, "@odata.nextLink");
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || uri.Host != "graph.microsoft.com" || !uri.IsDefaultPort ||
            uri.UserInfo.Length > 0 || uri.Fragment.Length > 0 || uri.Query.Length == 0 ||
            !Uri.UnescapeDataString(uri.AbsolutePath).Equals(
                Uri.UnescapeDataString("/v1.0" + collection), StringComparison.OrdinalIgnoreCase))
            throw InvalidResponse();

        // Retain Graph's opaque paging query, but never accept a new request target.
        return collection + uri.Query;
    }

    private static MailException InvalidResponse() => new("InvalidGraphResponse", 502);
    private static JArray Page(JObject body) => body["value"] as JArray ?? throw InvalidResponse();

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

    private static bool Flag(JObject inputs, string key) => inputs[key]?.Type switch
    {
        null => true,
        JTokenType.Boolean => (bool)inputs[key]!,
        _ => throw new MailException("InvalidInput")
    };

    private static int Limit(JObject inputs, string key, int fallback, int ceiling)
    {
        if (inputs[key] == null) return fallback;
        if (inputs[key]!.Type != JTokenType.Integer || !int.TryParse(inputs[key]!.ToString(), out int n)
            || n < 1 || n > ceiling) throw new MailException("InvalidInput");
        return n;
    }

    private static string Text(JObject inputs, string key, int max, string fallback) =>
        inputs[key] == null ? fallback : Validate(inputs[key]!, max);

    private static string Validate(JToken value, int max)
    {
        if (value.Type != JTokenType.String || ((string?)value)?.Trim() is not { Length: > 0 } text
            || text.Length > max || text.Any(char.IsControl)) throw new MailException("InvalidInput");
        return text;
    }

    private static HashSet<string> Strings(JObject inputs, string key, int max)
    {
        if (inputs[key] == null) return new(StringComparer.OrdinalIgnoreCase);
        if (inputs[key] is not JArray { Count: <= 100 } array) throw new MailException("InvalidInput");
        return array.Select(x => Validate(x, max)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
