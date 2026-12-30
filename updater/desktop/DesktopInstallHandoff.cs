using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

internal sealed class DesktopUpdateSpaceException : IOException { }
internal sealed class DesktopUpdatePermissionsException : IOException { }

internal sealed class InstallPreparationException : IOException
{
    internal readonly string Code;
    internal InstallPreparationException(string code) { Code = code; }
}

internal sealed class DesktopInstallHandoff : IDisposable
{
    private const string Helper = "CheZhi.Update.exe";
    private readonly Process worker;
    internal bool IsWaiting { get { return !approved && !worker.HasExited; } }
    private bool approved;
    // The pinned worker accepts install-stop only with the extended window.
    internal const int StopBudgetSeconds = 125;
    internal const int IdleBudgetSeconds = 50;
    internal static bool HasStopMargin(double elapsed, int graceSeconds)
    {
        return elapsed >= 0 && elapsed + graceSeconds + 10 < StopBudgetSeconds;
    }
    private bool stopSession;
    private IDisposable serviceReservation;
    internal void BindServiceReservation(IDisposable reservation)
    {
        if (reservation == null || serviceReservation != null) throw new InvalidOperationException();
        serviceReservation = reservation;
    }
    internal bool ServiceReserved { get { return serviceReservation != null; } }
    internal bool CanStartStop(int graceSeconds)
    {
        return readyClock.IsRunning && (!stopSession || HasStopMargin(readyClock.Elapsed.TotalSeconds, graceSeconds));
    }
    private readonly Stopwatch readyClock = new Stopwatch();
    internal static int RemainingSeconds(bool stopping, double elapsed)
    {
        return Math.Max(0, (int)Math.Ceiling((stopping ? StopBudgetSeconds : IdleBudgetSeconds) - elapsed));
    }
    internal int RemainingStopSeconds { get { return readyClock.IsRunning ? RemainingSeconds(stopSession,readyClock.Elapsed.TotalSeconds) : 0; } }
    internal bool WithinStopBudget { get { return RemainingStopSeconds > 0; } }

    private DesktopInstallHandoff(Process worker) { this.worker = worker; }

