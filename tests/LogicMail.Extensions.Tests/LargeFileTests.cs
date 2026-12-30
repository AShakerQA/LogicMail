using System.Net;
using Azure.Core;
using LogicMail.Extensions.Core;
using Xunit;

namespace LogicMail.Extensions.Tests;

public sealed class LargeFileTests
{
    private const string Path = "/users/demo%40example.test/messages/m1/attachments/a1/$value";

    [Fact]
    public async Task DownloadsFileLargerThanJsonGuardAndCountsThrottledAttempt()
    {
        var payload = new byte[17 * 1024 * 1024];
        payload[0] = 1;
        payload[^1] = 255;
        int calls = 0;
        using var http = new HttpClient(new Handler(() =>
        {
            if (++calls == 1)
            {
                var retry = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                retry.Headers.RetryAfter = new(TimeSpan.Zero);
                return retry;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        }));
        var client = new GraphClient(http, new Credential());
        string content = await client.GetBase64Async(Path, payload.Length, default);
        Assert.True(Convert.FromBase64String(content).AsSpan().SequenceEqual(payload));
        Assert.Equal(2, client.HttpAttempts);
        Assert.Equal(2, client.OperationAttempts);
    }

    [Theory]
    [InlineData(3, 4, 3)]       // Truncated even though the header fits the reservation.
    [InlineData(6, 6, 0)]       // Declared length above the reservation.
    [InlineData(9, 3, 4)]       // One overflow probe beyond the smaller header.
    [InlineData(50, -1, 6)]     // Missing Content-Length, one overflow probe only.
    [InlineData(50, 5, 6)]      // More data than Content-Length.
    [InlineData(4, 5, 4)]       // Less data than Content-Length.
    public async Task RejectsMismatchesBeforeReturningAnyBytes(int actual, int header, int bytesRead)
    {
        using var stream = new Chunked(new byte[actual]);
        using var http = new HttpClient(new Handler(() =>
        {
            var content = new StreamContent(stream);
            if (header >= 0) content.Headers.ContentLength = header;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }));
        var client = new GraphClient(http, new Credential());
        var error = await Assert.ThrowsAsync<MailException>(() => client.GetBase64Async(Path, 5, default));
        Assert.Equal("InvalidGraphResponse", error.Code);
        Assert.Equal(502, error.Status);
        Assert.Equal(bytesRead, stream.BytesRead);
        Assert.Equal(1, client.HttpAttempts);
    }

    [Theory]
    [InlineData(5, false)]
    [InlineData(173, false)]
    [InlineData(173, true)]
    public async Task ReturnsActualBytesAcrossMultipleChunksWithinReservation(int reservation, bool sendLength)
    {
        using var stream = new Chunked([1, 2, 3, 4, 5]);
        var content = new StreamContent(stream);
        if (sendLength) content.Headers.ContentLength = 5;
        using var http = new HttpClient(new Handler(() =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = content }));
        var client = new GraphClient(http, new Credential());
        Assert.Equal("AQIDBAU=", await client.GetBase64Async(Path, reservation, default));
        Assert.Equal(5, stream.BytesRead);
    }

    [Theory]
    [InlineData(Path, -1)]
    [InlineData(Path, 50_000_001)]
    [InlineData("https://other.example" + Path, 5)]
    [InlineData("/users/one/messages/m1/attachments/a1", 5)]
    public async Task RejectsInvalidRequestsBeforeSending(string path, int size)
    {
        using var http = new HttpClient(new Handler(() => throw new InvalidOperationException()));
        var client = new GraphClient(http, new Credential());
        await Assert.ThrowsAsync<MailException>(() => client.GetBase64Async(path, size, default));
        Assert.Equal(0, client.HttpAttempts);
    }

    private sealed class Chunked(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
        public int BytesRead { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await base.ReadAsync(buffer[..Math.Min(2, buffer.Length)], cancellationToken);
            BytesRead += read;
            return read;
        }
    }

    private sealed class Handler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("Bearer synthetic", request.Headers.Authorization!.ToString());
            Assert.Equal("https://graph.microsoft.com/v1.0" + Path, request.RequestUri!.AbsoluteUri);
            Assert.Equal(HttpMethod.Get, request.Method);
            return Task.FromResult(respond());
        }
    }

    private sealed class Credential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext context, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext context, CancellationToken cancellationToken)
        {
            Assert.Equal("https://graph.microsoft.com/.default", Assert.Single(context.Scopes));
            return ValueTask.FromResult(new AccessToken("synthetic", DateTimeOffset.UtcNow.AddMinutes(5)));
        }
    }
}
