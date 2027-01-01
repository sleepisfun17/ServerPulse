using System.Globalization;
using System.Text.Json;

namespace ServerPulse.Hub;

/// <param name="From">The first day with this price; null for every day before the next entry.</param>
/// <param name="Price">Per kWh. Null means no price, or for a computer: the shared one.</param>
internal sealed record PricePeriod(DateOnly? From, double? Price);

/// <param name="RestWatts">What the parts without a meter use while the computer is on, as entered by an administrator.</param>
internal sealed record ComputerPower(string Name, double RestWatts = 0, PricePeriod[]? Prices = null);

internal sealed record PowerFile(int Version, string? Currency, PricePeriod[]? Prices, ComputerPower[]? Computers);

internal sealed record ComputerPowerView(string Name, double RestWatts, double? Price);

/// <summary>The prices of today, for the Manage dialog.</summary>
internal sealed record PowerSettingsView(string Currency, double? Price, ComputerPowerView[] Computers);

/// <param name="PastDays">Use these prices for every day so far, instead of from today on.</param>
internal sealed record PowerSettingsRequest(string? Currency, double? Price, ComputerPowerView[]? Computers, bool PastDays = false);

/// <summary>Electricity prices and the estimated rest of each computer, in <c>data/power.json</c>. Every price keeps its first day, so a new one does not change old costs.</summary>
internal sealed class PowerSettings
{
    public const int MaxCurrencyLength = 5;
    public const double MaxPrice = 1_000_000;
    public const double MaxRestWatts = 5000;
    private readonly object _gate = new();
    private readonly string _path;
    private readonly TimeProvider _clock;
    private PowerFile _file = new(1, null, null, null);

    public PowerSettings(string path, TimeProvider clock, ILogger<PowerSettings>? logger = null)
    {
        _path = path;
        _clock = clock;
        if (!File.Exists(path))
            return;
        try
        {
            _file = JsonSerializer.Deserialize(File.ReadAllText(path), HubJson.Context.PowerFile) ?? _file;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            // Prices are not worth stopping the monitoring for. The copy keeps them for repair by hand.
            logger?.LogError(exception, "data/power.json cannot be read, so the Hub starts without electricity prices. A copy is kept as power.json.bad.");
            try { File.Copy(path, path + ".bad", overwrite: true); }
            catch (Exception copy) when (copy is IOException or UnauthorizedAccessException) { }
        }
    }

    public DateOnly Today => DateOnly.FromDateTime(_clock.GetLocalNow().DateTime);

    public PowerFile Current { get { lock (_gate) return _file; } }

    public PowerSettingsView View()
    {
        var file = Current;
        var today = Today;
        return new PowerSettingsView(CurrencyOf(file), PriceOn(file.Prices, today),
            [.. (file.Computers ?? []).Select(computer => new ComputerPowerView(computer.Name, computer.RestWatts, PriceOn(computer.Prices, today)))]);
    }

    /// <summary>Saves what the Manage dialog shows. Computers that are not in the request keep their values. False when a value is out of range.</summary>
    public bool Change(PowerSettingsRequest request)
    {
        var currency = request.Currency?.Trim() ?? "";
        if (currency.Length > MaxCurrencyLength || currency.Any(char.IsControl) || !IsPrice(request.Price)
            || request.Computers?.Any(computer => computer is not { Name: { Length: > 0 and <= 255 }, RestWatts: >= 0 and <= MaxRestWatts } || !IsPrice(computer.Price)) == true)
            return false;
        lock (_gate)
        {
            var today = Today;
            // Before there was any price, the first one is also the best answer for the days so far.
            var firstShared = HasNone(_file.Prices);
            var computers = (_file.Computers ?? []).ToDictionary(computer => computer.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var wanted in request.Computers ?? [])
            {
                var old = computers.GetValueOrDefault(wanted.Name)?.Prices;
                computers[wanted.Name] = new ComputerPower(wanted.Name, wanted.RestWatts, Changed(old, wanted.Price, today, request.PastDays || firstShared && HasNone(old)));
            }
            var file = new PowerFile(1, currency, Changed(_file.Prices, request.Price, today, request.PastDays || firstShared), [.. computers.Values]);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temporary = _path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(file, HubJson.Context.PowerFile));
            File.Move(temporary, _path, overwrite: true);
            _file = file;
            return true;
        }
    }

    public static double? PriceOn(PricePeriod[]? prices, DateOnly day) =>
        prices?.LastOrDefault(period => period.From is not { } from || from <= day)?.Price;

    /// <summary>The symbol an administrator chose, else the one of the region Windows is set to.</summary>
    public static string CurrencyOf(PowerFile file)
    {
        if (file.Currency is { } chosen)
            return chosen;
        var symbol = CultureInfo.CurrentCulture.NumberFormat.CurrencySymbol.Replace('\uFFE5', '¥');
        return symbol is "¤" || symbol.Length > MaxCurrencyLength ? "" : symbol;
    }

    private static bool IsPrice(double? price) => price is null or >= 0 and <= MaxPrice;

    private static bool HasNone(PricePeriod[]? prices) => prices?.Any(period => period.Price is not null) != true;

    private static PricePeriod[] Changed(PricePeriod[]? old, double? price, DateOnly today, bool everyDay)
    {
        if (everyDay)
            return price is null ? [] : [new PricePeriod(null, price)];
        return PriceOn(old, today) == price ? old ?? [] : [.. (old ?? []).Where(period => period.From is not { } from || from < today), new PricePeriod(today, price)];
    }
}
