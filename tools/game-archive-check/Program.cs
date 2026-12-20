using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using static SoulLink.Services.GameArchiveEngine;

int passed = 0;
void Check(bool ok, string title)
{
    if (!ok) throw new Exception("FAIL " + title);
    Console.WriteLine($"PASS {++passed}: {title}");
}
void Reject(Action action, string title)
{
    try { action(); }
    catch (InvalidDataException) { Check(true, title); return; }
    throw new Exception("Expected failure: " + title);
}

const string uid = "123456789";
const string other = "1600000001";
const string good = """
    {"format":"GOOD","version":3,"source":"mock","gi_player":{"uid":123456789},
     "characters":[{"key":"Amber","level":20,"ascension":0,"constellation":0,"talent":{"auto":1,"skill":1,"burst":1}}],
     "weapons":[{"key":"FavoniusWarbow","level":40,"ascension":1,"refinement":2,"location":"Amber","lock":true}],
     "artifacts":[{"setKey":"GladiatorsFinale","level":20,"rarity":5,"slotKey":"flower","mainStatKey":"hp",
                   "substats":[{"key":"critRate_","value":7.8},{"key":"","value":0}],"totalRolls":9,"gi_rolls":"12"}],
     "materials":{"SlimeCondensate":12,"SlimeSecretions":2,"Mora":100},
     "gi_collections":{"quests":{"finished":[101],"active":[102]},"blueprints":[1,2,3]},
     "gi_achievements":[2001],"gi_achievement_progress":{"2002":{"progress":4,"total":12}},
     "gi_tasks":{"commissions":{"finished":2,"total":4}},
     "gi_endgame":{"theater":{"season":9,"stars":6,"maxStars":10,"acts":9}},
     "extras":{"collections":[{"key":"daily","name":"样本","current":1,"target":2,"note":"核对"}]}}
    """;
Check(ListUids(good).SequenceEqual([uid]), "GOOD gi_player numeric UID");
var a = Import(good, "").Data;
Check(Rows(a, "characters").Single().Name == "安柏" && Rows(a, "weapons").Single().Name == "西风猎弓", "Chinese names");
Check(Rows(a, "artifacts").Single().Detail.Contains("暴击率") && Rows(a, "materials").Length == 3, "GOOD fields");
Check(a.Extras.Count == 4 && a.Extras["collections"].Single().Key == "daily" && a.Extras["quests"].Count == 2, "extension precedence");
Check(a.Extras["challenges"].Single().Current == 6 && a.Extras["todos"].Single().Current == 2, "game extension snapshots");
var again = Import(ExportGood(a), "").Data;
Check(JsonNode.DeepEquals(a.Good["artifacts"], again.Good["artifacts"]) && again.Extras["quests"].SequenceEqual(a.Extras["quests"]), "GOOD round trip");
var partial = Import("""{"format":"GOOD","version":3,"weapons":[]}""", uid, a).Data;
Check(Rows(partial, "weapons").Length == 0 && Rows(partial, "materials").Length == 3 && Rows(a,"weapons").Length == 1, "omitted sections retained, explicit clear, detached import");
Reject(() => Import(good, other), "wrong UID");
Reject(() => Import(good.Replace("\"gi_player\":", "\"uid\":1600000001,\"gi_player\":"), uid), "conflicting embedded UID");
Reject(() => Import(good.Replace("\"level\":20", "\"level\":20,\"level\":19"), uid), "duplicate JSON property");
Reject(() => Import(good.Replace("\"Mora\":100", "\"Mora\":-1"), uid, a), "negative material");
Reject(() => Import(good.Replace("7.8", "1e500"), uid), "nonfinite stat");
Reject(() => Import(good.Replace("\"version\":3", "\"version\":4"), uid), "unsupported GOOD version");
Reject(() => Import("""{"format":"GOOD","version":3,"materials":{}}""", ""), "unbound GOOD");
Check(Import("""{"format":"GOOD","version":3,"materials":{}}""", uid, a).Data.Good["materials"]!.AsObject().Count == 0, "explicitly cleared materials");
Check(Plan(new Archive(), [new Goal("Mora",10)]).Single().Missing == null, "unknown stock");
var plan = Plan(a, [new Goal("SlimeConcentrate", 2, 20, 0.5), new Goal("SlimeCondensate", 3), new Goal("SlimeSecretions", 2), new Goal("Mora", 80), new Goal("Mora", 60)]);
Check(plan[0].Craft == 1 && plan[0].Missing == 1 && plan[0].Resin == 40 && plan[3].Missing == 40, "stock reserved across tiers, duplicated goals merged");
Check(CharacterGoals(a, "Amber", 1, 1, 1, 1).Single(g => g.Key == "Mora").Target == 20000, "ascension cost");
Check(CharacterGoals(a, "Amber", 0, 2, 1, 1).Single(g => g.Key == "Mora").Target == 72500, "talent prerequisite");
Check(MaterialKeys().Contains("Mora") && CharacterKeys().Contains("Amber"), "selectors");
foreach (string name in CharacterKeys()) CharacterGoals(new Archive(), name, 6, 10, 10, 10);
Check(true, "all character cost tables through 6/10/10/10");

