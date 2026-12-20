using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RadioPit.Core;
using RadioPit.Core.Models;

namespace RadioPit.Desktop.ViewModels;

public sealed record InfoRow(string Label, string Value);

/// <summary>
/// The ⓘ panel of a station (the web's station details): what the public directory knows about the stream — website, place,
/// language, quality, popularity, tags. Works for a library station (looked up by its stream address) and for a Discover result
/// (already a directory entry).
/// </summary>
public sealed partial class StationInfoDialogViewModel : DialogViewModel
{
    readonly MainViewModel _main;
    public StationInfoDialogViewModel(MainViewModel main, string name, string streamUrl, string? favicon, string? codec, int? bitrate, bool? lossless)
    {
        _main = main;
        Title = string.IsNullOrWhiteSpace(name) ? "Station" : name.Trim();
        StreamUrl = streamUrl;
        Favicon = favicon;
        ConfirmText = "Close"; ShowCancel = false;
        _ownQuality = Ui.Quality(codec, bitrate, lossless);
    }

    readonly string _ownQuality;
    public string StreamUrl { get; }
    /// <summary>The logo shown at the top: the station's own, else the one the directory lists for it.</summary>
    [ObservableProperty] private string? _favicon;
    public string Initial => Title.Length > 0 ? Title[..1].ToUpperInvariant() : "?";
    public ObservableCollection<InfoRow> Rows { get; } = [];
    public ObservableCollection<string> TagChips { get; } = [];
    [ObservableProperty] private bool _isLoading = true;
    [ObservableProperty] private string? _notice;
    [ObservableProperty] private string? _website;
    public bool HasTags => TagChips.Count > 0;
    public bool HasWebsite => Website is not null;
    public TaskCompletionSource Result { get; } = new();

    partial void OnWebsiteChanged(string? value) => OnPropertyChanged(nameof(HasWebsite));

    [RelayCommand] void Confirm() => Result.TrySetResult();
    [RelayCommand] public override void Cancel() => Result.TrySetResult();
    [RelayCommand] Task OpenWebsite() => Website is null ? Task.CompletedTask : _main.OpenLinkAsync(Website);
    [RelayCommand] Task CopyStreamUrl() => _main.CopyAsync(StreamUrl, "Stream address copied");
    [RelayCommand]
    void SearchTag(string tag)
    {
        Result.TrySetResult();
        _main.Discover.SearchTag(tag);
    }

    public async Task LoadAsync(DirectoryStation? known)
    {
        try
        {
            var d = known;
            if (d is null)
            {
                try { d = await _main.Host.Directory.LookupAsync(StreamUrl); }
                catch (Exception e) { Log.Warn("station info: " + e.Message); Notice = "The station directory isn't reachable right now."; }
            }
            if (d is null)
            {
                Notice ??= "This stream isn't listed in the public station directory, so there's nothing more to show.";
                Rows.Add(new("Stream", StreamUrl));
                if (_ownQuality.Length > 0) Rows.Add(new("Quality", _ownQuality));
                return;
            }
            Website = Safe(d.Homepage);
            if (string.IsNullOrWhiteSpace(Favicon)) Favicon = Safe(d.Favicon);
            var place = string.Join(", ", new[] { d.Country }.Where(x => !string.IsNullOrWhiteSpace(x)));
            if (place.Length > 0) Rows.Add(new("Country", place));
            if (!string.IsNullOrWhiteSpace(d.Language)) Rows.Add(new("Language", string.Join(", ", d.Language!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Cap))));
            var q = Ui.Quality(d.Codec, d.Bitrate > 0 ? d.Bitrate : null, d.Tags?.Contains("lossless", StringComparison.OrdinalIgnoreCase) == true ? true : null);
            if (q.Length > 0) Rows.Add(new("Listed quality", q + (d.Hls == 1 ? " · HLS" : "")));
            else if (d.Hls == 1) Rows.Add(new("Format", "HLS"));
            if (d.Votes > 0) Rows.Add(new("Votes", d.Votes.ToString("N0")));
            if (d.Clickcount > 0) Rows.Add(new("Recent clicks", d.Clickcount.ToString("N0")));
            Rows.Add(new("Directory check", d.Lastcheckok == 1 ? "Online when last checked" : "Failed its last check"));
            Rows.Add(new("Stream", StreamUrl));
            foreach (var t in (d.Tags ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                         .Distinct(StringComparer.OrdinalIgnoreCase).Take(15)) TagChips.Add(t);
            OnPropertyChanged(nameof(HasTags));
        }
        finally { IsLoading = false; }
    }

    static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>The directory's homepage field is user-supplied: only real http(s) addresses become links.</summary>
    static string? Safe(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? u.ToString() : null;
}
