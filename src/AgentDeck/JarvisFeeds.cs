using System.Net.Http;
using System.Text.Json;
using System.Xml.Linq;

namespace AgentDeck;

// Outside readings for Jarvis's full-screen dashboard: local weather, a stock watchlist and top headlines.
// Free sources with no key. Each piece fails on its own (null) so one dead feed never blanks the others.
internal sealed record WeatherNow(double Temp, int Code, double Wind, double High, double Low, string Place, double? Lat = null, double? Lon = null);
internal sealed record Quote(string Symbol, double Price, double Change, double[] Points);
internal sealed record FeedSample(WeatherNow? Weather, Quote[] Quotes, string[] News, string AsOf);

internal static class JarvisFeeds
{
    internal static readonly string[] Watchlist = ["AAPL", "TSLA", "NVDA", "MSFT", "SPY"];
    private static readonly HttpClient Http = CreateClient();
    private static (double Lat, double Lon, string Place)? where;
    internal static FeedSample? Last; // what the HUD last showed; spoken commands get it as context
    internal static DateTimeOffset LastAt; // when Last was read

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 AgentDeck"); // Yahoo refuses requests with no browser agent
        return client;
    }

    public static async Task<FeedSample> SampleAsync()
    {
        var weather = Safe(WeatherAsync);
        var quotes = Task.WhenAll(Watchlist.Select(s => Safe(() => QuoteAsync(s))));
        var news = Safe(NewsAsync);
        await Task.WhenAll(weather, quotes, news);
        var prices = quotes.Result.OfType<Quote>().ToArray();
        // Every feed failed: keep the earlier readings, which still say when they were taken.
        if (weather.Result is null && prices.Length == 0 && news.Result is null && Last is not null) return Last;
        LastAt = DateTimeOffset.Now;
        return Last = new FeedSample(weather.Result, prices, news.Result ?? [], LastAt.ToString("MMM d, h:mm tt"));
    }

    private static async Task<T?> Safe<T>(Func<Task<T>> read) where T : class
    {
        try { return await read(); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException or System.Xml.XmlException or FormatException) { return null; }
    }

    private static async Task<WeatherNow> WeatherAsync()
    {
        // shortcut: location from the public IP, once per run; add a city setting if people want another place.
        if (where is null)
        {
            using var ip = JsonDocument.Parse(await Http.GetStringAsync("https://ipwho.is/"));
            var r = ip.RootElement;
            where = (r.GetProperty("latitude").GetDouble(), r.GetProperty("longitude").GetDouble(), r.GetProperty("city").GetString() ?? "");
        }
        var (lat, lon, place) = where.Value;
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(FormattableString.Invariant(
            $"https://api.open-meteo.com/v1/forecast?latitude={lat}&longitude={lon}&current=temperature_2m,weather_code,wind_speed_10m&daily=temperature_2m_max,temperature_2m_min&temperature_unit=fahrenheit&wind_speed_unit=mph&timezone=auto&forecast_days=1")));
        var now = doc.RootElement.GetProperty("current");
        var day = doc.RootElement.GetProperty("daily");
        return new WeatherNow(Math.Round(now.GetProperty("temperature_2m").GetDouble()), now.GetProperty("weather_code").GetInt32(), Math.Round(now.GetProperty("wind_speed_10m").GetDouble()),
            Math.Round(day.GetProperty("temperature_2m_max")[0].GetDouble()), Math.Round(day.GetProperty("temperature_2m_min")[0].GetDouble()), place, Math.Round(lat, 1), Math.Round(lon, 1)); // city-level is all the map needs
    }

    private static async Task<Quote> QuoteAsync(string symbol)
    {
        using var doc = JsonDocument.Parse(await Http.GetStringAsync($"https://query1.finance.yahoo.com/v8/finance/chart/{symbol}?range=1d&interval=5m"));
        var result = doc.RootElement.GetProperty("chart").GetProperty("result")[0];
        var meta = result.GetProperty("meta");
        var price = meta.GetProperty("regularMarketPrice").GetDouble();
        var previous = meta.GetProperty("chartPreviousClose").GetDouble();
        var points = result.GetProperty("indicators").GetProperty("quote")[0].GetProperty("close").EnumerateArray()
            .Where(p => p.ValueKind == JsonValueKind.Number).Select(p => Math.Round(p.GetDouble(), 2)).ToArray();
        return new Quote(symbol, Math.Round(price, 2), previous > 0 ? Math.Round(100 * (price - previous) / previous, 2) : 0, points);
    }

    private static async Task<string[]> NewsAsync()
    {
        var feed = XDocument.Parse(await Http.GetStringAsync("https://news.google.com/rss?hl=en-US&gl=US&ceid=US:en"));
        // Google titles end in " - Source"; drop it to keep the line short.
        return feed.Descendants("item").Select(i => (string?)i.Element("title") ?? "").Where(t => t.Length > 0)
            .Select(t => t.LastIndexOf(" - ", StringComparison.Ordinal) is var cut and > 20 ? t[..cut] : t).Take(4).ToArray();
    }
}
