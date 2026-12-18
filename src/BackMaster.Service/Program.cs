using BackMaster.Core.Filtering;
using BackMaster.Core.Ipc;
using BackMaster.Core.Security;
using BackMaster.Platform;
using BackMaster.Service;
using Microsoft.Extensions.Logging.EventLog;

// Installed as the "BackMaster" Windows service running as LocalSystem. It can also be
// run from an elevated console for testing; these switches only exist on the command
// line, which only an administrator can set for the installed service:
//   --data-dir <dir>   use another folder instead of %ProgramData%\BackMaster
//   --hosts <file>     edit another file instead of the real hosts file
//   --pipe <name>      listen on another pipe name
//   --no-harden        do not change folder permissions (for non-elevated test runs)
var options = ServiceOptions.FromArgs(args);

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = ServiceLock.ServiceName);
// The Event Log keeps only warnings by default; enforcement changes are worth seeing too.
builder.Services.Configure<EventLogSettings>(s => s.SourceName = "BackMaster");
builder.Logging.AddFilter<EventLogLoggerProvider>(level => level >= LogLevel.Information);
builder.Services.AddSingleton(options);
builder.Services.AddSingleton<EnforcementState>();
builder.Services.AddSingleton(new AttemptThrottle());
builder.Services.AddSingleton(new AttemptFeed());
// Where "a phrase has been set" is remembered: the SYSTEM-only registry key when installed,
// a plain file next to the test data when run with --no-harden.
builder.Services.AddSingleton(options.Harden
    ? PhraseMarker.InRegistry()
    : PhraseMarker.InFile(Path.Combine(options.Paths.DataDir, "phrase-was-set")));
// Holds policy.json open so it cannot be deleted, and restores it if it is changed anyway.
builder.Services.AddSingleton(_ => new PolicyGuard(options.Paths, options.Harden));
builder.Services.AddHostedService<EnforcementWorker>();
builder.Services.AddHostedService<PipeWorker>();
builder.Services.AddHostedService<DnsWatcher>();
builder.Services.AddHostedService<AppGuard>();
builder.Services.AddHostedService<HeartbeatWorker>();
// Keeps the MSI's "uninstall allowed" flag at 0 unless the phrase opened a window.
builder.Services.AddHostedService<UninstallGuard>();

builder.Build().Run();

namespace BackMaster.Service
{
    public sealed record ServiceOptions(DataPaths Paths, string PipeName, bool Harden)
    {
        public static ServiceOptions FromArgs(string[] args)
        {
            var paths = DataPaths.Default;
            string pipe = ServiceProtocol.PipeName;
            bool harden = true;
            for (int i = 0; i < args.Length; i++)
            {
                string? Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
                switch (args[i])
                {
                    case "--data-dir": paths = paths with { DataDir = Path.GetFullPath(Next()!) }; break;
                    case "--hosts": paths = paths with { HostsFile = Path.GetFullPath(Next()!) }; break;
                    case "--pipe": pipe = Next()!; break;
                    case "--no-harden": harden = false; break;
                }
            }
            return new ServiceOptions(paths, pipe, harden);
        }
    }
}
