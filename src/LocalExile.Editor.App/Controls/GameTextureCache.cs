using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dds;

namespace LocalExile.Editor.App.Controls;

/// <summary>
/// Parsed sprite-sheet sub-rectangle from PoE's <c>art/uiimages1.txt</c>.
/// </summary>
public readonly record struct UiSpriteEntry(
    string SpriteName,
    string AtlasVirtualPath,
    int X1,
    int Y1,
    int X2,
    int Y2)
{
    public int Width => Math.Max(0, X2 - X1 + 1);
    public int Height => Math.Max(0, Y2 - Y1 + 1);
}

/// <summary>
/// Lazy, viewport-culled, bounded-LRU texture cache for PoE <c>.dds</c> virtual assets and
/// <c>art/uiimages1.txt</c> UI sprite-sheet crops.
/// Decodes DDS textures asynchronously on background workers so panning/zooming stays 60 FPS,
/// and materializes/evicts Avalonia bitmaps safely on the UI thread via <see cref="DrainCompleted"/>.
/// </summary>
public sealed class GameTextureCache : IDisposable
{
    public const int DefaultMaxEntries = 512;
    private const int MaxAtlasImageCache = 4;
    private const int MaxConcurrentDecodes = 3;
    private const string UiImagesIndexPath = "art/uiimages1.txt";

    private sealed class CacheEntry
    {
        public CacheEntry(string key, IDisposable resource)
        {
            Key = key;
            Resource = resource;
        }

        public string Key { get; }
        public IDisposable Resource { get; }
    }

    private readonly record struct DecodeRequest(string CacheKey, string PathOrSprite, bool IsUiSprite);
    private readonly record struct DecodedResult(string CacheKey, RgbaImage? Image);

    private readonly Func<string, byte[]?> _readAssetBytes;
    private readonly Action? _onTextureDecoded;
    private readonly Func<RgbaImage, IDisposable?> _bitmapFactory;
    private readonly int _maxEntries;

    private readonly object _lruLock = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<CacheEntry> _lru = new();
    private readonly HashSet<string> _missingKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pendingKeys = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentQueue<DecodeRequest> _decodeQueue = new();
    private readonly ConcurrentQueue<DecodedResult> _completedQueue = new();