const string uigf = """
    {"info":{"version":"v4.2"},"hk4e":[
      {"uid":"123456789","timezone":8,"lang":"zh-cn","list":[
        {"id":"11","item_id":"10000021","gacha_type":"400","time":"2026-01-01 00:00:00"},
        {"id":"9","item_id":"10000002","gacha_type":"301","time":"2026-01-01 00:00:00"},
        {"id":"10","item_id":"10000003","gacha_type":"301","time":"2026-01-01 00:00:00"},
        {"id":"12","item_id":"11501","gacha_type":"302","time":"2026-01-01 01:02:03"}]},
      {"uid":1600000001,"timezone":-5,"list":[
        {"id":"9999999999999999999","item_id":"11302","gacha_type":"200","time":"2026-01-01 00:00:00"}]}],
      "hk4e_ugc":[{"uid":"123456789","timezone":8,"list":[
        {"id":"9","item_id":"123","item_name":"测试","item_type":"服饰","time":"2026-01-01 00:00:00","rank_type":"4","schedule_id":"71","op_gacha_type":"20011"}]}]}
    """;
Check(ListUids(uigf).SequenceEqual([uid, other]), "UIGF multi-UID and combined UGC");
Reject(() => Import(uigf, ""), "ambiguous selection");
var b = Import(uigf, uid, a);
Check(b.Added == 5 && b.Data.Wishes.Count == 4 && Rows(b.Data,"ugc").Length == 1, "UID partition");
var stats = Summarize(b.Data);
Check(stats[0].Pool == "301" && stats[0].Total == 3 && stats[0].Five == 2 && stats[0].Average == 1 && stats[0].Pity == 1 && stats[0].Four == 1, "301 + 400 numeric ID order at equal times");
Check(stats[1].Limit == 80 && stats[1].Pity == 0 && stats[1].Five == 1, "weapon pool independent");
Check(Import(uigf, other).Data.Wishes.Single().Id == "9999999999999999999", "19-digit id");
var reimport = Import(ExportUigf(b.Data), uid, b.Data);
Check(reimport.Added == 0 && reimport.Duplicates == 5 && reimport.Data.Wishes.SequenceEqual(b.Data.Wishes), "UIGF 4.2 round trip and deduplication");
Check(!Share(b.Data).Contains(uid) && !ExportUigf(b.Data).Contains(other), "privacy and partitioning");
Reject(() => Import(uigf.Replace("11501","11502"), uid, b.Data), "conflicting repeated wish");
Reject(() => Import(uigf.Replace("00:00:00","25:00:00"), uid), "impossible local time");
Reject(() => Import(uigf.Replace("\"id\":\"11\"", "\"uid\":1600000001,\"id\":\"11\""), uid), "mixed per-record UID");
Reject(() => Import(uigf.Replace("\"timezone\":8", "\"timezone\":1"), uid, b.Data), "timezone change");
Check(JsonSerializer.Deserialize<Archive>(JsonSerializer.Serialize(b.Data))!.Wishes.SequenceEqual(b.Data.Wishes), "archive persistence");
const string legacy = """
    {"info":{"uid":"123456789","uigf_version":"v2.2"},"list":[
      {"gacha_type":"301","name":"以理服人","time":"2020-11-01 12:34:56","rank_type":"3","id":null},
      {"gacha_type":"301","name":"以理服人","time":"2020-11-01 12:34:56","rank_type":"3","id":""}]}
    """;
