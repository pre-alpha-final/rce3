using System.Net;

namespace Mudslide;

internal sealed class FeedProtocolException(HttpStatusCode statusCode, string operation)
    : Exception($"Feed {operation} failed with HTTP {(int)statusCode} ({statusCode}).")
{
    public HttpStatusCode StatusCode { get; } = statusCode;
}

internal sealed class FeedListener
{
    private const string ConnectivityTestMessage = "connectivity test";

    private static readonly TimeSpan PollTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan ResetTimeout = TimeSpan.FromSeconds(10);

    private readonly HttpClient _client;
    private readonly MudslideOptions _options;
    private readonly INotificationSender _notificationSender;
    private readonly TimeSpan _retryDelay;
    private readonly TextWriter _output;
    private readonly TextWriter _error;
    private readonly Uri _readerUri;
    private readonly Uri _resetUri;

    public FeedListener(
        HttpClient client,
        MudslideOptions options,
        Guid readerId,
        INotificationSender notificationSender,
        TimeSpan retryDelay,
        TextWriter output,
        TextWriter error)
    {
        _client = client;
        _options = options;
        _notificationSender = notificationSender;
        _retryDelay = retryDelay;
        _output = output;
        _error = error;
        _readerUri = new Uri($"{options.FeedUri.AbsoluteUri}/{readerId:D}", UriKind.Absolute);
        _resetUri = new Uri($"{_readerUri.AbsoluteUri}/reset", UriKind.Absolute);
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var feedId = Uri.UnescapeDataString(_options.FeedUri.Segments[^1]);
        _output.WriteLine($"Connecting to feed {feedId}.");
        _output.WriteLine("Polling reader.");
        _output.WriteLine("Sending connectivity test notification.");
        var connectivityTestResult = await _notificationSender.SendAsync(
            ConnectivityTestMessage,
            cancellationToken);
        LogCommandResult(connectivityTestResult);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var (status, body) = await PollAsync(cancellationToken);

                if (body is not null)
                {
                    _output.WriteLine("Feed message received.");
                    if (NotificationMessage.TryParse(body, out var notification))
                    {
                        _output.WriteLine("Notification accepted; invoking Mudslide.");
                        var result = await _notificationSender.SendAsync(notification, cancellationToken);
                        LogCommandResult(result);
                    }
                    else
                    {
                        _output.WriteLine("Feed message ignored; it is not a notification.");
                    }

                    continue;
                }

                if (status == HttpStatusCode.NoContent)
                {
                    continue;
                }

                if (status == HttpStatusCode.Gone)
                {
                    _error.WriteLine("Reader became unusable; resetting it.");
                    await ResetUntilReadyAsync(cancellationToken);
                    continue;
                }

                if (IsTransient(status))
                {
                    _error.WriteLine($"Feed returned HTTP {(int)status}; retrying.");
                    await DelayBeforeRetryAsync(cancellationToken);
                    continue;
                }

                throw new FeedProtocolException(status, "poll");
            }
            catch (HttpRequestException)
            {
                _error.WriteLine("Feed request failed; retrying.");
                await DelayBeforeRetryAsync(cancellationToken);
            }
            catch (IOException)
            {
                _error.WriteLine("Feed response failed; retrying.");
                await DelayBeforeRetryAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _error.WriteLine("Feed poll timed out or was interrupted; retrying.");
                await DelayBeforeRetryAsync(cancellationToken);
            }
        }
    }

    private async Task<(HttpStatusCode Status, byte[]? Body)> PollAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(PollTimeout);
        using var response = await SendAsync(_readerUri, deadline.Token);
        var body = response.StatusCode == HttpStatusCode.OK
            ? await response.Content.ReadAsByteArrayAsync(deadline.Token)
            : null;
        return (response.StatusCode, body);
    }

    private async Task ResetUntilReadyAsync(CancellationToken cancellationToken)
    {
        _output.WriteLine("Resetting reader.");

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(ResetTimeout);
                using var response = await SendAsync(_resetUri, deadline.Token);
                if (response.StatusCode == HttpStatusCode.Found)
                {
                    _output.WriteLine("Reader ready; polling for messages.");
                    return;
                }

                if (IsTransient(response.StatusCode))
                {
                    _error.WriteLine($"Reader reset returned HTTP {(int)response.StatusCode}; retrying.");
                    await DelayBeforeRetryAsync(cancellationToken);
                    continue;
                }

                throw new FeedProtocolException(response.StatusCode, "reader reset");
            }
            catch (HttpRequestException)
            {
                _error.WriteLine("Reader reset request failed; retrying.");
                await DelayBeforeRetryAsync(cancellationToken);
            }
            catch (IOException)
            {
                _error.WriteLine("Reader reset response failed; retrying.");
                await DelayBeforeRetryAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _error.WriteLine("Reader reset timed out or was interrupted; retrying.");
                await DelayBeforeRetryAsync(cancellationToken);
            }
        }
    }

    private async Task<HttpResponseMessage> SendAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (_options.Authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", _options.Authorization);
        }

        return await _client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
    }

    private void LogCommandResult(CommandExecutionResult result)
    {
        if (!result.Started)
        {
            _error.WriteLine("Could not start the mudslide command.");
            return;
        }

        if (result.ExitCode == 0)
        {
            _output.WriteLine("Notification sent.");
            return;
        }

        _error.WriteLine($"The mudslide command exited with code {result.ExitCode}.");
    }

    private Task DelayBeforeRetryAsync(CancellationToken cancellationToken)
    {
        return _retryDelay == TimeSpan.Zero
            ? Task.CompletedTask
            : Task.Delay(_retryDelay, cancellationToken);
    }

    private static bool IsTransient(HttpStatusCode statusCode)
    {
        return statusCode == HttpStatusCode.RequestTimeout
            || statusCode == HttpStatusCode.TooManyRequests
            || (int)statusCode >= 500;
    }
}
