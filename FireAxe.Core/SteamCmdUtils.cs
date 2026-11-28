using Serilog;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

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

    // SteamCMD keeps its state (its own copy of the client, its login ticket) in its directory,
    // so two instances must never run at the same time.
    private static readonly SemaphoreSlim s_runLock = new(1, 1);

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

        return Path.Join(GetExecutableDirectory(executablePath), "steamapps", "workshop", "content", appId.ToString(), publishedFileId.ToString());
    }

    /// <summary>
    /// Downloads one workshop item and returns the directory that holds its files. Runs SteamCMD
    /// with the configured account (anonymously when no account is set) and asks
    /// <paramref name="requestSteamGuardCode"/> when Steam wants a verification code.
    /// </summary>
    public static async Task<string> DownloadWorkshopItemAsync(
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
        try
        {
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
            return contentPath;
        }
        finally
        {
            s_runLock.Release();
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

        using var process = new Process() { StartInfo = startInfo };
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
                    int readCount = await reader.ReadAsync(readBuffer.AsMemory(), cancellationToken).ConfigureAwait(false);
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
            catch (Exception)
            {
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
            var code = await requestSteamGuardCode(new SteamGuardCodeRequest(text, steamGuardPromptCount), cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(code))
            {
                throw new SteamCmdException("The Steam Guard code was not entered.");
            }
            await process.StandardInput.WriteLineAsync(code.Trim()).ConfigureAwait(false);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(s_runTimeout);
        using var killRegistration = timeoutCts.Token.Register(() => TryKill(process));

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
        catch (Exception ex) when (ex is not SteamCmdException)
        {
            TryKill(process);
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