using System.Diagnostics;

namespace BackMaster.Platform;

/// <summary>
/// Locks who may control the BackMaster service. By default every local administrator can
/// stop, disable or delete a service (the Services window, <c>sc stop</c>, <c>sc config</c>),
/// and on classroom PCs the students are local administrators. This permission list leaves
/// that only to SYSTEM; administrators may still see the service, query it and start it.
/// Uninstalling and upgrading still work, because Windows Installer runs as SYSTEM.
/// The service applies the list to itself on every start, so a change does not last.
/// It is a speed bump, not a wall: an administrator determined enough to edit the service's
/// registry key and reboot, or to keep killing the process, can still get past it.
/// </summary>
public static class ServiceLock
{
    /// <summary>The name the MSI installs the service under.</summary>
    public const string ServiceName = "BackMaster";

    /// <summary>
    /// SYSTEM: full control. Administrators: query config and status, list dependants,
    /// start, interrogate, user-defined control, read permissions; no stop, pause, change
    /// config, delete, change permissions or take ownership. Interactive and service
    /// accounts: read-only, as in Windows' own default for services.
    /// </summary>
    public const string Sddl =
        "D:" +
        "(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;SY)" +
        "(A;;CCLCSWRPLOCRRC;;;BA)" +
        "(A;;CCLCSWLOCRRC;;;IU)" +
        "(A;;CCLCSWLOCRRC;;;SU)";

    /// <summary>
    /// Applies <see cref="Sddl"/> to the named service with <c>sc.exe sdset</c>. Needs SYSTEM
    /// (or an administrator before the lock is first applied). Returns null on success, or
    /// what went wrong.
    /// </summary>
    public static string? Apply(string serviceName)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("sdset");
        start.ArgumentList.Add(serviceName);
        start.ArgumentList.Add(Sddl);

        try
        {
            using var sc = Process.Start(start) ?? throw new InvalidOperationException("sc.exe did not start.");
            string output = sc.StandardOutput.ReadToEnd() + sc.StandardError.ReadToEnd();
            if (!sc.WaitForExit(15_000))
            {
                sc.Kill();
                return "sc.exe sdset did not finish in time.";
            }
            return sc.ExitCode == 0 ? null : $"sc.exe sdset exited with {sc.ExitCode}: {output.Trim()}";
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return e.Message;
        }
    }
}
