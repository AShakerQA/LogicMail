using Newtonsoft.Json.Linq;

namespace LogicMail.Extensions.Core;

internal sealed record GraphRequest(string Method, string Url, JObject? Body = null);
internal sealed record GraphResult(int Status, JObject? Body, bool BatchRejected = false);

internal interface IGraph
{
    // Paths are relative to Graph v1.0. Validated page links can use users('key').
    Task<JObject> GetAsync(string url, CancellationToken ct);
    Task<IReadOnlyList<GraphResult>> BatchAsync(IReadOnlyList<GraphRequest> requests, CancellationToken ct);
}

internal interface IRawGraph
{
    Task<string> GetBase64Async(string url, int maxBytes, CancellationToken ct);
}

internal sealed class MailException(string code, int status = 400, string? reason = null) : Exception(code)
{
    public string Code => Message;
    public int Status => status;
    public string? Reason => reason;
}

internal static class GraphId
{
    internal static bool IsValid(JToken? id) =>
        id?.Type == JTokenType.String && (string?)id is { Length: > 0 and <= 1024 } value &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '+' or '/' or '=');
}
