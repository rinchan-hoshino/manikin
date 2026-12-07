using System.Reflection;

namespace Manikin.Core.Models;

/// <summary>
/// Assembly version reader shared across Core, CLI, and WPF App regardless of build flavor.
/// </summary>
public static class AppVersionInfo
{
    public static string GetCurrentAppVersion(Assembly? assembly = null)
    {
        var asm = assembly ?? Assembly.GetEntryAssembly() ?? typeof(AppVersionInfo).Assembly;
        var infoAttr = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        if (!string.IsNullOrWhiteSpace(infoAttr?.InformationalVersion))
        {
            string raw = infoAttr.InformationalVersion.Trim();
            int plusIdx = raw.IndexOf('+');
            if (plusIdx > 0)
                raw = raw[..plusIdx];
            int dashIdx = raw.IndexOf('-');
            if (dashIdx > 0)
                raw = raw[..dashIdx];
            if (!string.IsNullOrWhiteSpace(raw))
                return raw;
        }

        var ver = asm.GetName().Version;
        if (ver is not null)
            return $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";

        return "0.15.8";
    }
}
