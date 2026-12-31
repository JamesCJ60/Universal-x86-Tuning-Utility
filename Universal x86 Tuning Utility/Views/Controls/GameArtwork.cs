using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Universal_x86_Tuning_Utility.Models;
using Universal_x86_Tuning_Utility.Services;

namespace Universal_x86_Tuning_Utility.Views.Controls;

public sealed class GameArtwork : Border
{
    private const int MaximumBytes = 6 * 1024 * 1024;
    private const int PreviewSize = 64;
    private static readonly HttpClient GridClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(15)
    });
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        UseCookies = false,
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(15)
    }) { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = MaximumBytes };
    private static readonly SemaphoreSlim Slots = new(4);
    private CancellationTokenSource? _load;

    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source), typeof(object), typeof(GameArtwork), new PropertyMetadata(null, (owner, _) => ((GameArtwork)owner).Reload()));
    public object? Source { get => GetValue(SourceProperty); set => SetValue(SourceProperty, value); }
    public static readonly DependencyProperty FallbackSourceProperty = DependencyProperty.Register(
        nameof(FallbackSource), typeof(object), typeof(GameArtwork), new PropertyMetadata(null, (owner, _) => ((GameArtwork)owner).Reload()));
    public object? FallbackSource { get => GetValue(FallbackSourceProperty); set => SetValue(FallbackSourceProperty, value); }
    public static readonly DependencyProperty AspectProperty = DependencyProperty.Register(
        nameof(Aspect), typeof(double), typeof(GameArtwork), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public double Aspect { get => (double)GetValue(AspectProperty); set => SetValue(AspectProperty, value); }
    public static readonly DependencyProperty ReservedHeightProperty = DependencyProperty.Register(
        nameof(ReservedHeight), typeof(double), typeof(GameArtwork), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public double ReservedHeight { get => (double)GetValue(ReservedHeightProperty); set => SetValue(ReservedHeightProperty, value); }
    public static readonly DependencyProperty DecodeWidthProperty = DependencyProperty.Register(
        nameof(DecodeWidth), typeof(int), typeof(GameArtwork), new PropertyMetadata(384, (owner, _) => ((GameArtwork)owner).Reload()));
    public int DecodeWidth { get => (int)GetValue(DecodeWidthProperty); set => SetValue(DecodeWidthProperty, value); }

    public GameArtwork()
    {
        Loaded += (_, _) => Reload();
        Unloaded += (_, _) => ClearImage();
        IsVisibleChanged += (_, _) => Reload();
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (Aspect > 0 && double.IsFinite(constraint.Width))
            return new Size(constraint.Width, Math.Max(0, constraint.Width / Aspect - ReservedHeight));
        return base.MeasureOverride(constraint);
    }

    private void ClearImage()
    {
        _load?.Cancel();
        _load = null;
        Background = null;
    }

    private async void Reload()
    {
        ClearImage();
        if (!IsLoaded || !IsVisible) return;
        var source = Source is null or "" ? FallbackSource : Source;
        if (source is null or "") return;
        using var load = _load = new CancellationTokenSource();
        int width = DecodeWidth;
        bool wide = Aspect > 1.5;
        var fallback = Equals(FallbackSource, source) ? null : FallbackSource;
        try
        {
            await Task.Delay(70, load.Token);
            var preview = await Task.Run(() =>
            {
                var local = Preview(source, width, wide);
                if (local.Image != null || fallback == null) return local;
                load.Token.ThrowIfCancellationRequested();
                return (Image: Preview(fallback, width, wide).Image, Current: false);
            }, load.Token);
            load.Token.ThrowIfCancellationRequested();
            if (preview.Image != null) Show(preview.Image, source, width);
            if (preview.Current || !GameOfflineCache.NetworkAvailable) return;
            await Slots.WaitAsync(load.Token);
            try
            {
                var image = await Task.Run(async () =>
                {
                    var primary = await LoadAsync(source, width, load.Token).ConfigureAwait(false);
                    if (primary != null || fallback == null || preview.Image != null) return primary;
                    load.Token.ThrowIfCancellationRequested();
                    return await LoadAsync(fallback, width, load.Token).ConfigureAwait(false);
                }, load.Token);
                if (image != null && !load.IsCancellationRequested) Show(image, source, width);
            }
            finally { Slots.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { Serilog.Log.Debug("Game artwork unavailable ({Reason})", error.GetType().Name); }
        finally { if (_load == load) _load = null; }
    }

    private void Show(BitmapSource image, object source, int width)
    {
        var brush = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
        if (Aspect > 1.5 && image.PixelWidth < image.PixelHeight * 1.5) brush.Stretch = Stretch.Uniform;
        if (source is GameLibraryEntry { IsManual: true } || image is WriteableBitmap || image.PixelWidth <= 96 && width > 128)
        {
            brush.Stretch = Stretch.Uniform;
            brush.Viewport = new Rect(0.26, 0.26, 0.48, 0.48);
        }
        brush.Freeze();
        Background = brush;
    }

    private static string StoreKey(GameStoreGame listing) => "store-cover\n" + listing.SteamId + "\n" + listing.Name;

    private static string LibraryPath(GameLibraryEntry game, bool legacy = false)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{game.Launcher}\n{game.Id}\n{game.Name}")));
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UXTU", "GameImages", "Grids", key + (legacy ? ".jpg" : ".v2.jpg"));
    }

    private static (BitmapSource? Image, bool Current) Preview(object source, int width, bool wide)
    {
        if (source is GameLibraryEntry game)
        {
            if (game.IsManual) return (LocalImage(game.IconPath, width), true);
            if (wide && GameMetadataService.NativeBanner(game) is { } banner && CachedImage(banner, width) is { } hero)
                return (hero, true);
            var path = LibraryPath(game);
            var grid = LocalImage(path, width);
            if (grid != null) return (grid, File.GetLastWriteTimeUtc(path) > DateTime.UtcNow.AddDays(-30));
            return (LocalImage(LibraryPath(game, legacy: true), width), false);
        }
        var image = source is GameStoreGame listing
            ? LocalImage(GameOfflineCache.ImagePath(StoreKey(listing)), width) ?? CachedImage(GameMetadataService.NativeStoreCover(listing), width)
            : CachedImage(source as string, width);
        return (image, image != null);
    }

    private static BitmapSource? CachedImage(string? location, int width)
    {
        if (!Uri.TryCreate(location, UriKind.Absolute, out var uri)) return null;
        if (uri.IsFile && !uri.IsUnc) return LocalImage(uri.LocalPath, width);
        return uri.Scheme == Uri.UriSchemeHttps && !uri.IsLoopback && uri.IsDefaultPort
            ? LocalImage(GameOfflineCache.ImagePath(uri.AbsoluteUri), width) : null;
    }

    private static async Task<BitmapSource?> LoadAsync(object source, int width, CancellationToken token)
    {
        if (source is GameStoreGame listing)
        {
            var image = await new GameMetadataService().GetStoreCoverAsync(listing, token).ConfigureAwait(false);
            return image == null ? null : await ReadAsync(image, width, token, string.IsNullOrEmpty(listing.SteamId) ? StoreKey(listing) : null).ConfigureAwait(false);
        }
        if (source is not GameLibraryEntry game)
            return await ReadAsync((string)source, width, token).ConfigureAwait(false);
        if (game.IsManual) return LocalImage(game.IconPath, width);

        var covers = await new GameMetadataService().GetSquareCoversAsync(game, token).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        foreach (var candidate in covers)
        {
            token.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested) break;
            try
            {
                var preview = await ReadSquareAsync(candidate.Thumbnail, PreviewSize, timeout.Token).ConfigureAwait(false);
                if (preview == null || HasCaseBorder(preview)) continue;
                var cover = await ReadSquareAsync(candidate.Url, width, timeout.Token, candidate.Width).ConfigureAwait(false);
                if (cover == null) continue;
                token.ThrowIfCancellationRequested();
                SaveCover(game, cover);
                return cover;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { break; }
            catch (Exception error) when (error is HttpRequestException or IOException or NotSupportedException or ArgumentException or FormatException) { }
        }
        token.ThrowIfCancellationRequested();
        return null;
    }

    private static async Task<BitmapSource?> ReadSquareAsync(string url, int width, CancellationToken token, int? expectedSize = null)
    {
        using var response = await GridClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;
        await response.Content.LoadIntoBufferAsync(expectedSize == null ? 512 * 1024 : MaximumBytes, token).ConfigureAwait(false);
        using var stream = new BufferedStream(await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false));
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        if (decoder is not (JpegBitmapDecoder or PngBitmapDecoder) || decoder.Frames.Count != 1) return null;
        var frame = decoder.Frames[0];
        if (frame.PixelWidth != frame.PixelHeight || frame.PixelWidth is < PreviewSize or > 1024 ||
            expectedSize != null && frame.PixelWidth != expectedSize) return null;
        stream.Position = 0;
        return Decode(stream, Math.Min(width, frame.PixelWidth));
    }

    private static bool HasCaseBorder(BitmapSource preview)
    {
        const int margin = 2;
        const int span = PreviewSize - 2 * margin;
        const int minimumContrast = 3 * 22;
        var image = new FormatConvertedBitmap(preview, PixelFormats.Bgr32, null, 0);
        var pixels = new byte[PreviewSize * PreviewSize * 4];
        image.CopyPixels(pixels, PreviewSize * 4, 0);
        for (int edge = margin; edge < PreviewSize - margin; edge++)
        {
            if (edge >= PreviewSize / 4 && edge < 3 * PreviewSize / 4) continue;
            int vertical = 0, horizontal = 0;
            for (int i = margin; i < PreviewSize - margin; i++)
            {
                if (Contrast(i * PreviewSize + edge, 1) > minimumContrast) vertical++;
                if (Contrast(edge * PreviewSize + i, PreviewSize) > minimumContrast) horizontal++;
            }
            if (vertical >= span - 4 || horizontal >= span - 2) return true;
        }
        return false;

        int Contrast(int index, int step)
        {
            int a = index * 4, b = (index + step) * 4;
            return Math.Abs(pixels[a] - pixels[b]) + Math.Abs(pixels[a + 1] - pixels[b + 1]) + Math.Abs(pixels[a + 2] - pixels[b + 2]);
        }
    }

    private static void SaveCover(GameLibraryEntry game, BitmapSource cover)
    {
        var path = LibraryPath(game);
        var temp = path + "." + Path.GetRandomFileName();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            try
            {
                using (var file = File.Create(temp))
                {
                    var encoder = new JpegBitmapEncoder { QualityLevel = 92 };
                    encoder.Frames.Add(BitmapFrame.Create(cover));
                    encoder.Save(file);
                }
                File.Move(temp, path, true);
            }
            finally { File.Delete(temp); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static async Task<BitmapSource?> ReadAsync(string location, int width, CancellationToken token, string? cacheKey = null)
    {
        if (!Uri.TryCreate(location, UriKind.Absolute, out var uri)) return null;
        if (uri.IsFile && !uri.IsUnc) return LocalImage(uri.LocalPath, width);
        if (uri.Scheme != Uri.UriSchemeHttps || uri.IsLoopback || !uri.IsDefaultPort) return null;
        var key = cacheKey ?? uri.AbsoluteUri;
        if (cacheKey == null && LocalImage(GameOfflineCache.ImagePath(key), width) is { } cached) return cached;
        if (!GameOfflineCache.NetworkAvailable) return null;
        try
        {
            var bytes = await Client.GetByteArrayAsync(uri, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            using var stream = new BufferedStream(new MemoryStream(bytes, false));
            var image = Decode(stream, width);
            GameOfflineCache.SaveImage(key, bytes);
            return image;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or TaskCanceledException
            or NotSupportedException or ArgumentException or FormatException)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static BitmapSource? LocalImage(string path, int width)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path[1] != ':' || !File.Exists(path)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length is 0 or > MaximumBytes) return null;
            if (!path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase)) return Decode(stream, width);
            var frames = new IconBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames;
            var icon = frames[^1];
            foreach (var frame in frames)
                if (frame.PixelWidth > icon.PixelWidth) icon = frame;
            var copy = new WriteableBitmap(icon);
            copy.Freeze();
            return copy;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or FormatException)
        {
            return null;
        }
    }

    private static BitmapSource Decode(Stream stream, int width)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = width;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
