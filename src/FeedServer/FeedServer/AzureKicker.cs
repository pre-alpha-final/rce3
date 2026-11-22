namespace FeedServer;

public sealed class AzureKicker(
    Uri url,
    IHttpClientFactory clientFactory,
    IHostApplicationLifetime applicationLifetime,
    TimeProvider timeProvider,
    ILogger<AzureKicker> logger) : BackgroundService
{
    public const string UrlEnvironmentVariable = "RCE3_AZURE_KICKER_URL";

    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // The target can be this host, so wait for it to start listening.
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (applicationLifetime.ApplicationStarted.Register(() => started.TrySetResult()))
            {
                await started.Task.WaitAsync(stoppingToken);
            }

            using var timer = new PeriodicTimer(Interval, timeProvider);
            do
            {
                await KickAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task KickAsync(CancellationToken stoppingToken)
    {
        using var client = clientFactory.CreateClient(nameof(AzureKicker));
        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stoppingToken);
            if (!response.IsSuccessStatusCode)
            {
                FeedServerLog.AzureKickerUnsuccessfulStatus(logger, (int)response.StatusCode);
            }
        }
        catch (HttpRequestException exception)
        {
            FeedServerLog.AzureKickerRequestFailed(logger, exception.HttpRequestError);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            FeedServerLog.AzureKickerTimedOut(logger);
        }
    }
}
