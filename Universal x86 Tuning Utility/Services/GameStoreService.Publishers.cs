using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Universal_x86_Tuning_Utility.Models;

namespace Universal_x86_Tuning_Utility.Services;

public static partial class GameStoreService
{
    private const string Ea = "EA", Ubisoft = "Ubisoft", Rockstar = "Rockstar", BattleNet = "Battle.net";

    private const RegexOptions ShopOptions = RegexOptions.NonBacktracking | RegexOptions.Singleline |
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string ShopAnchor = @"<a\b[^>]*\bhref\s*=\s*[""']([^""']+)[""'][^>]*>.*?</a>";
    private readonly record struct ProductLink(string Name, string Slug);

    private static Task<Listing[]> RockstarAsync(Request request) => PublisherAsync(request, Rockstar,
        "https://store.rockstargames.com/view-all-games", "https://store.rockstargames.com/game/", RockstarProducts);

    private static readonly ProductLink[] RockstarProducts =
    {
        new("Grand Theft Auto V", "buy-gta-v"),
        new("Red Dead Redemption 2", "buy-red-dead-redemption-2"),
        new("Red Dead Redemption", "buy-red-dead-redemption"),
        new("Grand Theft Auto: The Trilogy – The Definitive Edition", "buy-grand-theft-auto-the-trilogy-the-definitive-edition"),
        new("L.A. Noire", "buy-la-noire"),
        new("Bully: Scholarship Edition", "buy-bully-scholarship-edition"),
        new("Max Payne 3", "buy-max-payne-3"),
        new("Grand Theft Auto IV: Complete Edition", "buy-grand-theft-auto-iv"),
        new("Grand Theft Auto: The Trilogy", "buy-grand-theft-auto-the-trilogy")
    };

    private static Task<Listing[]> BattleNetAsync(Request request)
    {
        var site = request.Country is "US" or "CA" or "MX" or "BR" or "AU" or "NZ" or "AR" or "CL"
            ? "https://us.shop.battle.net/en-us" : "https://eu.shop.battle.net/en-gb";
        return PublisherAsync(request, BattleNet, site, site + "/product/", BattleNetProducts);
    }

    private static readonly ProductLink[] BattleNetProducts =
    {
        new("Diablo IV", "diablo-iv"),
        new("Overwatch", "overwatch"),
        new("Call of Duty: Black Ops 7", "call-of-duty-black-ops-7"),
        new("Call of Duty: Black Ops 6", "call-of-duty-black-ops-6"),
        new("Call of Duty: Modern Warfare 4", "call-of-duty-modern-warfare-4"),
        new("Call of Duty: Modern Warfare III", "call-of-duty-modern-warfare-iii"),
        new("Call of Duty: Black Ops Cold War", "call-of-duty-black-ops-cold-war"),
        new("StarCraft Remastered", "starcraft-remastered"),
        new("StarCraft II", "starcraft-ii"),
        new("Warcraft Remastered Battle Chest", "warcraft-remastered-battle-chest"),
        new("Warcraft II: Remastered", "warcraft-2-remastered"),
        new("Diablo II: Resurrected - Infernal Edition", "diablo_ii_resurrected"),
        new("Diablo III Eternal Collection", "diablo-iii-eternal-collection"),
        new("Diablo III: Battle Chest", "diablo-iii-battle-chest"),
        new("Warcraft III: Reforged", "warcraft-3-reforged"),
        new("Heroes of the Storm", "heroes-of-the-storm")
    };

    private static readonly Lazy<Dictionary<string, string>> BattleNetSlugs = new(() =>
        BattleNetProducts.ToDictionary(game => EditionKey(game.Name), game => game.Slug, StringComparer.Ordinal));

    private static Task<Listing[]> EaAsync(Request request) => PublisherAsync(request, Ea,
        "https://www.ea.com/games/library/pc-games", "https://www.ea.com/games/", EaProducts);

