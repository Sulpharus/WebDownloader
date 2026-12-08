using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using WebDownloader.Core;

namespace WebDownloader;

/// <summary>Row in the list. Polled by the main window's timer rather than pushed, so bursts of progress cost nothing.</summary>
public sealed class DownloadViewModel : INotifyPropertyChanged
{
    public DownloadViewModel(DownloadItem item)
    {
        Item = item;
        Refresh();
    }

    public DownloadItem Item { get; }

    private string _name = "";
    public string Name { get => _name; private set => Set(ref _name, value); }

    private string _sizeText = "";
    public string SizeText { get => _sizeText; private set => Set(ref _sizeText, value); }

    private double _progress;
    public double Progress { get => _progress; private set => Set(ref _progress, value); }

    private string _progressText = "";
    public string ProgressText { get => _progressText; private set => Set(ref _progressText, value); }

    private bool _isIndeterminate;
    public bool IsIndeterminate { get => _isIndeterminate; private set => Set(ref _isIndeterminate, value); }

    private string _speedText = "";
    public string SpeedText { get => _speedText; private set => Set(ref _speedText, value); }

    private string _etaText = "";
    public string EtaText { get => _etaText; private set => Set(ref _etaText, value); }

    private string _statusText = "";
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }

    private string _connectionsText = "";
    public string ConnectionsText { get => _connectionsText; private set => Set(ref _connectionsText, value); }

    private DownloadStatus _state;
    public DownloadStatus State { get => _state; private set => Set(ref _state, value); }

    private string _tooltip = "";
    public string Tooltip { get => _tooltip; private set => Set(ref _tooltip, value); }

    private bool _refreshedOnce;

    public void Refresh()
    {
        var i = Item;
        // Completed/failed/paused rows don't change on their own; skip rebuilding their strings every tick.
        if (_refreshedOnce && i.Status == _state
            && i.Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Paused
            && i.FileName == _lastFileName) return;
        _refreshedOnce = true;
        _lastFileName = i.FileName;
        long done = i.DownloadedBytes;
        long total = i.TotalBytes;
        bool active = i.Status == DownloadStatus.Downloading;

        Name = i.FileName ?? FileNameHelper.FromUrl(i.Url);
        State = i.Status;

        if (i.Status == DownloadStatus.Completed) SizeText = total >= 0 ? Format.Bytes(total) : "";
        else if (total > 0) SizeText = $"{Format.Bytes(done)} / {Format.Bytes(total)}";
        else SizeText = done > 0 ? Format.Bytes(done) : "";

        Progress = i.Status == DownloadStatus.Completed ? 100 : total > 0 ? done * 100.0 / total : 0;
        ProgressText = i.Status == DownloadStatus.Completed || total > 0 ? $"{Progress:0.0}%" : "";
        IsIndeterminate = active && total < 0;

        double speed = i.BytesPerSecond;
        SpeedText = active ? Format.Speed(speed) : "";
        EtaText = active && total > 0 && speed > 1 ? Format.Duration(TimeSpan.FromSeconds((total - done) / speed)) : "";
        ConnectionsText = active && i.ActiveConnections > 0 ? i.ActiveConnections.ToString() : "";

        StatusText = i.Status switch
        {
            DownloadStatus.Downloading => i.StatusDetail ?? "Downloading",
            DownloadStatus.Queued => "Queued",
            DownloadStatus.Paused => "Paused",
            DownloadStatus.Completed => "Completed",
            DownloadStatus.Failed => "Failed: " + i.Error,
            DownloadStatus.Waiting => WaitingText(i),
            _ => i.Status.ToString(),
        };
        Tooltip = $"{i.Url}\n→ {i.FullPath ?? i.Directory}" + (i.Error is { } e ? $"\n\n{e}" : "");
    }

    private string? _lastFileName;

    private static string WaitingText(DownloadItem i)
    {
        var left = i.NextRetryUtc is { } at ? at - DateTime.UtcNow : TimeSpan.Zero;
        var when = left.TotalSeconds >= 1 ? $"in {Format.Duration(left)}" : "now";
        return $"Reconnecting {when} — {i.Error}";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