var old = Import(legacy, uid);
Check(old.Added == 2 && Import(legacy, uid, old.Data).Duplicates == 2, "legacy identical no-id pulls in one second");
Check(Import(ExportUigf(old.Data), uid).Added == 2, "legacy to modern round trip");
Check(Import(legacy.Replace("v2.2","v3.0").Replace("null","42").Replace("\"id\":\"\"","\"id\":43"), uid).Added == 2, "legacy 3.0 numeric IDs");
Check(Import(uigf.Replace("v4.2","v4.0"), other).Data.Timezone == -5, "4.0 server time");
Check(Predict(1, 89, true, 1)[0].Probability == 1 && Predict(1, 89, false, 1)[0].Probability == 0.5, "character guarantee");
var forecast = Predict(180, 0, false, 3);
Check(forecast[0].Probability == 1 && forecast[1].Probability > forecast[2].Probability && forecast[2].GuaranteedAt == 540, "multi-target cumulative probability");
Reject(() => Predict(0,90,true,1), "invalid pity");
var extensions = JsonNode.Parse(good)!.AsObject();
extensions.Remove("extras");
var extraData = Import(extensions.ToJsonString(), uid).Data;
Check(extraData.Extras["collections"].Count == 3 && extraData.Extras["collections"].Any(x => x.Target == 12), "collection counts and achievement progress");
Check(Import(extensions.ToJsonString(), uid, extraData).Data.Extras["collections"].Count == 3, "repeat extension snapshot");
Check(Import(good.Replace("123456789", "1600000001"), "").Data.Uid == other, "ten-digit GOOD UID");
Check(Name("TravelerAnemo").Contains("风"), "traveler element");
var unknown = Import(uigf.Replace("10000021","99999999"), uid).Data;
Check(Summarize(unknown)[0].Pity == -1 && Summarize(unknown)[0].Unknown == 1, "unknown rarity never fabricates pity");
Reject(() => Import(uigf.Replace("1600000001","123456789"), uid), "duplicate account block");
Reject(() => Import(uigf.Replace("v4.2","v5.0"), uid), "unsupported UIGF version");
Check(Plan(a, [new Goal("SlimeConcentrate",3), new Goal("SlimeSecretions",5)])[0].Craft == 0, "intermediate tier not reused");
Reject(() => Plan(a, [new Goal("Mora",int.MaxValue),new Goal("Mora",1)]), "goal overflow");
var worn = new EquipmentIndex(b.Data);
Check(worn.Weapons.Single().Owner == "Amber" && worn.Artifacts.Single().Owner == "", "worn and unassigned gear");
Check(worn.Details("Amber").Summary.Contains("天赋") && worn.Details("Amber").WishLines.Single().Contains("记录 11"), "character talents and ID-matched wish");
Check(worn.Details("Amber").EquipmentLines.Length == 2 && worn.Artifacts.Single().CritValue == 15.6m, "weapon equipped, no artifact assigned");
var equipped = JsonNode.Parse(good)!.AsObject();
var pieces = equipped["artifacts"]!.AsArray();
var first = pieces[0]!.AsObject();
first["location"] = "Amber";
first["substats"] = JsonNode.Parse("""[{"key":"critRate_","value":3.9},{"key":"critDMG_","value":7.8}]""");
first["unactivatedSubstats"] = JsonNode.Parse("""[{"key":"critDMG_","value":6.2}]""");
foreach (string slot in new[] { "plume", "sands", "goblet", "circlet" })
{
    var copy = first.DeepClone();
    copy["slotKey"] = slot;
    pieces.Add(copy);
}
EquipmentIndex Snapshot() => new(Import(equipped.ToJsonString(), uid).Data);
var five = Snapshot();
Check(five.Artifacts.All(e => e.CritValue == 15.6m), "CV ignores unactivated substats");
var linked = five.Details("Amber");
Check(linked.EquipmentLines.Length == 6 && linked.Summary.Contains("× 5") && linked.Summary.Contains("合计 78"), "five slots, set counts and total CV");
first["mainStatKey"] = "critRate_";
Check(Snapshot().Artifacts.First().CritValue == null, "main and substat collision has no CV");
first["mainStatKey"] = "hp";
first.Remove("substats");
Check(!Snapshot().Details("Amber").Summary.Contains("合计"), "missing substats suppress total");
first["substats"] = JsonNode.Parse("""[{"key":"atk","value":14}]""");
Check(Snapshot().Artifacts.First().CritValue == 0, "known non-crit stat is not missing");
first["slotKey"] = "plume";
Check(Snapshot().Details("Amber").Summary.Contains("核对") && !Snapshot().Details("Amber").Summary.Contains("合计"), "duplicate equipment slots suppress total");
var traveler = Import(good.Replace("\"key\":\"Amber\"", "\"key\":\"TravelerAnemoF\"").Replace("\"location\":\"Amber\"", "\"location\":\"Traveler\""), uid).Data;
Check(new EquipmentIndex(traveler).Details("TravelerAnemoF").EquipmentLines.First().Contains("西风猎弓"), "traveler shares equipment by location");
var oldPulls = Import(good, uid).Data;
oldPulls.Wishes.Add(new Wish("1","301","","安柏","角色",4,"2026-01-01 00:00:00"));
oldPulls.Wishes.Add(new Wish("2","301","10000003","安柏","角色",5,"2026-01-01 00:00:01"));
oldPulls.Wishes.Add(new Wish("3","301","","安柏","武器",4,"2026-01-01 00:00:02"));
Check(new EquipmentIndex(oldPulls).Details("Amber").WishLines.Single().Contains("记录 1"), "legacy matching never overrides IDs or known weapon type");
Console.WriteLine($"{passed} checks passed.");
