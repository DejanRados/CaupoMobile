using System.Diagnostics;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Text;
using Android.Util;
using Android.Views;
using Android.Widget;
using AndroidX.RecyclerView.Widget;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui.Handlers;
using Microsoft.Maui.Platform;
using CaupoMobile.Controls;
using CaupoMobile.Models;
using AColor = Android.Graphics.Color;
using AProgressBar = Android.Widget.ProgressBar;
using MauiColor = Microsoft.Maui.Graphics.Color;
using MauiApplication = Microsoft.Maui.Controls.Application;
using MauiSize = Microsoft.Maui.Graphics.Size;
using MauiRect = Microsoft.Maui.Graphics.Rect;
using Path = System.IO.Path;

namespace CaupoMobile.Handlers;

public sealed class NativeArticlesViewHandler : ViewHandler<NativeArticlesView, FrameLayout>
{
    public static readonly IPropertyMapper<NativeArticlesView, NativeArticlesViewHandler> Mapper =
        new PropertyMapper<NativeArticlesView, NativeArticlesViewHandler>(ViewMapper)
        {
            [nameof(NativeArticlesView.ItemsSource)] = MapRequest,
            [nameof(NativeArticlesView.IsLoading)] = MapRequest
        };

    private RecyclerView? _recyclerView;
    private AProgressBar? _progressBar;
    private ArticlesAdapter? _adapter;
    private MauiApplication? _application;

    public NativeArticlesViewHandler() : base(Mapper) { }

