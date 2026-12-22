using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RadioPit.Core;
using RadioPit.Core.Directory;
using RadioPit.Core.Library;
using RadioPit.Core.Models;

namespace RadioPit.Desktop.ViewModels;

/// <summary>One of the quality chips (Any / 128+ / 192+ / 320+ / Lossless).</summary>
public sealed partial class QualityOption(string label, int value) : ObservableObject
{
    public string Label { get; } = label;
    /// <summary>0 = any, kbps = at least that many, -1 = lossless.</summary>
    public int Value { get; } = value;
    [ObservableProperty] private bool _isOn;
}

/// <summary>One active filter, shown as a removable chip above the results.</summary>
public sealed class FilterChip(string kind, string label)
{
    public string Kind { get; } = kind;
    public string Label { get; } = label;
}

/// <summary>
/// Discover, laid out like the web and Android search: debounced search, genre / country / language / quality filters,
/// popular or A–Z order, endless scrolling, a Browse view of tags, countries and languages, and the last search remembered.
/// </summary>
public sealed partial class DiscoverViewModel(MainViewModel main) : ViewModelBase
{
    const int PageSize = 50;
    const int TopCount = 100;
    static readonly string[] SortNames = ["Most popular", "A–Z"];

    CancellationTokenSource? _debounce;
    CancellationTokenSource? _inFlight;
    CancellationTokenSource? _browseDebounce;
    int _seq;          // a reply only counts if it belongs to the latest search (the web's rbSearchSeq)
    bool _loaded;
    bool _restoring;

    public ObservableCollection<DirectoryItemViewModel> Results { get; } = [];

    // ------------------------------------------------------------ Ask AI mode

    AskAiViewModel? _ai;
    /// <summary>Ask AI, the other mode of this page: its own state, see <see cref="AskAiViewModel"/>.</summary>
    public AskAiViewModel Ai => _ai ??= new AskAiViewModel(this, main);

    /// <summary>True once the server says Ask AI is on. Until then the page looks as it did before: no switch, nothing to explain.</summary>
    [ObservableProperty] private bool _aiAvailable;
    [ObservableProperty] private bool _isAiMode;

    partial void OnIsAiModeChanged(bool value)
    {
        if (!value) Ai.Cancel();   // leaving the mode ends a paid run nobody is waiting for
    }

    [RelayCommand] void ShowSearch() => IsAiMode = false;
    [RelayCommand] void ShowAi() { if (AiAvailable) IsAiMode = true; }

    /// <summary>
    /// Asks the server once whether Ask AI is on (kept for the session by the client; a failed check is asked again the next time
    /// the page opens), so a server that has it off, or one we cannot reach, simply shows no Ask AI.
    /// </summary>
    async Task CheckAiAsync()
    {
        try
        {
            var on = await main.Host.AiSearch.IsEnabledAsync();
            Ui.Post(() => { AiAvailable = on == true; if (on != true) IsAiMode = false; });
        }
        catch (Exception e) { Log.Warn("ai status: " + e.Message); }
    }

    /// <summary>A result row for a station (Search and Ask AI show the same row).</summary>
    public DirectoryItemViewModel MakeItem(DirectoryStation s)
    {
        var have = main.Host.Library.Current.Stations.Select(x => x.Url).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new DirectoryItemViewModel(this, s) { IsAdded = have.Contains(s.PlayUrl) || have.Contains(s.Url) };
    }

    /// <summary>The station data comes from the radio-browser.info community directory (mirrored by RadioPit); the page says so and links to it.</summary>
    [RelayCommand] Task OpenRadioBrowser() => main.OpenLinkAsync("https://www.radio-browser.info/");
    public ObservableCollection<DirectoryFacet> Tags { get; } = [];
    public ObservableCollection<DirectoryFacet> Countries { get; } = [];
    public ObservableCollection<DirectoryFacet> Languages { get; } = [];
    public ObservableCollection<DirectoryFacet> QuickTags { get; } = [];
    public ObservableCollection<DirectoryFacet> BrowseTags { get; } = [];
    public ObservableCollection<PlaylistChoice> Targets { get; } = [];
    public IReadOnlyList<string> Sorts => SortNames;
    public IReadOnlyList<QualityOption> Qualities { get; } =
    [
        new("Any", 0) { IsOn = true }, new("128+", 128), new("192+", 192), new("320+", 320), new("Lossless", -1),
    ];