    private static readonly ProductLink[] EaProducts =
    {
        new("Ultima VII: The Complete Edition", "ultima/ultima-7"),
        new("Ultima VIII Gold Edition", "ultima/ultima-8-pagan"),
        new("EA SPORTS FC 27", "ea-sports-fc/fc-27/buy"),
        new("STAR WARS Zero Company", "starwars/zero-company/buy"),
        new("EA SPORTS Madden NFL 27", "madden-nfl/madden-nfl-27/buy"),
        new("EA SPORTS College Football 27", "ea-sports-college-football/college-football-27/buy"),
        new("The Sims 2 Legacy Collection", "the-sims/the-sims-2-25th-anniv-edition"),
        new("The Sims: Legacy Collection", "the-sims/the-sims-25th-anniv-edition"),
        new("The Sims: 25th Birthday Bundle", "the-sims/the-sims-25th-birthday-bundle"),
        new("Battlefield REDSEC", "battlefield/redsec/buy"),
        new("Battlefield 6", "battlefield/battlefield-6/buy"),
        new("EA SPORTS FC 26", "ea-sports-fc/fc-26/buy"),
        new("EA SPORTS Madden NFL 26", "madden-nfl/madden-nfl-26/buy"),
        new("F1 25", "f1/f1-25/buy"),
        new("EA SPORTS FC 25", "ea-sports-fc/fc-25/buy"),
        new("F1 24", "f1/f1-24/buy"),
        new("Tales of Kenzera: ZAU", "tales-of-kenzera/zau/buy"),
        new("Super Mega Baseball 4", "super-mega-baseball/super-mega-baseball-4"),
        new("EA SPORTS WRC", "ea-sports-wrc/wrc-24/buy"),
        new("EA SPORTS FC 24", "ea-sports-fc/fc-24/buy"),
        new("STAR WARS Jedi: Survivor", "starwars/jedi-survivor/buy"),
        new("EA SPORTS PGA TOUR", "ea-sports-pga-tour/pga-tour/buy"),
        new("WILD HEARTS", "wild-hearts/wild-hearts"),
        new("Dead Space", "dead-space/dead-space"),
        new("Mass Effect 3 (2012)", "mass-effect/mass-effect-3"),
        new("Crysis 2 Remastered", "crysis/crysis-2-remastered"),
        new("Crysis 3 Remastered", "crysis/crysis-3-remastered"),
        new("Need for Speed Unbound", "need-for-speed/need-for-speed-unbound/buy"),
        new("GRID Legends", "grid/grid-legends"),
        new("Battlefield 2042", "battlefield/battlefield-2042/buy"),
        new("Crysis Remastered", "crysis/crysis-remastered"),
        new("Lost in Random", "lost-in-random/lost-in-random"),
        new("Mass Effect Legendary Edition", "mass-effect/mass-effect-legendary-edition/buy"),
        new("It Takes Two", "it-takes-two/it-takes-two/buy"),
        new("Need for Speed Hot Pursuit Remastered", "need-for-speed/need-for-speed-hot-pursuit-remastered"),
        new("STAR WARS: Squadrons", "starwars/squadrons"),
        new("Command & Conquer Remastered Collection", "command-and-conquer/command-and-conquer-remastered/buy"),
        new("Super Mega Baseball 3", "super-mega-baseball/super-mega-baseball-3"),
        new("STAR WARS Jedi: Fallen Order", "starwars/jedi-fallen-order"),
        new("Need for Speed Heat", "need-for-speed/need-for-speed-heat"),
        new("Plants vs. Zombies: Battle for Neighborville", "plants-vs-zombies/plants-vs-zombies-battle-for-neighborville"),
        new("Sea of Solitude", "sea-of-solitude/sea-of-solitude"),
        new("Apex Legends", "apex-legends/apex-legends/buy"),
        new("Battlefield V", "battlefield/battlefield-5"),
        new("Burnout Paradise Remastered", "burnout/burnout-paradise-remastered"),
        new("Unravel Two", "unravel/unravel-two"),
        new("A Way Out", "a-way-out/a-way-out"),
        new("Fe", "fe/fe"),
        new("STAR WARS Battlefront II", "starwars/star-wars-battlefront-2"),
        new("Need for Speed Payback", "need-for-speed/need-for-speed-payback"),
        new("Mass Effect: Andromeda", "mass-effect/mass-effect-andromeda"),
        new("Titanfall 2", "titanfall/titanfall-2"),
        new("Battlefield 1", "battlefield/battlefield-1"),
        new("Mirror's Edge Catalyst", "mirrors-edge/mirrors-edge-catalyst"),
        new("Need for Speed", "need-for-speed/need-for-speed"),
        new("Plants vs. Zombies Garden Warfare 2", "plants-vs-zombies/plants-vs-zombies-garden-warfare-2"),
        new("Unravel", "unravel/unravel"),
        new("STAR WARS Battlefront", "starwars/star-wars-battlefront"),
        new("Dragon Age: Inquisition", "dragon-age/dragon-age-inquisition"),
        new("Super Mega Baseball: Extra Innings", "super-mega-baseball/super-mega-baseball-extra-innings"),
        new("Battlefield Hardline", "battlefield/battlefield-hardline"),
        new("The Sims 4", "the-sims/the-sims-4/buy"),
        new("Plants vs. Zombies Garden Warfare", "plants-vs-zombies/plants-vs-zombies-garden-warfare"),
        new("Need for Speed Rivals", "need-for-speed/need-for-speed-rivals"),
        new("Battlefield 4", "battlefield/battlefield-4"),
        new("Amazing Adventures Riddle of the Two Knights", "amazing-adventures/amazing-adventures-riddle-of-the-two-knights"),
        new("SimCity", "simcity/simcity"),
        new("Dead Space 3", "dead-space/dead-space-3"),
        new("Medal of Honor Warfighter", "medal-of-honor/medal-of-honor-warfighter"),
        new("Warp", "warp/warp"),
        new("Vacation Quest - Australia", "vacation-quest/vacation-quest-australia"),
        new("Mystery P.I. - The Curious Case of Counterfeit Cove", "mystery-pi/mystery-p-i-the-curious-case-of-counterfeit-cove"),
        new("Bejeweled 3", "bejeweled/bejeweled-3"),
        new("Dungeon Keeper", "dungeon-keeper/dungeon-keeper"),
        new("Syndicate (1993)", "syndicate/syndicate-1993")
    };