    protected override FrameLayout CreatePlatformView()
    {
        var container = new FrameLayout(Context);
        container.SetClipChildren(true);
        container.SetClipToPadding(true);

        _recyclerView = new RecyclerView(Context);
        _recyclerView.SetLayoutManager(new GridLayoutManager(Context, 5));
        _recyclerView.HasFixedSize = true;
        _recyclerView.SetItemAnimator(null);
        _recyclerView.SetItemViewCacheSize(15);
        _recyclerView.SetClipChildren(true);
        _recyclerView.SetClipToPadding(true);
        _recyclerView.VerticalScrollBarEnabled = false;
        _recyclerView.HorizontalScrollBarEnabled = false;

        container.AddView(_recyclerView, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        _progressBar = new AProgressBar(Context)
        {
            Indeterminate = true,
            Visibility = ViewStates.Gone
        };

        int progressSize = (int)Math.Round(36 * (Context.Resources?.DisplayMetrics?.Density ?? 1f));

        container.AddView(_progressBar, new FrameLayout.LayoutParams(progressSize, progressSize, GravityFlags.Center));

        return container;
    }

    // =====================================================
    // DIMENZIJE KONTROLE
    // =====================================================

    public override MauiSize GetDesiredSize(double widthConstraint, double heightConstraint)
    {
        return new MauiSize(0, 0);
    }

    public override void PlatformArrange(MauiRect frame)
    {
        if (PlatformView != null && double.IsFinite(frame.Width) && double.IsFinite(frame.Height))
        {
            int width = Math.Max(0, (int)Math.Round(Context.ToPixels(frame.Width)));
            int height = Math.Max(0, (int)Math.Round(Context.ToPixels(frame.Height)));

            if (PlatformView.IsLayoutRequested || PlatformView.MeasuredWidth != width || PlatformView.MeasuredHeight != height)
            {
                PlatformView.Measure(
                    Android.Views.View.MeasureSpec.MakeMeasureSpec(width, MeasureSpecMode.Exactly),
                    Android.Views.View.MeasureSpec.MakeMeasureSpec(height, MeasureSpecMode.Exactly));
            }
        }

        base.PlatformArrange(frame);
    }

    // =====================================================
    // HANDLER
    // =====================================================

    protected override void ConnectHandler(FrameLayout platformView)
    {
        base.ConnectHandler(platformView);

        var fontManager = MauiContext!.Services.GetRequiredService<IFontManager>();
        var typeface = fontManager.GetTypeface(Microsoft.Maui.Font.OfSize("OpenSansRegular", 8.5));

        _adapter = new ArticlesAdapter(Context, VirtualView, _recyclerView!, _progressBar!, typeface);

        _recyclerView!.SetAdapter(_adapter);
        _adapter.SetRequest(VirtualView.ItemsSource, VirtualView.IsLoading);

        _application = MauiApplication.Current;

        if (_application != null)
            _application.RequestedThemeChanged += Application_RequestedThemeChanged;
    }

    protected override void DisconnectHandler(FrameLayout platformView)
    {
        if (_application != null)
            _application.RequestedThemeChanged -= Application_RequestedThemeChanged;

        _application = null;

        _recyclerView?.StopScroll();
        _recyclerView?.SetAdapter(null);

        _adapter?.Release();
        _adapter = null;

        _recyclerView = null;
        _progressBar = null;

        base.DisconnectHandler(platformView);
    }

    private void Application_RequestedThemeChanged(object? sender, AppThemeChangedEventArgs e)
    {
        _adapter?.UpdateTheme();
    }

    private static void MapRequest(NativeArticlesViewHandler handler, NativeArticlesView view)
    {
        handler._adapter?.SetRequest(view.ItemsSource, view.IsLoading);
    }

    // =====================================================
    // NATIVNI ANDROID ADAPTER
    // =====================================================

    private sealed class ArticlesAdapter : RecyclerView.Adapter
    {
        private const int MaxThumbnailSize = 96;
        private const long MaxCacheBytes = 32L * 1024 * 1024;

        private readonly Context _context;
        private readonly NativeArticlesView _owner;
        private readonly RecyclerView _recyclerView;
        private readonly AProgressBar _progressBar;
        private readonly Typeface? _typeface;
        private readonly float _density;

        private readonly HashSet<ArticleHolder> _boundHolders = new();
        private readonly Dictionary<string, Bitmap> _bitmapCache = new(StringComparer.Ordinal);

        private IReadOnlyList<Artikl> _requestedItems = Array.Empty<Artikl>();
        private PreparedArticle[] _items = Array.Empty<PreparedArticle>();

        private int _cacheThumbnailSize;
        private int _requestVersion;

        private bool _isLoading;
        private bool _isPreparing;
        private bool _released;
        private bool _firstBindLogged;
        private bool _incrementalRequest;

        private AColor _backgroundColor;
        private AColor _pressedColor;
        private AColor _borderColor;
        private AColor _textColor;
        private int _themeVersion;

        private sealed record SourceArticle(Artikl Article, string? Path, Func<CancellationToken, Task<Stream>>? Stream);
        private sealed record PreparedArticle(Artikl Article, Bitmap? Image);

        public ArticlesAdapter(Context context, NativeArticlesView owner, RecyclerView recyclerView, AProgressBar progressBar, Typeface? typeface)
        {
            _context = context;
            _owner = owner;
            _recyclerView = recyclerView;
            _progressBar = progressBar;
            _typeface = typeface;
            _density = context.Resources?.DisplayMetrics?.Density ?? 1f;

            HasStableIds = true;
            UpdateTheme();
        }

        public override int ItemCount => _items.Length;

        public override long GetItemId(int position) => _items[position].Article.IdArtikla;

        private int Dp(float value) => (int)Math.Round(value * _density);

        // =====================================================
        // PROMJENA LISTE ARTIKALA
        // =====================================================

        public void SetRequest(IReadOnlyList<Artikl>? items, bool isLoading)
        {
            if (_released)
                return;

            items ??= Array.Empty<Artikl>();

            if (ReferenceEquals(_requestedItems, items) && _isLoading == isLoading)
                return;

            _incrementalRequest = !isLoading && !_isLoading &&
                _recyclerView.Visibility == ViewStates.Visible &&
                (_items.Length == 0 || items.Count == 0 ||
                    _items[0].Article.VrstaArtikla == items[0].VrstaArtikla);

            _requestedItems = items;
            _isLoading = isLoading;

            Interlocked.Increment(ref _requestVersion);

            if (!_incrementalRequest)
            {
                _recyclerView.StopScroll();
                _recyclerView.Visibility = ViewStates.Invisible;
                _progressBar.Visibility = !isLoading && items.Count > 0 ? ViewStates.Visible : ViewStates.Gone;
            }

            if (isLoading)
            {
                ClearDisplayedItems();
                return;
            }

            if (!_isPreparing)
                _ = PrepareLoopAsync();
        }

        private async Task PrepareLoopAsync()
        {
            _isPreparing = true;

            try
            {
                while (!_released && !_isLoading)
                {
                    int version = Volatile.Read(ref _requestVersion);
                    var requested = _requestedItems;
                    bool incremental = _incrementalRequest;

                    var stopwatch = Stopwatch.StartNew();

                    PreparedArticle[]? prepared;

                    if (incremental && TryReusePreparedImages(requested, out prepared))
                    {
                        await Task.Yield();

                        if (_released || _isLoading)
                            return;

                        if (version != Volatile.Read(ref _requestVersion))
                            continue;

                        PublishUpdatedItems(prepared!);

                        Debug.WriteLine($"[CAUPO RECYCLER] Inkrementalno osvjezavanje: {stopwatch.ElapsedMilliseconds} ms, bez ucitavanja slika.");

                        return;
                    }

                    var sources = requested.Select(a => new SourceArticle(
                        a, (a.Image as FileImageSource)?.File, (a.Image as StreamImageSource)?.Stream)).ToArray();

                    try
                    {
                        prepared = await Task.Run(() => PrepareArticlesAsync(sources, version));
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[CAUPO RECYCLER] Priprema artikala nije uspjela: {ex}");
                        prepared = sources.Select(x => new PreparedArticle(x.Article, null)).ToArray();
                    }

                    if (_released || _isLoading)
                        return;

                    if (version != Volatile.Read(ref _requestVersion) || prepared == null)
                        continue;

                    if (incremental)
                        PublishUpdatedItems(prepared);
                    else
                        PublishItems(prepared, version);

                    Debug.WriteLine($"[CAUPO RECYCLER] Pripremljeno {_items.Length} artikala za {stopwatch.ElapsedMilliseconds} ms.");
                    Debug.WriteLine($"[CAUPO RECYCLER] Memorijski cache: {_bitmapCache.Count} slika.");

                    return;
                }
            }
            finally
            {
                _isPreparing = false;

                if (_released)
                    _bitmapCache.Clear();
            }
        }

        // =====================================================
        // PONOVNA UPOTREBA VEC PRIPREMLJENIH SLIKA
        // =====================================================

        private bool TryReusePreparedImages(IReadOnlyList<Artikl> requested, out PreparedArticle[]? prepared)
        {
            var existing = _items.ToDictionary(x => x.Article.IdArtikla);

            var result = new PreparedArticle[requested.Count];

            for (int i = 0; i < requested.Count; i++)
            {
                var article = requested[i];

                if (article.Image == null)
                {
                    result[i] = new PreparedArticle(article, null);
                    continue;
                }

                if (!existing.TryGetValue(article.IdArtikla, out var previous) ||
                    previous.Image == null ||
                    !ReferenceEquals(previous.Article.Image, article.Image))
                {
                    prepared = null;
                    return false;
                }

                result[i] = ReferenceEquals(previous.Article, article)
                    ? previous
                    : new PreparedArticle(article, previous.Image);
            }

            prepared = result;

            return true;
        }

        // =====================================================
        // INKREMENTALNO OSVJEZAVANJE RECYCLERVIEWA
        // =====================================================

        private void PublishUpdatedItems(PreparedArticle[] prepared)
        {
            var previous = _items;

            bool sameOrder = previous.Length == prepared.Length;

            if (sameOrder)
            {
                for (int i = 0; i < previous.Length; i++)
                {
                    if (previous[i].Article.IdArtikla != prepared[i].Article.IdArtikla)
                    {
                        sameOrder = false;
                        break;
                    }
                }
            }

            if (sameOrder)
            {
                _items = prepared;

                int changed = 0;

                for (int i = 0; i < prepared.Length; i++)
                {
                    if (SameContent(previous[i], prepared[i]))
                        continue;

                    NotifyItemChanged(i);
                    changed++;
                }

                Debug.WriteLine($"[CAUPO RECYCLER] Osvjezeno elemenata: {changed}.");
            }
            else
            {
                using var callback = new ArticleDiffCallback(previous, prepared);
                using var diff = DiffUtil.CalculateDiff(callback, true);

                _items = prepared;

                diff.DispatchUpdatesTo(this);

                Debug.WriteLine($"[CAUPO RECYCLER] Promjena strukture: {previous.Length} -> {prepared.Length} artikala.");
            }

            _progressBar.Visibility = ViewStates.Gone;
            _recyclerView.Visibility = ViewStates.Visible;
        }

        private static bool SameContent(PreparedArticle previous, PreparedArticle current)
        {
            return ReferenceEquals(previous.Article, current.Article) &&
                   ReferenceEquals(previous.Image, current.Image);
        }

        private sealed class ArticleDiffCallback : DiffUtil.Callback
        {
            private readonly PreparedArticle[] _previous;
            private readonly PreparedArticle[] _current;

            public ArticleDiffCallback(PreparedArticle[] previous, PreparedArticle[] current)
            {
                _previous = previous;
                _current = current;
            }

            public override int OldListSize => _previous.Length;

            public override int NewListSize => _current.Length;

            public override bool AreItemsTheSame(int oldItemPosition, int newItemPosition)
            {
                return _previous[oldItemPosition].Article.IdArtikla ==
                       _current[newItemPosition].Article.IdArtikla;
            }

            public override bool AreContentsTheSame(int oldItemPosition, int newItemPosition)
            {
                return SameContent(_previous[oldItemPosition], _current[newItemPosition]);
            }
        }

        // =====================================================
        // POCETNI PRIKAZ I PROMJENA GRUPE
        // =====================================================

        private void PublishItems(PreparedArticle[] prepared, int version)
        {
            foreach (var holder in _boundHolders)
                holder.Unbind();

            _boundHolders.Clear();

            _items = prepared;
            _firstBindLogged = false;

            _progressBar.Visibility = ViewStates.Gone;
            _recyclerView.Visibility = ViewStates.Visible;

            NotifyDataSetChanged();

            if (_items.Length > 0)
                _recyclerView.ScrollToPosition(0);

            _recyclerView.RequestLayout();
            _recyclerView.Invalidate();

            _recyclerView.Post(() =>
            {
                if (_released || _isLoading || version != Volatile.Read(ref _requestVersion))
                    return;

                if (_recyclerView.Parent is FrameLayout container && container.Width > 0 && container.Height > 0)
                {
                    int width = container.Width;
                    int height = container.Height;

                    _recyclerView.ForceLayout();
                    container.ForceLayout();

                    container.Measure(
                        Android.Views.View.MeasureSpec.MakeMeasureSpec(width, MeasureSpecMode.Exactly),
                        Android.Views.View.MeasureSpec.MakeMeasureSpec(height, MeasureSpecMode.Exactly));

                    container.Layout(container.Left, container.Top, container.Right, container.Bottom);

                    _recyclerView.Invalidate();
                    container.Invalidate();
                }

                Debug.WriteLine($"[CAUPO RECYCLER] Pocetni prikaz: {_recyclerView.Width}x{_recyclerView.Height}, kontrole: {_recyclerView.ChildCount}, artikli: {_items.Length}.");
            });
        }

        private void ClearDisplayedItems()
        {
            if (_items.Length == 0)
                return;

            foreach (var holder in _boundHolders)
                holder.Unbind();

            _boundHolders.Clear();
            _items = Array.Empty<PreparedArticle>();

            NotifyDataSetChanged();
        }

        // =====================================================
        // GRUPNA PRIPREMA SLIKA
        // =====================================================

        private async Task<PreparedArticle[]?> PrepareArticlesAsync(SourceArticle[] sources, int version)
        {
            var paths = sources.Where(x => !string.IsNullOrWhiteSpace(x.Path))
                .Select(x => x.Path!).ToHashSet(StringComparer.Ordinal);

            int streamCount = sources.Count(x => string.IsNullOrWhiteSpace(x.Path) && x.Stream != null);
            int imageCount = paths.Count + streamCount;

            int thumbnailSize = imageCount == 0 ? MaxThumbnailSize :
                Math.Clamp((int)Math.Sqrt(MaxCacheBytes / (4d * imageCount)), 1, MaxThumbnailSize);

            if (_cacheThumbnailSize != thumbnailSize)
            {
                _bitmapCache.Clear();
                _cacheThumbnailSize = thumbnailSize;
            }

            int maxEntries = (int)(MaxCacheBytes / (4L * thumbnailSize * thumbnailSize));
            int missingEntries = paths.Count(path => !_bitmapCache.ContainsKey(path)) + streamCount;

            foreach (string path in _bitmapCache.Keys.ToArray())
            {
                if (_bitmapCache.Count + missingEntries <= maxEntries)
                    break;

                if (!paths.Contains(path))
                    _bitmapCache.Remove(path);
            }

            var prepared = new PreparedArticle[sources.Length];
            var failedPaths = new HashSet<string>(StringComparer.Ordinal);

            using var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };

            using var options = new BitmapFactory.Options
            {
                InScaled = false,
                InPreferredConfig = Bitmap.Config.Argb8888
            };

            int generated = 0;
            int saved = 0;
            int memoryHits = 0;
            int diskHits = 0;
            int failed = 0;

            for (int i = 0; i < sources.Length; i++)
            {
                if (version != Volatile.Read(ref _requestVersion))
                    return null;

                var source = sources[i];
                Bitmap? bitmap = null;

                try
                {
                    if (!string.IsNullOrWhiteSpace(source.Path))
                    {
                        if (_bitmapCache.TryGetValue(source.Path, out bitmap))
                        {
                            memoryHits++;
                        }
                        else if (!failedPaths.Contains(source.Path))
                        {
                            string thumbnailPath = GetThumbnailPath(source.Path, thumbnailSize);

                            bitmap = ReadThumbnail(thumbnailPath, thumbnailSize, options);

                            if (bitmap != null)
                            {
                                diskHits++;
                            }
                            else
                            {
                                bitmap = DecodeThumbnail(source.Path, null, thumbnailSize, bounds, options);

                                if (bitmap != null)
                                {
                                    generated++;

                                    if (SaveThumbnail(thumbnailPath, bitmap))
                                        saved++;
                                }
                            }

                            if (bitmap != null)
                            {
                                _bitmapCache[source.Path] = bitmap;
                            }
                            else
                            {
                                failedPaths.Add(source.Path);
                                failed++;
                            }
                        }
                    }
                    else if (source.Stream != null)
                    {
                        using var stream = await source.Stream(CancellationToken.None).ConfigureAwait(false);

                        if (stream != null)
                        {
                            using var buffer = new MemoryStream();

                            await stream.CopyToAsync(buffer).ConfigureAwait(false);

                            bitmap = DecodeThumbnail(null, buffer.ToArray(), thumbnailSize, bounds, options);

                            if (bitmap != null)
                                generated++;
                            else
                                failed++;
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (source.Path != null)
                        failedPaths.Add(source.Path);

                    failed++;

                    Debug.WriteLine($"[CAUPO RECYCLER] Slika artikla {source.Article.IdArtikla}: {ex.Message}");
                }

                prepared[i] = new PreparedArticle(source.Article, bitmap);
            }

            if (version != Volatile.Read(ref _requestVersion))
                return null;

            if (diskHits > 0 || generated > 0)
                RemoveUnusedThumbnails(paths);

            Debug.WriteLine($"[CAUPO RECYCLER] Minijature {thumbnailSize}px: RAM={memoryHits}, disk={diskHits}, generisano={generated}, spremljeno={saved}, neuspjesno={failed}.");

            return prepared;
        }

        // =====================================================
        // TRAJNI CACHE MINIJATURA
        // =====================================================

        private static string GetThumbnailPath(string originalPath, int size)
        {
            return $"{originalPath}.thumb-{size}.png";
        }

        private static Bitmap? ReadThumbnail(string path, int size, BitmapFactory.Options options)
        {
            try
            {
                if (!File.Exists(path))
                    return null;

                options.InSampleSize = 1;

                var bitmap = BitmapFactory.DecodeFile(path, options);

                if (bitmap != null)
                {
                    if (bitmap.Width > 0 && bitmap.Height > 0 && bitmap.Width <= size && bitmap.Height <= size)
                        return bitmap;

                    bitmap.Dispose();
                }

                File.Delete(path);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[CAUPO THUMBNAILS] Citanje minijature: {ex.Message}");
            }

            return null;
        }

        private static bool SaveThumbnail(string path, Bitmap bitmap)
        {
            string tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                using (var stream = File.Create(tempPath))
                {
                    if (!bitmap.Compress(Bitmap.CompressFormat.Png!, 100, stream))
                        return false;
                }

                File.Move(tempPath, path, overwrite: true);

                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[CAUPO THUMBNAILS] Spremanje minijature: {ex.Message}");
                return false;
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[CAUPO THUMBNAILS] Brisanje privremenog fajla: {ex.Message}");
                }
            }
        }

        private static void RemoveUnusedThumbnails(IEnumerable<string> originalPaths)
        {
            var folders = originalPaths.Select(path => Path.GetDirectoryName(path))
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.Ordinal);

            int removed = 0;

            foreach (string? folder in folders)
            {
                try
                {
                    foreach (string thumbnail in Directory.EnumerateFiles(folder!, "*.img.thumb-*.png"))
                    {
                        int index = thumbnail.LastIndexOf(".thumb-", StringComparison.Ordinal);

                        if (index < 0)
                            continue;

                        string original = thumbnail[..index];

                        if (File.Exists(original))
                            continue;

                        File.Delete(thumbnail);
                        removed++;
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[CAUPO THUMBNAILS] Ciscenje minijatura: {ex.Message}");
                }
            }

            if (removed > 0)
                Debug.WriteLine($"[CAUPO THUMBNAILS] Uklonjeno zastarjelih minijatura: {removed}.");
        }

        // =====================================================
        // DEKODIRANJE ORIGINALNE SLIKE
        // =====================================================

        private static Bitmap? DecodeThumbnail(string? path, byte[]? bytes, int size, BitmapFactory.Options bounds, BitmapFactory.Options options)
        {
            if (path != null)
                BitmapFactory.DecodeFile(path, bounds);
            else if (bytes is { Length: > 0 })
                BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, bounds);
            else
                return null;

            int width = bounds.OutWidth;
            int height = bounds.OutHeight;

            if (width <= 0 || height <= 0)
                return null;

            int largest = Math.Max(width, height);
            int sampleSize = 1;

            while (largest / sampleSize >= size * 2)
                sampleSize *= 2;

            options.InSampleSize = sampleSize;

            Bitmap? bitmap = path != null
                ? BitmapFactory.DecodeFile(path, options)
                : BitmapFactory.DecodeByteArray(bytes!, 0, bytes!.Length, options);

            if (bitmap == null)
                return null;

            largest = Math.Max(bitmap.Width, bitmap.Height);

            if (largest <= size)
                return bitmap;

            double scale = (double)size / largest;

            int targetWidth = Math.Max(1, (int)Math.Round(bitmap.Width * scale));
            int targetHeight = Math.Max(1, (int)Math.Round(bitmap.Height * scale));

            var resized = Bitmap.CreateScaledBitmap(bitmap, targetWidth, targetHeight, true);

            if (!ReferenceEquals(bitmap, resized))
                bitmap.Dispose();

            return resized;
        }

