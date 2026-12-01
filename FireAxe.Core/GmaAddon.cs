using Serilog;
using System;
using System.ComponentModel;
using System.Threading.Tasks;

namespace FireAxe;

/// <summary>
/// An addon stored as a single GMA archive ("Garry's Mod Addon") inside the library directory.
/// Only Garry's Mod mounts this format: the engine loads a <c>.gma</c> that sits inside a
/// subfolder of <c>garrysmod/addons</c>.
/// </summary>
public class GmaAddon : AddonNode
{
    private readonly WeakReference<GmaFileInfo?> _fileInfo = new(null);

    protected GmaAddon()
    {
        PropertyChanged += OnPropertyChanged;
    }

    public override Type SaveType => typeof(GmaAddonSave);

    public override bool RequireFile => true;

    public override string FileExtension => ".gma";

    public override bool CanGetSuggestedName => true;

    public Task? CheckGmaValidityTask { get; private set => NotifyAndSetIfChanged(ref field, value); } = null;

    /// <summary>The parsed header and file table of the archive, or null when unreadable.</summary>
    public GmaFileInfo? RetrieveInfo()
    {
        this.ThrowIfInvalid();

        if (!_fileInfo.TryGetTarget(out var fileInfo))
        {
            GmaUtils.TryReadFileTable(FullFilePath, out fileInfo);
            _fileInfo.SetTarget(fileInfo);
        }
        return fileInfo;
    }

    public override Task<string?> TryGetSuggestedNameAsync(object? arg = null, CancellationToken cancellationToken = default)
    {
        this.ThrowIfInvalid();

        if (RetrieveInfo()?.Name is { } name)
        {
            name = SanitizeName(name, out bool empty);
            if (!empty)
            {
                return Task.FromResult<string?>(name);
            }
        }

        return Task.FromResult<string?>(null);
    }

    public Task CheckGmaValidity()
    {
        this.ThrowIfInvalid();

        if (CheckGmaValidityTask is { IsCompleted: false })
        {
            return CheckGmaValidityTask;
        }

        Task GetTask()
        {
            var addonTaskCreator = this.GetValidTaskCreator();
            return Task.Run(async () =>
            {
                InvalidGmaFileProblem? problem = null;
                try
                {
                    if (File.Exists(FullFilePath) && !GmaUtils.TryReadFileTable(FullFilePath, out _))
                    {
                        problem = new(this);
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Exception occurred during checking the GMA file: {FilePath}", FullFilePath);
                    problem = new(this);
                }
                await addonTaskCreator.StartNew(self => self.SetProblem(problem)).ConfigureAwait(false);
            });
        }

        var checkTask = GetTask();
        CheckGmaValidityTask = checkTask;
        checkTask.ContinueWith(_ =>
        {
            if (CheckGmaValidityTask == checkTask)
            {
                CheckGmaValidityTask = null;
            }
        }, Root.TaskScheduler);

        return checkTask;
    }

    protected override void OnPostCheck(Action<Task> taskSubmitter)
    {
        base.OnPostCheck(taskSubmitter);

        taskSubmitter(CheckGmaValidity());
    }

    protected override long? GetFileSize()
    {
        var path = FullFilePath;

        try
        {
            if (File.Exists(path))
            {
                return new FileInfo(path).Length;
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Exception occurred during GmaAddon.GetFileSize.");
        }

        return null;
    }

    protected override Task<byte[]?> DoGetImageAsync(CancellationToken cancellationToken)
    {
        var path = FullFilePath;
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return GmaUtils.GetAddonImage(path);
        }, cancellationToken);
    }

    protected override void OnClearCaches()
    {
        base.OnClearCaches();

        _fileInfo.SetTarget(null);
    }

    protected override Task OnDestroyAsync()
    {
        var tasks = new List<Task>();

        if (CheckGmaValidityTask is { } task)
        {
            tasks.Add(task);
        }

        var baseTask = base.OnDestroyAsync();
        tasks.Add(baseTask);

        return TaskUtils.WhenAllIgnoreCanceled(tasks);
    }

    private void OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        var name = e.PropertyName;
        if (name == nameof(FullFilePath))
        {
            NotifyImageChanged();
        }
    }
}