    private static async Task<Listing[]> PublisherAsync(Request request, string store, string feed, string root, ProductLink[] products)
    {
        if (request.Section is GameStoreSection.GamePass or GameStoreSection.NewReleases or GameStoreSection.TopSellers ||
            request.Page > 0 && (store != Ea || !request.Browse))
            return Array.Empty<Listing>();

        var key = TitleKey(request.Term);
        if (!request.Browse && key.Length == 0) return Array.Empty<Listing>();
        if (store == Rockstar && !request.Comparing)
        {
            if (key.StartsWith("GTA", StringComparison.Ordinal)) key = "GRANDTHEFTAUTO" + key[3..];
            if (key == "GRANDTHEFTAUTO5") key = "GRANDTHEFTAUTOV";
        }
        bool Matches(string title)
        {
            if (request.Browse) return true;
            var name = TitleKey(title);
            return request.Comparing ? name == key : name.Contains(key, StringComparison.Ordinal);
        }

        var matches = products.Where(product => Matches(product.Name)).ToArray();
        if (request.ExistingOffer(store) is { } existing &&
            Uri.TryCreate(root + existing.Id, UriKind.Absolute, out var known) &&
            known.AbsoluteUri.StartsWith(root, StringComparison.OrdinalIgnoreCase) && known.AbsoluteUri == existing.Url)
            matches = new[] { new ProductLink(request.Comparison!.Game.Name, existing.Id) };
        if (!request.Browse && matches.Length == 0 && store != Ea) return Array.Empty<Listing>();
        if (request.Page > 0) feed += $"?page={request.Page + 1}";

        var rows = new Dictionary<string, Listing>(StringComparer.OrdinalIgnoreCase);
        var grid = request.Catalogue ?? request.Comparison?.Grid;
        if (!request.Comparing || matches.Length == 0)
        {
            Listing[] catalogue;
            if (store == Ea && grid != null && request.Page == 0)
            {
                await grid.EaCatalogueSlot.WaitAsync(request.Token).ConfigureAwait(false);
                try
                {
                    catalogue = grid.EaGames ??= await PublisherCatalogueAsync(request, store, feed, root, products).ConfigureAwait(false);
                }
                finally { grid.EaCatalogueSlot.Release(); }
            }
            else catalogue = await PublisherCatalogueAsync(request, store, feed, root, products).ConfigureAwait(false);
            foreach (var row in catalogue)
                if (Matches(row.Name)) rows[row.Offer.Id] = row;
        }

        if (!request.Browse || request.Catalogue?.Shop == store && (store != Ea || rows.Count == 0 && request.Page == 0))
            foreach (var product in matches)
                rows.TryAdd(product.Slug, ShopListing(request, store, product.Name, product.Slug, root + product.Slug, "", ""));

        var listings = rows.Values.ToArray();
        if (listings.Length == 0) return listings;
        return store switch
        {
            Ea => await EaPricesAsync(request, listings).ConfigureAwait(false),
            Rockstar => await RockstarPricesAsync(request, listings).ConfigureAwait(false),
            BattleNet => await BattleNetPricesAsync(request, listings).ConfigureAwait(false),
            _ => listings
        };
    }

