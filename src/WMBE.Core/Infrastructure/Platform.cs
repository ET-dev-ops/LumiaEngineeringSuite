using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Wmbe.Core.Infrastructure;

/// <summary>Host platform helpers.</summary>
public static class Platform
{
    /// <summary>True when the current process is running elevated (member of the Administrators role).</summary>
    public static bool IsElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(id);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static string ProcessArchitecture => RuntimeInformation.ProcessArchitecture.ToString();
    public static string OsArchitecture => RuntimeInformation.OSArchitecture.ToString();
}
