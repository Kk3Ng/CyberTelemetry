using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using CyberTelemetry.Configuration;
using CyberTelemetry.Models;

namespace CyberTelemetry.Services;

public sealed class WeatherClient : IDisposable
{
    private readonly HttpClient _client = new(new HttpClientHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(8)
    };
    private readonly PanelSettings _settings;
    private readonly string _cachePath = Path.Combine(AppContext.BaseDirectory, "weather-cache.json");

    public WeatherClient(PanelSettings settings)
    {
        _settings = settings;
        _client.DefaultRequestHeaders.Referrer = new Uri("https://www.weather.com.cn/");
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 CyberTelemetry/2.0");
    }

    public WeatherSnapshot? ReadCache()
    {
        try
        {
            var snapshot = JsonSerializer.Deserialize<WeatherSnapshot>(File.ReadAllText(_cachePath));
            return snapshot?.Location == _settings.WeatherLocationName ? snapshot : null;
        }
        catch { return null; }
    }

    public async Task<WeatherSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        if (!Regex.IsMatch(_settings.WeatherCityCode, @"^\d{9}$"))
            throw new InvalidOperationException("天气站点编码必须为九位数字。");
        var endpoint = $"https://d1.weather.com.cn/sk_2d/{_settings.WeatherCityCode}.html?_={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
        var text = await _client.GetStringAsync(endpoint, cancellationToken).ConfigureAwait(false);
        var snapshot = Parse(text, _settings.WeatherCityCode, _settings.WeatherLocationName, DateTimeOffset.Now);
        try { File.WriteAllText(_cachePath, JsonSerializer.Serialize(snapshot)); }
        catch { }
        return snapshot;
    }

    public static WeatherSnapshot Parse(string text, string cityCode, string location, DateTimeOffset now)
    {
        var marker = text.IndexOf("dataSK", StringComparison.Ordinal);
        var start = marker < 0 ? -1 : text.IndexOf('{', marker);
        var end = start < 0 ? -1 : text.LastIndexOf('}');
        if (start < 0 || end < start) throw new InvalidDataException("天气响应缺少实况数据。");
        using var document = JsonDocument.Parse(text[start..(end + 1)]);
        var root = document.RootElement;
        string Read(string name) => root.TryGetProperty(name, out var value) ? value.ToString() : string.Empty;
        if (Read("city") != cityCode ||
            !double.TryParse(Read("temp"), NumberStyles.Float, CultureInfo.InvariantCulture, out var temperature) ||
            temperature is < -70 or > 65)
            throw new InvalidDataException("天气站点或温度无效。");
        var date = Regex.Match(Read("date"), @"(?<month>\d{1,2})月(?<day>\d{1,2})日");
        if (!date.Success || !TimeOnly.TryParse(Read("time"), CultureInfo.InvariantCulture, out var clock))
            throw new InvalidDataException("天气响应缺少观测时间。");
        var observed = new DateTimeOffset(now.Year,
            int.Parse(date.Groups["month"].Value), int.Parse(date.Groups["day"].Value),
            clock.Hour, clock.Minute, 0, TimeSpan.FromHours(8));
        if (observed > now.AddDays(7)) observed = observed.AddYears(-1);
        if (observed > now.AddMinutes(20)) throw new InvalidDataException("天气观测时间异常。");
        return new WeatherSnapshot(location, temperature, Read("weather"),
            Read("WD") + Read("WS"), Read("SD"), observed, now);
    }

    public void Dispose() => _client.Dispose();
}