    private static async Task<Listing[]> PublisherCatalogueAsync(Request request, string store, string feed, string root, ProductLink[] products)
    {
        var baseUri = new Uri(root);
        var rows = new Dictionary<string, Listing>(StringComparer.OrdinalIgnoreCase);
        var html = await ShopHtmlAsync(feed, request.Token).ConfigureAwait(false);
        foreach (Match anchor in Regex.Matches(html, ShopAnchor, ShopOptions))
        {
            request.Token.ThrowIfCancellationRequested();
            if (!Uri.TryCreate(baseUri, WebUtility.HtmlDecode(anchor.Groups[1].Value), out var uri) || uri.Host != baseUri.Host)
                continue;
            var path = uri.AbsolutePath;
            if (store == Rockstar && path.StartsWith("/en/game/", StringComparison.OrdinalIgnoreCase)) path = path[3..];
            if (!path.StartsWith(baseUri.AbsolutePath, StringComparison.OrdinalIgnoreCase) ||
                path.Length <= baseUri.AbsolutePath.Length) continue;
            var slug = path[baseUri.AbsolutePath.Length..].TrimEnd('/');
            var body = ShopText(anchor.Value);
            var product = products.FirstOrDefault(link => string.Equals(link.Slug, slug, StringComparison.OrdinalIgnoreCase));
            if (store == Ea)
            {
                if (!body.Contains("Base game", StringComparison.OrdinalIgnoreCase) || !slug.Contains('/')) continue;
                var name = First(ShopField(anchor.Value, @"<h[1-6]\b[^>]*>([^<>]+)</h[1-6]>"),
                    ShopField(anchor.Value, @"\bclass=""[^""]*(?:title|game-name)[^""]*""[^>]*>([^<>]+)<"),
                    product.Name ?? "");
                if (name.Length == 0) continue;
                product = new(name, slug);
            }
            else if (product.Name == null || !TitleKey(body).Contains(TitleKey(product.Name), StringComparison.Ordinal)) continue;

            var priceText = store == BattleNet && Regex.IsMatch(body,
                @"\b(pack|bundle|upgrade|expansion|vault|deluxe|ultimate|points|collection|subscription|from)\b", ShopOptions) ? "" : body;
            var row = ShopListing(request, store, product.Name, slug, root + slug, anchor.Value, priceText);
            if (!rows.TryGetValue(slug, out var prior) || prior.Offer.Price == null) rows[slug] = row;
        }

        return rows.Values.ToArray();
    }