        // =====================================================
        // TEME I STIL DUGMADI
        // =====================================================

        public void UpdateTheme()
        {
            var app = MauiApplication.Current;

            if (app == null)
                return;

            string prefix = app.RequestedTheme == AppTheme.Dark ? "Dark" : "Light";

            _backgroundColor = ((MauiColor)app.Resources[prefix + "Article"]).ToPlatform();
            _pressedColor = ((MauiColor)app.Resources[prefix + "ArticleHover"]).ToPlatform();
            _borderColor = ((MauiColor)app.Resources[prefix + "Outline"]).ToPlatform();
            _textColor = ((MauiColor)app.Resources[prefix + "GlobalFont"]).ToPlatform();

            _themeVersion++;

            foreach (var holder in _boundHolders)
                holder.ApplyTheme();
        }

        private GradientDrawable CreateBackground(AColor color)
        {
            var drawable = new GradientDrawable();

            drawable.SetColor(color);
            drawable.SetCornerRadius(Dp(6));
            drawable.SetStroke(Math.Max(1, Dp(0.5f)), _borderColor);

            return drawable;
        }

        private StateListDrawable CreateButtonBackground()
        {
            var background = new StateListDrawable();

            background.AddState(new[] { Android.Resource.Attribute.StatePressed }, CreateBackground(_pressedColor));
            background.AddState(Array.Empty<int>(), CreateBackground(_backgroundColor));

            return background;
        }

