// Donations.cs (2026-11-30 17:24 PT, David): daily-donation guard for the Xaara Donations Kiosk (owner XaaraPublicWorks
// Resident). pay object to an object of that name: at most L$100, at most once per Pacific calendar day. The last donation
// is kept in routes/_donations.json; each one is appended to /workspace/secondlife/donations.md. Seeded with the first
// one (2026-11-30 17:23 PT, L$100 to 30e3a7f4-...), so a missing file still refuses a second payment that day.
using System.Globalization;
using System.Text.Json;
using LibreMetaverse;

namespace GalatayText;

public static partial class Program
{
    internal const string DonationKioskName = "Xaara Donations Kiosk";
    internal const string DonationKioskOwner = "XaaraPublicWorks Resident";
    internal const int DonationMaxL = 100;
    internal static readonly (string date, string at, int amount, string obj) DonationSeed = ("2026-11-30", "2026-11-30 17:23", 100, "30e3a7f4-e0f9-5847-5e7b-858560966990");
    static string DonationsFile => Path.Combine(RouteDir, "_donations.json");
    static string DonationsLog => Env("GT_DONATIONS_MD", "/workspace/secondlife/donations.md");

    internal static bool IsDonationKiosk(string objName) =>
        string.Equals((objName ?? "").Trim(), DonationKioskName, StringComparison.OrdinalIgnoreCase);

    internal static string PacificDay(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), PacificTz).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // pure: null = allowed (or not the kiosk), else the refusal
    internal static string DonationRefusal(string objName, int amount, string todayPt, string lastDonationDay)
    {
        if (!IsDonationKiosk(objName)) return null;
        if (amount > DonationMaxL) return $"refused: the {DonationKioskName} gets at most L${DonationMaxL} a day (asked L${amount})";
        if (lastDonationDay == todayPt) return $"refused: already donated to the {DonationKioskName} today ({todayPt} PT); one donation per day (David's rule)";
        return null;
    }

    // pure: last donation day from the store JSON; missing/unreadable -> the seed
    internal static string ParseLastDonationDay(string json)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(json)) return DonationSeed.date;
            using var d = JsonDocument.Parse(json);
            return d.RootElement.TryGetProperty("last_day", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : DonationSeed.date;
        }
        catch (JsonException) { return DonationSeed.date; }
    }

    internal static string DonationJson(string day, string at, int amount, string obj) =>
        JsonSerializer.Serialize(new Dictionary<string, object> { ["kiosk"] = DonationKioskName, ["owner"] = DonationKioskOwner, ["last_day"] = day, ["last_at"] = at, ["amount"] = amount, ["object"] = obj },
            new JsonSerializerOptions { WriteIndented = true }) + "\n";

    internal static string DonationMdLine(string at, string obj, int amount, int? before, int? after) =>
        $"- {at} PT: {DonationKioskName} {obj}, L${amount}, balance {before?.ToString() ?? "?"} -> {after?.ToString() ?? "?"}";

    static string LastDonationDay()
    {
        try { return ParseLastDonationDay(File.Exists(DonationsFile) ? File.ReadAllText(DonationsFile) : null); } catch { return DonationSeed.date; }
    }

    static void RecordDonation(UUID obj, int amount, int? before, int? after)
    {
        var now = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, PacificTz);
        var day = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); var at = now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        try { File.WriteAllText(DonationsFile, DonationJson(day, at, amount, obj.ToString())); } catch (Exception e) { Log("pay", $"donation store write failed: {e.Message}"); }
        try { File.AppendAllText(DonationsLog, DonationMdLine(at, obj.ToString(), amount, before, after) + "\n"); } catch (Exception e) { Log("pay", $"donations.md append failed: {e.Message}"); }
        Log("pay", $"donation recorded: {DonationKioskName} {obj} L${amount} on {day} PT");
    }
}
