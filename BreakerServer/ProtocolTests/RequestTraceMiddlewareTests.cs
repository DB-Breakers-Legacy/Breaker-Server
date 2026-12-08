using BreakerServer.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BreakerServer.ProtocolTests;

public sealed class RequestTraceMiddlewareTests
{
    // A rejected request was logged as "-> 200" (live run 20261207-022644: the Survivor's result polls), which hid
    // the failure from anyone reading the log.
    [Theory]
    [InlineData(true, 400)]
    [InlineData(false, 500)]
    public async Task FailedRequest_IsLoggedWithTheStatusTheClientGets(bool malformed, int expected)
    {
        Exception error = malformed ? new InvalidDataException("bad body") : new InvalidOperationException("bug");
        var logger = new ListLogger();
        var middleware = new RequestTraceMiddleware(_ => throw error, logger);
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/x";

        Assert.Same(error, await Assert.ThrowsAnyAsync<Exception>(() => middleware.InvokeAsync(context)));

        var line = Assert.Single(logger.Lines, x => x.Text.StartsWith("HTTP POST /x ->", StringComparison.Ordinal));
        Assert.StartsWith($"HTTP POST /x -> {expected} ", line.Text);
        Assert.Equal(LogLevel.Warning, line.Level);
    }

    private sealed class ListLogger : ILogger<RequestTraceMiddleware>
    {
        public List<(LogLevel Level, string Text)> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add((logLevel, formatter(state, exception)));
    }
}
