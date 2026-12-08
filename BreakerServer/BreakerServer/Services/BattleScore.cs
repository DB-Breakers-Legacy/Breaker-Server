using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;

namespace BreakerServer.Services;

public sealed record ScoreLine(string Category, int Points);

/// <summary>
/// Match points. In battle/result the game sends how often a player did each scored thing ("result_set_launch_key": 2);
/// the server turns the counts into points per category and answers category_result plus the four best categories.
/// Points, limits and tie order: the game's own tables resultSettings.rsg and resultMedalCategory.rmc
/// (data/Common/RuleCsv/VsRival, Season 9). Categories per role: sub_14043C260.
/// </summary>
public static class BattleScore
{
    private const int ShownCategories = 4;   // besides category_result
    private const long NoTableLimit = 100_000;

    /// <summary>For a player whose counts can't be read.</summary>
    public static readonly IReadOnlyList<ScoreLine> Base = [new("category_result", 50)];

    private enum Role { Both, Survivor, Raider }

    // Hundredths: the table has 0.01, 0.03, 0.2 and 0.33, and the sum is rounded up, so a float error would add a point.
    private sealed record Item(string Name, int Hundredths, long Limit = NoTableLimit);

    private sealed record Category(string Name, Role Role, Item[] Items);

    // Only the best one counts. Each is sent as 1, except the escaped survivors of a Raider's win.
    private static readonly Item[] Outcomes =
    [
        new("result_defeat_raider", 20000),
        new("result_launch_machine_survivor_win", 20000),
        new("result_escape_survivor_win", 15000),
        new("result_survivor_lose", 5000),
        new("result_raider_win", 20000),
        new("result_escaped_raider_win", 5000, 7),
        new("result_raider_lose", 5000)
    ];

    // In the table's tie order: of two categories with the same points, the first one here is shown first.
    private static readonly Category[] Categories =
    [
        new("category_move", Role.Both, [new("result_distance", 3, 6000)]),
        new("category_alive", Role.Survivor, [new("result_survivor_alive_time", 20), new("result_chace_time", 100)]),
        new("category_recovery", Role.Survivor, [new("result_heal_survivor_hp", 33)]),
        new("category_friendship", Role.Survivor, [new("result_rescue_survivor", 5000, 7), new("result_pickup_survivor", 5000, 6)]),
        new("category_evolution", Role.Raider, [new("result_raider_level", 5000)]),
        new("category_rescue", Role.Survivor, [new("result_rescue_civilian", 4000)]),
        new("category_civilian", Role.Raider, [new("result_absorb_civilian", 3500)]),
        new("category_survivor", Role.Raider,
            [new("result_survivor_defeat", 3000), new("result_absorb_survivor", 4000), new("result_down_survivor", 2000)]),
        new("category_raider_decoy", Role.Survivor,
            [new("result_defense_change_decoy_time", 2000), new("result_defense_decoy_time", 1000),
             new("result_escape_change_decoy_time", 4000), new("result_escape_decoy_time", 2000)]),
        new("category_raider_freeze", Role.Survivor,
            [new("result_special_damage_hit", 4000, 15), new("result_blowed_damage_hit", 4000, 15)]),
        new("category_raider_damage", Role.Survivor, [new("result_to_raider_damage", 800)]),
        new("category_db", Role.Both, [new("result_discover_db", 3000), new("result_keep_db", 1)]),
        new("category_discover_key", Role.Survivor, [new("result_get_launch_key", 8000, 5)]),
        new("category_set_key", Role.Survivor, [new("result_set_launch_key", 10000, 5)]),
        new("category_interact_system", Role.Survivor, [new("result_intaract_super_time_machine", 1500)]),
        new("category_stop_escape", Role.Raider, [new("result_broke_time_machine", 20000)]),
        new("category_broke_super_timemachine", Role.Raider, [new("result_broke_super_time_machine", 20000)]),
        new("category_shenron", Role.Both, [new("result_summon_shenron", 15000), new("result_shenron_grant_wish", 20000)]),
        new("category_scramble", Role.Survivor,
            [new("result_trasure_box", 1500, 10), new("result_rare_crate", 1000, 15), new("result_normal_crate", 500, 40)])
    ];

    /// <summary>The counts in battle/result argument 4: base64url of a 16-byte IV and AES-128-CBC encrypted JSON
    /// (sub_14043A290). Null when they can't be read or no key is configured.</summary>
    public static IReadOnlyDictionary<string, long>? TryReadCounts(string text, byte[] key)
    {
        if (key.Length == 0)
            return null;
        try
        {
            var data = Base64Url.DecodeFromChars(text);
            if (data.Length < 32)
                return null;
            using var aes = Aes.Create();
            aes.Key = key;
            using var json = JsonDocument.Parse(aes.DecryptCbc(data.AsSpan(16), data.AsSpan(0, 16)));
            if (json.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            var counts = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var item in json.RootElement.EnumerateObject())
                if (item.Value.ValueKind == JsonValueKind.Number && item.Value.TryGetInt64(out var count))
                    counts[item.Name] = count;
            return counts;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or JsonException)
        {
            return null;
        }
    }

    public static IReadOnlyList<ScoreLine> Calculate(bool raider, IReadOnlyDictionary<string, long> counts)
    {
        var role = raider ? Role.Raider : Role.Survivor;
        // OrderByDescending keeps the table's order for equal points; a short list is filled up with zeros (official).
        var best = Categories.Where(x => x.Role == Role.Both || x.Role == role)
            .Select(x => new ScoreLine(x.Name, RoundUp(x.Items.Sum(Hundredths))))
            .OrderByDescending(x => x.Points)
            .Take(ShownCategories);
        return [new ScoreLine("category_result", RoundUp(Outcomes.Max(Hundredths))), .. best];

        // The counts come from the client: never above the table's limit.
        long Hundredths(Item item) => Math.Clamp(counts.GetValueOrDefault(item.Name), 0, item.Limit) * item.Hundredths;
        static int RoundUp(long hundredths) => (int)((hundredths + 99) / 100);
    }
}
