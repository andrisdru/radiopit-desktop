using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RadioPit.Core.Library;
using RadioPit.Core.Models;

namespace RadioPit.Desktop.ViewModels;

public sealed partial class StationItemViewModel(MainViewModel main, Station station) : ViewModelBase
{
    [ObservableProperty] private Station _station = station;
    [ObservableProperty] private bool _isCurrent;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private bool _isConnecting;

    public string Name => Station.Name;
    public string? IconUrl => Station.IconUrl;
    public string Detail => Ui.Quality(Station.Codec, Station.Bitrate, Station.Lossless);
    public bool IsLossless => Station.Lossless == true;
    public string Initial => string.IsNullOrWhiteSpace(Station.Name) ? "?" : Station.Name.Trim()[..1].ToUpperInvariant();

    partial void OnStationChanged(Station value)
    {
        OnPropertyChanged(nameof(Name)); OnPropertyChanged(nameof(IconUrl)); OnPropertyChanged(nameof(Detail));
        OnPropertyChanged(nameof(IsLossless)); OnPropertyChanged(nameof(Initial));
    }

    [RelayCommand] Task Play() => main.PlayStationAsync(Station);
    [RelayCommand] Task Edit() => main.Library.EditStationAsync(Station);
    [RelayCommand] Task Delete() => main.Library.DeleteStationAsync(Station);
    [RelayCommand] Task MoveUp() => main.Library.MoveAsync(Station, -1);
    [RelayCommand] Task MoveDown() => main.Library.MoveAsync(Station, +1);
    [RelayCommand] Task CopyUrl() => main.CopyAsync(Station.Url, "Stream address copied");
    [RelayCommand] Task Info() => main.ShowStationInfoAsync(Station.Name, Station.Url, Station.IconUrl, Station.Codec, Station.Bitrate, Station.Lossless);
}

public sealed class StationGroupViewModel(string title, string? playlistId, List<StationItemViewModel> stations)
{
    public string Title { get; } = title;
    public string? PlaylistId { get; } = playlistId;
    public List<StationItemViewModel> Stations { get; } = stations;
    public string CountText => Stations.Count == 1 ? "1 station" : $"{Stations.Count} stations";
}

public sealed partial class PlaylistItemViewModel(MainViewModel main, Playlist? playlist, int count, bool isAll = false) : ViewModelBase
{
    [ObservableProperty] private bool _isSelected;
    public Playlist? Playlist { get; } = playlist;
    public bool IsAll { get; } = isAll;
    public string? Id => Playlist?.Id;
    public string Name => IsAll ? "All stations" : Playlist?.Name ?? PlaylistGroup.UncategorizedName;
    public int Count { get; } = count;
    public bool IsPublic => Playlist?.IsPublic == true;
    public bool IsEditable => Playlist is not null;
    public string Key => IsAll ? "*" : Playlist?.Id ?? "-";

    [RelayCommand] void Select() => main.SelectPlaylist(Key);
    [RelayCommand] Task Rename() => main.Library.RenamePlaylistAsync(Playlist!);
    [RelayCommand] Task Delete() => main.Library.DeletePlaylistAsync(Playlist!);
    [RelayCommand] Task ToggleShare() => main.Library.ToggleShareAsync(Playlist!);
    [RelayCommand] Task CopyShareLink() => main.Library.CopyShareLinkAsync(Playlist!);
    [RelayCommand] Task CopyM3uLink() => main.Library.CopyM3uLinkAsync();
    [RelayCommand] Task MoveUp() => main.Library.MovePlaylistAsync(Playlist!, -1);
    [RelayCommand] Task MoveDown() => main.Library.MovePlaylistAsync(Playlist!, +1);
}
