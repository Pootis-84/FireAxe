using System;
using System.Threading;
using System.Threading.Tasks;

namespace FireAxe;

/// <summary>
/// A workshop item download performed by SteamCMD, shown in the download list like any other
/// download. SteamCMD reports no progress of its own, so the bytes are measured from the content
/// directory it writes into. The password is never involved: SteamCMD logs in with its own cached
/// ticket.
/// </summary>
public sealed class SteamCmdDownloadItem : IDownloadItem
{
    private readonly object _lock = new();
    private readonly CancellationTokenSource _cancellation = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly string _url;
    private readonly string _filePath;
    private readonly long _totalBytes;

    private long _downloadedBytes = 0;
    private double _bytesPerSecondSpeed = 0;
    private DownloadStatus _status = DownloadStatus.Preparing;
    private Exception? _exception = null;
    private bool _disposed = false;

    public SteamCmdDownloadItem(string url, string filePath, long totalBytes)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(filePath);

        _url = url;
        _filePath = filePath;
        _totalBytes = Math.Max(0, totalBytes);
    }

    public string Url => _url;

    public string FilePath => _filePath;

    /// <summary>SteamCMD can't pause a download; the process would have to be suspended.</summary>
    public bool CanPause => false;

    /// <summary>Canceled by <see cref="Cancel"/>; SteamCMD kills the process and the item ends as canceled.</summary>
    public CancellationToken CancellationToken => _cancellation.Token;

    public long DownloadedBytes
    {
        get
        {
            lock (_lock)
            {
                return _downloadedBytes;
            }
        }
    }

    public long TotalBytes
    {
        get
        {
            lock (_lock)
            {
                return _totalBytes;
            }
        }
    }

    public double BytesPerSecondSpeed
    {
        get
        {
            lock (_lock)
            {
                return _bytesPerSecondSpeed;
            }
        }
    }

    public DownloadStatus Status
    {
        get
        {
            lock (_lock)
            {
                return _status;
            }
        }
    }

    public Exception Exception
    {
        get
        {
            lock (_lock)
            {
                if (_exception is null)
                {
                    throw new InvalidOperationException("exception not set");
                }
                return _exception;
            }
        }
    }

    /// <summary>Called by the downloader with the size of the content directory so far.</summary>
    public void ReportProgress(long downloadedBytes, double bytesPerSecondSpeed)
    {
        lock (_lock)
        {
            if (_disposed || _status.IsCompleted())
            {
                return;
            }
            _downloadedBytes = Math.Max(0, downloadedBytes);
            _bytesPerSecondSpeed = Math.Max(0, bytesPerSecondSpeed);
            if (_status == DownloadStatus.Preparing)
            {
                _status = DownloadStatus.Running;
            }
        }
    }

    /// <summary>Ends the item with a completed status.</summary>
    public void Complete(DownloadStatus status, Exception? exception = null)
    {
        if (!status.IsCompleted())
        {
            throw new ArgumentException("The status must be a completed one.", nameof(status));
        }

        lock (_lock)
        {
            if (_status.IsCompleted())
            {
                return;
            }
            _status = status;
            _exception = exception;
        }
        _completion.TrySetResult();
    }

    public void Pause()
    {
        throw new NotSupportedException("SteamCMD cannot pause a download.");
    }

    public void Resume()
    {
        throw new NotSupportedException("SteamCMD cannot pause a download.");
    }

    public void Cancel()
    {
        lock (_lock)
        {
            if (_status.IsCompleted())
            {
                return;
            }
            _status = DownloadStatus.Cancelled;
        }
        _completion.TrySetResult();
        _cancellation.Cancel();
    }

    public void Wait()
    {
        _completion.Task.GetAwaiter().GetResult();
    }

    public Task WaitAsync()
    {
        return _completion.Task;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }
        _cancellation.Dispose();
    }
}