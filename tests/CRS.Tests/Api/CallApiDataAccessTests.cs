using System.Net;
using System.Text;
using System.Text.Json;
using CRS.Core.DataAccess;
using CRS.Core.Models;
using CRS.Core.Models.DTO;
using FakeItEasy;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CRS.Tests.Api;

public sealed class CallApiDataAccessTests
{
    private readonly StubHandler handler = new();
    private readonly CallApiDataAccess api;
    public CallApiDataAccessTests()
    {
        api = new(new HttpClient(handler) { BaseAddress = new Uri("https://api.example.invalid/") });
    }
    private Task<IReadOnlyList<CallInfo>> Calls(CancellationToken ct = default) => api.GetCallsAsync("330", new(2026, 11, 13), ct);
    [Fact] public async Task PostsExpectedContractWithoutAuthenticationScaffolding()
    {
        handler.Body = "[]";
        await Calls();
        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal("/api/3cx/call-logs/by-extension", handler.Uri!.AbsolutePath);
        Assert.Null(handler.Authorization);
        using var json = JsonDocument.Parse(handler.RequestBody!);
        Assert.Equal("330", json.RootElement.GetProperty("extension").GetString());
        Assert.Equal("Both", json.RootElement.GetProperty("callType").GetString());
        Assert.StartsWith("2026-11-13", json.RootElement.GetProperty("date").GetString());
    }
    [Theory] [InlineData("[]")] [InlineData("null")]
    public async Task EmptyResponseIsHandled(string json) { handler.Body = json; Assert.Empty(await Calls()); }
    [Fact] public async Task ParsesCallFields()
    {
        handler.Body = """[{"callID":"123","extension":"330","callDateTime":"2026-11-13T09:30:00","isAnswered":true,"recordingID":"file.wav"}]""";
        var call = Assert.Single(await Calls()); Assert.Equal("123", call.CallID); Assert.Equal("file.wav", call.RecordingKey);
    }
    [Theory] [InlineData(400)] [InlineData(401)] [InlineData(403)] [InlineData(404)] [InlineData(429)] [InlineData(500)] [InlineData(503)]
    public async Task HttpFailuresBecomeSafeDependencyErrors(int status)
    {
        handler.Status = (HttpStatusCode)status; handler.Body = "secret-upstream-error";
        var error = await Assert.ThrowsAsync<DependencyException>(() => Calls());
        Assert.DoesNotContain("secret-upstream-error", error.Message);
    }
    [Theory] [InlineData("not json")] [InlineData("{}")] [InlineData("[null]")] [InlineData("[{}]")] [InlineData("[{\"callDateTime\":\"bad-date\"}]")]
    public async Task MalformedOrIncompleteDataIsRejected(string json)
    {
        handler.Body = json; await Assert.ThrowsAsync<DependencyException>(() => Calls());
    }
    [Fact] public async Task NetworkFailureHasSafeError()
    {
        handler.Error = new HttpRequestException("secret endpoint");
        var error = await Assert.ThrowsAsync<DependencyException>(() => Calls()); Assert.DoesNotContain("secret", error.Message);
    }
    [Fact] public async Task TimeoutHasActionableMessage()
    {
        handler.Error = new TaskCanceledException();
        Assert.Contains("timed out", (await Assert.ThrowsAsync<DependencyException>(() => Calls())).Message);
    }
    [Fact] public async Task CallerCancellationIsNotChangedToTimeout()
    {
        using var cts = new CancellationTokenSource(); cts.Cancel();
        handler.Error = new OperationCanceledException(cts.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Calls(cts.Token));
    }
    [Fact] public async Task DownloadsRawRecordingBytesUsingEscapedKey()
    {
        handler.Bytes = [0, 255, 128, 13];
        var bytes = await api.GetRecordingAsync("folder/file name+1.wav", default);
        Assert.Equal(handler.Bytes, bytes);
        Assert.Equal(HttpMethod.Get, handler.Method);
        Assert.Equal("/api/3cx/call-logs/call-file/folder%2Ffile%20name%2B1.wav", handler.Uri!.AbsolutePath);
    }

    [Theory] [InlineData(200)] [InlineData(404)]
    public async Task MissingOrEmptyRecordingReturnsNull(int status)
    {
        handler.Status = (HttpStatusCode)status;
        handler.Bytes = [];
        Assert.Null(await api.GetRecordingAsync("file", default));
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public byte[]? Bytes { get; set; }
        public string Body { get; set; } = "[]";
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public Exception? Error { get; set; }
        public Uri? Uri { get; private set; }
        public HttpMethod? Method { get; private set; }
        public string? Authorization { get; private set; }
        public string? RequestBody { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Error != null)
            {
                throw Error;
            }

            Uri = request.RequestUri; Method = request.Method; Authorization = request.Headers.Authorization?.ToString();
            RequestBody = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new(Status) { Content = Bytes is { } bytes ? new ByteArrayContent(bytes) : new StringContent(Body, Encoding.UTF8, "application/json") };
        }
    }
}
