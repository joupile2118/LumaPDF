namespace FeasibilityPoc.Services;

/// <summary>
/// Optional, environment-variable gated trace used to debug the automated
/// benchmark. Set LUMA_TRACE to a file path before launching the app.
/// </summary>
internal static class TraceLog
{
    private static readonly string? s_path = Environment.GetEnvironmentVariable("LUMA_TRACE");

    public static void Write(string message)
    {
        if (string.IsNullOrWhiteSpace(s_path)) return;
        try
        {
            File.AppendAllText(s_path, $"[{DateTimeOffset.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch
        {
            // Diagnostics must never affect app behavior.
        }
    }
}
