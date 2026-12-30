using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Azure.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LogicMail.Extensions.Core;

// One client per invocation. The HTTP pool and managed identity credential live across runs.
internal sealed class GraphClient(HttpClient http, TokenCredential credential) : IGraph, IRawGraph
{
    private const string Endpoint = "https://graph.microsoft.com/v1.0";
    private const int MaxRetries = 2;
    private const int MaxResponseBytes = 16 * 1024 * 1024;

    public int HttpAttempts { get; private set; }
    public int OperationAttempts { get; private set; }

    public Task<JObject> GetAsync(string url, CancellationToken ct) =>
        SendAsync(ValidatePath(url, allowPageLink: true), null, ReadJsonAsync, ct);

    public Task<string> GetBase64Async(string url, int maxBytes, CancellationToken ct)
    {
        if (maxBytes is < 0 or > RetrievalLimits.MaxPayloadMB * RetrievalLimits.BytesPerMB || !url.EndsWith("/$value", StringComparison.Ordinal)
            || url.Contains('?'))
            throw InvalidResponse();

        return SendAsync(ValidatePath(url), null, ReadRawAsync, ct);

        async Task<string> ReadRawAsync(HttpContent content, CancellationToken token)
        {
            long? declared = content.Headers.ContentLength;
            if (declared > maxBytes)
                throw InvalidResponse();

            // HTTP Content-Length describes the raw file exactly when present.
            // Otherwise use the metadata reservation, plus a single overflow probe.
            using var stream = await content.ReadAsStreamAsync(token);
            var buffer = new byte[(int)(declared ?? maxBytes) + 1];
            int count = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false,
                cancellationToken: token);
            if (count > maxBytes || (declared.HasValue && count != declared.Value)) throw InvalidResponse();
            token.ThrowIfCancellationRequested();
            return Convert.ToBase64String(buffer, 0, count);
        }
    }

    private static string ValidatePath(string url, bool allowPageLink = false)
    {
        var userPath = url.StartsWith("/users/", StringComparison.OrdinalIgnoreCase);
        if (allowPageLink)
            userPath |= url.StartsWith("/users(", StringComparison.OrdinalIgnoreCase) ||
                        url.StartsWith("/users%28", StringComparison.OrdinalIgnoreCase);
        return userPath && !url.Contains('#') && !url.Contains('\\') && !url.Any(char.IsControl)
            ? url : throw InvalidResponse();
    }

    public async Task<IReadOnlyList<GraphResult>> BatchAsync(IReadOnlyList<GraphRequest> requests, CancellationToken ct)
    {
        var results = new List<GraphResult>(requests.Count);
        foreach (var page in requests.Chunk(20))
            results.AddRange(await SubmitAsync(page, ct));
        return results;
    }

    private static JObject Operation(GraphRequest request, int index)
    {
        var operation = new JObject
        {
            ["id"] = index.ToString(CultureInfo.InvariantCulture),
            ["method"] = request.Method,
            ["url"] = ValidatePath(request.Url)
        };
        if (request.Body != null)
        {
            operation["headers"] = new JObject { ["Content-Type"] = "application/json" };
            operation["body"] = request.Body;
        }
        return operation;
    }

    private async Task<GraphResult[]> SubmitAsync(GraphRequest[] page, CancellationToken ct)
    {
        var results = new GraphResult[page.Length];
        var pending = Enumerable.Range(0, page.Length).ToArray();
        for (int attempt = 0; ; attempt++)
        {
            var batch = new JObject { ["requests"] = new JArray(pending.Select(i => Operation(page[i], i))) };
            var retry = new List<int>();
            var delay = TimeSpan.Zero;
            try
            {
                var response = await SendAsync("/$batch", batch, ReadJsonAsync, ct);
                if (response["responses"] is not JArray replies || replies.Count != pending.Length)
                    throw InvalidResponse();

                var expected = pending.ToHashSet();
                foreach (var item in replies)
                {
                    if (item is not JObject reply || reply["id"]?.Type != JTokenType.String ||
                        !int.TryParse((string?)reply["id"], NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                        || !expected.Remove(index) || reply["status"]?.Type != JTokenType.Integer ||
                        !int.TryParse(reply["status"]!.ToString(), out int status) || status is < 100 or > 599)
                        throw InvalidResponse();

                    results[index] = new GraphResult(status, reply["body"] as JObject);
                    if (status == 429 && attempt < MaxRetries)
                    {
                        var headers = reply["headers"] as JObject;
                        var wait = RetryDelay(headers?.GetValue("Retry-After", StringComparison.OrdinalIgnoreCase)?.ToString(), attempt);
                        if (wait > delay) delay = wait;
                        retry.Add(index);
                    }
                }
            }
            catch (MailException e) when (e.Code == "GraphRequestFailed" && e.Status is 401 or 403 or 429)
            {
                // Graph rejected the entire envelope. A retry only contained the pending members.
                foreach (var index in pending) results[index] = new GraphResult(e.Status, null, BatchRejected: true);
                return results;
            }
            catch (MailException e) when (attempt > 0 && e.Code == "IdentityUnavailable")
            {
                // Token acquisition failed before sending the retry. Keep the original 429s.
                return results;
            }
            catch (Exception e) when (attempt > 0 && e is MailException or OperationCanceledException)
            {
                // A retry response was lost. Keep known outcomes from the original batch.
                foreach (var index in pending) results[index] = new GraphResult(0, null);
                return results;
            }

            if (retry.Count == 0) return results;
            try { await Task.Delay(delay, ct); }
            catch (OperationCanceledException) { return results; } // No retry submitted yet.
            pending = retry.ToArray();
        }
    }

    private static TimeSpan RetryDelay(string? value, int attempt)
    {
        if (RetryConditionHeaderValue.TryParse(value, out var retry))
        {
            var delay = retry.Delta ?? retry.Date!.Value - DateTimeOffset.UtcNow;
            // The overall action deadline will cancel before a long Retry-After expires.
            return TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, 0, 120));
        }
        return TimeSpan.FromSeconds(1 << attempt);
    }

    private async Task<T> SendAsync<T>(string url, JObject? batch,
        Func<HttpContent, CancellationToken, Task<T>> read, CancellationToken ct)
    {
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                var token = await credential.GetTokenAsync(
                    new TokenRequestContext(["https://graph.microsoft.com/.default"]), ct);
                using var request = new HttpRequestMessage(batch == null ? HttpMethod.Get : HttpMethod.Post, Endpoint + url);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
                if (batch != null)
                    request.Content = new StringContent(batch.ToString(Formatting.None), Encoding.UTF8, "application/json");

                HttpAttempts++;
                OperationAttempts += (batch?["requests"] as JArray)?.Count ?? 1;
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < MaxRetries)
                {
                    var delay = RetryDelay(response.Headers.RetryAfter?.ToString(), attempt);
                    response.Dispose();
                    try { await Task.Delay(delay, ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        // The deadline interrupted backoff, before any new request was sent.
                        throw new MailException("GraphRequestFailed", 429);
                    }
                    continue;
                }
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new MailException("GraphRequestFailed", (int)response.StatusCode is >= 400 and <= 599
                        ? (int)response.StatusCode : 502);

                return await read(response.Content, ct);
            }
        }
        catch (Azure.Identity.AuthenticationFailedException) { throw new MailException("IdentityUnavailable", 502); }
        catch (JsonException) { throw InvalidResponse(); }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            throw new MailException("GraphUnavailable", 502);
        }
    }

    private static async Task<JObject> ReadJsonAsync(HttpContent content, CancellationToken ct)
    {
        if (content.Headers.ContentLength > MaxResponseBytes)
            throw new MailException("ResponseTooLarge", 413);
        using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int count;
        while ((count = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + count > MaxResponseBytes)
                throw new MailException("ResponseTooLarge", 413);
            buffer.Write(chunk, 0, count);
        }

        buffer.Position = 0;
        using var reader = new JsonTextReader(new StreamReader(buffer))
        {
            DateParseHandling = DateParseHandling.None, MaxDepth = 32
        };
        var result = JObject.Load(reader, new JsonLoadSettings
        {
            DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error
        });
        if (reader.Read()) throw InvalidResponse();
        return result;
    }

    private static MailException InvalidResponse() => new("InvalidGraphResponse", 502);
}
