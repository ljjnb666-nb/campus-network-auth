using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal static class UpdateHelper
{
    private static int helperInUse;
    private static readonly Regex OfferDigest = new Regex(@"\A[a-f0-9]{64}\z", RegexOptions.CultureInvariant);
#if CHEZHI_UPDATE_FIXTURE
    internal static Action<Process> FixtureTerminateHelper;
#endif

    internal static Task<UpdateOffer> Query(UpdateOffer approved, IProgress<UpdateTransfer> progress, CancellationToken cancellation)
    {
        return QueryCore(approved, progress, cancellation, null);
    }

    // Cancellation callbacks publish a signal. Process termination and confirmation
    // run on the worker even when the caller has already returned.
    internal static async Task AwaitCancellation(Task work, CancellationToken cancellation)
    {
        var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (cancellation.Register(() => signal.TrySetResult(true))) {
            await Task.WhenAny(work, signal.Task).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            await work.ConfigureAwait(false);
        }
    }

    private static void TerminateHelper(Process process)
    {
        try {
#if CHEZHI_UPDATE_FIXTURE
            if (FixtureTerminateHelper != null) { FixtureTerminateHelper(process); return; }
#endif
            process.Kill();
        } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
    }

    // Called only on the worker. Keep the image lease and single-helper
    // gate until actual exit even if the OS refuses termination.
    private static void StopAndWait(Process process)
    {
        for (int attempt = 0; attempt < 3; attempt++) {
            TerminateHelper(process);
            if (process.WaitForExit(1000 << attempt)) return;
        }
        // A persistent failure must not cause busy polling or a second helper.
        while (!process.WaitForExit(30000)) { }
    }

    internal static async Task<UpdateOffer> QueryCore(UpdateOffer approved, IProgress<UpdateTransfer> progress, CancellationToken cancellation,
        Action<UpdateCheckResult> onCheckResult)
    {
        cancellation.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref helperInUse, 1, 0) != 0) throw new HelperBusyException();
        var work = Task.Run(() => RunHelper(approved, progress, cancellation, onCheckResult));
        // Observe faults even if the foreground has returned on timeout or cancellation.
        var observed = work.ContinueWith(task => { var ignored = task.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        await AwaitCancellation(work, cancellation).ConfigureAwait(false);
        return await work.ConfigureAwait(false);
    }

    private static UpdateOffer RunHelper(UpdateOffer approved, IProgress<UpdateTransfer> progress, CancellationToken cancellation,
        Action<UpdateCheckResult> onCheckResult)
    {
        bool exitConfirmed = true; // No child yet.
        try {
            cancellation.ThrowIfCancellationRequested();
            string digest = approved == null ? null : approved.offer_sha256;
            if (approved != null && (digest == null || !OfferDigest.IsMatch(digest))) throw new IOException("Invalid approved offer digest");
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "CheZhi.Update.exe");
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Unexpected updater link");
            // Retain the read lease through process creation to prevent an in-place swap.
            using (var image = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var hash = SHA256.Create()) {
                string actual = BitConverter.ToString(hash.ComputeHash(image)).Replace("-", "");
                if (!actual.Equals(UpdateBuildInfo.HelperHash, StringComparison.OrdinalIgnoreCase)) throw new IOException("Unexpected updater digest");
                var info = new ProcessStartInfo(path, approved == null ? "check" : "stage-desktop " + digest) {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    RedirectStandardInput = approved != null,
                    StandardOutputEncoding = new System.Text.UTF8Encoding(false),
                };
                using (var process = new Process { StartInfo = info }) {
                    process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs args) {
                        var data = args.Data;
                        if (progress == null || String.IsNullOrEmpty(data) || data.Length > 256 || data[0] != '{') return;
                        try { progress.Report(new JavaScriptSerializer().Deserialize<UpdateTransfer>(data)); } catch (ArgumentException) { } catch (InvalidOperationException) { }
                    };
                    cancellation.ThrowIfCancellationRequested();
                    if (!process.Start()) throw new IOException("Unable to start update helper");
                    exitConfirmed = false;
                    bool terminationRequested = false;
                    Stopwatch stageCancellation = null;
                    try {
                        var output = process.StandardOutput.ReadToEndAsync();
                        process.BeginErrorReadLine();
                        while (!process.WaitForExit(100)) {
                            if (cancellation.IsCancellationRequested && !terminationRequested) {
                                if (approved != null && stageCancellation == null) {
                                    stageCancellation = Stopwatch.StartNew();
                                    try { process.StandardInput.BaseStream.WriteByte(1); process.StandardInput.BaseStream.Flush(); }
                                    catch (IOException) { } catch (InvalidOperationException) { }
                                }
                                if (stageCancellation != null && stageCancellation.Elapsed < TimeSpan.FromSeconds(2)) continue;
                                terminationRequested = true;
                                StopAndWait(process);
                                break;
                            }
                        }
                        exitConfirmed = true;
                        cancellation.ThrowIfCancellationRequested();
                        AwaitCancellation(output, cancellation).GetAwaiter().GetResult();
                        string result = output.GetAwaiter().GetResult().Trim();
                        if (process.ExitCode != 0) {
                            if (approved != null) throw new TransferFailedException(result);
                            throw new IOException("Update operation failed");
                        }
                        if (result == "offer-changed") throw new OfferChangedException();
                        if (result == "no-release" || result == "up-to-date" || result == "no-applicable-update") {
                            if (approved != null) throw new OfferChangedException();
                            if (onCheckResult != null) onCheckResult(new UpdateCheckResult { result = result });
                            return null;
                        }
                        var serializer = new JavaScriptSerializer();
#if CHEZHI_PUBLIC_FIRST_INSTALL
                        var checkResult = serializer.Deserialize<UpdateCheckResult>(result);
                        if (checkResult != null && checkResult.result == "current-release") {
                            if (approved != null) throw new OfferChangedException();
                            if (checkResult.version != UpdateBuildInfo.Version) throw new IOException("Unexpected current release version");
                            if (onCheckResult != null) onCheckResult(checkResult);
                            return null;
                        }
#endif
                        var offer = serializer.Deserialize<UpdateOffer>(result);
                        if (offer == null || String.IsNullOrWhiteSpace(offer.version) ||
                            offer.offer_sha256 == null || !OfferDigest.IsMatch(offer.offer_sha256) ||
                            (offer.required && offer.policy_valid_until <= 0)) throw new IOException("Invalid update result");
                        if (approved != null && !String.Equals(digest, offer.offer_sha256, StringComparison.Ordinal)) throw new OfferChangedException();
                        return offer;
                    } finally {
                        if (!exitConfirmed) {
                            if (!terminationRequested) StopAndWait(process);
                            else if (!process.HasExited) process.WaitForExit();
                            exitConfirmed = true;
                        }
                    }
                }
            }
        } finally {
            if (exitConfirmed) Interlocked.Exchange(ref helperInUse, 0);
        }
    }
}