    [ObservableProperty] private string _query = "";
    [ObservableProperty] private DirectoryFacet? _tag;
    [ObservableProperty] private DirectoryFacet? _country;
    [ObservableProperty] private DirectoryFacet? _language;
    [ObservableProperty] private int _quality;
    [ObservableProperty] private int _sortIndex;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _hasMore;
    [ObservableProperty] private bool _isBrowse;
    [ObservableProperty] private string _browseFilter = "";
    [ObservableProperty] private string _resultTitle = "Popular stations";
    [ObservableProperty] private PlaylistChoice? _target;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] private string _emptyText = "";

    /// <summary>The genre / country / language / quality filters that are on (the search text has its own clear button).</summary>
    public ObservableCollection<FilterChip> ActiveChips { get; } = [];
    public bool HasActiveFilters => ActiveChips.Count > 0;

    public bool HasFilters => Tag is not null || Country is not null || Language is not null || Quality != 0 || !string.IsNullOrWhiteSpace(Query);
    bool Unfiltered => string.IsNullOrWhiteSpace(Query) && Tag is null && Country is null && Language is null && Quality == 0;

    // ------------------------------------------------------------ loading

    public async Task EnsureLoadedAsync()
    {
        RefreshTargets();
        _ = CheckAiAsync();
        if (_loaded) return;
        _loaded = true;
        Restore();        // synchronous, so a caller that sets its own filters right after (SearchTag) wins
        _ = SearchAsync();
        try
        {
            var tags = await main.Host.Directory.FacetAsync("tags", 150);
            var countries = await main.Host.Directory.FacetAsync("countries", 250);
            var languages = await main.Host.Directory.FacetAsync("languages", 120);
            Ui.Post(() =>
            {
                Merge(Tags, tags.Where(t => t.Stationcount >= 50));
                Merge(Countries, countries.OrderBy(c => c.Name));
                Merge(Languages, languages.Where(l => l.Stationcount >= 20).OrderBy(l => l.Name));
                QuickTags.Clear();
                foreach (var t in tags.Where(t => t.Stationcount >= 200).Take(14)) QuickTags.Add(t);
                BrowseTags.Clear();
                foreach (var t in Tags.Take(120)) BrowseTags.Add(t);
            });
        }
        catch (Exception e) { Log.Warn("facets: " + e.Message); }
    }

    /// <summary>Adds what the list lacks (by name), so a filter restored from the last visit keeps its own entry.</summary>
    static void Merge(ObservableCollection<DirectoryFacet> list, IEnumerable<DirectoryFacet> incoming)
    {
        var have = list.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var f in incoming) if (have.Add(f.Name)) list.Add(f);
    }

    void RefreshTargets()
    {
        var keep = Target?.Id;
        Targets.Clear();
        Targets.Add(new PlaylistChoice(null, PlaylistGroup.UncategorizedName));
        foreach (var p in main.Host.Library.Current.Playlists.OrderBy(p => p.Order)) Targets.Add(new PlaylistChoice(p.Id, p.Name));
        var selected = main.SelectedPlaylistKey is "*" or "-" ? keep : main.SelectedPlaylistKey;
        Target = Targets.FirstOrDefault(t => t.Id == selected) ?? Targets[0];
    }

    // ------------------------------------------------------------ remembered search

    void Restore()
    {
        var s = main.Host.Settings;
        _restoring = true;
        try
        {
            Query = s.DiscoverQuery ?? "";
            Tag = Pick(Tags, s.DiscoverTag, split: false);
            Country = Pick(Countries, s.DiscoverCountry, split: true);
            Language = Pick(Languages, s.DiscoverLanguage, split: false);
            SetQuality(s.DiscoverQuality);
            SortIndex = s.DiscoverSort == "az" ? 1 : 0;
        }
        finally { _restoring = false; }
        NotifyFilters();
    }

    /// <summary>"Name" or "Name|code" back into a facet that is also in the picker's list.</summary>
    static DirectoryFacet? Pick(ObservableCollection<DirectoryFacet> list, string? saved, bool split)
    {
        if (string.IsNullOrWhiteSpace(saved)) return null;
        var parts = saved.Split('|');
        var f = new DirectoryFacet { Name = parts[0], Iso3166_1 = split && parts.Length > 1 ? parts[1] : null };
        list.Insert(0, f);
        return f;
    }

    static string? Pack(DirectoryFacet? f, bool withCode) =>
        f is null ? null : withCode && f.Iso3166_1 is { Length: > 0 } c ? $"{f.Name}|{c}" : f.Name;

    void Remember()
    {
        var s = main.Host.Settings;
        s.DiscoverQuery = Query.Trim();
        s.DiscoverTag = Pack(Tag, false);
        s.DiscoverCountry = Pack(Country, true);
        s.DiscoverLanguage = Pack(Language, false);
        s.DiscoverQuality = Quality;
        s.DiscoverSort = SortIndex == 1 ? "az" : "popular";
        main.Host.SaveSettings();
    }

    // ------------------------------------------------------------ filters

    partial void OnQueryChanged(string value) { OnPropertyChanged(nameof(HasFilters)); if (!_restoring) Debounced(); }
    partial void OnTagChanged(DirectoryFacet? value) => FilterChanged();
    partial void OnCountryChanged(DirectoryFacet? value) => FilterChanged();
    partial void OnLanguageChanged(DirectoryFacet? value) => FilterChanged();
    partial void OnSortIndexChanged(int value) => FilterChanged();
    partial void OnQualityChanged(int value)
    {
        foreach (var q in Qualities) q.IsOn = q.Value == value;
        FilterChanged();
    }

    /// <summary>Tells the page which filters are on: the chips row, the highlighted pickers and the "Clear filters" buttons.</summary>
    void NotifyFilters()
    {
        OnPropertyChanged(nameof(HasFilters));
        ActiveChips.Clear();
        if (Tag is not null) ActiveChips.Add(new("tag", "Genre: " + Tag.Name));
        if (Country is not null) ActiveChips.Add(new("country", "Country: " + Country.Name));
        if (Language is not null) ActiveChips.Add(new("language", "Language: " + Cap(Language.Name)));
        if (Quality == -1) ActiveChips.Add(new("quality", "Quality: lossless"));
        else if (Quality > 0) ActiveChips.Add(new("quality", $"Quality: {Quality} kbps+"));
        OnPropertyChanged(nameof(HasActiveFilters));
    }

    void FilterChanged()
    {
        NotifyFilters();
        if (!_restoring) _ = SearchAsync();
    }

    void SetQuality(int v) { Quality = v; foreach (var q in Qualities) q.IsOn = q.Value == v; }

    [RelayCommand] void SelectQuality(QualityOption o) => Quality = o.Value;

    [RelayCommand]
    void SelectTag(DirectoryFacet t)
    {
        IsBrowse = false;
        Tag = ReferenceEquals(Tag, t) || string.Equals(Tag?.Name, t.Name, StringComparison.OrdinalIgnoreCase) ? null : t;
    }

    [RelayCommand] void SelectCountry(DirectoryFacet c) { IsBrowse = false; Country = c; }
    [RelayCommand] void SelectLanguage(DirectoryFacet l) { IsBrowse = false; Language = l; }

    [RelayCommand]
    void ClearFilters()
    {
        _restoring = true;
        Query = ""; Tag = null; Country = null; Language = null; SetQuality(0);
        _restoring = false;
        NotifyFilters();
        _ = SearchAsync();
    }

    /// <summary>The X in the search box: empty it and search again at once.</summary>
    [RelayCommand]
    void ClearQuery()
    {
        Query = "";
        _ = SearchAsync();
    }

    /// <summary>The X on a filter chip: switch that one filter off.</summary>
    [RelayCommand]
    void RemoveFilter(FilterChip chip)
    {
        switch (chip.Kind)
        {
            case "tag": Tag = null; break;
            case "country": Country = null; break;
            case "language": Language = null; break;
            case "quality": Quality = 0; break;
        }
    }

    /// <summary>The "Top stations" button: drop every filter and show the most voted stations.</summary>
    [RelayCommand]
    void TopStations()
    {
        IsBrowse = false;
        _restoring = true;
        SortIndex = 0;
        _restoring = false;
        ClearFilters();
    }

    /// <summary>Jumps to Discover showing one genre (a tag chip in the station info panel).</summary>
    public void SearchTag(string tag)
    {
        main.Page = Page.Discover;
        var t = Tags.FirstOrDefault(x => string.Equals(x.Name, tag, StringComparison.OrdinalIgnoreCase));
        if (t is null) { t = new DirectoryFacet { Name = tag }; Tags.Insert(0, t); }
        IsBrowse = false;
        _restoring = true;
        Query = ""; Country = null; Language = null; SetQuality(0); Tag = t;
        _restoring = false;
        NotifyFilters();
        _ = SearchAsync();
    }

    // ------------------------------------------------------------ browse

    [RelayCommand]
    void ToggleBrowse()
    {
        IsBrowse = !IsBrowse;
        if (IsBrowse) _ = EnsureLoadedAsync();
    }

    // The tag finder in Browse asks the server, so a rare tag outside the top list is still reachable.
    partial void OnBrowseFilterChanged(string value)
    {
        _browseDebounce?.Cancel();
        var cts = _browseDebounce = new CancellationTokenSource();
        _ = Task.Delay(350, cts.Token).ContinueWith(async t =>
        {
            if (t.IsCanceled) return;
            try
            {
                var list = string.IsNullOrWhiteSpace(value) ? Tags.Take(120).ToList()
                    : (await main.Host.Directory.FacetAsync("tags", 100, value, cts.Token)).Where(x => x.Stationcount >= 2).ToList();
                if (cts.IsCancellationRequested) return;
                Ui.Post(() => { BrowseTags.Clear(); foreach (var f in list) BrowseTags.Add(f); });
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Log.Warn("tag finder: " + e.Message); }
        }, TaskScheduler.Default);
    }

    // ------------------------------------------------------------ search

    void Debounced()
    {
        _debounce?.Cancel();
        var cts = _debounce = new CancellationTokenSource();
        _ = Task.Delay(400, cts.Token).ContinueWith(t => { if (!t.IsCanceled) Ui.Post(() => _ = SearchAsync()); }, TaskScheduler.Default);
    }

    DirectoryClient.Query CurrentQuery(int offset)
    {
        // Genre and lossless are both tags; the directory ANDs a comma list, so they combine (the old code let one replace the other).
        string? tag = Tag?.Name, tagList = null;
        if (Quality == -1) { if (tag is null) tag = "lossless"; else { tagList = tag + ",lossless"; tag = null; } }
        var az = SortIndex == 1;
        return new(
            Name: string.IsNullOrWhiteSpace(Query) ? null : Query.Trim(),
            Tag: tag, TagList: tagList,
            CountryCode: Country?.Iso3166_1 is { Length: > 0 } c ? c : null,
            Language: Language?.Name,
            BitrateMin: Quality > 0 ? Quality : null,
            Order: az ? "name" : "votes", Reverse: !az,
            Limit: PageSize, Offset: offset);
    }

    string Describe()
    {
        var bits = new List<string>();
        if (!string.IsNullOrWhiteSpace(Query)) bits.Add($"“{Query.Trim()}”");
        if (Tag is not null) bits.Add(Tag.Name);
        if (Country is not null) bits.Add(Country.Name);
        if (Language is not null) bits.Add(Cap(Language.Name));
        if (Quality == -1) bits.Add("lossless"); else if (Quality > 0) bits.Add($"{Quality} kbps+");
        return string.Join(" · ", bits);
    }

    static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    [RelayCommand]
    public async Task SearchAsync()
    {
        _debounce?.Cancel();
        _inFlight?.Cancel();
        var cts = _inFlight = new CancellationTokenSource();
        var seq = ++_seq;
        IsBusy = true; Error = null;
        try
        {
            List<DirectoryStation> res;
            var top = Unfiltered && SortIndex == 0;
            if (top) res = await main.Host.Directory.TopVoteAsync(TopCount, cts.Token);
            else res = await main.Host.Directory.SearchAsync(CurrentQuery(0), cts.Token);
            if (seq != _seq) return;   // a newer search has started: this answer is stale
            ResultTitle = top ? "Popular stations" : res.Count == 0 ? "No stations found" : Describe();
            Results.Clear();
            Add(res);
            IsEmpty = res.Count == 0;
            EmptyText = res.Count > 0 ? "" : HasFilters ? $"Nothing matches {Describe()}." : "No stations found.";
            HasMore = !top && res.Count == PageSize;
            Remember();
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (seq != _seq) return;
            Log.Warn("search: " + e.Message);
            Error = "The station directory isn't reachable right now.";
            IsEmpty = false;
        }
        finally { if (seq == _seq) IsBusy = false; }
    }

    [RelayCommand]
    public async Task LoadMoreAsync()
    {
        if (IsBusy || !HasMore) return;
        var seq = _seq;
        IsBusy = true;
        try
        {
            var res = await main.Host.Directory.SearchAsync(CurrentQuery(Results.Count), _inFlight?.Token ?? default);
            if (seq != _seq) return;
            Add(res);
            HasMore = res.Count == PageSize;
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log.Warn("more: " + e.Message); }
        finally { if (seq == _seq) IsBusy = false; }
    }

    void Add(IEnumerable<DirectoryStation> items)
    {
        var have = main.Host.Library.Current.Stations.Select(s => s.Url).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = Results.Select(r => r.Station.Stationuuid).Where(u => u.Length > 0).ToHashSet();
        foreach (var s in items)
        {
            if (s.Stationuuid.Length > 0 && !seen.Add(s.Stationuuid)) continue;   // paging can repeat a row when votes move
            Results.Add(new DirectoryItemViewModel(this, s) { IsAdded = have.Contains(s.PlayUrl) || have.Contains(s.Url) });
        }
    }

    // ------------------------------------------------------------ row actions

    public async Task AddAsync(DirectoryItemViewModel item)
    {
        if (item.IsAdded) return;
        await main.TryAsync(async () =>
        {
            var st = await main.Host.Api.AddStationAsync(DirectoryClient.ToNewStation(item.Station, Target?.Id));
            main.Host.Library.Set(main.Host.Library.Current with { Stations = [.. main.Host.Library.Current.Stations.Where(x => x.Id != st.Id), st] });
            item.IsAdded = true;
            main.ShowToast($"Added {st.Name} to {Target?.Name ?? PlaylistGroup.UncategorizedName}");
        }, "add the station");
    }

    /// <summary>Listen before adding: a temporary station that is not in the library.</summary>
    public Task PreviewAsync(DirectoryItemViewModel item) =>
        main.Host.Player.PlayAsync(new Station
        {
            Id = "preview-" + (item.Station.Stationuuid.Length > 0 ? item.Station.Stationuuid : item.Station.PlayUrl), Name = item.Name, Url = item.Station.PlayUrl, IconUrl = item.Station.Favicon,
            Codec = item.Station.Codec, Bitrate = item.Station.Bitrate > 0 ? item.Station.Bitrate : null,
        });

    public Task InfoAsync(DirectoryItemViewModel item) =>
        main.ShowStationInfoAsync(item.Name, item.Station.PlayUrl, item.Station.Favicon, item.Station.Codec,
            item.Station.Bitrate > 0 ? item.Station.Bitrate : null, null, item.Station);
}
