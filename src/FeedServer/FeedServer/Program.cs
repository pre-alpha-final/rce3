using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace FeedServer;

public class Program
{
    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        var initialOptions = builder.Configuration
            .GetSection(FeedServerOptions.SectionName)
            .Get<FeedServerOptions>() ?? new FeedServerOptions();

        builder.Services
            .AddOptions<FeedServerOptions>()
            .Bind(builder.Configuration.GetSection(FeedServerOptions.SectionName))
            .Validate(FeedServerOptions.IsValid, FeedServerOptions.ValidationFailureMessage)
            .ValidateOnStart();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<FeedStore>();
        builder.Services.AddHostedService<FeedExpirationService>();

        var configuredKickerUrl = Environment.GetEnvironmentVariable(AzureKicker.UrlEnvironmentVariable);
        var kickerUrl = ParseKickerUrl(configuredKickerUrl);
        if (kickerUrl is not null)
        {
            builder.Services.AddHttpClient(nameof(AzureKicker), client => client.Timeout = TimeSpan.FromSeconds(30))
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    AllowAutoRedirect = true,
                    UseCookies = false
                })
                .RemoveAllLoggers();
            builder.Services.AddHostedService(services => new AzureKicker(
                kickerUrl,
                services.GetRequiredService<IHttpClientFactory>(),
                services.GetRequiredService<IHostApplicationLifetime>(),
                services.GetRequiredService<TimeProvider>(),
                services.GetRequiredService<ILogger<AzureKicker>>()));
        }

        builder.Services.AddResponseCompression(options =>
        {
            options.Providers.Add<GzipCompressionProvider>();
            options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Append("application/octet-stream");
        });
        builder.Services.AddCors(options =>
        {
            options.AddDefaultPolicy(policy => policy
                .AllowAnyOrigin()
                .WithMethods(HttpMethods.Get, HttpMethods.Post)
                .WithHeaders("Authorization", "Content-Type", "Content-Encoding"));
        });

        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.MaxRequestBodySize = initialOptions.MaxMessageSizeBytes;
            options.Limits.RequestHeadersTimeout = initialOptions.RequestHeadersTimeout;
            options.Limits.MinRequestBodyDataRate = new MinDataRate(
                initialOptions.MinRequestBodyDataRateBytesPerSecond,
                initialOptions.MinRequestBodyDataRateGracePeriod);
        });

        if (!HasConfiguredUrls(builder.Configuration))
        {
            builder.WebHost.UseUrls($"http://0.0.0.0:{initialOptions.Port}");
        }

        var app = builder.Build();
        if (kickerUrl is null && !string.IsNullOrWhiteSpace(configuredKickerUrl))
        {
            FeedServerLog.InvalidAzureKickerUrl(app.Logger);
        }

        app.UseRouting();
        app.UseCors();
        app.UseWhen(FeedEndpoints.CanCompressPoll, branch => branch.UseResponseCompression());

        FeedEndpoints.Map(app);

        app.Run();
    }

    private static Uri? ParseKickerUrl(string? value)
    {
        return Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var url)
            && url.Scheme is "http" or "https"
            && url.IsWellFormedOriginalString()
            ? url
            : null;
    }

    private static bool HasConfiguredUrls(ConfigurationManager configuration)
    {
        return !string.IsNullOrWhiteSpace(configuration["urls"])
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS"));
    }
}
