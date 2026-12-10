using Google.Protobuf.WellKnownTypes;
using Grpc.Core;

namespace GrpcMockServer.Tests;

/// <summary>
/// Verifies what the request log records for calls whose matched stub fails, and which request headers it keeps.
/// </summary>
public class RecordedCallEndToEndTests
{
    [Fact]
    public async Task UnaryFail_MatchedCall_RecordedWithFailureStatus()
    {
        await using var server = await GrpcMockServer.StartAsync(mock => mock
            .ForUnary<StringValue, StringValue>(TestMethods.EchoUpperFullName)
            .Fail(StatusCode.Unavailable, "try later"));

        var invoker = server.CreateCallInvoker();

        var ex = await Assert.ThrowsAsync<RpcException>(() =>
            invoker.AsyncUnaryCall(TestMethods.EchoUpper, null, new CallOptions(), new StringValue { Value = "x" }).ResponseAsync);
        Assert.Equal(StatusCode.Unavailable, ex.StatusCode);

        server.Requests.VerifyCalled(TestMethods.EchoUpperFullName, 1);

        var recorded = Assert.Single(server.Requests.For(TestMethods.EchoUpperFullName));
        Assert.True(recorded.Matched);
        Assert.Equal(StatusCode.Unavailable, recorded.Status.StatusCode);
    }

    [Fact]
    public async Task StreamThenFail_MatchedCall_RecordedWithFailureStatus()
    {
        await using var server = await GrpcMockServer.StartAsync(mock => mock
            .ForServerStreaming<Int32Value, StringValue>(TestMethods.FeedItemsFullName)
            .StreamThenFail(StatusCode.NotFound, new StringValue { Value = "one" }));

        var invoker = server.CreateCallInvoker();
        var call = invoker.AsyncServerStreamingCall(
            TestMethods.FeedItems, null, new CallOptions(), new Int32Value { Value = 0 });

        var ex = await Assert.ThrowsAsync<RpcException>(async () =>
        {
            await foreach (var _ in call.ResponseStream.ReadAllAsync())
            {
            }
        });
        Assert.Equal(StatusCode.NotFound, ex.StatusCode);

        var recorded = Assert.Single(server.Requests.For(TestMethods.FeedItemsFullName));
        Assert.True(recorded.Matched);
        Assert.Equal(StatusCode.NotFound, recorded.Status.StatusCode);
    }

    [Fact]
    public async Task UnaryRespond_MatchedCall_RecordedRequestHeadersIncludeCustomHeader()
    {
        await using var server = await GrpcMockServer.StartAsync(mock => mock
            .ForUnary<StringValue, StringValue>(TestMethods.EchoUpperFullName)
            .Respond(new StringValue { Value = "ok" }));

        var invoker = server.CreateCallInvoker();
        var headers = new Metadata { { "x-tenant-id", "acme" } };

        await invoker.AsyncUnaryCall(
            TestMethods.EchoUpper, null, new CallOptions(headers: headers), new StringValue { Value = "x" });

        var recorded = Assert.Single(server.Requests.For(TestMethods.EchoUpperFullName));
        Assert.True(recorded.Matched);
        Assert.Equal("acme", recorded.Headers.GetValue("x-tenant-id"));
    }
}
