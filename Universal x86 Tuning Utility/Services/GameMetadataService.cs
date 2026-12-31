using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Universal_x86_Tuning_Utility.Models;
using Universal_x86_Tuning_Utility.Scripts.Misc;

namespace Universal_x86_Tuning_Utility.Services;

public sealed class GameMetadataService
{
    private static readonly HttpClient Shared = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        MaxConnectionsPerServer = 4,
        UseCookies = false,
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30)
    })
    {
        Timeout = TimeSpan.FromSeconds(6),
        MaxResponseContentBufferSize = 4 * 1024 * 1024
    };

    private Task<string?> FindGridIdAsync(string title, CancellationToken token) =>
        JsonAsync(GetImages.SteamGridRequest("search/autocomplete/" + Uri.EscapeDataString(title)),
            root => MatchId(Rows(root, "data"), title), token);

    internal static string? NativeStoreCover(GameStoreGame game) =>
        ValidId(game.SteamId) ? SteamHeader(game.SteamId) : null;

    internal async Task<string?> GetStoreCoverAsync(GameStoreGame game, CancellationToken token)
    {
        if (NativeStoreCover(game) is { } cover) return cover;
        if (!GameOfflineCache.NetworkAvailable) return null;
        var title = GameStoreService.SearchTitle(game.Name);
        if (title.Length == 0) return null;
        var id = await FindGridIdAsync(title, token).ConfigureAwait(false);
        if (id == null) return null;
        var request = GetImages.SteamGridRequest($"grids/game/{id}?dimensions=460x215,920x430&types=static&mimes=image/png,image/jpeg&nsfw=false&humor=false");
        return await JsonAsync(request, root => Rows(root, "data")
            .Where(item => Field(item, "nsfw").ValueKind != JsonValueKind.True && Field(item, "humor").ValueKind != JsonValueKind.True)
            .OrderByDescending(item => Number(item, "score"))
            .Select(item => Https(Text(item, "url"), "steamgriddb.com"))
            .FirstOrDefault(url => url != null), token).ConfigureAwait(false);
    }

    internal sealed record SquareCover(string Url, string Thumbnail, int Width, int Preference, int Votes);

    internal async Task<SquareCover[]> GetSquareCoversAsync(GameLibraryEntry game, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (game.IsManual || !GameOfflineCache.NetworkAvailable) return Array.Empty<SquareCover>();

        string? platform = null;
        if (ValidId(game.Id))
        {
            if (game.Launcher == "Steam") platform = "steam/" + game.Id;
            else if (game.Launcher.StartsWith("GOG", StringComparison.OrdinalIgnoreCase)) platform = "gog/" + game.Id;
        }
        if (platform == null)
        {
            var title = GameStoreService.SearchTitle(game.Name);
            if (title.Length == 0) return Array.Empty<SquareCover>();
            var id = await FindGridIdAsync(title, token).ConfigureAwait(false);
            if (id == null) return Array.Empty<SquareCover>();
            platform = "game/" + id;
        }
        var request = GetImages.SteamGridRequest($"grids/{platform}?dimensions=512x512,1024x1024&types=static&mimes=image/png,image/jpeg&nsfw=false&humor=false&epilepsy=false");
        return await JsonAsync(request, SquareCovers, token).ConfigureAwait(false) ?? Array.Empty<SquareCover>();
    }

    private static SquareCover[] SquareCovers(JsonElement root) => Rows(root, "data")
        .Select(ParseSquareCover)
        .OfType<SquareCover>()
        .OrderByDescending(cover => cover.Preference)
        .ThenByDescending(cover => cover.Width)
        .ThenByDescending(cover => cover.Votes)
        .DistinctBy(cover => cover.Url)
        .Take(6)
        .ToArray();

    private static SquareCover? ParseSquareCover(JsonElement item)
    {
        int width = Number(item, "width");
        if (width is not (512 or 1024) || width != Number(item, "height") ||
            Field(item, "nsfw").ValueKind == JsonValueKind.True || Field(item, "humor").ValueKind == JsonValueKind.True ||
            Field(item, "epilepsy").ValueKind == JsonValueKind.True || Field(item, "animated").ValueKind == JsonValueKind.True ||
            Text(item, "mime") is not (null or "image/png" or "image/jpeg")) return null;

        var url = Https(Text(item, "url"), "steamgriddb.com");
        var thumbnail = Https(Text(item, "thumb"), "steamgriddb.com");
        if (url == null || thumbnail == null || url == thumbnail) return null;

        var tags = Rows(item, "tags").Select(tag => tag.ValueKind == JsonValueKind.String ? tag.GetString() : Text(tag, "name"));
        var labels = Normalise(string.Join(" ", tags.Append(Text(item, "notes"))));
        if (Regex.IsMatch(labels, @"\b(JEWEL ?CASE|STEEL ?BOOK|DVD CASE|BOX MOCK ?UP|SPINE|BORDER|SIDE ?BAR)\b") ||
            Regex.IsMatch(labels, @"\b(STEAM|GOG|XBOX|PLAYSTATION|PLATFORM) (CASE|BANNER|HEADER|TEMPLATE|LOGO|BRANDING)\b"))
            return null;

        bool custom = Text(item, "style") is "material" or "blurred" or "no_logo" ||
            Regex.IsMatch(labels, @"\b(FAN ?ART|CUSTOM|UNOFFICIAL|MINIMALIST|REDESIGN|NO LOGO)\b");
        bool original = Regex.IsMatch(labels, @"\b(OFFICIAL|ORIGINAL|KEY ?ART|PUBLISHER|RETAIL ART)\b");
        int votes = Field(item, "upvotes").ValueKind == JsonValueKind.Number
            ? Number(item, "upvotes") - Number(item, "downvotes") : Number(item, "score");
        int preference = custom ? 0 : original ? 2 : 1;
        return new SquareCover(url, thumbnail, width, preference, votes);
    }

    internal static string? NativeBanner(GameLibraryEntry game) =>
        game.Launcher == "Steam" && ValidId(game.Id) ? SteamHeader(game.Id) : null;

    private static string SteamHeader(string id)
    {
        const string file = "header.jpg";
        const string alternate = "library_header.jpg";
        if (GameAchievementService.GetSteamPath() is { Length: > 0 } path)
        {
            var cache = Path.Combine(path, "appcache", "librarycache");
            var folder = Path.Combine(cache, id);
            if (Directory.Exists(folder))
            {
                try
                {
                    var options = new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        MaxRecursionDepth = 1,
                        AttributesToSkip = FileAttributes.ReparsePoint
                    };
                    var asset = Directory.EnumerateFiles(folder, "*.jpg", options)
                        .FirstOrDefault(item => Path.GetFileName(item) == file || Path.GetFileName(item) == alternate);
                    if (asset != null) return asset;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            var legacy = Path.Combine(cache, id + "_" + file);
            if (File.Exists(legacy)) return legacy;
            var alternateLegacy = Path.Combine(cache, id + "_" + alternate);
            if (File.Exists(alternateLegacy)) return alternateLegacy;
        }
        return $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{id}/{file}";
    }

    public Task<GameMetadata> GetDetailsAsync(GameLibraryEntry game, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (game.IsManual) return Task.FromResult(new GameMetadata());
        return DetailsAsync(game.Name, game.Launcher == "Steam" ? game.Id : null, game.Launcher, game.Id, cancellationToken);
    }

    public Task<GameMetadata> GetDetailsAsync(string name, string? steamAppId, CancellationToken cancellationToken, string? launcher = null) =>
        DetailsAsync(name, steamAppId, launcher, null, cancellationToken);

    private static string SteamLocale => $"cc={RegionInfo.CurrentRegion.TwoLetterISORegionName}&l={SteamLanguage()}";

    private sealed record SteamMatch(string Id, int? Score);

    private Task<SteamMatch?> SearchSteamAsync(string title, string? appId, CancellationToken token)
    {
        var term = Regex.Replace(title, @"\s+(?:[-–]\s*(?:19|20)\d{2}|\((?:19|20)\d{2}\))$", "");
        var query = $"https://store.steampowered.com/api/storesearch/?term={Uri.EscapeDataString(term)}&{SteamLocale}";
        return JsonAsync(new HttpRequestMessage(HttpMethod.Get, query), root =>
        {
            var games = Rows(root, "items").Where(item => Text(item, "type") == "app" &&
                Field(item, "is_dlc").ValueKind != JsonValueKind.True).ToArray();
            var id = appId ?? MatchId(games, title);
            if (id == null) return null;
            var match = games.FirstOrDefault(item => Field(item, "id").ToString() == id);
            return match.ValueKind == JsonValueKind.Object ? new SteamMatch(id, MetacriticScore(match)) : null;
        }, token);
    }

    internal async Task<int?> GetMetacriticAsync(string name, string appId, bool useAppDetails, CancellationToken token)
    {
        if (!ValidId(appId) || !GameOfflineCache.NetworkAvailable) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            if (!useAppDetails)
                return (await SearchSteamAsync(GameStoreService.SearchTitle(name), appId, timeout.Token).ConfigureAwait(false))?.Score;

            var url = $"https://store.steampowered.com/api/appdetails?appids={appId}&{SteamLocale}&filters=metacritic";
            var result = await JsonAsync(new HttpRequestMessage(HttpMethod.Get, url), root =>
                SteamDetails(root, appId), timeout.Token).ConfigureAwait(false);
            return result?.Metacritic;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
    }

    private async Task<GameMetadata> DetailsAsync(string name, string? steamId, string? launcher, string? localId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string title = GameStoreService.SearchTitle(name);
        if (title.Length == 0) return new GameMetadata();
        var online = GameOfflineCache.NetworkAvailable;
        var platformNews = online ? PlatformNewsAsync(title, launcher, token) : Task.FromResult<GameNewsItem[]?>(null);
        if (!ValidId(steamId)) steamId = null;
        int? searchScore = null;
        if (online && steamId == null)
        {
            var match = await SearchSteamAsync(title, null, token).ConfigureAwait(false);
            steamId = match?.Id;
            searchScore = match?.Score;
        }

        GameMetadata? details = null;
        GameNewsItem[]? announcements = null;
        if (online && steamId != null)
        {
            var info = $"https://store.steampowered.com/api/appdetails?appids={steamId}&{SteamLocale}&filters=basic,publishers,metacritic,release_date,pc_requirements,achievements,categories";
            var news = $"https://api.steampowered.com/ISteamNews/GetNewsForApp/v2/?appid={steamId}&count=6&maxlength=0&feeds=steam_community_announcements";
            var metadata = JsonAsync(new HttpRequestMessage(HttpMethod.Get, info), root => SteamDetails(root, steamId), token);
            var articles = JsonAsync(new HttpRequestMessage(HttpMethod.Get, news), root => SteamNews(root, steamId).ToArray(), token);
            await Task.WhenAll(metadata, articles).ConfigureAwait(false);
            details = await metadata.ConfigureAwait(false);
            announcements = await articles.ConfigureAwait(false);
            if (details?.Requirements is { MemoryOnly: true } original && SteamLanguage() != "english")
            {
                using var retry = CancellationTokenSource.CreateLinkedTokenSource(token);
                retry.CancelAfter(TimeSpan.FromSeconds(2));
                var url = $"https://store.steampowered.com/api/appdetails?appids={steamId}&cc={RegionInfo.CurrentRegion.TwoLetterISORegionName}&l=english&filters=pc_requirements";
                try
                {
                    var english = await JsonAsync(new HttpRequestMessage(HttpMethod.Get, url),
                        root => SteamDetails(root, steamId)?.Requirements, retry.Token).ConfigureAwait(false);
                    details = details with { Requirements = original.Supplement(english) };
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            }
        }

        if (details?.Description == null && localId != null && launcher is "Microsoft Store" or "Xbox")
        {
            var cached = await Task.Run(() => XboxGameCache.GetDetails(localId), token).ConfigureAwait(false);
            if (cached != null)
                details = (details ?? new GameMetadata()) with
                {
                    Description = Plain(cached.Description),
                    HeroUrl = details?.HeroUrl ?? cached.HeroUrl,
                    Publisher = details?.Publisher ?? cached.Publisher
                };
        }
        if (online && details?.Description == null && localId != null && launcher != null && launcher != "Steam")
        {
            var native = await GameStoreService.FindAsync(name, launcher, localId, token).ConfigureAwait(false);
            if (native != null)
                details = (details ?? new GameMetadata()) with
                {
                    Description = Plain(native.Description),
                    HeroUrl = details?.HeroUrl ?? (native.ImageUrl.Length == 0 ? null : native.ImageUrl),
                    Publisher = details?.Publisher ?? native.Publisher,
                    ReleaseDate = details?.ReleaseDate ?? native.ReleaseDate
                };
        }
        var newsItems = await platformNews.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return (details ?? new GameMetadata()) with
        {
            SteamAppId = steamId,
            Metacritic = details?.Metacritic ?? searchScore,
            HeroUrl = details?.HeroUrl ?? (steamId == null ? null : SteamHeader(steamId)),
            News = (announcements ?? Array.Empty<GameNewsItem>()).Concat(newsItems ?? Array.Empty<GameNewsItem>())
                .OrderByDescending(item => item.Published).DistinctBy(item => item.Url)
                .DistinctBy(item => item.Title, StringComparer.OrdinalIgnoreCase).Take(6).ToArray()
        };
    }

    internal static int? MetacriticScore(JsonElement item)
    {
        static int? Read(JsonElement score) =>
            int.TryParse(score.ToString().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                && value is > 0 and <= 100 ? value : null;
        var metacritic = Field(item, "metacritic");
        return Read(metacritic.ValueKind == JsonValueKind.Object ? Field(metacritic, "score") : metacritic)
            ?? Read(Field(item, "metascore"));
    }

    private static GameMetadata? SteamDetails(JsonElement root, string id)
    {
        var app = Field(root, id);
        var data = Field(app, "data");
        if (Field(app, "success").ValueKind != JsonValueKind.True || data.ValueKind != JsonValueKind.Object ||
            data.TryGetProperty("steam_appid", out var appId) && appId.ToString() != id) return null;
        return new GameMetadata
        {
            Description = Plain(Text(data, "short_description")),
            Requirements = GameRequirements.FromSteam(Field(data, "pc_requirements")),
            SteamAchievementCount = SteamAchievementCount(data),
            Metacritic = MetacriticScore(data),
            HeroUrl = Https(Text(data, "header_image"), "steamstatic.com", "steampowered.com"),
            Publisher = Rows(data, "publishers").Select(p => Plain(p.ToString())).FirstOrDefault(p => p != null),
            ReleaseDate = Text(Field(data, "release_date"), "date")
        };
    }

    private static int? SteamAchievementCount(JsonElement data)
    {
        int total = Number(Field(data, "achievements"), "total");
        if (total > 0) return total;
        const int steamAchievements = 22;
        var categories = Field(data, "categories");
        if (categories.ValueKind != JsonValueKind.Array || categories.GetArrayLength() == 0) return null;
        return categories.EnumerateArray().All(category => Number(category, "id") is > 0 and not steamAchievements) ? 0 : null;
    }

    internal static string SteamLanguage() => CultureInfo.CurrentUICulture.Name switch
    {
        "zh-CN" => "schinese", "ja-JP" => "japanese", "uk-UA" => "ukrainian", "de-DE" => "german",
        "tr-TR" => "turkish", "id-ID" => "indonesian", "pt-BR" => "brazilian", "fr-FR" => "french",
        "es-ES" => "spanish", "nl-NL" => "dutch", "pt-PT" => "portuguese", "ru-RU" => "russian",
        "it-IT" => "italian", "pl-PL" => "polish", "th-TH" => "thai", "ar-SA" => "arabic",
        _ => "english"
    };

    private static string Normalise(string value) => Regex.Replace(value, @"[^\p{L}\p{N}]+", " ").Trim().ToUpperInvariant();

    internal static bool ValidId(string? value) => uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0;

    private static string? MatchId(IEnumerable<JsonElement> games, string title)
    {
        var key = Normalise(title);
        if (key.Length == 0) return null;
        var ids = games.Where(game => Text(game, "name") is { } name && Normalise(GameStoreService.SearchTitle(name)) == key)
            .Select(game => Field(game, "id").ToString()).Where(ValidId).Distinct().Take(2).ToArray();
        return ids.Length == 1 ? ids[0] : null;
    }

    private static IEnumerable<GameNewsItem> SteamNews(JsonElement root, string id)
    {
        var news = Field(root, "appnews");
        if (Field(news, "appid").ToString() != id) yield break;
        foreach (var item in Rows(news, "newsitems"))
        {
            var title = Plain(Text(item, "title"));
            var url = Https(Text(item, "url")?.Replace("://steamstore-a.akamaihd.net/news/", "://store.steampowered.com/news/"),
                "steampowered.com", "steamcommunity.com");
            var date = Number(item, "date");
            if (title == null || url == null || date <= 0) continue;
            var content = Text(item, "contents")?.Replace("{STEAM_CLAN_IMAGE}", "https://clan.fastly.steamstatic.com/images");
            yield return new GameNewsItem(title, url, ArticleImage(content), "Steam", DateTimeOffset.FromUnixTimeSeconds(date));
        }
    }

    private Task<GameNewsItem[]?> PlatformNewsAsync(string title, string? launcher, CancellationToken token)
    {
        string game = Normalise(title);
        if (launcher?.StartsWith("Epic", StringComparison.OrdinalIgnoreCase) == true)
        {
            var query = "https://store-content-ipv4.ak.epicgames.com/api/en-US/content/blog-posts?count=25&start=0";
            return JsonAsync(new HttpRequestMessage(HttpMethod.Get, query), root => EpicNews(root, game).ToArray(), token);
        }
        bool xbox = launcher is "Microsoft Store" or "Xbox" or "PC Game Pass";
        if (!xbox && launcher?.StartsWith("GOG", StringComparison.OrdinalIgnoreCase) != true)
            return Task.FromResult<GameNewsItem[]?>(null);
        var feed = xbox ? "https://news.xbox.com/en-us/feed/" : "https://www.gog.com/en/frontpage/rss";
        return ReadAsync(new HttpRequestMessage(HttpMethod.Get, feed), xml => FeedNews(xml, game, xbox).ToArray(), token);
    }

    private static IEnumerable<GameNewsItem> EpicNews(JsonElement root, string game)
    {
        foreach (var item in Rows(root, "elements"))
        {
            string? title = Plain(Text(item, "title") ?? Text(item, "_title"));
            string? slug = Text(item, "slug") ?? Text(item, "_urlPattern")?.Split('/').LastOrDefault();
            string? date = Text(item, "date") ?? Text(item, "_activeDate");
            if (title == null || !Mentions(title, game) || string.IsNullOrWhiteSpace(slug) ||
                !Regex.IsMatch(slug, @"^[\w-]+$") || !DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var published)) continue;
            var image = Https(Text(item, "trendingImage") ?? Text(item, "image"), "unrealengine.com", "epicgames.com");
            yield return new GameNewsItem(title, "https://store.epicgames.com/en-US/news/" + slug, image, "Epic Games", published);
        }
    }

    private static IEnumerable<GameNewsItem> FeedNews(string xml, string game, bool xbox)
    {
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        foreach (var item in XDocument.Load(reader).Descendants("item").Take(100))
        {
            var title = Plain(item.Element("title")?.Value);
            var url = Https(item.Element("link")?.Value, xbox ? "news.xbox.com" : "gog.com");
            if (url == null || title == null || !(Mentions(title, game) || item.Elements("category").Any(c => Normalise(c.Value) == game))) continue;
            var date = item.Element("pubDate")?.Value.Replace(" EEST", " +0300").Replace(" EET", " +0200");
            if (!DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var published)) continue;
            var content = item.Elements().FirstOrDefault(e => e.Name.LocalName is "encoded" or "description")?.Value;
            yield return new GameNewsItem(title, url, ArticleImage(content), xbox ? "Xbox Wire" : "GOG", published);
        }
    }

    private static bool Mentions(string title, string game)
    {
        string headline = Normalise(title);
        return game == headline || (game.Contains(' ') || game.Length >= 7) && $" {headline} ".Contains($" {game} ", StringComparison.Ordinal);
    }

    private static string? ArticleImage(string? content)
    {
        if (string.IsNullOrEmpty(content)) return null;
        var match = Regex.Match(content, @"(?:\[img\]|(?:\[img|<img)\b[^>\]]*?\bsrc\s*=\s*[""'])(https://[^\s<>""'\[\]]+)",
            RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
        return Https(WebUtility.HtmlDecode(match.Groups[1].Value), "steamstatic.com", "xbox.com", "xboxlive.com", "gog.com", "gog-statics.com");
    }

    private static string? Https(string? url, params string[] domains)
    {
        if (url is not { Length: > 0 and <= 2048 } || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0) return null;
        return domains.Any(domain => uri.Host == domain || uri.Host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase)) ? uri.AbsoluteUri : null;
    }

    private static string? Plain(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var plain = WebUtility.HtmlDecode(Regex.Replace(value, "<[^>]*>", "", RegexOptions.NonBacktracking)).Trim();
        return plain.Length > 0 ? plain : null;
    }

    private static JsonElement Field(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var field) ? field : default;

    private static IEnumerable<JsonElement> Rows(JsonElement value, string key) =>
        Field(value, key) is { ValueKind: JsonValueKind.Array } items ? items.EnumerateArray() : Array.Empty<JsonElement>();

    private static string? Text(JsonElement value, string key) =>
        Field(value, key) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;

    private static int Number(JsonElement value, string key) =>
        Field(value, key) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt32(out var number) ? number : 0;

    private Task<T?> JsonAsync<T>(HttpRequestMessage request, Func<JsonElement, T?> parse, CancellationToken token) where T : class =>
        ReadAsync(request, text =>
        {
            using var json = JsonDocument.Parse(text);
            return parse(json.RootElement);
        }, token);

    private async Task<T?> ReadAsync<T>(HttpRequestMessage request, Func<string, T?> parse, CancellationToken token) where T : class
    {
        using (request)
        {
            try
            {
                request.Headers.UserAgent.ParseAdd(GameStoreService.UserAgent);
                using var response = await Shared.SendAsync(request, token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return null;
                var text = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return parse(text);
            }
            catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or JsonException or XmlException or InvalidOperationException)
            {
                token.ThrowIfCancellationRequested();
                return null;
            }
        }
    }
}