    private readonly object _atlasLock = new();
    private Dictionary<string, UiSpriteEntry>? _uiSprites;
    private bool _uiSpritesLoaded;
    private readonly Dictionary<string, LinkedListNode<(string Path, RgbaImage Image)>> _atlasCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Path, RgbaImage Image)> _atlasLru = new();

    private int _activeWorkers;
    private volatile bool _disposed;

    public GameTextureCache(
        Func<string, byte[]?> readAssetBytes,
        Action? onTextureDecoded = null,
        int maxEntries = DefaultMaxEntries,
        Func<RgbaImage, IDisposable?>? bitmapFactory = null)
    {
        _readAssetBytes = readAssetBytes ?? throw new ArgumentNullException(nameof(readAssetBytes));
        _onTextureDecoded = onTextureDecoded;
        _maxEntries = Math.Max(1, maxEntries);
        _bitmapFactory = bitmapFactory ?? CreateAvaloniaBitmap;
    }

    public int MaxEntries => _maxEntries;

    public int CachedCount
    {
        get
        {
            lock (_lruLock)
            {
                return _entries.Count;
            }
        }
    }

    public int MissingCount
    {
        get
        {
            lock (_lruLock)
            {
                return _missingKeys.Count;
            }
        }
    }

    public bool HasPendingWork
    {
        get
        {
            lock (_lruLock)
            {
                return _pendingKeys.Count > 0 || !_completedQueue.IsEmpty;
            }
        }
    }

    /// <summary>
    /// Returns a cached Avalonia <see cref="Bitmap"/> for a direct virtual texture path (e.g.
    /// <c>Art/2DArt/SkillIcons/passives/lavalash.dds</c>), or schedules an asynchronous background decode
    /// and returns <see langword="null"/> until ready.
    /// </summary>
    public Bitmap? TryGetBitmap(string? virtualPath)
        => TryGetResource(NormalizeKey(virtualPath), isUiSprite: false) as Bitmap;

    /// <summary>
    /// Returns a cached Avalonia <see cref="Bitmap"/> for a UI sprite name from <c>art/uiimages1.txt</c>
    /// (e.g. <c>Art/2DArt/UIImages/InGame/PassiveSkillScreenGroupBackgroundSmall</c>), or schedules
    /// an asynchronous background decode/crop and returns <see langword="null"/> until ready.
    /// </summary>
    public Bitmap? TryGetUiSprite(string? spriteName)
        => TryGetResource(NormalizeKey(spriteName), isUiSprite: true) as Bitmap;

    /// <summary>
    /// Non-blocking cache lookup returning the underlying cached <see cref="IDisposable"/> resource
    /// (a <see cref="WriteableBitmap"/> in production, or a test double in headless unit tests).
    /// </summary>
    public IDisposable? TryGetResource(string? key, bool isUiSprite = false)
    {
        if (_disposed || string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        string norm = NormalizeKey(key);
        string cacheKey = isUiSprite ? "sprite:" + norm : norm;

        lock (_lruLock)
        {
            if (_entries.TryGetValue(cacheKey, out LinkedListNode<CacheEntry>? node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                return node.Value.Resource;
            }

            if (_missingKeys.Contains(cacheKey) || !_pendingKeys.Add(cacheKey))
            {
                return null;
            }
        }

        _decodeQueue.Enqueue(new DecodeRequest(cacheKey, norm, isUiSprite));
        EnsureWorkersRunning();
        return null;
    }

    /// <summary>
    /// Synchronous decode-and-insert helper intended for deterministic headless testing.
    /// </summary>
    public IDisposable? GetOrLoadSync(string key, bool isUiSprite = false)
    {
        if (_disposed || string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        string norm = NormalizeKey(key);
        string cacheKey = isUiSprite ? "sprite:" + norm : norm;

        lock (_lruLock)
        {
            if (_entries.TryGetValue(cacheKey, out LinkedListNode<CacheEntry>? existing))
            {
                _lru.Remove(existing);
                _lru.AddFirst(existing);
                return existing.Value.Resource;
            }

            if (_missingKeys.Contains(cacheKey))
            {
                return null;
            }
        }

        RgbaImage? decoded = DecodeRequestCore(new DecodeRequest(cacheKey, norm, isUiSprite));
        return InsertDecodedResult(cacheKey, decoded);
    }

    /// <summary>
    /// Materializes completed background decodes into bitmaps and enforces bounded LRU eviction.
    /// Call on the UI thread (e.g. at the start of <c>Render</c>) so bitmaps are created and evicted
    /// without cross-thread races.
    /// </summary>
    public int DrainCompleted(int maxPerFrame = 24)
    {
        if (_disposed)
        {
            return 0;
        }

        int processed = 0;
        while (processed < maxPerFrame && _completedQueue.TryDequeue(out DecodedResult result))
        {
            InsertDecodedResult(result.CacheKey, result.Image);
            processed++;
        }

        if (!_completedQueue.IsEmpty && !_disposed)
        {
            _onTextureDecoded?.Invoke();
        }

        return processed;
    }

    /// <summary>Clears all cached bitmaps and negative-lookup entries (e.g. when workspace/bundles change).</summary>
    public void Clear()
    {
        List<IDisposable> toDispose = [];
        lock (_lruLock)
        {
            foreach (CacheEntry entry in _lru)
            {
                toDispose.Add(entry.Resource);
            }

            _lru.Clear();
            _entries.Clear();
            _missingKeys.Clear();
            _pendingKeys.Clear();
        }

        while (_decodeQueue.TryDequeue(out _)) { }
        while (_completedQueue.TryDequeue(out _)) { }

        lock (_atlasLock)
        {
            _atlasCache.Clear();
            _atlasLru.Clear();
            _uiSprites = null;
            _uiSpritesLoaded = false;
        }

        foreach (IDisposable item in toDispose)
        {
            try
            {
                item.Dispose();
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Clear();
    }

    private IDisposable? InsertDecodedResult(string cacheKey, RgbaImage? image)
    {
        if (_disposed)
        {
            return null;
        }

        if (image is null)
        {
            lock (_lruLock)
            {
                _pendingKeys.Remove(cacheKey);
                _missingKeys.Add(cacheKey);
            }

            return null;
        }

        IDisposable? resource;
        try
        {
            resource = _bitmapFactory(image);
        }
        catch
        {
            resource = null;
        }

        if (resource is null)
        {
            lock (_lruLock)
            {
                _pendingKeys.Remove(cacheKey);
                _missingKeys.Add(cacheKey);
            }

            return null;
        }

        List<IDisposable>? evicted = null;
        lock (_lruLock)
        {
            _pendingKeys.Remove(cacheKey);
            if (_disposed)
            {
                resource.Dispose();
                return null;
            }

            if (_entries.TryGetValue(cacheKey, out LinkedListNode<CacheEntry>? existing))
            {
                _lru.Remove(existing);
                _lru.AddFirst(existing);
                resource.Dispose();
                return existing.Value.Resource;
            }

            var node = new LinkedListNode<CacheEntry>(new CacheEntry(cacheKey, resource));
            _lru.AddFirst(node);
            _entries[cacheKey] = node;

            while (_entries.Count > _maxEntries && _lru.Last is { } tail)
            {
                _lru.RemoveLast();
                _entries.Remove(tail.Value.Key);
                evicted ??= [];
                evicted.Add(tail.Value.Resource);
            }
        }

        if (evicted is not null)
        {
            foreach (IDisposable item in evicted)
            {
                try
                {
                    item.Dispose();
                }
                catch
                {
                    // Best-effort cleanup.
                }
            }
        }

        return resource;
    }

    private void EnsureWorkersRunning()
    {
        while (!_disposed && !_decodeQueue.IsEmpty)
        {
            int current = Volatile.Read(ref _activeWorkers);
            if (current >= MaxConcurrentDecodes)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _activeWorkers, current + 1, current) == current)
            {
                _ = Task.Run(WorkerLoop);
                return;
            }
        }
    }

    private void WorkerLoop()
    {
        try
        {
            while (!_disposed && _decodeQueue.TryDequeue(out DecodeRequest req))
            {
                RgbaImage? decoded = null;
                try
                {
                    decoded = DecodeRequestCore(req);
                }
                catch
                {
                    decoded = null;
                }

                if (_disposed)
                {
                    break;
                }

                _completedQueue.Enqueue(new DecodedResult(req.CacheKey, decoded));
                _onTextureDecoded?.Invoke();
            }
        }
        finally
        {
            Interlocked.Decrement(ref _activeWorkers);
            if (!_disposed && !_decodeQueue.IsEmpty)
            {
                EnsureWorkersRunning();
            }
        }
    }

    private RgbaImage? DecodeRequestCore(DecodeRequest req)
    {
        if (req.IsUiSprite)
        {
            return DecodeUiSprite(req.PathOrSprite);
        }

        return DecodeDirectTexture(req.PathOrSprite);
    }

    private RgbaImage? DecodeDirectTexture(string virtualPath)
    {
        byte[]? bytes = _readAssetBytes(virtualPath);
        if (bytes is null || bytes.Length == 0)
        {
            return null;
        }

        string ext = Path.GetExtension(virtualPath);
        return PureImageCodec.TryDecode(bytes, ext, out RgbaImage? decoded) ? decoded : null;
    }

    private RgbaImage? DecodeUiSprite(string spriteName)
    {
        Dictionary<string, UiSpriteEntry>? index = GetOrLoadUiSpriteIndex();
        if (index is not null && index.TryGetValue(spriteName, out UiSpriteEntry entry))
        {
            RgbaImage? atlas = GetOrDecodeAtlasImage(entry.AtlasVirtualPath);
            if (atlas is not null)
            {
                return CropRgbaImage(atlas, entry.X1, entry.Y1, entry.X2, entry.Y2);
            }
        }

        // Graceful fallback: if a direct .dds file exists at the sprite path (e.g. modded loose texture)
        string fallbackDds = spriteName.EndsWith(".dds", StringComparison.OrdinalIgnoreCase)
            ? spriteName
            : spriteName + ".dds";
        return DecodeDirectTexture(fallbackDds);
    }

    private Dictionary<string, UiSpriteEntry>? GetOrLoadUiSpriteIndex()
    {
        lock (_atlasLock)
        {
            if (_uiSpritesLoaded)
            {
                return _uiSprites;
            }
        }

        Dictionary<string, UiSpriteEntry>? parsed = null;
        byte[]? bytes = _readAssetBytes(UiImagesIndexPath);
        if (bytes is { Length: > 0 })
        {
            try
            {
                string text = AssetTextEncoding.Decode(bytes);
                parsed = ParseUiImagesIndex(text);
            }
            catch
            {
                parsed = null;
            }
        }

        lock (_atlasLock)
        {
            if (!_uiSpritesLoaded)
            {
                _uiSprites = parsed;
                _uiSpritesLoaded = true;
            }

            return _uiSprites;
        }
    }

    private RgbaImage? GetOrDecodeAtlasImage(string atlasVirtualPath)
    {
        string norm = NormalizeKey(atlasVirtualPath);
        lock (_atlasLock)
        {
            if (_atlasCache.TryGetValue(norm, out LinkedListNode<(string Path, RgbaImage Image)>? node))
            {
                _atlasLru.Remove(node);
                _atlasLru.AddFirst(node);
                return node.Value.Image;
            }
        }

        RgbaImage? decoded = DecodeDirectTexture(norm);
        if (decoded is null)
        {
            return null;
        }

        lock (_atlasLock)
        {
            if (_atlasCache.TryGetValue(norm, out LinkedListNode<(string Path, RgbaImage Image)>? existing))
            {
                _atlasLru.Remove(existing);
                _atlasLru.AddFirst(existing);
                return existing.Value.Image;
            }

            var node = new LinkedListNode<(string Path, RgbaImage Image)>((norm, decoded));
            _atlasLru.AddFirst(node);
            _atlasCache[norm] = node;

            while (_atlasCache.Count > MaxAtlasImageCache && _atlasLru.Last is { } tail)
            {
                _atlasLru.RemoveLast();
                _atlasCache.Remove(tail.Value.Path);
            }
        }

        return decoded;
    }

    /// <summary>
    /// Parses PoE's <c>art/uiimages1.txt</c> lines of the form:
    /// <c>"Art/2DArt/UIImages/..." "Art/Textures/Interface/.../1.dds" x1 y1 x2 y2</c>.
    /// </summary>
    public static Dictionary<string, UiSpriteEntry> ParseUiImagesIndex(string text)
    {
        var map = new Dictionary<string, UiSpriteEntry>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(text))
        {
            return map;
        }

        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            ReadOnlySpan<char> span = line.AsSpan().Trim();
            if (span.Length < 10 || span[0] != '"')
            {
                continue;
            }

            int endName = span[1..].IndexOf('"');
            if (endName <= 0)
            {
                continue;
            }

            string spriteName = NormalizeKey(span.Slice(1, endName).ToString());
            ReadOnlySpan<char> rest = span[(endName + 2)..].TrimStart();
            if (rest.Length < 4 || rest[0] != '"')
            {
                continue;
            }

            int endAtlas = rest[1..].IndexOf('"');
            if (endAtlas <= 0)
            {
                continue;
            }

            string atlasPath = NormalizeKey(rest.Slice(1, endAtlas).ToString());
            string[] coords = rest[(endAtlas + 2)..].ToString()
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (coords.Length < 4
                || !int.TryParse(coords[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int x1)
                || !int.TryParse(coords[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int y1)
                || !int.TryParse(coords[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int x2)
                || !int.TryParse(coords[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int y2))
            {
                continue;
            }

            map.TryAdd(spriteName, new UiSpriteEntry(spriteName, atlasPath, x1, y1, x2, y2));
        }

        return map;
    }

    public static RgbaImage? CropRgbaImage(RgbaImage source, int x1, int y1, int x2, int y2)
    {
        int sx1 = Math.Clamp(x1, 0, source.Width - 1);
        int sy1 = Math.Clamp(y1, 0, source.Height - 1);
        int sx2 = Math.Clamp(x2, sx1, source.Width - 1);
        int sy2 = Math.Clamp(y2, sy1, source.Height - 1);
        int w = sx2 - sx1 + 1;
        int h = sy2 - sy1 + 1;
        if (w <= 0 || h <= 0)
        {
            return null;
        }

        if (sx1 == 0 && sy1 == 0 && w == source.Width && h == source.Height)
        {
            return source;
        }

        byte[] dst = new byte[checked(w * h * 4)];
        int srcStride = source.Width * 4;
        int dstStride = w * 4;
        for (int row = 0; row < h; row++)
        {
            Buffer.BlockCopy(
                source.Pixels,
                ((sy1 + row) * srcStride) + (sx1 * 4),
                dst,
                row * dstStride,
                dstStride);
        }

        return new RgbaImage(w, h, dst);
    }

    private static IDisposable? CreateAvaloniaBitmap(RgbaImage image)
    {
        var pixelSize = new PixelSize(image.Width, image.Height);
        var wb = new WriteableBitmap(pixelSize, new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Unpremul);
        using ILockedFramebuffer fb = wb.Lock();
        int rowBytes = image.Width * 4;
        for (int y = 0; y < image.Height; y++)
        {
            Marshal.Copy(image.Pixels, y * rowBytes, fb.Address + (y * fb.RowBytes), rowBytes);
        }

        return wb;
    }

    private static string NormalizeKey(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Trim().Replace('\\', '/').TrimStart('/');
}