        // =====================================================
        // KREIRANJE NATIVNOG DUGMETA
        // =====================================================

        public override RecyclerView.ViewHolder OnCreateViewHolder(ViewGroup parent, int viewType)
        {
            var root = new FrameLayout(_context)
            {
                Clickable = true,
                LongClickable = true,
                Focusable = true,
                ImportantForAccessibility = ImportantForAccessibility.Yes
            };

            root.SetClipChildren(true);

            var rootParams = new RecyclerView.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(64));

            int halfGap = Dp(1.5f);

            rootParams.SetMargins(halfGap, 0, Dp(3) - halfGap, Dp(3));
            root.LayoutParameters = rootParams;

            var image = new ImageView(_context)
            {
                ImportantForAccessibility = ImportantForAccessibility.No
            };

            image.SetScaleType(ImageView.ScaleType.FitCenter);

            var imageParams = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(31), GravityFlags.Top);

            imageParams.SetMargins(Dp(3), Dp(3), Dp(3), 0);

            var label = new TextView(_context)
            {
                Gravity = GravityFlags.Center,
                Ellipsize = TextUtils.TruncateAt.End,
                Typeface = _typeface,
                ImportantForAccessibility = ImportantForAccessibility.No
            };

            label.SetTextSize(ComplexUnitType.Sp, 8.5f);
            label.SetMaxLines(2);
            label.SetIncludeFontPadding(false);

            var labelParams = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(27), GravityFlags.Bottom);

            labelParams.SetMargins(Dp(2), 0, Dp(2), Dp(3));

            root.AddView(image, imageParams);
            root.AddView(label, labelParams);

            var holder = new ArticleHolder(this, root, image, label);

            holder.ApplyTheme();

            return holder;
        }

        public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position)
        {
            if (holder is not ArticleHolder articleHolder)
                return;

            _boundHolders.Add(articleHolder);

            articleHolder.Bind(_items[position]);

            if (!_firstBindLogged)
            {
                _firstBindLogged = true;

                Debug.WriteLine($"[CAUPO RECYCLER] Prvi bind: pozicija {position}, bitmapa: {_items[position].Image != null}.");
            }
        }

        public override void OnViewRecycled(Java.Lang.Object holder)
        {
            if (holder is ArticleHolder articleHolder)
            {
                articleHolder.Unbind();
                _boundHolders.Remove(articleHolder);
            }

            base.OnViewRecycled(holder);
        }

        // =====================================================
        // OSLOBADJANJE RESURSA
        // =====================================================

        public void Release()
        {
            _released = true;

            Interlocked.Increment(ref _requestVersion);

            foreach (var holder in _boundHolders)
                holder.Unbind();

            _boundHolders.Clear();

            _items = Array.Empty<PreparedArticle>();
            _requestedItems = Array.Empty<Artikl>();

            if (!_isPreparing)
                _bitmapCache.Clear();
        }

        // =====================================================
        // RECIKLIRANI PRIKAZ ARTIKLA
        // =====================================================

        private sealed class ArticleHolder : RecyclerView.ViewHolder
        {
            private readonly ArticlesAdapter _adapter;
            private readonly FrameLayout _root;
            private readonly ImageView _image;
            private readonly TextView _label;

            private Artikl? _artikl;
            private Bitmap? _currentBitmap;
            private string? _currentText;
            private int _appliedTheme = -1;

            public ArticleHolder(ArticlesAdapter adapter, FrameLayout root, ImageView image, TextView label) : base(root)
            {
                _adapter = adapter;
                _root = root;
                _image = image;
                _label = label;

                root.Click += Root_Click;
                root.LongClick += Root_LongClick;
            }

            public void ApplyTheme()
            {
                if (_appliedTheme == _adapter._themeVersion)
                    return;

                _root.Background = _adapter.CreateButtonBackground();
                _label.SetTextColor(_adapter._textColor);

                _appliedTheme = _adapter._themeVersion;
            }

            public void Bind(PreparedArticle item)
            {
                _artikl = item.Article;

                string text = item.Article.PrikazNaziva;

                if (_currentText != text)
                {
                    _currentText = text;

                    _label.Text = text;
                    _root.ContentDescription = text;
                }

                ApplyTheme();

                if (!ReferenceEquals(_currentBitmap, item.Image))
                {
                    _currentBitmap = item.Image;

                    if (item.Image != null)
                        _image.SetImageBitmap(item.Image);
                    else
                        _image.SetImageDrawable(null);
                }
            }

            public void Unbind()
            {
                _artikl = null;

                if (_currentBitmap != null)
                {
                    _currentBitmap = null;
                    _image.SetImageDrawable(null);
                }
            }

            private void Root_Click(object? sender, EventArgs e)
            {
                if (_artikl != null)
                    _adapter._owner.RaiseArticleTapped(_artikl);
            }

            private void Root_LongClick(object? sender, Android.Views.View.LongClickEventArgs e)
            {
                e.Handled = _artikl != null;

                if (_artikl != null)
                    _adapter._owner.RaiseArticleLongPressed(_artikl);
            }
        }
    }
}