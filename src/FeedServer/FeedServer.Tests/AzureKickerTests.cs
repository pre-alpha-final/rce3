using System.Collections.Concurrent;
using System.Net;
using System.Threading.Channels;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FeedServer.Tests;

[CollectionDefinition(nameof(AzureKickerTests), DisableParallelization = true)]
public sealed class AzureKickerTestCollection;

[Collection(nameof(AzureKickerTests))]
public sealed class AzureKickerTests : IDisposable
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);
    private const string Target = "https://broker.test/feed-help?test=1";
    private readonly string? originalUrl = Environment.GetEnvironmentVariable(AzureKicker.UrlEnvironmentVariable);

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("  ", false)]
    [InlineData("ftp://broker.test/", true)]
    [InlineData("/feed-help", true)]
    [InlineData("http:/broker.test", true)]
    public void SkipsRequestsWithoutAValidConfiguredUrl(string? url, bool expectWarning)
    {
        Environment.SetEnvironmentVariable(AzureKicker.UrlEnvironmentVariable, url);
        using var handler = new ControlledHandler();
        var logs = new RecordedLogs();
        using var factory = new KickerFactory(handler, new ManualTimeProvider(), logs);

        Assert.DoesNotContain(factory.Services.GetServices<IHostedService>(), service => service is AzureKicker);
        Assert.False(handler.HasRequest);
        Assert.Equal(expectWarning, logs.Messages.Any(message => message.Contains("Azure kicker is disabled.")));
        if (expectWarning)
        {
            Assert.DoesNotContain(logs.Messages, message => message.Contains(url!));
        }
    }

    [Fact]
    public async Task KicksAtStartupAndEveryFiveMinutesDespiteFailuresAndCancelsOnShutdown()
    {
        Environment.SetEnvironmentVariable(AzureKicker.UrlEnvironmentVariable, Target);
        using var handler = new ControlledHandler();
        var time = new ManualTimeProvider();
        var logs = new RecordedLogs();
        await using var factory = new KickerFactory(handler, time, logs);

        var clientFactory = factory.Services.GetRequiredService<IHttpClientFactory>();
        using var client = clientFactory.CreateClient(nameof(AzureKicker));
        Assert.Equal(TimeSpan.FromSeconds(30), client.Timeout);

        var first = await handler.NextRequestAsync();
        Assert.Equal(HttpMethod.Get, first.Method);
        Assert.Equal(new Uri(Target), first.Uri);
        Assert.False(first.HasAuthorization);
        Assert.True(time.Schedule.HasValue);
        var schedule = time.Schedule.Value;
        Assert.Equal(TimeSpan.FromMinutes(5), schedule.DueTime);
        Assert.Equal(TimeSpan.FromMinutes(5), schedule.Period);
        Assert.False(handler.HasRequest);

        first.Response.SetException(new HttpRequestException(HttpRequestError.ConnectionError, Target));
        schedule.Tick();
        var afterNetworkError = await handler.NextRequestAsync();
        Assert.Contains("Azure kicker request failed with ConnectionError.", logs.Messages);

        afterNetworkError.Response.SetResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        schedule.Tick();
        var afterStatusError = await handler.NextRequestAsync();
        Assert.Contains("Azure kicker received HTTP 503.", logs.Messages);

        afterStatusError.Response.SetException(new TaskCanceledException(Target));
        schedule.Tick();
        var pendingAtShutdown = await handler.NextRequestAsync();
        Assert.Contains("Azure kicker request timed out.", logs.Messages);

        await factory.DisposeAsync().AsTask().WaitAsync(TestTimeout);
        Assert.True(pendingAtShutdown.CancellationToken.IsCancellationRequested);
        Assert.Single(logs.Messages, message => message == "Azure kicker request timed out.");
        Assert.DoesNotContain(logs.Messages, message => message.Contains(Target));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(AzureKicker.UrlEnvironmentVariable, originalUrl);
    }

    private sealed class KickerFactory(ControlledHandler handler, ManualTimeProvider time, RecordedLogs logs)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureLogging(logging => logging.AddProvider(logs));
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<TimeProvider>(time);
                services.AddHttpClient(nameof(AzureKicker)).ConfigurePrimaryHttpMessageHandler(() => handler);
            });
        }
    }

    private sealed class ControlledHandler : HttpMessageHandler
    {
        private readonly Channel<PendingRequest> requests = Channel.CreateUnbounded<PendingRequest>();

        public bool HasRequest => requests.Reader.TryPeek(out _);

        public Task<PendingRequest> NextRequestAsync() =>
            requests.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var pending = new PendingRequest(
                request.Method, request.RequestUri!, request.Headers.Contains("Authorization"), cancellationToken);
            requests.Writer.TryWrite(pending);
            return pending.Response.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed record PendingRequest(
        HttpMethod Method, Uri Uri, bool HasAuthorization, CancellationToken CancellationToken)
    {
        public TaskCompletionSource<HttpResponseMessage> Response { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        public (TimeSpan DueTime, TimeSpan Period, Action Tick)? Schedule { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (period == TimeSpan.FromMinutes(1))
            {
                return base.CreateTimer(callback, state, dueTime, period);
            }

            var timer = new ManualTimer(() => callback(state));
            Schedule = (dueTime, period, timer.Tick);
            return timer;
        }

        private sealed class ManualTimer(Action callback) : ITimer
        {
            private Action? callback = callback;

            public void Tick() => Volatile.Read(ref callback)?.Invoke();

            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

            public void Dispose() => Volatile.Write(ref callback, null);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class RecordedLogs : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Enqueue(formatter(state, exception));
        }

        public void Dispose()
        {
        }
    }
}