    internal static bool IsInstalled()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (String.IsNullOrEmpty(local)) return false;
#if CHEZHI_PUBLIC_FIRST_INSTALL
        const string product = "CheZhiCampusPublic";
#else
        const string product = "CheZhiCampus";
#endif
        string home = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        string defaultRoot = Path.Combine(local, product);
        try {
            using (var entry = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + product)) {
                object raw = entry == null ? null : entry.GetValue("InstallLocation", null,
                    Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (raw != null && (entry.GetValueKind("InstallLocation") != Microsoft.Win32.RegistryValueKind.String ||
                    !(raw is string) || String.IsNullOrWhiteSpace((string)raw))) return false;
                string root = raw == null ? defaultRoot : (string)raw;
                if (!Regex.IsMatch(root, @"\A[A-Za-z]:[\\/]") || root.IndexOf(':', 2) >= 0) return false;
                string given = root.Replace('/', Path.DirectorySeparatorChar).TrimEnd(Path.DirectorySeparatorChar);
                root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
                if (given.Length < 4 || !String.Equals(given, root, StringComparison.OrdinalIgnoreCase) ||
                    Array.Exists(given.Substring(3).Split(Path.DirectorySeparatorChar), part => part.Length == 0 || part.EndsWith(".") || part.EndsWith(" "))) return false;
                if (root.StartsWith(Path.Combine(local, DesktopUpdateLease.RootName) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase) || new DriveInfo(Path.GetPathRoot(root)).DriveType != DriveType.Fixed) return false;
                if (!String.Equals(root, defaultRoot, StringComparison.OrdinalIgnoreCase) && Directory.Exists(defaultRoot)) return false;
                return String.Equals(Path.GetFileName(root), product, StringComparison.OrdinalIgnoreCase) &&
                    String.Equals(home, Path.Combine(root, "current"), StringComparison.OrdinalIgnoreCase);
            }
        } catch (IOException) { return false; } catch (ArgumentException) { return false; }
        catch (UnauthorizedAccessException) { return false; } catch (System.Security.SecurityException) { return false; }
    }

    internal static async Task<DesktopInstallHandoff> PrepareAsync(string offer, bool stopSession)
    {
        if (!IsInstalled())
            throw new IOException("Installation requires an approved installed product offer.");
        string directory = await Task.Run(() => DesktopUpdateLease.PrepareWorkerDirectory()).ConfigureAwait(false);
        return await PrepareInWorkerDirectoryAsync(offer, directory, stopSession).ConfigureAwait(false);
    }

    internal static async Task<DesktopInstallHandoff> PrepareInWorkerDirectoryAsync(string offer, string directory, bool stopSession = false)
    {
        if (offer == null || !Regex.IsMatch(offer, @"\A[a-f0-9]{64}\z", RegexOptions.CultureInvariant))
            throw new IOException("Installation requires an approved offer.");
        var desktop = Process.GetCurrentProcess();
        int pid;
        using (desktop) pid = desktop.Id;
        var worker = await Task.Run(() => Start(offer, pid, directory, stopSession)).ConfigureAwait(false);
        var handoff = await WaitForWorker(worker, TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        handoff.stopSession = stopSession;
        return handoff;
    }

    internal static async Task RecoverAtStartupAsync()
    {
        string current = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
#if CHEZHI_PUBLIC_FIRST_INSTALL
        const string product = "CheZhiCampusPublic";
#else
        const string product = "CheZhiCampus";
#endif
        // The verified worker binds the running image to the private journal's original directory.
        if (!String.Equals(Path.GetFileName(current), "current", StringComparison.OrdinalIgnoreCase) ||
            !String.Equals(Path.GetFileName(Path.GetDirectoryName(current)), product, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Recovery requires the installed desktop.");
        Process worker;
        using (var desktop = Process.GetCurrentProcess())
        {
            string directory = DesktopUpdateLease.PrepareWorkerDirectory();
            string journal = DesktopUpdateLease.FindRecovery(Path.GetDirectoryName(directory));
            if (journal == null) throw new IOException("Recovery journal is missing.");
            string plan = Path.Combine(journal, "recovery.txt");
            if ((File.GetAttributes(plan) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Unexpected recovery plan link.");
            string[] fields;
            using (var file = new FileStream(plan, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = new StreamReader(file))
            {
                if (file.Length > 128) throw new IOException("Invalid recovery plan size.");
                fields = reader.ReadToEnd().Split('\n');
            }
            if (fields.Length != 3 || fields[2] != "" ||
                !Regex.IsMatch(fields[0], @"\A(0|[1-9][0-9]{0,4})(\.(0|[1-9][0-9]{0,4})){2}\z") ||
                !Regex.IsMatch(fields[1], @"\A[a-f0-9]{64}\z"))
                throw new IOException("Invalid recovery plan.");
            string path = Path.Combine(directory, Helper);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Unexpected recovery worker link.");
            using (var image = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Verify(image, fields[1]);
                worker = StartWorker(path, "recover " + desktop.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), directory);
            }
        }
        using (var handoff = await WaitForWorker(worker, TimeSpan.FromSeconds(10)).ConfigureAwait(false))
            handoff.ApproveExit();
    }

    private static async Task<DesktopInstallHandoff> WaitForWorker(Process worker, TimeSpan timeout)
    {
        var handoff = new DesktopInstallHandoff(worker);
        try
        {
            await ReadReplyAsync(worker.StandardOutput, timeout).ConfigureAwait(false);
            handoff.readyClock.Start();
            return handoff;
        }
        catch
        {
            handoff.Dispose();
            throw;
        }
    }

    internal static async Task ReadReplyAsync(TextReader reader, TimeSpan timeout)
    {
        var response = new char[6];
        using (var deadline = new System.Threading.CancellationTokenSource())
        {
            var read = reader.ReadBlockAsync(response, 0, response.Length);
            var timer = Task.Delay(timeout, deadline.Token);
            if (await Task.WhenAny(read, timer).ConfigureAwait(false) != read)
            {
                // The pipe read can still fault when the worker sees stdin close.
                var observed = read.ContinueWith(task => { var ignored = task.Exception; },
                    System.Threading.CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted |
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw new InstallPreparationException("TIMEOUT");
            }
            deadline.Cancel();
            if (await read.ConfigureAwait(false) != response.Length)
                throw new IOException("Update worker did not accept the handoff.");
        }
        string reply = new String(response);
        if (reply == "SPACE\n") throw new DesktopUpdateSpaceException();
        if (reply == "ACLNO\n") throw new DesktopUpdatePermissionsException();
        if (reply == "SHORT\n" || reply == "STALE\n" || reply == "BADPK\n" ||
            reply == "CHECK\n" || reply == "ERROR\n")
            throw new InstallPreparationException(reply.Substring(0, 5));
        if (reply != "READY\n")
            throw new IOException("Update worker did not accept the handoff.");
    }

    private static Process Start(string offer, int pid, string directory, bool stopSession)
    {
        string source = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, Helper);
        string path = Path.Combine(directory, Helper);
        string temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Unexpected updater link.");
        try
        {
            using (var image = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Verify(image, UpdateBuildInfo.HelperHash);
                image.Position = 0;
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    image.CopyTo(output);
                    output.Flush(true);
                }
            }
            if (File.Exists(path))
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Unexpected worker link.");
                File.Replace(temp, path, null);
            }
            else File.Move(temp, path);
            using (var image = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Verify(image, UpdateBuildInfo.HelperHash);
                return StartWorker(path, (stopSession ? "install-stop " : "install ") + offer + " " +
                    pid.ToString(System.Globalization.CultureInfo.InvariantCulture), directory);
            }
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static Process StartWorker(string path, string arguments, string directory)
    {
        return Process.Start(new ProcessStartInfo(path, arguments) {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true,
        });
    }

    private static void Verify(FileStream image, string expected)
    {
        if (image.Length < 1 || image.Length > 128L * 1024 * 1024) throw new IOException("Invalid update helper size.");
        using (var hash = SHA256.Create())
        {
            string actual = BitConverter.ToString(hash.ComputeHash(image)).Replace("-", "");
            if (!String.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Update helper integrity check failed.");
        }
    }

    internal void ApproveExit()
    {
        if (approved) throw new InvalidOperationException("Handoff already approved.");
        // Explicit approval is written only once, just before the UI exits.
        var command = System.Text.Encoding.ASCII.GetBytes("exit\r\n");
        worker.StandardInput.BaseStream.Write(command, 0, command.Length);
        worker.StandardInput.BaseStream.Flush();
        approved = true;
    }

    public void Dispose()
    {
        try { worker.StandardInput.Close(); }
        catch (IOException) { }
        finally {
            try { worker.Dispose(); }
            finally {
                if (serviceReservation != null) serviceReservation.Dispose();
                serviceReservation = null;
            }
        }
    }
}