    private static readonly ProductLink[] UbisoftProducts =
    {
        new("Assassin's Creed Mirage", "assassins-creed-mirage/62ea4f8e09372571f2736a71.html"),
        new("Assassin's Creed Shadows", "assassins-creed-shadows/660e5a17fbff4e2940488bce.html"),
        new("Far Cry 5", "far-cry-5/591567f6ca1a6460388b4568.html"),
        new("Tom Clancy's Rainbow Six Siege", "tom-clancys-rainbow-six-siege/67c0ae5b4997ec4c09ed9c34.html"),
        new("Silent Hunter 3", "silent-hunter-3/56c4948988a7e300458b47f8.html"),
        new("The Crew 2 Special Edition", "the-crew-2-special-edition/60c1d2e20d253c133844ea10.html"),
        new("Anno History Collection", "anno-history-collection/5ebc0cd00d253c242044526a.html")
    };

    private static bool IsUbisoftSeries(string key) => Regex.IsMatch(key,
        @"^(ASSASSINSCREED|FARCRY|TOMCLANCY|RAINBOWSIX|ANNO|RAYMAN|THECREW|FORHONOR|STARWARSOUTLAWS|AVATARFRONTIERS|WATCHDOGS|PRINCEOFPERSIA|IMMORTALSFENYX|RIDERSREPUBLIC|TRACKMANIA|TRIALS|SILENTHUNTER|SKULLANDBONES|THESETTLERS|MIGHTANDMAGIC|SPLINTERCELL|GHOSTRECON)", ShopOptions);

    private static async Task<Listing[]> UbisoftAsync(Request request)
    {
        var key = TitleKey(request.Term);
        var knownSeries = IsUbisoftSeries(key);
        if (request.Section is GameStoreSection.GamePass or GameStoreSection.NewReleases || !request.Browse && key.Length == 0)
            return Array.Empty<Listing>();

        var region = request.Country switch
        {
            "GB" => "uk",
            "US" => "us",
            "AU" => "anz",
            "CA" => "ca",
            _ => "eu"
        };
        var site = new Uri($"https://store.ubisoft.com/{region}/");
        const int pageSize = 36;
        var topSellers = request.Section == GameStoreSection.TopSellers;
        var path = topSellers ? "deals-best-sellers" : request.Browse ? "games-all" : $"search?q={request.Query}";
        if (request.Page > 0)
            path += $"{(topSellers || request.Browse ? '?' : '&')}start={pageSize * request.Page}&sz={pageSize}";
        var rows = new Dictionary<string, Listing>(StringComparer.OrdinalIgnoreCase);
        var selected = request.Catalogue?.Shop == Ubisoft;

        void ReadCatalogue(string html, bool supplementary)
        {
            foreach (var row in UbisoftListings(request, site, html))
            {
                var name = TitleKey(row.Name);
                if (request.Comparing ? name != key : supplementary && !name.Contains(key, StringComparison.Ordinal)) continue;
                if (supplementary && !row.Offer.Price.HasValue) continue;
                if (!rows.TryGetValue(row.Offer.Id, out var prior) || !prior.Offer.Price.HasValue)
                    rows[row.Offer.Id] = row;
            }
        }

        var html = await ShopHtmlAsync(site + path, request.Token).ConfigureAwait(false);
        if (topSellers)
        {
            var heading = ShopText(ShopField(html, @"<h1\b[^>]*>(.*?)</h1>"));
            if (TitleKey(heading) != "BESTSELLERS") return Array.Empty<Listing>();
            ReadCatalogue(html, false);
            return rows.Values.ToArray();
        }
        ReadCatalogue(html, false);
        if (request.Page == 0 && (rows.Count == 0 && selected ||
            knownSeries && !rows.Values.Any(row => TitleKey(row.Name) == key && row.Offer.Price.HasValue) ||
            rows.Count > 0 && rows.Values.All(row => !row.Offer.Price.HasValue)))
        {
            var feeds = new[] { "games-all", "games", "deals" }.Where(feed => feed != path);
            var pages = await Task.WhenAll(feeds.Select(feed => ShopHtmlAsync(site + feed, request.Token))).ConfigureAwait(false);
            foreach (var page in pages) ReadCatalogue(page, true);
        }
        if (request.Page == 0 && rows.Count == 0 && (!request.Browse || selected))
        {
            foreach (var product in UbisoftProducts)
            {
                if (request.Comparing ? TitleKey(product.Name) != key : !TitleKey(product.Name).Contains(key, StringComparison.Ordinal))
                    continue;
                var id = ShopField(product.Slug, @"/([a-f0-9]{24})\.html");
                rows[id] = ShopListing(request, Ubisoft, product.Name, id, new Uri(site, product.Slug).AbsoluteUri, "", "");
            }
        }
        return rows.Values.Where(row => !request.Browse || selected || row.Offer.Price.HasValue).ToArray();
    }

