using System;

namespace FireAxe;

public interface IDownloadItem : IDisposable
{
    string Url { get; }

    string FilePath { get; }

    /// <summary>
    /// Whether the download can be paused and resumed. A process-driven download (SteamCMD) can't,
    /// so its entry offers no pause control.
    /// </summary>
    bool CanPause { get; }

    long DownloadedBytes { get; }

    long TotalBytes { get; }

    double BytesPerSecondSpeed { get; }

    DownloadStatus Status { get; }

    Exception Exception { get; }

    void Pause();

    void Resume();

    void Cancel();

    void Wait();

    Task WaitAsync();
}
