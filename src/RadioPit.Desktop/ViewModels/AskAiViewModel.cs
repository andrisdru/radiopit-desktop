using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RadioPit.Core;
using RadioPit.Core.Directory;

namespace RadioPit.Desktop.ViewModels;

/// <summary>One of the example sentences under the Ask AI box.</summary>
public sealed class AiExample(string label, string query)
{
    public string Label { get; } = label;
    public string Query { get; } = query;
}

/// <summary>
/// Discover's Ask AI mode: a sentence in, a handful of stations out, a one-line reason each (the web player's and Android's Ask AI tab).
///
/// Kept apart from the Search mode on purpose, as on the web: its own list and status, so a filter change, Top stations or a clear
/// can neither cancel nor wipe a run. Only the row (<see cref="DirectoryItemViewModel"/>) and the Add / Listen / Info actions are shared.
///
/// Every run costs the server money. Leaving the mode or the page, or signing out, cancels a run in flight (<see cref="Cancel"/>);
/// that closes the connection, which is what makes the server stop calling the model. A second Ask is ignored while a run is going,
/// because restarting would abort a paid run.
/// </summary>
public sealed partial class AskAiViewModel(DiscoverViewModel discover, MainViewModel main) : ViewModelBase
{
    CancellationTokenSource? _run;

    public ObservableCollection<DirectoryItemViewModel> Results { get; } = [];

    /// <summary>The same four the web player offers.</summary>
    public IReadOnlyList<AiExample> Examples { get; } =
    [
        new("Smooth jazz, rainy evening", "smooth jazz for a rainy evening"),
        new("Japanese city pop", "Japanese city pop"),
        new("Upbeat 80s hits", "upbeat 80s hits"),
        new("Calm for studying", "calm music for studying"),
    ];

    public int MaxQuery => AiSearchClient.MaxQuery;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(AskCommand))] private string _question = "";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(AskCommand))] private bool _isRunning;
    /// <summary>What the run is doing right now ("Searching the catalogue…").</summary>
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string? _error;
    /// <summary>The model's short note, shown only when it found nothing.</summary>
    [ObservableProperty] private string _note = "";
    [ObservableProperty] private string _countText = "";
    [ObservableProperty] private bool _hasResults;
    [ObservableProperty] private bool _showNote;

    bool CanAsk => !IsRunning && !string.IsNullOrWhiteSpace(Question);

    [RelayCommand(CanExecute = nameof(CanAsk))]
    async Task AskAsync()
    {
        if (IsRunning) return;
        var cts = _run = new CancellationTokenSource();
        IsRunning = true;
        Error = null; Note = ""; ShowNote = false; CountText = ""; Status = "Thinking…";
        Results.Clear(); HasResults = false;
        try
        {
            await foreach (var ev in main.Host.AiSearch.AskAsync(Question, cts.Token))
            {
                switch (ev)
                {
                    case AiProgress p: Status = p.Text; break;
                    case AiFailed f: Error = f.Message; break;
                    case AiResult r: Show(r); break;
                }
            }
        }
        catch (OperationCanceledException) { /* left the mode, the page, or signed out */ }
        catch (Exception e)
        {
            Log.Warn("ask ai: " + e.Message);
            Error = "AI search is not available right now. Please try again later.";
        }
        finally
        {
            if (ReferenceEquals(_run, cts)) { _run = null; IsRunning = false; Status = ""; }
            cts.Dispose();
        }
    }

    void Show(AiResult r)
    {
        foreach (var pick in r.Picks) Results.Add(discover.MakeItem(pick));
        HasResults = Results.Count > 0;
        CountText = Results.Count switch { 0 => "", 1 => "1 suggestion", var n => $"{n} suggestions" };
        if (Results.Count == 0)
        {
            Note = string.IsNullOrWhiteSpace(r.Message) ? "No stations fit that. Try describing it a different way." : r.Message.Trim();
            ShowNote = true;
        }
    }

    /// <summary>An example chip: put it in the box and ask at once (ignored while a run is going).</summary>
    [RelayCommand]
    async Task UseExample(AiExample example)
    {
        if (IsRunning) return;
        Question = example.Query;
        await AskAsync();
    }

    /// <summary>Stops a run in flight, if there is one. Safe to call at any time.</summary>
    public void Cancel()
    {
        var cts = _run;
        if (cts is null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>Cancels and empties everything: the next account must not see this one's suggestions.</summary>
    public void Reset()
    {
        Cancel();
        Results.Clear();
        Question = ""; Status = ""; Error = null; Note = ""; CountText = ""; HasResults = false; ShowNote = false;
    }
}
