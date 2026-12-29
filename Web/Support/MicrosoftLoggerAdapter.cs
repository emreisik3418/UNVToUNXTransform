using Microsoft.Extensions.Logging;
using UNVToUNXMigration.Infrastructure;
using MsLogger = Microsoft.Extensions.Logging.ILogger;

namespace UNVToUNXMigration.Web.Support;

/// <summary>Routes the core's log calls to the ASP.NET Core log, for short helper operations.</summary>
public class MicrosoftLoggerAdapter : UNVToUNXMigration.Infrastructure.ILogger
{
    private readonly MsLogger _inner;
    public List<string> Warnings { get; } = new();
    public List<string> Errors { get; } = new();

    public MicrosoftLoggerAdapter(MsLogger inner) => _inner = inner;

    public void LogInformation(string message) => _inner.LogDebug("{Message}", message);
    public void LogSuccess(string message) => _inner.LogDebug("{Message}", message);

    public void LogWarning(string message)
    {
        lock (Warnings) Warnings.Add(message);
        _inner.LogWarning("{Message}", message);
    }

    public void LogError(string message, Exception? ex = null)
    {
        lock (Errors) Errors.Add(ex == null ? message : $"{message} {ex.Message}");
        _inner.LogError(ex, "{Message}", message);
    }
}
