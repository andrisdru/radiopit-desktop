using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RadioPit.Core.Feedback;

namespace RadioPit.Desktop.ViewModels;

/// <summary>
/// The feedback card in the corner. It opens from "Send feedback" in the sidebar, or by itself when
/// <see cref="FeedbackPrompter"/> says it is time; it never stops the music and never takes the keyboard.
/// </summary>
public sealed partial class FeedbackViewModel(MainViewModel main) : ViewModelBase
{
    static readonly TimeSpan Tick = TimeSpan.FromSeconds(10);
    readonly FeedbackPrompter _prompter = new(main.Host.Api);

    [ObservableProperty] private bool _isOpen;
    /// <summary>Opened by itself, so it also offers "Not now" and "Don't ask again".</summary>
    [ObservableProperty] private bool _isAsking;
    [ObservableProperty] private bool _isSending;
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _intro = "";
    [ObservableProperty] private string _text = "";
    [ObservableProperty] private string _email = "";
    [ObservableProperty] private string? _error;

    /// <summary>Set by the window: shown and not minimised (the app often plays from the tray for days).</summary>
    public Func<bool>? IsWindowVisible { get; set; }
    /// <summary>Set by the card: puts the cursor in the text box. Only for a card the user asked for.</summary>
    public Action? FocusText { get; set; }

    public async Task RunAsync()
    {
        while (true)
        {
            await Task.Delay(Tick);
            if (!main.IsSignedIn || !main.Player.IsPlaying || IsWindowVisible?.Invoke() != true) continue;
            var key = main.Host.Key;
            var free = !IsOpen && main.Dialog is null && !main.ShowNowPlaying && !main.ShowVisualizer;
            if (await _prompter.ListenedAsync(Tick, free) is not { } prompt) continue;
            if (IsOpen || main.Host.Key != key) continue;
            Open(asking: true, prompt.Title!, prompt.Text!);
        }
    }

    void Open(bool asking, string title, string intro)
    {
        IsAsking = asking; Title = title; Intro = intro; Error = null;
        IsOpen = true;
    }

    [RelayCommand]
    void OpenFromMenu()
    {
        Open(asking: false, "Send feedback", "What's missing, or what annoys you? Andris, who makes RadioPit, reads every message.");
        FocusText?.Invoke();
    }

    /// <summary>What was typed stays, so closing by accident loses nothing.</summary>
    [RelayCommand] public void Close() => IsOpen = false;

    [RelayCommand]
    async Task NeverAsync()
    {
        Close();
        await _prompter.NeverAsync();
    }

    [RelayCommand]
    async Task SendAsync()
    {
        IsSending = true; Error = null;
        try { Error = await _prompter.SendAsync(Text, Email, IsAsking); }
        finally { IsSending = false; }
        if (Error is not null)
        {
            // Closed meanwhile: they must still learn that it did not arrive.
            if (!IsOpen) main.ShowToast("Your feedback was not sent. It is still there under \"Send feedback\".");
            return;
        }
        Clear();
        main.ShowToast("Thank you! I read every message.");
    }

    void Clear() { Close(); Text = ""; Email = ""; }

    public void OnSignedOut() { Clear(); _prompter.Reset(); }
}
