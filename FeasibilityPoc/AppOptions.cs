using System.Globalization;

namespace FeasibilityPoc;

public enum ReaderThemePreference
{
    System,
    Light,
    Dark
}

public enum MenuBarStandard
{
    Microsoft,
    Apple
}

/// <summary>Command line switches used by the feasibility prototype and its automation.</summary>
public sealed class AppOptions
{
    public static AppOptions Empty { get; } = new();

    public string? FilePath { get; private set; }
    public bool Benchmark { get; private set; }
    public string? OutputPath { get; private set; }
    public double Seconds { get; private set; } = 8;
    public double ScrollSpeed { get; private set; } = 1200;
    public string? Mode { get; private set; }
    public int? Page { get; private set; }
    public string? Theme { get; private set; }
    public string? MenuBar { get; private set; }
    public bool? ShowSidebar { get; private set; }
    public bool InvertColors { get; private set; }

    public static AppOptions Parse(string[] args)
    {
        var options = new AppOptions();
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg.ToLowerInvariant())
            {
                case "--benchmark":
                case "--bench":
                    options.Benchmark = true;
                    break;
                case "--out":
                    options.OutputPath = Next(i++);
                    break;
                case "--seconds":
                    if (double.TryParse(Next(i++), NumberStyles.Float, CultureInfo.InvariantCulture, out double sec))
                        options.Seconds = Math.Clamp(sec, 1, 120);
                    break;
                case "--speed":
                    if (double.TryParse(Next(i++), NumberStyles.Float, CultureInfo.InvariantCulture, out double speed))
                        options.ScrollSpeed = Math.Clamp(speed, 100, 10000);
                    break;
                case "--mode":
                    options.Mode = Next(i++);
                    break;
                case "--page":
                    if (int.TryParse(Next(i++), out int page))
                        options.Page = page;
                    break;
                case "--theme":
                    options.Theme = Next(i++);
                    break;
                case "--menubar":
                    options.MenuBar = Next(i++);
                    break;
                case "--sidebar":
                    options.ShowSidebar = Next(i++) switch
                    {
                        "0" or "false" or "off" => false,
                        _ => true
                    };
                    break;
                case "--invert":
                case "--invert-colors":
                    options.InvertColors = true;
                    break;
                default:
                    if (!arg.StartsWith("--", StringComparison.Ordinal) && options.FilePath is null)
                        options.FilePath = arg;
                    break;
            }
        }

        return options;

        string? Next(int index)
        {
            if (index + 1 < args.Length) return args[index + 1];
            return null;
        }
    }
}
