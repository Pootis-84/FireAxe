using Serilog;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ValveKeyValue;

namespace FireAxe;

/// <summary>
/// The SteamCMD configuration: where the executable is, and which account to log in with.
/// The password is never part of it: the login must already be cached by SteamCMD itself.
/// An empty <see cref="UserName"/> means an anonymous login.
/// </summary>
public sealed record SteamCmdSettings(string ExecutablePath, string UserName);

/// <summary>
/// How far a SteamCMD download has come, measured from its content directory.
/// </summary>
public sealed record SteamCmdDownloadProgress(long DownloadedBytes, double BytesPerSecondSpeed);

/// <summary>
/// A prompt of SteamCMD for a Steam Guard code. <see cref="Prompt"/> is the line SteamCMD
/// printed, and <see cref="Attempt"/> starts at one and grows when Steam rejects a code.
/// </summary>
public sealed record SteamGuardCodeRequest(string Prompt, int Attempt);

/// <summary>
/// SteamCMD failure with the tail of its output, which is what tells the user whether the
/// account is wrong, does not own the game, or the connection was lost.
/// </summary>
public sealed class SteamCmdException : Exception
{
    public SteamCmdException(string message) : base(message)
    {
    }

    public SteamCmdException(string message, Exception? innerException) : base(message, innerException)
    {
    }
}

/// <summary>
/// Downloads workshop items with Valve's SteamCMD. Steam only returns a direct url for items
/// uploaded through the old UGC system; the others are served through SteamPipe, and some games
/// serve them only to an account that owns the game, so SteamCMD is the only way to get them.
/// </summary>
public static class SteamCmdUtils
{
    private const string WindowsExecutableFileName = "steamcmd.exe";
    private const string UnixExecutableFileName = "steamcmd.sh";

    private const int MaxCapturedOutputLineCount = 200;
    private const int MaxSteamGuardPromptCount = 3;
    private const int TailLineCount = 8;

    private static readonly TimeSpan s_runTimeout = TimeSpan.FromMinutes(30);

    private static readonly TimeSpan s_killExitTimeout = TimeSpan.FromSeconds(10);

    // SteamCMD keeps its state (its own copy of the client, its login ticket) in its directory,
    // so two instances must never run at the same time.
    private static readonly SemaphoreSlim s_runLock = new(1, 1);

    // The killed SteamCMD process that did not confirm its exit within s_killExitTimeout. A run
    // must not start, and its manifest must not be rewritten, while that process is still alive:
    // two instances of one installation overwrite each other's records. Its original Process is
    // kept instead of its pid, because the handle of that Process reports the exit of exactly
    // that process, while a reopened pid may belong to a recycled process and a failed query
    // proves nothing at all. Guarded by s_runLock: every access happens with the run lock held.
    private static Process? s_unconfirmedProcess;

    // "Steam Guard code:", "Two-factor code:", "Please enter the current code from your Steam
    // Guard Mobile Authenticator app", and the e-mail variant all name the guard and a code.
    private static readonly Regex s_steamGuardPromptRegex = new(
        @"(steam guard|two-factor|two factor|authenticator).*code|code.*(steam guard|authenticator)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex s_invalidPasswordRegex = new(@"invalid password|account logon denied", RegexOptions.IgnoreCase);

    // SteamCMD asks for the password of an account whose login is not cached on this computer.
    private static readonly Regex s_passwordPromptRegex = new(
        @"^\s*(?:please\s+)?(?:enter\s+)?(?:the\s+)?password\s*:?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Seen when the logged-in account does not own the game whose item is requested.
    private static readonly Regex s_noConnectionRegex = new(@"failed \(no connection\)", RegexOptions.IgnoreCase);

    /// <summary>
    /// Finds the SteamCMD executable: the configured path (a directory or the executable itself),
    /// a copy next to the application, an installation directory in the usual places, or PATH.
    /// </summary>
    private static string? TryFindExecutable(string? configuredPath)
    {
        foreach (var candidate in EnumerateExecutableCandidates(configuredPath))
        {
            try
            {
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Ignored an invalid SteamCMD candidate path: {Path}", candidate);
            }
        }
        return null;
    }

    /// <summary>
    /// The directory SteamCMD downloads a workshop item into. SteamCMD always places workshop
    /// content below its own installation, regardless of any install directory argument.
    /// </summary>
    private static string GetWorkshopContentPath(string executablePath, uint appId, ulong publishedFileId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);

        return Path.Join(GetWorkshopContentRootPath(executablePath, appId), publishedFileId.ToString(CultureInfo.InvariantCulture));
    }

    private static string GetWorkshopContentRootPath(string executablePath, uint appId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);

        return Path.Join(GetExecutableDirectory(executablePath), "steamapps", "workshop", "content", appId.ToString(CultureInfo.InvariantCulture));
    }

