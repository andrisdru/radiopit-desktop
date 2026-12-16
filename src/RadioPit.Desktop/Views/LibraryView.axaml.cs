using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using RadioPit.Desktop.ViewModels;

namespace RadioPit.Desktop.Views;

public partial class LibraryView : UserControl
{
    static readonly DataFormat<string> StationFormat = DataFormat.CreateStringApplicationFormat("radiopit-station-id");
    PointerPressedEventArgs? _press;
    StationItemViewModel? _dragged;
    Point _pressAt;

    public LibraryView()
    {
        InitializeComponent();
        // Tiles are created from a template, so the drag is wired once here and finds the tile under the pointer.
        AddHandler(PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, (_, _) => _press = null, RoutingStrategies.Tunnel);
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    /// <summary>The station tile under the pointer, but not when the pointer is on a button inside it (the ⓘ).</summary>
    static StationItemViewModel? TileUnder(object? source)
    {
        if (source is not Visual v) return null;
        foreach (var a in v.GetSelfAndVisualAncestors())
            if (a is Button b) return b.Classes.Contains("tile") ? b.DataContext as StationItemViewModel : null;
        return null;
    }

    void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        _press = null;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (TileUnder(e.Source) is not { } tile) return;
        _press = e; _dragged = tile; _pressAt = e.GetPosition(this);
    }

    async void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_press is null || _dragged is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var d = e.GetPosition(this) - _pressAt;
        if (Math.Abs(d.X) < 10 && Math.Abs(d.Y) < 10) return;
        var press = _press; var tile = _dragged;
        _press = null;
        var item = DataTransferItem.Create(StationFormat, tile.Station.Id);
        var data = new DataTransfer();
        data.Add(item);
        try { await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Move); }
        catch (Exception ex) { RadioPit.Core.Log.Warn("drag: " + ex.Message); }
    }

    void OnDragOver(object? sender, DragEventArgs e) =>
        e.DragEffects = e.DataTransfer.Contains(StationFormat) && TileUnder(e.Source) is not null ? DragDropEffects.Move : DragDropEffects.None;

    async void OnDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not LibraryViewModel vm || e.DataTransfer.TryGetValue(StationFormat) is not { Length: > 0 } id) return;
        if (TileUnder(e.Source) is not { } target) return;
        e.Handled = true;
        await vm.DropOnAsync(id, target.Station);
    }
}
