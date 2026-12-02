using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace RequestProxy;

internal static class ProxyProtocol
{
    private static readonly byte[] CommandPrefix = "requestproxy: "u8.ToArray();
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    internal const int MaxCommandBytes = 64 * 1024;
    internal const int MaxReplyTransferBytes = 10 * 1024 * 1024;
    internal const int MaxDecodedReplyBytes = 64 * 1024 * 1024;

    public static string? ReadCommand(byte[] message)
    {
        if (!message.AsSpan().StartsWith(CommandPrefix))
        {
            return null;
        }

        try
        {
            var url = StrictUtf8.GetString(message.AsSpan(CommandPrefix.Length));
            return url.Contains('\r') || url.Contains('\n') ? null : url.Trim();
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    public static bool TryParseUrl(string value, [NotNullWhen(true)] out Uri? uri)
    {
        if (!value.Any(char.IsControl)
            && Uri.TryCreate(value, UriKind.Absolute, out uri)
            && uri.Scheme is "http" or "https"
            && uri.Host.Length > 0
            && uri.UserInfo.Length == 0
            && uri.Fragment.Length == 0)
        {
            return true;
        }

        uri = null;
        return false;
    }

    public static async Task<ByteArrayContent> CreateReplyContentAsync(
        string url, object result, CancellationToken cancellationToken)
    {
        var prefix = Encoding.UTF8.GetBytes($"requestproxy_response: {url}\n");
        var json = JsonSerializer.SerializeToUtf8Bytes(result);
        var decodedLength = prefix.Length + (long)json.Length;
        if (decodedLength <= MaxDecodedReplyBytes)
        {
            using var compressed = new MemoryStream();
            await using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            {
                await gzip.WriteAsync(prefix, cancellationToken);
                await gzip.WriteAsync(json, cancellationToken);
            }

            if (compressed.Length < decodedLength && compressed.Length <= MaxReplyTransferBytes)
            {
                var content = new ByteArrayContent(compressed.GetBuffer(), 0, (int)compressed.Length);
                content.Headers.ContentEncoding.Add("gzip");
                return content;
            }

            if (decodedLength <= MaxReplyTransferBytes)
            {
                return new ByteArrayContent([.. prefix, .. json]);
            }
        }

        return new ByteArrayContent([.. prefix, .. JsonSerializer.SerializeToUtf8Bytes(TooLarge())]);
    }

    public static object Error(string name, string message) => new { error = new { name, message } };

    public static object TooLarge() => Error("ResponseTooLarge", "The response exceeds the Request Proxy reply limit.");

    public static async Task<byte[]?> ReadBoundedAsync(
        HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0)
            {
                return output.ToArray();
            }

            if (read > maxBytes - output.Length)
            {
                return null;
            }

            output.Write(buffer.AsSpan(0, read));
        }
    }
}

internal readonly record struct Origin(string Scheme, string Host, int Port)
{
    public static Origin Of(Uri uri) => new(uri.Scheme, uri.IdnHost.ToLowerInvariant(), uri.Port);
}
