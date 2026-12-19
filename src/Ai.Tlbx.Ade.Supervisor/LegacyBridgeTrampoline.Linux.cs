using System.Diagnostics;
using System.Globalization;
using Ai.Tlbx.Ade.Common.Identity;

namespace Ai.Tlbx.Ade.Supervisor;

public static partial class LegacyBridgeTrampoline
{
    internal static int ReadPort(string[] args)
    {
        var index = Array.IndexOf(args, "--port");
        return index >= 0 && index + 1 < args.Length &&
            int.TryParse(args[index + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= 65535
            ? port : 2000;
    }

    private static async Task<int> RunLinuxAsync(string source, string[] args)
    {
        var port = ReadPort(args);
        var group = File.Exists("/proc/self/cgroup")
            ? File.ReadLines("/proc/self/cgroup").FirstOrDefault(line =>
                LegacyMigration.LegacyUnits.Contains(Path.GetFileName(line), StringComparer.Ordinal))
            : null;
        if (group is null)
            return await RunBridgeMigrationAsync(source, port).ConfigureAwait(false);

        try
        {
            var userUnit = group.Contains("/user@", StringComparison.Ordinal);
            if (!userUnit && !SetupInstaller.IsElevated())
            {
                return await RunUnderExistingSystemUnitAsync(source, args, port).ConfigureAwait(false);
            }

            // A plain child process dies with the old unit when setup stops it.
            // Ask the same manager to run migration in a separate cgroup.
            var start = new ProcessStartInfo("systemd-run") { UseShellExecute = false };
            if (userUnit) start.ArgumentList.Add("--user");
            foreach (var arg in new[] { "--wait", "--collect", "--unit=tlbx-legacy-migration",
                Environment.ProcessPath!, MigrateFlag, "--legacy-dir", source, "--port", port.ToString(CultureInfo.InvariantCulture) })
                start.ArgumentList.Add(arg);
            using var migration = Process.Start(start) ?? throw new IOException("Cannot start systemd migration.");
            await migration.WaitForExitAsync().ConfigureAwait(false);
            if (migration.ExitCode == 0) return 0;
            Console.Error.WriteLine("Migration failed. Check journalctl -u tlbx-legacy-migration.");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Legacy service migration failed: {ex.Message}");
        }

        // Even a unit configured with Restart=always must not hammer disk or the download service.
        await Task.Delay(TimeSpan.FromMinutes(5)).ConfigureAwait(false);
        return 1;
    }

    private static async Task<int> RunUnderExistingSystemUnitAsync(string source, string[] args, int port)
    {
        // A system unit with User= cannot disable itself or assume a user bus.
        // Keep exactly one manager and reuse the installed supervisor on subsequent boots.
        var root = SetupInstaller.GetDefaultInstallRoot(false);
        var supervisor = Path.Combine(root, TlbxRuntimeLayout.SupervisorBinaryName);
        var userUnit = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".config/systemd/user/default.target.wants/tlbx.service");
        if (File.Exists(userUnit))
            throw new IOException("tlbx.service is already enabled for this user. Disable the old system unit with systemctl disable --now.");
        var version = TlbxRuntimeLayout.ReadVersionPointer(TlbxRuntimeLayout.GetCurrentPointerPath(root));
        if (version is null || !File.Exists(supervisor) || TlbxRuntimeLayout.ResolveServerBinaryInVersion(root, version) is null)
        {
            if (await RunBridgeMigrationAsync(source, port, keepServiceManager: true).ConfigureAwait(false) != 0)
                throw new IOException("Could not stage tlbx under the existing system unit.");
        }

        var start = new ProcessStartInfo(supervisor) { UseShellExecute = false, WorkingDirectory = root };
        start.ArgumentList.Add("run");
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var child = Process.Start(start) ?? throw new IOException("Cannot start the installed tlbx supervisor.");
        await child.WaitForExitAsync().ConfigureAwait(false);
        return child.ExitCode;
    }
}
