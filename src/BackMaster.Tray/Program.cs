using BackMaster.Platform;

namespace BackMaster.Tray;

internal static class Program
{
    /// <summary>
    /// BackMaster.Tray.exe           tray icon for the signed-in user (started at logon)
    /// BackMaster.Tray.exe --admin   settings window for an administrator (Start menu shortcut)
    /// The tray never writes settings itself: the service saves them, and only for a caller
    /// that unlocked with the phrase. There is deliberately no command-line way to save.
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        if (args is ["--admin"])
        {
            if (!Elevation.IsElevated)
                return Elevation.RunSelfElevated(new[] { "--admin" }) ?? 1;

            // Elevation alone is not proof of authorisation: in a classroom the students are
            // local administrators, so the Start-menu shortcut must still demand the phrase,
            // exactly like the tray does. The service verifies it; we fail closed if the
            // service is unreachable (otherwise stopping it would reopen this door), and only
            // let an unconfigured machine through so the first phrase can ever be set.
            var client = new PipeClient();
            using var gate = new PhraseDialog(client, allowFirstTimeSetup: true);
            gate.ShowDialog();
            if (!gate.Unlocked)
                return 0;

            Application.Run(new SettingsForm(DataPaths.Default, Messages.Load(), client, gate.Token, gate.SetupMode));
            return 0;
        }

        using var single = new Mutex(true, @"Local\BackMaster.Tray", out bool first);
        if (!first) return 0;
        Application.Run(new TrayApp());
        return 0;
    }
}
