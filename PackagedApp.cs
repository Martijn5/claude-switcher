using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace ClaudeSwitcher;

/// <summary>
/// Starts Microsoft Store / MSIX apps (such as that edition of Claude Desktop) by their app ID. Windows doesn't let
/// other programs start an exe under C:\Program Files\WindowsApps directly, so this goes through Windows' own
/// activation API. Arguments reach the app; environment variables can't be passed this way.
/// </summary>
internal static class PackagedApp
{
    public static void Activate(string appUserModelId, IEnumerable<string> args)
    {
        var manager = (IApplicationActivationManager)new ApplicationActivationManager();
        try
        {
            manager.ActivateApplication(appUserModelId, JoinArguments(args), 0);
        }
        catch (COMException ex)
        {
            throw new LaunchException(
                $"Windows could not start the app \"{appUserModelId}\": {ex.Message}\n\n" +
                "Check \"claudeDesktopAppId\" in profiles.json. PowerShell shows the right value with:\n" +
                "Get-StartApps | Where-Object Name -like '*Claude*'");
        }
        finally
        {
            Marshal.ReleaseComObject(manager);
        }
    }

    /// <summary>True when <paramref name="imagePath"/> is inside an installed version of the app's package.</summary>
    internal static bool IsInPackage(string? imagePath, string appUserModelId)
    {
        if (imagePath is null || ParseFamily(appUserModelId) is not var (name, publisherId))
            return false;
        // Package folders look like C:\Program Files\WindowsApps\Claude_2.9939.4.0_x64__pzs8sxrjxfjjc\...
        var pattern = $@"[\\/]WindowsApps[\\/]{Regex.Escape(name)}_[^\\/]*_{Regex.Escape(publisherId)}[\\/]";
        return Regex.IsMatch(imagePath, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>"Claude_pzs8sxrjxfjjc!Claude" -> ("Claude", "pzs8sxrjxfjjc").</summary>
    internal static (string Name, string PublisherId)? ParseFamily(string appUserModelId)
    {
        string family = appUserModelId.Split('!', 2)[0].Trim();
        int underscore = family.LastIndexOf('_');
        return underscore > 0 && underscore < family.Length - 1
            ? (family[..underscore], family[(underscore + 1)..])
            : null;
    }

    /// <summary>Joins arguments into one command line using the usual Windows (MSVC) quoting rules.</summary>
    internal static string JoinArguments(IEnumerable<string> args) => string.Join(' ', args.Select(Quote));

    private static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny([' ', '\t', '"']) < 0)
            return arg;
        var quoted = new StringBuilder("\"");
        int backslashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }
            // Backslashes are only special right before a quote.
            quoted.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes).Append(c);
            backslashes = 0;
        }
        return quoted.Append('\\', backslashes * 2).Append('"').ToString();
    }

    [ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        uint ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId, [MarshalAs(UnmanagedType.LPWStr)] string arguments, int options);
        uint ActivateForFile([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId, IntPtr itemArray, [MarshalAs(UnmanagedType.LPWStr)] string verb);
        uint ActivateForProtocol([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId, IntPtr itemArray);
    }

    [ComImport, Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")]
    private class ApplicationActivationManager
    {
    }
}
