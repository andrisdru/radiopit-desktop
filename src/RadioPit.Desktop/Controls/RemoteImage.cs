using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;

namespace RadioPit.Desktop.Controls;

/// <summary>
/// Shows an image from an untrusted URL via the guarded ImageCache, with a fallback (station initial,
/// gradient tile) while loading or when the logo is missing/broken (docs ch. 5 "be ready to show a placeholder").
/// </summary>
public class RemoteImage : Image
{
    public static readonly StyledProperty<string?> UrlProperty = AvaloniaProperty.Register<RemoteImage, string?>(nameof(Url));
    public static readonly StyledProperty<string?> FallbackUrlProperty = AvaloniaProperty.Register<RemoteImage, string?>(nameof(FallbackUrl));
    public static readonly StyledProperty<int> DecodeWidthProperty = AvaloniaProperty.Register<RemoteImage, int>(nameof(DecodeWidth), 192);
    public static readonly StyledProperty<bool> HasImageProperty = AvaloniaProperty.Register<RemoteImage, bool>(nameof(HasImage));

    public string? Url { get => GetValue(UrlProperty); set => SetValue(UrlProperty, value); }
    public string? FallbackUrl { get => GetValue(FallbackUrlProperty); set => SetValue(FallbackUrlProperty, value); }
    public int DecodeWidth { get => GetValue(DecodeWidthProperty); set => SetValue(DecodeWidthProperty, value); }
    public bool HasImage { get => GetValue(HasImageProperty); private set => SetValue(HasImageProperty, value); }

    int _version;

    static RemoteImage()
    {
        UrlProperty.Changed.AddClassHandler<RemoteImage>((x, _) => x.Load());
        FallbackUrlProperty.Changed.AddClassHandler<RemoteImage>((x, _) => x.Load());
    }

    async void Load()
    {
        var v = ++_version;
        var cache = App.Images;
        if (cache is null) return;
        Bitmap? bmp = null;
        if (!string.IsNullOrWhiteSpace(Url)) bmp = await cache.GetAsync(Url, DecodeWidth);
        if (bmp is null && !string.IsNullOrWhiteSpace(FallbackUrl)) bmp = await cache.GetAsync(FallbackUrl, DecodeWidth);
        if (v != _version) return;
        Source = bmp;
        HasImage = bmp is not null;
    }
}
