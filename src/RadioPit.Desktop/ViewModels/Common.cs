using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RadioPit.Core.Models;

namespace RadioPit.Desktop.ViewModels;

public abstract class ViewModelBase : ObservableObject;

public static class Ui
{
    public static void Post(Action a) { if (Dispatcher.UIThread.CheckAccess()) a(); else Dispatcher.UIThread.Post(a); }

    public static string Quality(string? codec, int? bitrate, bool? lossless)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(codec)) parts.Add(codec.ToUpperInvariant());
        if (lossless == true) parts.Add("Lossless");
        else if (bitrate is > 0) parts.Add($"{bitrate} kbps");
        return string.Join(" · ", parts);
    }

    public static string Ago(DateTimeOffset t)
    {
        var d = DateTimeOffset.UtcNow - t;
        if (d.TotalMinutes < 1) return "just now";
        if (d.TotalMinutes < 60) return $"{(int)d.TotalMinutes} min ago";
        if (d.TotalHours < 24) return $"{(int)d.TotalHours} h ago";
        return t.ToLocalTime().ToString("ddd HH:mm");
    }
}

public enum Page { Library, Discover, History, Devices, Settings }

// ----------------------------------------------------------------- dialogs

public abstract partial class DialogViewModel : ViewModelBase
{
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string? _message;
    [ObservableProperty] private string _confirmText = "OK";
    [ObservableProperty] private bool _isDanger;
    [ObservableProperty] private string? _error;
    public string CancelText { get; init; } = "Cancel";
    public bool ShowCancel { get; init; } = true;
    public abstract void Cancel();
}

public sealed partial class ConfirmDialogViewModel : DialogViewModel
{
    public TaskCompletionSource<bool> Result { get; } = new();
    [RelayCommand] void Confirm() => Result.TrySetResult(true);
    [RelayCommand] public override void Cancel() => Result.TrySetResult(false);
}

public sealed partial class PromptDialogViewModel : DialogViewModel
{
    [ObservableProperty] private string _text = "";
    public string? Watermark { get; init; }
    public TaskCompletionSource<string?> Result { get; } = new();
    [RelayCommand] void Confirm() { if (!string.IsNullOrWhiteSpace(Text)) Result.TrySetResult(Text.Trim()); }
    [RelayCommand] public override void Cancel() => Result.TrySetResult(null);
}

public sealed record StationEdit(string Name, string Url, string? PlaylistId, string? IconUrl);

public sealed partial class StationDialogViewModel : DialogViewModel
{
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _url = "";
    [ObservableProperty] private string _iconUrl = "";
    [ObservableProperty] private PlaylistChoice? _playlist;
    [ObservableProperty] private bool _isFindingLogo;
    public List<PlaylistChoice> Playlists { get; init; } = [];
    public TaskCompletionSource<StationEdit?> Result { get; } = new();
    /// <summary>(stream url, name) → logo url or null. Looks the station up in the directory.</summary>
    public Func<string, string, Task<string?>>? FindLogo { get; init; }
    public string? IconPreview => Core.Security.UrlGuard.TryParse(IconUrl, out var u) ? u.ToString() : null;
    partial void OnIconUrlChanged(string value) => OnPropertyChanged(nameof(IconPreview));

    [RelayCommand]
    async Task FindLogoAsync()
    {
        if (FindLogo is null || IsFindingLogo) return;
        if (!Core.Security.UrlGuard.TryParse(Url, out _) && string.IsNullOrWhiteSpace(Name)) { Error = "Enter the stream address or name first."; return; }
        IsFindingLogo = true; Error = null;
        try
        {
            var found = await FindLogo(Url.Trim(), Name.Trim());
            if (found is null) Error = "No logo found in the station directory. You can paste a logo address instead.";
            else IconUrl = found;
        }
        catch { Error = "Couldn't reach the station directory."; }
        finally { IsFindingLogo = false; }
    }

    [RelayCommand]
    void Confirm()
    {
        if (string.IsNullOrWhiteSpace(Name)) { Error = "Give the station a name."; return; }
        if (!Core.Security.UrlGuard.TryParse(Url, out _)) { Error = "The stream address must start with http:// or https://"; return; }
        if (!string.IsNullOrWhiteSpace(IconUrl) && !Core.Security.UrlGuard.TryParse(IconUrl, out _)) { Error = "The logo address must start with http:// or https://"; return; }
        Result.TrySetResult(new StationEdit(Name.Trim(), Url.Trim(), Playlist?.Id, string.IsNullOrWhiteSpace(IconUrl) ? null : IconUrl.Trim()));
    }
    [RelayCommand] public override void Cancel() => Result.TrySetResult(null);
}

public sealed record PlaylistChoice(string? Id, string Name)
{
    public override string ToString() => Name;
}

public sealed partial class KeyDialogViewModel : DialogViewModel
{
    public string Key { get; init; } = "";
    public TaskCompletionSource<bool> Result { get; } = new();
    [RelayCommand] void Confirm() => Result.TrySetResult(true);
    [RelayCommand] public override void Cancel() => Result.TrySetResult(true);
}

public sealed record Shortcut(string Keys, string Action);

public sealed partial class ShortcutsDialogViewModel : DialogViewModel
{
    public IReadOnlyList<Shortcut> Items { get; } =
    [
        new("Space", "Play / stop"),
        new("S", "Stop"),
        new("N  ·  P", "Next / previous station"),
        new("↑  ·  ↓", "Volume up / down"),
        new("M", "Mute / unmute"),
        new("/  ·  Ctrl+F", "Search your stations"),
        new("A", "Add a station"),
        new("V", "Now playing view"),
        new("F", "Full-screen visualizer"),
        new("←  ·  →", "Change the visualizer (when it is open)"),
        new("F11", "Full screen"),
        new("T", "Sleep timer: off, 15, 30, 60 min"),
        new("Esc", "Close the visualizer / leave full screen"),
        new("?  ·  F1", "This list"),
    ];
    public TaskCompletionSource<bool> Result { get; } = new();
    [RelayCommand] void Confirm() => Result.TrySetResult(true);
    [RelayCommand] public override void Cancel() => Result.TrySetResult(true);
}