    private static IEnumerable<string> UbisoftCards(string html, CancellationToken token)
    {
        if (html.Length == 0) yield break;
        html = Regex.Replace(html, @"<script\b[^>]*>.*?</script>|<style\b[^>]*>.*?</style>", "", ShopOptions);
        var complete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match item in Regex.Matches(html, @"<li\b[^>]*>.*?</li>", ShopOptions))
        {
            token.ThrowIfCancellationRequested();
            var card = item.Value;
            var id = ShopField(card, @"/([a-f0-9]{24})\.html");
            if (id.Length == 0 || !card.Contains("<img", StringComparison.OrdinalIgnoreCase)) continue;
            if (card.IndexOf("<li", 3, StringComparison.OrdinalIgnoreCase) < 0) complete.Add(id);
            yield return card;
        }
        var images = Regex.Matches(html, @"<img\b[^>]*?/images/(?:large|medium|small)/([a-f0-9]{24})\.[^>]*>", ShopOptions);
        for (int i = 0; i < images.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var id = images[i].Groups[1].Value;
            if (complete.Contains(id)) continue;
            var start = images[i].Index;
            var end = i + 1 < images.Count ? images[i + 1].Index : html.Length;
            var link = html.IndexOf("/" + id + ".html", start, end - start, StringComparison.OrdinalIgnoreCase);
            if (link < 0) continue;
            var close = html.IndexOf("</a>", link, end - link, StringComparison.OrdinalIgnoreCase);
            if (close >= 0) yield return html[start..(close + 4)];
        }
    }

    private static IEnumerable<Listing> UbisoftListings(Request request, Uri site, string html)
    {
        foreach (var card in UbisoftCards(html, request.Token))
        {
            var link = ShopField(card, @"\bhref\s*=\s*[""']([^""']+/[a-f0-9]{24}\.html)[^""']*[""']");
            if (link.Length == 0 || !Uri.TryCreate(site, link, out var uri) ||
                uri.Host != site.Host || WebUrl(uri.AbsoluteUri, "store.ubisoft.com").Length == 0) continue;
            var id = ShopField(link, @"/([a-f0-9]{24})\.html");
            var imageId = ShopField(card, @"/images/(?:large|medium|small)/([a-f0-9]{24})\.");
            if (imageId.Length != 0 && !id.Equals(imageId, StringComparison.OrdinalIgnoreCase)) continue;
            var name = First(ShopField(card, @"<img\b[^>]*\balt\s*=\s*""([^""]+)"""),
                ShopField(card, @"<img\b[^>]*\balt\s*=\s*'([^']+)'")).TrimEnd(',', ' ');
            name = Regex.Replace(name, @"^Boxshot\s+|\s+(?:-\s*)?Standard Edition$", "", ShopOptions);
            var body = ShopText(card);
            if (name.Length == 0 || Regex.IsMatch(name + " " + body,
                @"\b(DLC|season pass|expansion|add-on|upgrade|credits|coins|tokens|currency|soundtrack|playstation|xbox|nintendo|ps[45]|switch)\b", ShopOptions))
                continue;
            var row = ShopListing(request, Ubisoft, name, id, uri.AbsoluteUri, card, body);
            if (row.Offer.Price == null && !SubscriptionPrice(body))
            {
                var currency = ShopField(card, @"\bdata-currency(?:-code)?\s*=\s*[""']([a-z]{3})[""']");
                var prices = Regex.Matches(card, @"\bdata-price\s*=\s*[""'](\d+(?:\.\d{1,2})?)[""']", ShopOptions);
                if (prices.Count == 1 && request.Currency.Equals(currency, StringComparison.OrdinalIgnoreCase) &&
                    decimal.TryParse(prices[0].Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var price)
                    && price > 0)
                    row = row with { Offer = row.Offer with { Price = price } };
            }
            yield return row;
        }
    }

    private static async Task<string> ShopHtmlAsync(string url, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd(UserAgent);
            request.Headers.AcceptLanguage.ParseAdd("en-GB,en;q=0.9");
            using var response = await Client.SendAsync(request, budget.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(budget.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (Recoverable(error, token)) { return ""; }
    }

    private static string ShopField(string card, string pattern) =>
        WebUtility.HtmlDecode(Regex.Match(card, pattern, ShopOptions).Groups[1].Value).Trim();

    private static string ShopText(string card) =>
        Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(card, "<[^>]+>", " ", ShopOptions)), @"\s+", " ", ShopOptions).Trim();

    private static bool SubscriptionPrice(string body) => Regex.IsMatch(body,
        @"\b(?:monthly|per month|subscription|trial|EA Play)\b|\bUbisoft\+|\bfrom\s+(?:[^\w\s]|\d|[a-z]{3}\s*\d)", ShopOptions);

    private static Listing ShopListing(Request request, string store, string name, string id, string url, string card, string body)
    {
        var image = First(ShopField(card, @"<meta\b[^>]*\bcontent=[""']([^""']+)[""']"),
            ShopField(card, @"<img\b[^>]*\bdata-src=[""']([^""']+)[""']"),
            ShopField(card, @"<img\b[^>]*\bsrc=[""']([^""']+)[""']"));
        if (image.Length > 0 && Uri.TryCreate(new Uri(url), image, out var uri))
            image = WebUrl(uri.AbsoluteUri, "ea.com", "ubisoft.com", "ubi.com", "rockstargames.com", "ctfassets.net",
                "battle.net", "blizzard.com", "blz-contentstack.com", "blzstatic.com");
        else image = "";

        decimal? price = null, original = null;
        if (body.Length != 0 && !SubscriptionPrice(body))
        {
            var marker = request.Currency switch
            {
                "GBP" => @"GBP|£",
                "EUR" => @"EUR|€",
                "USD" when request.Country == "US" => @"USD|US\$|\$",
                "AUD" => @"AUD|AU?\$",
                "CAD" => @"CAD|CA?\$",
                "BRL" => @"BRL|R\$",
                "PLN" => @"PLN|zł",
                _ => Regex.Escape(request.Currency)
            };
            const string number = @"(\d+(?:[.,]\d{1,2})?)";
            var prices = Regex.Matches(body, $@"(?:{marker})\s*{number}", ShopOptions);
            var trailing = Regex.Matches(body, $@"{number}\s*(?:{marker})", ShopOptions);
            if (trailing.Count > prices.Count) prices = trailing;
            var amounts = new List<decimal>();
            foreach (Match match in prices)
            {
                var before = match.Index - 1;
                var after = match.Index + match.Length;
                if (before >= 0 && match.Value[0] == '$' && char.IsLetter(body[before]) ||
                    before >= 1 && body[before] is ',' or '.' && char.IsDigit(body[before - 1]) ||
                    after < body.Length && (char.IsDigit(body[after]) || body[after] is ',' or '.')) continue;
                var value = match.Groups[1].Value.Replace(',', '.');
                if (decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) &&
                    !amounts.Contains(amount)) amounts.Add(amount);
            }
            if (amounts.Count == 2 && (body.Contains('%') || store == Ubisoft &&
                Regex.IsMatch(card, @"\b(price-standard|price-old|original-price|list-price)\b|<(?:del|s)\b", ShopOptions)))
            {
                price = Math.Min(amounts[0], amounts[1]);
                original = Math.Max(amounts[0], amounts[1]);
            }
            else if (amounts.Count == 1)
            {
                price = amounts[0];
            }
        }

        return new(name, new(store, id, url, price, original, request.Currency), image);
    }
}
