using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RadioPit.Audio;
using RadioPit.Core;
using RadioPit.Core.Models;
using RadioPit.Core.Remote;
using RadioPit.Core.Taste;

namespace RadioPit.Desktop.ViewModels;

/// <summary>One genre chip.</summary>
public sealed partial class TasteChipViewModel(TasteDialogViewModel owner, TasteGenre genre) : ViewModelBase
{
    public TasteGenre Genre { get; } = genre;
    public string Label => Genre.Label;
    [ObservableProperty] private bool _isPicked;
    [RelayCommand] void Toggle() => owner.Toggle(Genre);
}

/// <summary>One offered station, ticked until the user says otherwise.</summary>
public sealed partial class TasteRowViewModel(TasteDialogViewModel owner, DirectoryStation s) : ViewModelBase
{
    public DirectoryStation Station { get; } = s;
    public string Name => Station.Name.Trim();
    public string AddName => "Add " + Name;
    public string? Favicon => Station.Favicon;
    public string Initial => Name.Length > 0 ? Name[..1].ToUpperInvariant() : "?";
    public string Detail => string.Join(" · ", new[] { Station.Country, Ui.Quality(Station.Codec, Station.Bitrate > 0 ? Station.Bitrate : null, null) }.Where(x => !string.IsNullOrWhiteSpace(x)));
    /// <summary>Ask AI only: the model's one-line reason. Untrusted, so the row shows it as plain text.</summary>
    public string? Why => Station.AiWhy;
    public bool HasWhy => !string.IsNullOrWhiteSpace(Station.AiWhy);
    [ObservableProperty] private bool _isTicked = true;
    [ObservableProperty] private bool _isPreviewing;
    [RelayCommand] Task Preview() => owner.PreviewAsync(this);
}

/// <summary>A heading with its tick-all box.</summary>
public sealed class TasteGroupViewModel : ObservableObject
{
    public TasteGroupViewModel(TasteDialogViewModel owner, TasteGroup group)
    {
        Name = group.Name;
        Rows = group.Stations.Select(s => new TasteRowViewModel(owner, s)).ToList();
        foreach (var row in Rows)
            row.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(TasteRowViewModel.IsTicked)) return;
                OnPropertyChanged(nameof(AllTicked));
                owner.SelectionChanged();
            };
    }

    public string Name { get; }
    public IReadOnlyList<TasteRowViewModel> Rows { get; }
    public string Title => $"{Name} ({Rows.Count})";
    public string AllName => "Add all of " + Name;
    public bool AllTicked
    {
        get => Rows.All(r => r.IsTicked);
        set { foreach (var r in Rows) r.IsTicked = value; }
    }
}

/// <summary>
/// "What do you like to hear?": shown once, right after the app creates a new account, like the web player's. Chips write a
/// sentence and are answered from the station directory; a sentence the user typed goes to Ask AI. The ticked stations are
/// saved as one playlist per heading and the first one starts. Closing it at any point adds nothing more.
///
/// The rules live in <c>RadioPit.Core.Taste</c>; this is the window around them.
/// </summary>
public sealed partial class TasteDialogViewModel : DialogViewModel
{
    const string PreviewId = "taste-preview-";
    const string CantPlay = "Can't play this station.";

    readonly MainViewModel _main;
    readonly TasteSentence _sentence = new();
    readonly TasteSearch _search;
    readonly TasteAdder _adder;
    readonly CancellationTokenSource _closed = new();

    public TasteDialogViewModel(MainViewModel main)
    {
        _main = main;
        _search = new TasteSearch(main.Host.Directory, main.Host.AiSearch);
        _adder = new TasteAdder(main.Host.Api, main.Host.Library);
        Chips = TasteSentence.Genres.Select(g => new TasteChipViewModel(this, g)).ToList();
        main.Host.Player.Changed += OnPlayerChanged;
    }

    public TaskCompletionSource<bool> Result { get; } = new();
    public IReadOnlyList<TasteChipViewModel> Chips { get; }
    public ObservableCollection<TasteGroupViewModel> Groups { get; } = [];
    public int MaxLength => TasteSentence.MaxLength;

    public string Text
    {
        get => _sentence.Text;
        set { if (_sentence.Text != (value ?? "")) { _sentence.Text = value ?? ""; OnPropertyChanged(); } }
    }

    /// <summary>Only a server with Ask AI on can read a sentence, so only then is one invited.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Hint), nameof(Placeholder))] private bool _aiOn;
    public string Hint => AiOn
        ? "Tap what you like, or write it in your own words. Your own words are sent to an AI service."
        : "Tap what you like.";
    public string Placeholder => AiOn ? "e.g. calm jazz like a Tokyo café at night" : "Your choices appear here";

