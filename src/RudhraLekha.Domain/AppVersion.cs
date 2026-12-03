using System.Reflection;

namespace RudhraLekha.Domain;

/// <summary>The version this build was made with (VERSION file + build number, see Directory.Build.props).</summary>
public static class AppVersion
{
    /// <summary>For example "1.0.57". A development build ends in ".0".</summary>
    public static string Current { get; } = Read();

    private static string Read()
    {
        var info = typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(info))
        {
            return typeof(AppVersion).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        }

        // Drop the "+commit" build metadata the SDK adds.
        var plus = info.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 ? info : info[..plus];
    }
}