    private static string GetWorkshopManifestPath(string executablePath, uint appId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);

        return Path.Join(GetExecutableDirectory(executablePath), "steamapps", "workshop", $"appworkshop_{appId.ToString(CultureInfo.InvariantCulture)}.acf");
    }

    /// <summary>
    /// A downloaded item that still sits in SteamCMD's own directory. The SteamCMD run lock stays
    /// held until the lease is disposed: the caller moves the payload out of that directory, and a
    /// running download may reuse its chunks, so neither the move nor the deletion may overlap one.
    /// Disposing deletes the directory and its record in <c>appworkshop_&lt;appId&gt;.acf</c>; the
    /// record has to go with the directory, otherwise SteamCMD reuses chunks from the missing
    /// directory on the next download and cancels that item with "(Failure)".
    /// </summary>
    public sealed class WorkshopItemLease : IDisposable
    {
        private readonly uint _appId;
        private readonly string _executablePath;
        private bool _disposed;

        internal WorkshopItemLease(uint appId, string executablePath, string contentPath)
        {
            _appId = appId;
            _executablePath = executablePath;
            ContentPath = contentPath;
        }

        /// <summary>The directory SteamCMD downloaded the item into.</summary>
        public string ContentPath { get; }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            try
            {
                if (IsUnconfirmedProcessRunning())
                {
                    // A killed SteamCMD is still alive, or its exit cannot be confirmed, and it still
                    // owns this directory; the next run waits for it and cleans up afterwards.
                    Log.Warning("Left the SteamCMD copy of the workshop item in place: a killed SteamCMD process has not confirmed its exit. {Path}", ContentPath);
                }
                else
                {
                    try
                    {
                        if (Directory.Exists(ContentPath))
                        {
                            Directory.Delete(ContentPath, true);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "Exception occurred during deleting the SteamCMD content directory: {Path}", ContentPath);
                    }
                    ReconcileWorkshopManifest(_executablePath, _appId);
                }
            }
            finally
            {
                s_runLock.Release();
            }
        }
    }

    /// <summary>
    /// Drops the records of the items whose content directory is gone. FireAxe deletes those
    /// directories after importing their content, so the records are stale; a stale record makes
    /// SteamCMD reuse chunks from a directory that no longer exists and cancels the download it
    /// is part of.
    /// </summary>
    private static void ReconcileWorkshopManifest(string executablePath, uint appId)
    {
        string manifestPath = GetWorkshopManifestPath(executablePath, appId);
        try
        {
            RewriteWorkshopManifest(manifestPath, GetWorkshopContentRootPath(executablePath, appId));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Exception occurred during reconciling the SteamCMD workshop manifest: {Path}", manifestPath);
        }
    }

    private static void RewriteWorkshopManifest(string manifestPath, string contentRootPath)
    {
        if (!File.Exists(manifestPath))
        {
            return;
        }

        var serializer = KVSerializer.Create(KVSerializationFormat.KeyValues1Text);
        KVObject root;
        using (var stream = File.OpenRead(manifestPath))
        {
            root = serializer.Deserialize(stream);
        }
        if (root.Name is not { Length: > 0 } rootName)
        {
            return;
        }

        KVObject? installed = root.Children
            .FirstOrDefault(child => IsCollectionNamed(child, "WorkshopItemsInstalled"));
        KVObject? details = root.Children
            .FirstOrDefault(child => IsCollectionNamed(child, "WorkshopItemDetails"));

        KVObject[] keptInstalled = FilterExistingItems(installed, contentRootPath);
        KVObject[] keptDetails = FilterExistingItems(details, contentRootPath);
        if (keptInstalled.Length == (installed?.Children.Count() ?? 0)
            && keptDetails.Length == (details?.Children.Count() ?? 0))
        {
            return;
        }

        ulong sizeOnDisk = 0;
        foreach (KVObject item in keptInstalled)
        {
            if (item.TryGetChildValueIgnoreCase("size") is { } value)
            {
                sizeOnDisk += value.ToUInt64(CultureInfo.InvariantCulture);
            }
        }

        var children = new List<KVObject>();
        foreach (KVObject child in root.Children)
        {
            if (IsCollectionNamed(child, "WorkshopItemsInstalled"))
            {
                children.Add(new KVObject(child.Name, keptInstalled));
            }
            else if (IsCollectionNamed(child, "WorkshopItemDetails"))
            {
                children.Add(new KVObject(child.Name, keptDetails));
            }
            else if (installed is not null && child.Name.Equals("SizeOnDisk", StringComparison.OrdinalIgnoreCase))
            {
                children.Add(new KVObject(child.Name, sizeOnDisk));
            }
            else
            {
                children.Add(child);
            }
        }

        string tempPath = manifestPath + "." + Path.GetRandomFileName() + ".tmp";
        try
        {
            using (var stream = File.Create(tempPath))
            {
                serializer.Serialize(stream, new KVObject(rootName, children));
            }
            File.Move(tempPath, manifestPath, true);
        }
        catch
        {
            try
            {
                File.Delete(tempPath);
            }
            catch
            {
            }
            throw;
        }

        Log.Information(
            "Removed {Count} workshop item records whose content SteamCMD no longer has from {Path}.",
            (installed?.Children.Count() ?? 0) - keptInstalled.Length, manifestPath);
    }

    private static KVObject[] FilterExistingItems(KVObject? items, string contentRootPath)
    {
        if (items is null)
        {
            return [];
        }
        return items.Children
            .Where(item => Directory.Exists(Path.Join(contentRootPath, item.Name)))
            .ToArray();
    }

    private static bool IsCollectionNamed(KVObject obj, string name)
    {
        return obj.Value?.ValueType == KVValueType.Collection
            && obj.Name.Equals(name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Downloads one workshop item and returns a lease on the directory that holds its files. Runs
    /// SteamCMD with the configured account (anonymously when no account is set) and asks
    /// <paramref name="requestSteamGuardCode"/> when Steam wants a verification code. The lease
    /// keeps the SteamCMD run lock until it is disposed, and disposing also deletes SteamCMD's own
    /// copy of the item.
    /// </summary>
    public static async Task<WorkshopItemLease> DownloadWorkshopItemAsync(
        uint appId,
        ulong publishedFileId,
        SteamCmdSettings settings,
        Func<SteamGuardCodeRequest, CancellationToken, Task<string?>> requestSteamGuardCode,
        CancellationToken cancellationToken,
        Action<SteamCmdDownloadProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(requestSteamGuardCode);

        string exePath = TryFindExecutable(settings.ExecutablePath)
            ?? throw new SteamCmdException("SteamCMD was not found. Install SteamCMD or set its executable path in the settings; some games only serve their workshop items through SteamCMD.");

        await s_runLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        bool releaseLock = true;
        try
        {
            await WaitForUnconfirmedProcessAsync(cancellationToken).ConfigureAwait(false);
            ReconcileWorkshopManifest(exePath, appId);

            string output = await RunAsync(exePath, appId, publishedFileId, settings, requestSteamGuardCode, progress, cancellationToken).ConfigureAwait(false);

            bool succeeded = output.Contains("Success. Downloaded item", StringComparison.Ordinal);
            if (!succeeded)
            {
                throw new SteamCmdException(BuildFailureMessage(output, publishedFileId));
            }

            string contentPath = GetWorkshopContentPath(exePath, appId, publishedFileId);
            if (!Directory.Exists(contentPath) || !Directory.EnumerateFileSystemEntries(contentPath).Any())
            {
                throw new SteamCmdException($"SteamCMD reported success but produced no content in \"{contentPath}\".\n{Tail(output)}");
            }
            releaseLock = false;
            return new WorkshopItemLease(appId, exePath, contentPath);
        }
        finally
        {
            if (releaseLock)
            {
                s_runLock.Release();
            }
        }
    }

    private static async Task<string> RunAsync(
        string exePath,
        uint appId,
        ulong publishedFileId,
        SteamCmdSettings settings,
        Func<SteamGuardCodeRequest, CancellationToken, Task<string?>> requestSteamGuardCode,
        Action<SteamCmdDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(exePath)
        {
            WorkingDirectory = GetExecutableDirectory(exePath),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        bool anonymous = string.IsNullOrWhiteSpace(settings.UserName);
        startInfo.ArgumentList.Add("+login");
        if (anonymous)
        {
            startInfo.ArgumentList.Add("anonymous");
        }
        else
        {
            // The password is deliberately not passed: SteamCMD logs in with the ticket it stored
            // when the user last logged in to it, so FireAxe never has to hold the password.
            startInfo.ArgumentList.Add(settings.UserName);
        }
        startInfo.ArgumentList.Add("+workshop_download_item");
        startInfo.ArgumentList.Add(appId.ToString());
        startInfo.ArgumentList.Add(publishedFileId.ToString());
        startInfo.ArgumentList.Add("+quit");

        Log.Information(
            "Running SteamCMD: +login {Login} +workshop_download_item {AppId} {PublishedFileId} +quit",
            anonymous ? "anonymous" : settings.UserName, appId, publishedFileId);

        // The process is normally disposed by its owner when this run ends. A process whose exit
        // stays unconfirmed is transferred to s_unconfirmedProcess instead and disposed there
        // once its exit is confirmed, so it is never disposed twice.
        using var processOwner = new ProcessOwner(new Process() { StartInfo = startInfo });
        Process process = processOwner.Process;
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            throw new SteamCmdException($"SteamCMD could not be started from \"{exePath}\": {ex.Message}", ex);
        }

        var outputLines = new List<string>();
        int steamGuardPromptCount = 0;

        // The timeout has to reach everything that can block: the wait for the process, the reads,
        // and the Steam Guard prompt. Otherwise a prompt nobody answers keeps the run alive even
        // after the timeout has killed SteamCMD, and the run lock is never released.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(s_runTimeout);
        using var killRegistration = timeoutCts.Token.Register(() => TryKill(process));

        async Task ReadAsync(StreamReader reader)
        {
            try
            {
                // SteamCMD writes the Steam Guard prompt without a line break and then waits for
                // the code, so lines can't be the unit of reading: the buffer is tested for the
                // prompt as it grows, and a line is recorded only when it is complete.
                var lineBuffer = new StringBuilder();
                var readBuffer = new char[4096];
                while (true)
                {
                    int readCount = await reader.ReadAsync(readBuffer.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
                    if (readCount <= 0)
                    {
                        break;
                    }
                    for (int i = 0; i < readCount; i++)
                    {
                        char c = readBuffer[i];
                        if (c == '\n')
                        {
                            AddOutputLine(lineBuffer.ToString().TrimEnd('\r'));
                            lineBuffer.Clear();
                        }
                        else
                        {
                            lineBuffer.Append(c);
                        }
                    }
                    if (lineBuffer.Length > 0)
                    {
                        await HandlePromptAsync(lineBuffer).ConfigureAwait(false);
                    }
                }
                if (lineBuffer.Length > 0)
                {
                    AddOutputLine(lineBuffer.ToString());
                }
            }
            catch
            {
                // SteamCMD waits on its input after a prompt that can't be answered (a missing
                // cached login), so the wait below would never see it exit. The kill only unblocks
                // that wait; the exit is still confirmed there before the run lock is released.
                TryKill(process);
                throw;
            }
        }

        void AddOutputLine(string line)
        {
            if (line.Length == 0)
            {
                return;
            }
            lock (outputLines)
            {
                outputLines.Add(line);
                if (outputLines.Count > MaxCapturedOutputLineCount)
                {
                    outputLines.RemoveAt(0);
                }
            }
            Log.Debug("SteamCMD: {Line}", line);
        }

        async Task HandlePromptAsync(StringBuilder lineBuffer)
        {
            string text = lineBuffer.ToString();
            if (s_passwordPromptRegex.IsMatch(text))
            {
                // The login of the account is not cached on this computer. Asking for the password
                // here would mean storing it, so the user does the login in SteamCMD itself once.
                lineBuffer.Clear();
                throw new SteamCmdException(
                    $"SteamCMD has no cached login for the account \"{settings.UserName}\", so it asks for the password. " +
                    $"Run \"steamcmd +login {settings.UserName}\" once in a console, complete the Steam Guard verification, and try again. " +
                    "FireAxe never stores the password.");
            }
            if (!s_steamGuardPromptRegex.IsMatch(text))
            {
                return;
            }
            lineBuffer.Clear();

            // The prompt arrives while SteamCMD waits for the code on stdin. Writing the code is
            // the only way forward; every other command was given as an argument, so nothing else
            // can be consumed by mistake.
            steamGuardPromptCount++;
            if (steamGuardPromptCount > MaxSteamGuardPromptCount)
            {
                throw new SteamCmdException("Steam asked for a Steam Guard code too many times. Check the account in the settings.");
            }
            Log.Information("SteamCMD asks for a Steam Guard code: {Prompt}", text);
            var code = await requestSteamGuardCode(new SteamGuardCodeRequest(text, steamGuardPromptCount), timeoutCts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(code))
            {
                throw new SteamCmdException("The Steam Guard code was not entered.");
            }
            await process.StandardInput.WriteLineAsync(code.Trim()).ConfigureAwait(false);
        }

        // SteamCMD prints no usable progress, so the size of the directory it fills is measured
        // instead; this is what the download list shows.
        async Task ReportProgressAsync()
        {
            if (progress is null)
            {
                return;
            }
            string contentPath = GetWorkshopContentPath(exePath, appId, publishedFileId);
            long lastBytes = 0;
            long lastTicks = Environment.TickCount64;
            while (!process.HasExited)
            {
                try
                {
                    await Task.Delay(1000, timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                if (process.HasExited)
                {
                    return;
                }
                long bytes = GetDirectorySize(contentPath);
                long now = Environment.TickCount64;
                double seconds = Math.Max((now - lastTicks) / 1000.0, 0.001);
                progress(new SteamCmdDownloadProgress(bytes, Math.Max(0, (bytes - lastBytes) / seconds)));
                lastBytes = bytes;
                lastTicks = now;
            }
        }

        var readTasks = Task.WhenAll(ReadAsync(process.StandardOutput), ReadAsync(process.StandardError));
        try
        {
            await Task.WhenAll(readTasks, process.WaitForExitAsync(timeoutCts.Token), ReportProgressAsync()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Whatever went wrong, SteamCMD has to be gone before the run lock is released: Kill
            // only requests the termination, and the next instance must not overlap this one.
            await TerminateAsync(process, processOwner).ConfigureAwait(false);
            if (ex is SteamCmdException)
            {
                throw;
            }
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            if (timeoutCts.IsCancellationRequested)
            {
                throw new SteamCmdException($"SteamCMD did not finish within {s_runTimeout.TotalMinutes:0} minutes.", ex);
            }
            throw new SteamCmdException($"SteamCMD failed: {ex.Message}", ex);
        }

        string output;
        lock (outputLines)
        {
            output = string.Join('\n', outputLines);
        }
        return output;
    }

    private static string BuildFailureMessage(string output, ulong publishedFileId)
    {
        string tail = Tail(output);
        if (s_invalidPasswordRegex.IsMatch(output))
        {
            return $"Steam rejected the Steam account name or password.\n{tail}";
        }
        if (s_noConnectionRegex.IsMatch(output))
        {
            return $"Steam refused the download of the item {publishedFileId}. The item usually requires a Steam account that owns the game.\n{tail}";
        }
        return $"SteamCMD could not download the item {publishedFileId}.\n{tail}";
    }

    private static string Tail(string output)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join('\n', lines.TakeLast(TailLineCount));
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Exception occurred during killing the SteamCMD process.");
        }
    }

    /// <summary>
    /// Kills SteamCMD and waits until it has really exited. <see cref="Process.Kill(bool)"/> only
    /// requests the termination; the process keeps running until the system gets to it, and its
    /// last writes to the SteamCMD directory must not overlap the next instance.
    /// </summary>
    private static async Task TerminateAsync(Process process, ProcessOwner owner)
    {
        TryKill(process);
        try
        {
            await process.WaitForExitAsync().WaitAsync(s_killExitTimeout).ConfigureAwait(false);
            return;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "SteamCMD (pid {ProcessId}) did not confirm its exit after it was killed.", process.Id);
        }

        // The installation stays guarded by the process itself: only an exit observed on its own
        // handle releases the guard. The run hands the process over, so it is disposed here and
        // nowhere else.
        owner.Transfer();
        s_unconfirmedProcess = process;
    }

    /// <summary>
    /// Waits a little for a killed SteamCMD whose exit is still unconfirmed. Nothing may run, and
    /// no manifest may be rewritten, while it is alive: two instances of one installation
    /// overwrite each other's records. When it does not go away, or its state cannot be read, the
    /// run fails instead of assuming that it is gone.
    /// </summary>
    private static async Task WaitForUnconfirmedProcessAsync(CancellationToken cancellationToken)
    {
        Process? process = s_unconfirmedProcess;
        if (process is null)
        {
            return;
        }

        Log.Warning("Waiting for the SteamCMD process {ProcessId}, which was killed but has not exited yet.", process.Id);
        try
        {
            await process.WaitForExitAsync(cancellationToken).WaitAsync(s_killExitTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new SteamCmdException(
                $"The SteamCMD process {process.Id} was killed but is still running. Close it and try again; two instances must not share one SteamCMD installation.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A query that fails is not an exit: the guard stays closed until the process ends.
            throw new SteamCmdException(
                $"The state of the killed SteamCMD process {process.Id} could not be determined. Close it and try again; two instances must not share one SteamCMD installation.",
                ex);
        }

        ClearUnconfirmedProcess(process);
    }

    /// <summary>
    /// True when a killed SteamCMD is still alive. Touching its directory or its manifest then
    /// risks fighting with it, so the caller has to leave them alone. Only an exit observed on the
    /// process handle clears the guard; a process whose state cannot be read counts as alive.
    /// </summary>
    private static bool IsUnconfirmedProcessRunning()
    {
        Process? process = s_unconfirmedProcess;
        if (process is null)
        {
            return false;
        }

        bool hasExited;
        try
        {
            hasExited = process.HasExited;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "The exit of the SteamCMD process {ProcessId} could not be determined.", process.Id);
            return true;
        }

        if (!hasExited)
        {
            return true;
        }

        ClearUnconfirmedProcess(process);
        return false;
    }

    private static void ClearUnconfirmedProcess(Process process)
    {
        s_unconfirmedProcess = null;
        process.Dispose();
    }

    /// <summary>
    /// Owns the SteamCMD process of one run. Disposing it disposes the process, unless the process
    /// was handed over to <see cref="s_unconfirmedProcess"/> because its exit could not be
    /// confirmed; that field then disposes it once the exit is confirmed, so it is disposed once.
    /// </summary>
    private sealed class ProcessOwner : IDisposable
    {
        private bool _transferred;

        public ProcessOwner(Process process)
        {
            Process = process;
        }

        public Process Process { get; }

        public void Transfer()
        {
            _transferred = true;
        }

        public void Dispose()
        {
            if (!_transferred)
            {
                Process.Dispose();
            }
        }
    }

    private static long GetDirectorySize(string directoryPath)
    {
        try
        {
            if (!Directory.Exists(directoryPath))
            {
                return 0;
            }
            long size = 0;
            foreach (string file in Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories))
            {
                try
                {
                    size += new FileInfo(file).Length;
                }
                catch (Exception)
                {
                }
            }
            return size;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Exception occurred during measuring the SteamCMD content directory: {Path}", directoryPath);
            return 0;
        }
    }

    private static string GetExecutableDirectory(string executablePath)
    {
        return Path.GetDirectoryName(Path.GetFullPath(executablePath)) ?? ".";
    }

    private static IEnumerable<string> EnumerateExecutableCandidates(string? configuredPath)
    {
        string executableFileName = OperatingSystem.IsWindows()
            ? WindowsExecutableFileName
            : UnixExecutableFileName;

        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            string path = configuredPath.Trim();
            // A directory means "the SteamCMD installation is here"; a file is the executable.
            yield return Directory.Exists(path) ? Path.Join(path, executableFileName) : path;
        }

        yield return Path.Join(AppContext.BaseDirectory, "steamcmd", executableFileName);

        string? pathVariable = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathVariable))
        {
            foreach (string directory in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                yield return Path.Join(directory, executableFileName);
            }
        }

        if (OperatingSystem.IsWindows())
        {
            foreach (char drive in "CDEFG")
            {
                yield return $"{drive}:\\steamcmd\\{executableFileName}";
            }

            string? localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                // The WinGet package puts it here; the Links folder is the shim on PATH.
                yield return Path.Join(localAppData, "Microsoft", "WinGet", "Links", executableFileName);
                string packagesDirectory = Path.Join(localAppData, "Microsoft", "WinGet", "Packages");
                if (Directory.Exists(packagesDirectory))
                {
                    foreach (string directory in EnumerateDirectoriesSafely(packagesDirectory, "Valve.SteamCMD_*"))
                    {
                        yield return Path.Join(directory, executableFileName);
                    }
                }
            }
        }
        else
        {
            yield return "/usr/bin/steamcmd";
            yield return "/usr/games/steamcmd";
            yield return Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "steamcmd", executableFileName);
        }
    }

    private static IEnumerable<string> EnumerateDirectoriesSafely(string directory, string pattern)
    {
        try
        {
            return Directory.EnumerateDirectories(directory, pattern).ToArray();
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Exception occurred during enumerating the directories: {Pattern} in {Directory}", pattern, directory);
            return [];
        }
    }
}