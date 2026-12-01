using Serilog;
using SteamDatabase.ValvePak;
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;

namespace FireAxe;

public abstract class VpkAddon : AddonNode
{
    private readonly WeakReference<VpkAddonInfo?> _addonInfo = new(null);

    protected VpkAddon()
    {
        PropertyChanged += OnPropertyChanged;
    }

    public abstract string? VpkFilePath
    {
        get;
    }

    /// <summary>
    /// Keeps the <c>_dir</c> suffix of a multi-part VPK's name: the engine recognizes the
    /// directory file by it, and the file name is the node name plus <c>.vpk</c>.
    /// </summary>
    protected override string NormalizeName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        if (VpkFilePath is not { } vpkPath || !VpkUtils.TryGetDirectoryVpkStem(vpkPath, out _)
            || name.EndsWith("_dir", StringComparison.OrdinalIgnoreCase))
        {
            return name;
        }
        return name + "_dir";
    }

    /// <summary>
    /// The data chunks of a multi-part VPK. The engine resolves them from the directory file's
    /// stem, so a chunk follows the directory file as <c>&lt;stem&gt;_NNN.vpk</c>.
    /// </summary>
    protected override IEnumerable<(string Path, string Name)> EnumerateContentChunks(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        if (VpkFilePath is not { } vpkPath || !VpkUtils.TryGetDirectoryVpkStem(vpkPath, out _))
        {
            yield break;
        }
        string stem = name.EndsWith("_dir", StringComparison.OrdinalIgnoreCase)
            ? name[..^"_dir".Length]
            : name;
        foreach (var (chunkPath, index) in VpkUtils.EnumerateVpkDataChunks(vpkPath))
        {
            yield return (chunkPath, $"{stem}_{index}.vpk");
        }
    }

    public override Type SaveType => typeof(VpkAddonSave);

    public override bool RequireFile => true;

    public override bool CanGetSuggestedName => true;

    public Task? CheckVpkValidityTask { get; private set => NotifyAndSetIfChanged(ref field, value); } = null;

    public VpkAddonInfo? RetrieveInfo()
    {
        this.ThrowIfInvalid();

        if (!_addonInfo.TryGetTarget(out var addonInfo))
        {
            if (TryCreatePackage(VpkFilePath, out var pak))
            {
                using (pak)
                {
                    addonInfo = Root.Game.MetadataProvider?.GetAddonInfo(pak);
                    _addonInfo.SetTarget(addonInfo);
                }
            }
        }
        return addonInfo;
    }

    public override Task<string?> TryGetSuggestedNameAsync(object? arg = null, CancellationToken cancellationToken = default)
    {
        this.ThrowIfInvalid();

        if (RetrieveInfo()?.Title is { } title)
        {
            title = SanitizeName(title, out bool empty);
            if (!empty)
            {
                return Task.FromResult<string?>(title);
            }
        }

        return Task.FromResult<string?>(null);
    }

    public Task CheckVpkValidity()
    {
        this.ThrowIfInvalid();

        if (CheckVpkValidityTask is { IsCompleted: false })
        {
            return CheckVpkValidityTask;
        }

        Task GetTask()
        {
            var vpkPath = VpkFilePath;
            if (vpkPath is null)
            {
                InvalidateProblem<InvalidVpkFileProblem>();
                return Task.CompletedTask;
            }
            var addonTaskCreator = this.GetValidTaskCreator();
            return Task.Run(async () =>
            {
                InvalidVpkFileProblem? problem = null;
                bool exist = false;
                try
                {
                    exist = File.Exists(vpkPath);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Exception occurred during checking the existence of the file: {FilePath}", vpkPath);
                }
                if (exist)
                {
                    try
                    {
                        using var pak = new Package();
                        pak.Read(vpkPath);
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "Exception occurred during reading the VPK file: {VpkPath}", vpkPath);
                        problem = new(this);
                    }
                }
                await addonTaskCreator.StartNew(self => self.SetProblem(problem)).ConfigureAwait(false);
            });
        }

        var checkTask = GetTask();
        CheckVpkValidityTask = checkTask;
        checkTask.ContinueWith(_ =>
        {
            if (CheckVpkValidityTask == checkTask)
            {
                CheckVpkValidityTask = null;
            }
        }, Root.TaskScheduler);

        return checkTask;
    }

    protected override void OnPostCheck(Action<Task> taskSubmitter)
    {
        base.OnPostCheck(taskSubmitter);

        taskSubmitter(CheckFileValidity());
    }

    /// <summary>
    /// Checks the payload file. Derived classes that carry several payload shapes dispatch on
    /// the shape the item currently holds.
    /// </summary>
    protected virtual Task CheckFileValidity() => CheckVpkValidity();

    protected override long? GetFileSize()
    {
        var path = VpkFilePath;
        if (path == null)
        {
            return null;
        }

        try
        {
            if (File.Exists(path))
            {
                return new FileInfo(path).Length;
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Exception occurred during VpkAddon.GetFileSize.");
        }

        return null;
    }

    protected override Task<byte[]?> DoGetImageAsync(CancellationToken cancellationToken)
    {
        string? vpkPath = VpkFilePath;
        if (vpkPath == null)
        {
            return Task.FromResult<byte[]?>(null);
        }
        return Task.Run(() =>
        {
            if (TryCreatePackage(vpkPath, out var pak))
            {
                using (pak)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return Root.Game.MetadataProvider?.GetAddonImage(pak);
                }
            }
            return null;
        }, cancellationToken);
    }

    protected override void OnClearCaches()
    {
        base.OnClearCaches();

        _addonInfo.SetTarget(null);
    }

    protected override Task OnDestroyAsync()
    {
        var tasks = new List<Task>();

        if (CheckVpkValidityTask is { } task)
        {
            tasks.Add(task);
        }

        var baseTask = base.OnDestroyAsync();
        tasks.Add(baseTask);

        return TaskUtils.WhenAllIgnoreCanceled(tasks);
    }

    private static bool TryCreatePackage(string? path, [NotNullWhen(true)] out Package? pak)
    {
        pak = null;
        if (path == null)
        {
            return false;
        }
        // A stale record can point at a directory; Windows reports reading one as a file as
        // "access denied", which is not worth an exception in the log.
        if (Directory.Exists(path))
        {
            Log.Debug("The VPK path is a directory and holds no VPK: {Path}", path);
            return false;
        }
        try
        {
            pak = new Package();
            pak.Read(path);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Exception in VpkAddon.TryCreatePackage.");
            if (pak != null)
            {
                pak.Dispose();
                pak = null;
            }
            return false;
        }
    }

    private void OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        var name = e.PropertyName;
        if (name == nameof(VpkFilePath))
        {
            NotifyImageChanged();
        }
    }
}
