using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace CollectionMaxxing.Infrastructure.Scanning;

/// <summary>
/// Says once, at startup, when the native image library cannot load (#957). The API still starts: everything else works,
/// and <c>:verify-cover</c> answers that covers could not be compared.
/// </summary>
public sealed partial class CoverComparisonStartupCheck(Func<string> load, ILogger<CoverComparisonStartupCheck> logger) : IHostedService
{
    /// <summary>The first native call loads the library with everything it links against.</summary>
    public static string LoadNativeLibrary() => Cv2.GetVersionString() ?? string.Empty;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            load();
        }
#pragma warning disable CA1031 // A missing library surfaces as several exception types, and none of them may stop the API.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            CannotLoad(exception);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Error, Message = "Covers cannot be compared: the OpenCV library did not load. :verify-cover will answer as unavailable.")]
    private partial void CannotLoad(Exception exception);
}
