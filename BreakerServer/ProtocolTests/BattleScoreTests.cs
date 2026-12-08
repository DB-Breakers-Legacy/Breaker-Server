using System.Security.Cryptography;
using System.Text;
using BreakerServer.Services;
using Xunit;

namespace BreakerServer.ProtocolTests;

public sealed class BattleScoreTests
{
    // The counts three official battle/result requests carried and the score list the official server answered.
    [Theory]
    [InlineData(
        """{"result_escape_survivor_win":1,"result_rescue_civilian":3,"result_to_raider_damage":2,"result_rescue_survivor":3,"result_pickup_survivor":1,"result_distance":6000,"result_survivor_alive_time":740,"result_chace_time":19,"result_heal_survivor_hp":100,"result_set_launch_key":1,"result_trasure_box":6,"result_rare_crate":3,"result_normal_crate":6,"result_special_damage_hit":1,"result_blowed_damage_hit":2,"result_defense_decoy_time":6,"result_escape_decoy_time":4,"result_play_time":759}""",
        "result=150 friendship=200 move=180 alive=167 scramble=150")]
    [InlineData(
        """{"result_survivor_lose":1,"result_rescue_civilian":3,"result_to_raider_damage":1,"result_distance":5934,"result_survivor_alive_time":574,"result_chace_time":12,"result_heal_survivor_hp":100,"result_set_launch_key":2,"result_trasure_box":2,"result_rare_crate":5,"result_normal_crate":6,"result_blowed_damage_hit":2,"result_defense_decoy_time":10,"result_play_time":574}""",
        "result=50 set_key=200 move=179 alive=127 rescue=120")]
    [InlineData(
        """{"result_survivor_lose":1,"result_rescue_civilian":4,"result_to_raider_damage":14,"result_discover_db":2,"result_keep_db":136,"result_shenron_grant_wish":1,"result_distance":6000,"result_survivor_alive_time":834,"result_chace_time":22,"result_heal_survivor_hp":300,"result_get_launch_key":1,"result_set_launch_key":2,"result_intaract_super_time_machine":16,"result_trasure_box":6,"result_rare_crate":2,"result_normal_crate":5,"result_special_damage_hit":3,"result_blowed_damage_hit":6,"result_defense_change_decoy_time":9,"result_defense_decoy_time":35,"result_play_time":843}""",
        "result=50 raider_decoy=530 raider_freeze=360 interact_system=240 set_key=200")]
    public void Survivor_GetsTheOfficialScores(string counts, string expected) =>
        Assert.Equal(expected, Scores(raider: false, counts));

    // Official lists of other players. Their counts are not known: these are chosen to give the list, so this checks the
    // points, the order and the zero that fills up a short list, not the reading of a real Raider's counts.
    [Theory]
    [InlineData(true,
        """{"result_escaped_raider_win":3,"result_absorb_civilian":7,"result_survivor_defeat":6,"result_absorb_survivor":1,"result_down_survivor":10,"result_raider_level":4,"result_summon_shenron":1,"result_shenron_grant_wish":1,"result_distance":2000}""",
        "result=150 survivor=420 shenron=350 civilian=245 evolution=200")]
    [InlineData(false,
        """{"result_survivor_lose":1,"result_distance":1250,"result_survivor_alive_time":250,"result_trasure_box":3,"result_rare_crate":1}""",
        "result=50 scramble=55 alive=50 move=38 recovery=0")]
    public void OfficialLists_AreReachable(bool raider, string counts, string expected) =>
        Assert.Equal(expected, Scores(raider, counts));

    // Counts a real Raider client sent to our server (local capture 2026-11-11). Points from the game's table.
    [Fact]
    public void Raider_LiveCounts() => Assert.Equal(
        "result=200 civilian=385 survivor=360 evolution=200 move=63",
        Scores(raider: true, """{"result_raider_win":1,"result_absorb_civilian":11,"result_survivor_defeat":6,"result_absorb_survivor":1,"result_down_survivor":7,"result_raider_level":4,"result_keep_db":77,"result_distance":2090,"result_play_time":240}"""));

    // The counts come from the client: nothing above the game's own maximum, nothing negative, nothing unknown.
    [Fact]
    public void ImpossibleCounts_AreLimited() => Assert.Equal(
        "result=50 set_key=500 move=180 alive=0 recovery=0",
        Scores(raider: false, """{"result_survivor_lose":1,"result_set_launch_key":9000000000,"result_distance":999999,"result_chace_time":-5,"result_made_up":77,"result_trasure_box":"x"}"""));

    [Fact]
    public void UnreadableText_GivesNoCounts()
    {
        var key = RandomNumberGenerator.GetBytes(16);
        var good = Encrypt("""{"result_raider_lose":1}""", key);
        Assert.Equal(1, BattleScore.TryReadCounts(good, key)!["result_raider_lose"]);

        Assert.Null(BattleScore.TryReadCounts(good, []));                                   // no key configured
        Assert.Null(BattleScore.TryReadCounts(good, RandomNumberGenerator.GetBytes(16)));   // wrong key
        foreach (var bad in new[] { "", "AAAA", "not base64!", good[..^4], Encrypt("[1]", key), Encrypt("{", key) })
            Assert.Null(BattleScore.TryReadCounts(bad, key));
    }

    // As the game does it (sub_14043A290): random IV + AES-128-CBC with PKCS7, base64url without padding.
    internal static string Encrypt(string json, byte[] key)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        var cipher = aes.EncryptCbc(Encoding.UTF8.GetBytes(json), aes.IV);
        return Convert.ToBase64String([.. aes.IV, .. cipher]).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string Scores(bool raider, string counts)
    {
        var key = RandomNumberGenerator.GetBytes(16);
        return string.Join(' ', BattleScore.Calculate(raider, BattleScore.TryReadCounts(Encrypt(counts, key), key)!)
            .Select(x => $"{x.Category["category_".Length..]}={x.Points}"));
    }
}
