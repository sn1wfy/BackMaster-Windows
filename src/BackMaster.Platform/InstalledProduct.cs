using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace BackMaster.Platform;

/// <summary>
/// Finds the installed BackMaster MSI and starts its uninstall. BackMaster is hidden from
/// Settings > Apps, and its product code changes with every build, so it is looked up by the
/// fixed upgrade code from installer/Package.wxs instead.
/// </summary>
public static class InstalledProduct
{
    /// <summary>Must match Package/@UpgradeCode in installer/Package.wxs.</summary>
    public const string UpgradeCode = "{485687A7-624F-4B4C-A25D-328CCE31939B}";

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiEnumRelatedProducts(string upgradeCode, uint reserved, uint index, StringBuilder productCode);

    /// <summary>The installed product code, or null when BackMaster was not installed from the MSI.</summary>
    public static string? FindProductCode()
    {
        try
        {
            var code = new StringBuilder(39);
            return MsiEnumRelatedProducts(UpgradeCode, 0, 0, code) == 0 ? code.ToString() : null;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>The command an administrator can type to uninstall.</summary>
    public static string UninstallCommand(string productCode) => $"msiexec /x {productCode}";

    /// <summary>
    /// Closes the other BackMaster tray icons (they run from the install folder and would hold
    /// its files open), then starts the Windows Installer uninstall with its normal window. It
    /// asks for administrator approval itself. The caller should exit straight afterwards.
    /// The uninstall only goes through while the service's uninstall window is open.
    /// </summary>
    public static void StartUninstall(string productCode)
    {
        int self = Environment.ProcessId;
        foreach (var tray in Process.GetProcessesByName("BackMaster.Tray"))
        {
            using (tray)
            {
                if (tray.Id == self) continue;
                try { tray.Kill(); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    // Another user's tray needs more rights; the installer offers to close it.
                }
            }
        }
        Process.Start(new ProcessStartInfo("msiexec.exe", $"/x {productCode}") { UseShellExecute = true })?.Dispose();
    }
}