    [ObservableProperty] private string _status = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsBusy)), NotifyCanExecuteChangedFor(nameof(FindCommand))] private bool _isSearching;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsBusy)), NotifyCanExecuteChangedFor(nameof(FindCommand), nameof(AddCommand))] private bool _isAdding;
    public bool IsBusy => IsSearching || IsAdding;

    public bool HasResults => Groups.Count > 0;
    IEnumerable<TasteRowViewModel> Rows => Groups.SelectMany(g => g.Rows);
    public string AddText => $"Add {Rows.Count(r => r.IsTicked)} & play";

    public void SelectionChanged()
    {
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(AddText));
        AddCommand.NotifyCanExecuteChanged();
    }

    public async Task CheckAiAsync()
    {
        try { AiOn = await _main.Host.AiSearch.IsEnabledAsync(_closed.Token) == true; }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log.Warn("ai status: " + e.Message); }
    }

    public void Toggle(TasteGenre genre)
    {
        _sentence.Toggle(genre);
        SyncSentence();
    }

    void SyncSentence()
    {
        foreach (var chip in Chips) chip.IsPicked = _sentence.IsPicked(chip.Genre);
        OnPropertyChanged(nameof(Text));
    }

    bool CanFind => !IsSearching && !IsAdding;

    [RelayCommand(CanExecute = nameof(CanFind))]
    async Task FindAsync()
    {
        if (!CanFind) return;
        var request = _sentence.Prepare(AiOn);
        SyncSentence();
        if (request is null) { Status = "Tap at least one thing you like."; return; }

        StopPreview();
        Groups.Clear();
        SelectionChanged();
        IsSearching = true;
        Status = "Looking for stations…";
        try
        {
            var have = _main.Host.Library.Current.Stations.Select(s => s.Url).ToHashSet();
            var found = await _search.FindAsync(request, have,
                text => Ui.Post(() => { if (IsSearching) Status = text; }), _closed.Token);
            foreach (var g in found.Groups) Groups.Add(new TasteGroupViewModel(this, g));
            Status = found.Status;
            SelectionChanged();
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log.Warn("taste search: " + e.Message); Status = "Couldn't look for stations. Try again."; }
        finally { IsSearching = false; }
    }

    bool CanAdd => !IsAdding && Rows.Any(r => r.IsTicked);

    [RelayCommand(CanExecute = nameof(CanAdd))]
    async Task AddAsync()
    {
        if (!CanAdd) return;
        var chosen = Groups
            .Select(g => new TasteGroup(g.Name, g.Rows.Where(r => r.IsTicked).Select(r => r.Station).ToList()))
            .Where(g => g.Stations.Count > 0)
            .ToList();
        IsAdding = true;

        // Play before saving anything: the music should not wait for every station to be saved.
        var top = chosen[0].Stations[0];
        var url = top.PlayUrl.Trim();
        var first = AsStation("taste-first-" + url, top);
        var player = _main.Host.Player;
        _ = player.PlayAsync(first);

        var added = await _adder.AddAsync(chosen,
            (n, total) => Status = $"Adding {n} of {total}…",
            (pick, saved) => { if (ReferenceEquals(pick, top)) player.Adopt(first, saved); },
            _closed.Token);

        if (_closed.IsCancellationRequested) return;
        IsAdding = false;
        if (added == 0) { Status = "Couldn't add the stations. Try again."; return; }
        Close(added: true);
    }

    // ------------------------------------------------------------ preview

    static Station AsStation(string id, DirectoryStation s) => new()
    {
        Id = id, Name = s.Name.Trim(), Url = s.PlayUrl.Trim(),
        IconUrl = string.IsNullOrWhiteSpace(s.Favicon) ? null : s.Favicon,
        Codec = s.Codec, Bitrate = s.Bitrate > 0 ? s.Bitrate : null,
    };

    /// <summary>Listen before adding, through the player like Discover's Listen; a second press stops.</summary>
    public Task PreviewAsync(TasteRowViewModel row)
    {
        var player = _main.Host.Player;
        var id = PreviewId + row.Station.PlayUrl.Trim();
        if (player.Station?.Id == id && player.IsActive) { player.Stop(); return Task.CompletedTask; }
        if (Status == CantPlay) Status = "";
        return player.PlayAsync(AsStation(id, row.Station));
    }

    void OnPlayerChanged(PlaybackSnapshot snapshot) => Ui.Post(() =>
    {
        var id = snapshot.Station?.Id;
        var on = snapshot.State is PlayerStates.Playing or PlayerStates.Connecting;
        foreach (var row in Rows) row.IsPreviewing = on && id == PreviewId + row.Station.PlayUrl.Trim();
        if (snapshot.State == PlayerStates.Error && id?.StartsWith(PreviewId, StringComparison.Ordinal) == true)
            Status = CantPlay;
    });

    void StopPreview()
    {
        var player = _main.Host.Player;
        if (player.IsActive && player.Station?.Id.StartsWith(PreviewId, StringComparison.Ordinal) == true) player.Stop();
    }

    // ------------------------------------------------------------ closing

    void Close(bool added)
    {
        _main.Host.Player.Changed -= OnPlayerChanged;
        Result.TrySetResult(added);
    }

    /// <summary>Skip, the X and Escape: stops the search and the saving, and any preview.</summary>
    [RelayCommand]
    public override void Cancel()
    {
        if (Result.Task.IsCompleted) return;
        _closed.Cancel();
        StopPreview();
        Close(added: false);
    }
}
