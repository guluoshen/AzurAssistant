using System.IO;
using System.Reflection;
using AzurAssistant.Contracts;
using AzurAssistant.Features.KiboAtlas;
using AzurAssistant.Features.KiboFarm;
using AzurAssistant.Runtime;
using AzurAssistant.UI;

var root = Path.Combine(AppContext.BaseDirectory, "resume-test-data");
if (Directory.Exists(root)) Directory.Delete(root, true);
Directory.CreateDirectory(root);

var failures = 0;
var assertions = 0;
void Check(bool ok, string what)
{
    assertions++;
    Console.WriteLine((ok ? "PASS  " : "FAIL  ") + what);
    if (!ok) failures++;
}

static TaskContext MakeContext(List<string> logs) => new(null!, null!, logs.Add);

static KiboFarmTask MakeTask(IKiboFarmDriver driver, int startPage, int startSlot, int endPage, int endSlot, int rounds,
    KiboFarmProgressStore? store, Func<TaskContext, CancellationToken, Task<KiboFarmAtlasFilter>>? filter = null)
    => new(driver, startPage, startSlot, endPage, endSlot, rounds,
        delay: static (_, _) => Task.CompletedTask, prepareAtlasFilter: filter, progressStore: store);

// ============ Test 1: 普通模式，组中途中断（7 轮完成 / 10 轮）后从第 8 轮续跑 ============
{
    var dir = Path.Combine(root, "t1");
    var store = new KiboFarmProgressStore(Path.Combine(dir, "progress.json"));
    var logs1 = new List<string>();
    var d1 = new FakeDriver { FailOnHoldCall = 8, SnapshotAfterRound = 7, ProgressPath = store.FilePath };
    var t1 = MakeTask(d1, 1, 1, 1, 6, 5, store);
    var r1 = await t1.ExecuteAsync(MakeContext(logs1), CancellationToken.None);
    Check(!r1.Success, "T1 run1 fails on simulated interruption");
    Check(d1.StartChallenges == 2 && d1.HoldCalls == 8 && d1.RoundsExitedNormal == 7, $"T1 run1 played rounds: starts={d1.StartChallenges}, holds={d1.HoldCalls}, done={d1.RoundsExitedNormal}");
    var mid = d1.MidProgress;
    Check(mid is not null && mid.GroupStartPage == 1 && mid.GroupStartSlot == 4 && mid.CompletedRoundsInGroup == 2,
        $"T1 per-round checkpoint after 7th completed round: {Describe(mid)}");

    var logs2 = new List<string>();
    var d2 = new FakeDriver();
    var t2 = MakeTask(d2, 1, 1, 1, 6, 5, store);
    var r2 = await t2.ExecuteAsync(MakeContext(logs2), CancellationToken.None);
    Check(r2.Success, "T1 run2 succeeds: " + r2.Message);
    Check(d2.StartChallenges == 1 && d2.RoundsExitedNormal == 3 && d2.HoldCalls == 3, $"T1 run2 resumes group 2 remaining 3 rounds: starts={d2.StartChallenges}, done={d2.RoundsExitedNormal}, holds={d2.HoldCalls}");
    Check(d2.Taps.All(t => t.Cell is 4 or 5 or 6), "T1 run2 does not touch group-1 cells: " + string.Join(",", d2.Taps.Select(t => t.Cell)));
    Check(logs2.Any(l => l.Contains("从 1 号第 4 栏位继续")), "T1 run2 logs resume position");
    Check(logs2.Any(l => l.Contains("第 3/5 轮完成")) && logs2.Any(l => l.Contains("第 5/5 轮完成")), "T1 run2 logs absolute round numbers 3/5..5/5");
    Check(!File.Exists(store.FilePath), "T1 progress file cleared after completion");
    Check(d1.RoundsExitedNormal + d2.RoundsExitedNormal == 10, "T1 total rounds across two runs = 10 (no redo)");
}

// ============ Test 2: 普通模式，整组打完、退出关卡时中断，重开跳过该组直接下一组 ============
{
    var dir = Path.Combine(root, "t2");
    var store = new KiboFarmProgressStore(Path.Combine(dir, "progress.json"));
    var logs1 = new List<string>();
    var d1 = new FakeDriver { FailOnReturnCall = 1 };
    var t1 = MakeTask(d1, 1, 1, 1, 6, 3, store);
    var r1 = await t1.ExecuteAsync(MakeContext(logs1), CancellationToken.None);
    Check(!r1.Success && d1.RoundsExitedNormal == 3, "T2 run1 plays group 1 then fails on ReturnFromLevel");
    var saved = store.Load();
    Check(saved is not null && saved.GroupStartSlot == 1 && saved.CompletedRoundsInGroup == 3, $"T2 checkpoint after exit failure: {Describe(saved)}");

    var logs2 = new List<string>();
    var d2 = new FakeDriver();
    var t2 = MakeTask(d2, 1, 1, 1, 6, 3, store);
    var r2 = await t2.ExecuteAsync(MakeContext(logs2), CancellationToken.None);
    Check(r2.Success, "T2 run2 succeeds: " + r2.Message);
    Check(d2.StartChallenges == 1 && d2.RoundsExitedNormal == 3, $"T2 run2 only plays group 2: starts={d2.StartChallenges}, done={d2.RoundsExitedNormal}");
    Check(d2.Taps.Any(t => t.Cell is 4 or 5 or 6), "T2 run2 reaches group-2 cells");
    Check(logs2.Any(l => l.Contains("断点所在的组已完成全部 3 轮，跳过本组")), "T2 run2 logs skipping the already-finished group");
    Check(!File.Exists(store.FilePath), "T2 progress cleared after completion");
    Check(d1.RoundsExitedNormal + d2.RoundsExitedNormal == 6, "T2 total rounds across two runs = 6 (no redo)");
}

// ============ Test 3: 图鉴过滤模式，组中途中断（14/50）后续打剩余 36 轮 ============
{
    var dir = Path.Combine(root, "t3");
    var store = new KiboFarmProgressStore(Path.Combine(dir, "progress.json"));
    var history = new KiboFarmHistoryStore(Path.Combine(dir, "history.json"));
    var atlas = MakeAtlas("A", "B", "C", "D", "E", "F");
    Func<TaskContext, CancellationToken, Task<KiboFarmAtlasFilter>> filter =
        (_, _) => Task.FromResult(new KiboFarmAtlasFilter(atlas, history));

    var logs1 = new List<string>();
    var d1 = new FakeDriver { FailOnHoldCall = 65, PageNames = Names("A", "B", "C", "D", "E", "F") };
    var t1 = MakeTask(d1, 1, 1, 1, 6, 50, store, filter);
    var r1 = await t1.ExecuteAsync(MakeContext(logs1), CancellationToken.None);
    Check(!r1.Success, "T3 run1 fails after 50 + 14 rounds: " + r1.Message);
    Check(d1.RoundsExitedNormal == 64, $"T3 run1 completed rounds = {d1.RoundsExitedNormal} (expect 64)");
    var mid = store.Load();
    Check(mid is not null && mid.GroupStartSlot == 0 && mid.CompletedRoundsInGroup == 14
        && mid.GroupNames is not null && mid.GroupNames.SequenceEqual(new[] { "D", "E", "F" }),
        $"T3 checkpoint records names+rounds only (no cell): {Describe(mid)} names={string.Join(",", mid?.GroupNames ?? [])}");
    var hist1 = history.Load();
    Check(hist1 is not null && hist1.Records["A"].AddedCasts == 50 && hist1.Records["D"].AddedCasts == 14,
        $"T3 history after run1: A={hist1?.Records["A"].AddedCasts}, D={hist1?.Records["D"].AddedCasts}");

    var logs2 = new List<string>();
    var d2 = new FakeDriver { PageNames = Names("A", "B", "C", "D", "E", "F") };
    var t2 = MakeTask(d2, 1, 1, 1, 6, 50, store, filter);
    var r2 = await t2.ExecuteAsync(MakeContext(logs2), CancellationToken.None);
    Check(r2.Success, "T3 run2 succeeds: " + r2.Message);
    Check(d2.StartChallenges == 1 && d2.RoundsExitedNormal == 36 && d2.HoldCalls == 36,
        $"T3 run2 plays remaining 36 rounds only: starts={d2.StartChallenges}, done={d2.RoundsExitedNormal}, holds={d2.HoldCalls}");
    Check(d2.Taps.All(t => t.Cell is 4 or 5 or 6), "T3 run2 selected only group-2 cells: " + string.Join(",", d2.Taps.Select(t => t.Cell)));
    Check(logs2.Any(l => l.Contains("本段刷 36 轮")), "T3 run2 filter computed 36 remaining rounds");
    Check(logs2.Any(l => l.Contains("第 1/36 轮完成")) && logs2.Any(l => l.Contains("第 36/36 轮完成")), "T3 run2 logs 1/36..36/36");
    var hist2 = history.Load();
    Check(hist2 is not null && hist2.Records["D"].AddedCasts == 50 && hist2.Records["E"].AddedCasts == 50 && hist2.Records["F"].AddedCasts == 50,
        $"T3 history after run2: D={hist2?.Records["D"].AddedCasts}, E={hist2?.Records["E"].AddedCasts}, F={hist2?.Records["F"].AddedCasts}");
    Check(!File.Exists(store.FilePath), "T3 progress cleared after completion");
    Check(d1.RoundsExitedNormal + d2.RoundsExitedNormal == 100, "T3 total rounds = 100 for two groups of 50 (no redo)");
}

// ============ Test 4: 改了区间，旧断点被忽略并清掉，从头跑 ============
{
    var dir = Path.Combine(root, "t4");
    var store = new KiboFarmProgressStore(Path.Combine(dir, "progress.json"));
    store.Save(new KiboFarmProgress(KiboFarmProgress.CurrentSchema, 1, 1, 1, 6, 5, 1, 4, 2, DateTimeOffset.Now));
    var logs = new List<string>();
    var d = new FakeDriver();
    var task = MakeTask(d, 1, 1, 1, 3, 5, store);
    var r = await task.ExecuteAsync(MakeContext(logs), CancellationToken.None);
    Check(r.Success, "T4 succeeds: " + r.Message);
    Check(logs.Any(l => l.Contains("忽略与当前区间不匹配的旧速刷断点")), "T4 logs ignored stale checkpoint");
    Check(d.StartChallenges == 1 && d.RoundsExitedNormal == 5 && d.Taps.All(t => t.Cell is 1 or 2 or 3),
        $"T4 starts from beginning: starts={d.StartChallenges}, done={d.RoundsExitedNormal}, cells={string.Join(",", d.Taps.Select(t => t.Cell))}");
    Check(!File.Exists(store.FilePath), "T4 stale checkpoint file removed");
}

// ============ Test 5: 正常一次跑完，断点文件不残留 ============
{
    var dir = Path.Combine(root, "t5");
    var store = new KiboFarmProgressStore(Path.Combine(dir, "progress.json"));
    var d = new FakeDriver();
    var r = await MakeTask(d, 1, 1, 1, 3, 2, store).ExecuteAsync(MakeContext(new List<string>()), CancellationToken.None);
    Check(r.Success && d.RoundsExitedNormal == 2, "T5 normal run succeeds");
    Check(!File.Exists(store.FilePath), "T5 no progress file left after normal completion");
}

// ============ Test 6: 栏位名带「星彩」前缀要能匹配图鉴本体；重新扫描后的旧断点不串轮次 ============
{
    var dir = Path.Combine(root, "t6");
    var store = new KiboFarmProgressStore(Path.Combine(dir, "progress.json"));
    var history = new KiboFarmHistoryStore(Path.Combine(dir, "history.json"));
    // 模拟：新图鉴里晶晶萤已满；其余三只分别差 31/30/32 次（上限 50），整组应按 32 轮刷
    var atlas = new KiboAtlasSnapshot(KiboAtlasSnapshot.CurrentSchema, DateTimeOffset.Now, 50,
    [
        new KiboAtlasEntry("NO.65", true, "晶晶萤", null,
            [new KiboEcoTask("skill", "累计释放晶晶萤主动战斗技能50次", Current: 50, Target: 50, Completed: true)]),
        new KiboAtlasEntry("NO.127", true, "浮云", null,
            [new KiboEcoTask("skill", "累计释放浮云主动战斗技能25次", Current: 19, Target: 25, Completed: false)]),
        new KiboAtlasEntry("NO.116", true, "落星貓", null,
            [new KiboEcoTask("skill", "累计释放落星猫主动战斗技能25次", Current: 20, Target: 25, Completed: false)]),
        new KiboAtlasEntry("NO.128", true, "木灵偶", null,
            [new KiboEcoTask("skill", "累计释放木灵偶主动战斗技能25次", Current: 18, Target: 25, Completed: false)]),
    ]);
    Func<TaskContext, CancellationToken, Task<KiboFarmAtlasFilter>> filter =
        (_, _) => Task.FromResult(new KiboFarmAtlasFilter(atlas, history));
    // 旧版（schema 1）按栏位记的断点停在 1 号第 1 栏位、已打 1 轮：仍能识别区间，改按全区间重新扫描
    store.Save(new KiboFarmProgress(1, 1, 1, 1, 4, 50, 1, 1, 1, DateTimeOffset.Now));
    var logs = new List<string>();
    var d = new FakeDriver { PageNames = Names("星彩晶晶萤", "闪光星彩浮云", "异色落星猫", "闪光异色木灵偶") };
    var r = await MakeTask(d, 1, 1, 1, 4, 50, store, filter).ExecuteAsync(MakeContext(logs), CancellationToken.None);
    Check(r.Success, "T6 succeeds: " + r.Message);
    Check(logs.Any(l => l.Contains("星彩晶晶萤") && l.Contains("已达主动技上限")), "T6 star-prefixed completed pet is skipped");
    Check(d.StartChallenges == 1 && d.RoundsExitedNormal == 32, $"T6 plays 32 rounds only: starts={d.StartChallenges}, done={d.RoundsExitedNormal}");
    Check(d.Taps.All(t => t.Cell is 2 or 3 or 4), "T6 selected only cells 2..4: " + string.Join(",", d.Taps.Select(t => t.Cell)));
    Check(logs.Any(l => l.Contains("本段刷 32 轮")), "T6 filter computed 32 rounds");
    Check(logs.Any(l => l.Contains("第 1/32 轮完成")) && logs.Any(l => l.Contains("第 32/32 轮完成")),
        "T6 logs 1/32..32/32 without stale checkpoint offset");
    var hist = history.Load();
    Check(hist is not null && hist.Records["浮云"].AddedCasts == 32 && hist.Records["落星貓"].AddedCasts == 32 && hist.Records["木灵偶"].AddedCasts == 32,
        "T6 history records star-prefixed pets under atlas spellings");
}

// ============ Test 7: 先满先换——中途满的奇波换下、重算下一段轮次 ============
{
    var dir = Path.Combine(root, "t7");
    var store = new KiboFarmProgressStore(Path.Combine(dir, "progress.json"));
    var history = new KiboFarmHistoryStore(Path.Combine(dir, "history.json"));
    // A 剩 5、B 剩 20、C 剩 20、D 剩 10
    var atlas = MakeAtlasCurrents(("A", 45), ("B", 30), ("C", 30), ("D", 40));
    Func<TaskContext, CancellationToken, Task<KiboFarmAtlasFilter>> filter =
        (_, _) => Task.FromResult(new KiboFarmAtlasFilter(atlas, history));
    var logs = new List<string>();
    var d = new FakeDriver { PageNames = Names("A", "B", "C", "D") };
    var r = await MakeTask(d, 1, 1, 1, 4, 50, store, filter).ExecuteAsync(MakeContext(logs), CancellationToken.None);
    Check(r.Success, "T7 succeeds: " + r.Message);
    Check(d.StartChallenges == 2 && d.RoundsExitedNormal == 20, $"T7 swaps mid-run and recomputes rounds: starts={d.StartChallenges}, done={d.RoundsExitedNormal}");
    Check(d.Taps.Contains((1, 4)), "T7 slot 1 replaced by cell 4: " + string.Join(",", d.Taps.Select(t => $"{t.TeamSlot}<-{t.Cell}")));
    Check(logs.Any(l => l.Contains("换下")), "T7 logs swapping a capped pet");
    var hist = history.Load();
    Check(hist is not null && hist.Records["A"].AddedCasts == 5 && hist.Records["B"].AddedCasts == 20 && hist.Records["C"].AddedCasts == 20 && hist.Records["D"].AddedCasts == 15,
        "T7 history per chunk: " + string.Join(",", hist?.Records.Select(kv => $"{kv.Key}={kv.Value.AddedCasts}") ?? []));
    Check(!File.Exists(store.FilePath), "T7 progress cleared after completion");
}

// ============ Test 8: 同名两只同时上阵，每轮算双倍次数 ============
{
    var dir = Path.Combine(root, "t8");
    var store = new KiboFarmProgressStore(Path.Combine(dir, "progress.json"));
    var history = new KiboFarmHistoryStore(Path.Combine(dir, "history.json"));
    var atlas = MakeAtlasCurrents(("A", 40)); // 剩 10 次，两只同名一起上只需 5 轮
    Func<TaskContext, CancellationToken, Task<KiboFarmAtlasFilter>> filter =
        (_, _) => Task.FromResult(new KiboFarmAtlasFilter(atlas, history));
    var logs = new List<string>();
    var d = new FakeDriver { PageNames = Names("A", "A") };
    var r = await MakeTask(d, 1, 1, 1, 2, 50, store, filter).ExecuteAsync(MakeContext(logs), CancellationToken.None);
    Check(r.Success, "T8 succeeds: " + r.Message);
    Check(d.StartChallenges == 1 && d.RoundsExitedNormal == 5, $"T8 two copies finish remaining 10 casts in 5 rounds: starts={d.StartChallenges}, done={d.RoundsExitedNormal}");
    var hist = history.Load();
    Check(hist is not null && hist.Records["A"].AddedCasts == 10, $"T8 history counts double casts: A={hist?.Records["A"].AddedCasts}");
}

// ============ Test 9: 按剩余次数优化组队——同名 2 只配刚好同时满的另一只 ============
{
    var dir = Path.Combine(root, "t9");
    var store = new KiboFarmProgressStore(Path.Combine(dir, "progress.json"));
    var history = new KiboFarmHistoryStore(Path.Combine(dir, "history.json"));
    // A×2 各剩 50（两只一起 25 轮），B 剩 25，C 剩 40；最优应选 A,A,B 而不是 A,A,C
    var atlas = MakeAtlasCurrents(("A", 0), ("B", 25), ("C", 10));
    Func<TaskContext, CancellationToken, Task<KiboFarmAtlasFilter>> filter =
        (_, _) => Task.FromResult(new KiboFarmAtlasFilter(atlas, history));
    var logs = new List<string>();
    var d = new FakeDriver { PageNames = Names("A", "A", "C", "B") };
    var r = await MakeTask(d, 1, 1, 1, 4, 50, store, filter).ExecuteAsync(MakeContext(logs), CancellationToken.None);
    Check(r.Success, "T9 succeeds: " + r.Message);
    var firstTaps = d.Taps.Take(3).Select(t => t.Cell).ToArray();
    Check(firstTaps.SequenceEqual(new[] { 1, 2, 4 }), "T9 picks A,A,B first (skips C): " + string.Join(",", firstTaps));
    Check(d.StartChallenges == 2 && d.RoundsExitedNormal == 65, $"T9 rounds 25 + 40 = 65: starts={d.StartChallenges}, done={d.RoundsExitedNormal}");
    var hist = history.Load();
    Check(hist is not null && hist.Records["A"].AddedCasts == 50 && hist.Records["B"].AddedCasts == 25 && hist.Records["C"].AddedCasts == 40,
        "T9 history: " + string.Join(",", hist?.Records.Select(kv => $"{kv.Key}={kv.Value.AddedCasts}") ?? []));
}

// ============ Test 10: 图鉴过滤模式停在组中途：断点只记奇波名+轮次，续跑按图鉴+历史重新扫描跳过 ============
{
    var dir = Path.Combine(root, "t10");
    var store = new KiboFarmProgressStore(Path.Combine(dir, "progress.json"));
    var history = new KiboFarmHistoryStore(Path.Combine(dir, "history.json"));
    // 1 号 X 剩 40、2 号 Y 剩 33（优化器不会先选它们），3–5 号 A/B/C 各剩 50
    var atlas = MakeAtlasCurrents(("X", 10), ("Y", 17), ("A", 0), ("B", 0), ("C", 0));
    Func<TaskContext, CancellationToken, Task<KiboFarmAtlasFilter>> filter =
        (_, _) => Task.FromResult(new KiboFarmAtlasFilter(atlas, history));
    // 第一段 A/B/C 打完 50 轮；第二段 X/Y 打 10 轮，第 11 轮前中断（第 61 次 HoldForward）
    var logs1 = new List<string>();
    var d1 = new FakeDriver { FailOnHoldCall = 61, ProgressPath = store.FilePath, PageNames = Names("X", "Y", "A", "B", "C") };
    var r1 = await MakeTask(d1, 1, 1, 1, 5, 50, store, filter).ExecuteAsync(MakeContext(logs1), CancellationToken.None);
    Check(!r1.Success, "T10 run1 interrupted: " + r1.Message);
    Check(d1.StartChallenges == 2 && d1.RoundsExitedNormal == 60, $"T10 run1 rounds 50 + 10: starts={d1.StartChallenges}, done={d1.RoundsExitedNormal}");
    var mid = d1.MidProgress;
    Check(mid is not null && mid.GroupStartPage == 0 && mid.GroupStartSlot == 0 && mid.CompletedRoundsInGroup == 10,
        $"T10 checkpoint stores no cell, only rounds: {Describe(mid)}");
    Check(mid?.GroupNames is not null && mid.GroupNames.SequenceEqual(new[] { "X", "Y" }),
        $"T10 checkpoint records current pet names X,Y: {string.Join(",", mid?.GroupNames ?? [])}");

    var logs2 = new List<string>();
    var d2 = new FakeDriver { PageNames = Names("X", "Y", "A", "B", "C") };
    var r2 = await MakeTask(d2, 1, 1, 1, 5, 50, store, filter).ExecuteAsync(MakeContext(logs2), CancellationToken.None);
    Check(r2.Success, "T10 run2 succeeds: " + r2.Message);
    Check(logs2.Any(l => l.Contains("检测到未完成进度：X、Y 已打 10 轮") && l.Contains("重新扫描")), "T10 run2 logs resume by pet names and rescan");
    Check(logs2.Any(l => l.Contains("A") && l.Contains("跳过")) && logs2.Any(l => l.Contains("C") && l.Contains("跳过")), "T10 run2 rescans and skips full pets via atlas + history");
    Check(logs2.Any(l => l.Contains("X（剩 30 次）")) && logs2.Any(l => l.Contains("Y（剩 23 次）")), "T10 run2 computes remaining from atlas + history only");
    Check(d2.StartChallenges == 1 && d2.RoundsExitedNormal == 30, $"T10 run2 plays remaining 30 rounds in one segment: starts={d2.StartChallenges}, done={d2.RoundsExitedNormal}");
    var hist = history.Load();
    Check(hist is not null && hist.Records["X"].AddedCasts == 40 && hist.Records["Y"].AddedCasts == 40
        && hist.Records["A"].AddedCasts == 50 && hist.Records["B"].AddedCasts == 50 && hist.Records["C"].AddedCasts == 50,
        "T10 history totals: " + string.Join(",", hist?.Records.Select(kv => $"{kv.Key}={kv.Value.AddedCasts}") ?? []));
    Check(d1.RoundsExitedNormal + d2.RoundsExitedNormal == 90, "T10 total rounds = 60 + 30 = 90 (no redo)");
    Check(!File.Exists(store.FilePath), "T10 progress cleared after completion");
}

// ============ Test 11: 小屋每页奇波会换位：续跑按名字重新定位，不依赖上次栏位号 ============
{
    var dir = Path.Combine(root, "t11");
    var store = new KiboFarmProgressStore(Path.Combine(dir, "progress.json"));
    var history = new KiboFarmHistoryStore(Path.Combine(dir, "history.json"));
    var atlas = MakeAtlasCurrents(("X", 10), ("Y", 17), ("A", 0), ("B", 0), ("C", 0));
    Func<TaskContext, CancellationToken, Task<KiboFarmAtlasFilter>> filter =
        (_, _) => Task.FromResult(new KiboFarmAtlasFilter(atlas, history));
    var logs1 = new List<string>();
    var d1 = new FakeDriver { FailOnHoldCall = 11, ProgressPath = store.FilePath, PageNames = Names("X", "Y", "A", "B", "C") };
    var r1 = await MakeTask(d1, 1, 1, 1, 5, 50, store, filter).ExecuteAsync(MakeContext(logs1), CancellationToken.None);
    Check(!r1.Success && d1.RoundsExitedNormal == 10, $"T11 run1 interrupted after 10 rounds on A/B/C: done={d1.RoundsExitedNormal}");
    var mid = d1.MidProgress;
    Check(mid is not null && mid.CompletedRoundsInGroup == 10 && mid.GroupStartPage == 0 && mid.GroupStartSlot == 0
        && mid.GroupNames is not null && mid.GroupNames.SequenceEqual(new[] { "A", "B", "C" }),
        $"T11 checkpoint names A,B,C without cells: {Describe(mid)}");

    // 第二次运行前奇波换了栏位：原 3/4/5 的 A/B/C 挪到 1/2/3，X/Y 挪到 4/5
    var logs2 = new List<string>();
    var d2 = new FakeDriver { PageNames = Names("A", "B", "C", "X", "Y") };
    var r2 = await MakeTask(d2, 1, 1, 1, 5, 50, store, filter).ExecuteAsync(MakeContext(logs2), CancellationToken.None);
    Check(r2.Success, "T11 run2 succeeds: " + r2.Message);
    var firstThree = d2.Taps.Take(3).Select(t => t.Cell).ToArray();
    Check(firstThree.SequenceEqual(new[] { 1, 2, 3 }),
        "T11 run2 finds A/B/C at new cells 1,2,3 (not old 3,4,5): " + string.Join(",", d2.Taps.Select(t => $"{t.TeamSlot}<-{t.Cell}")));
    Check(logs2.Any(l => l.Contains("A（剩 40 次）")), "T11 run2 uses history counts for moved pets");
    Check(d2.StartChallenges == 2 && d2.RoundsExitedNormal == 80, $"T11 run2 rounds 40 (A/B/C) + 40 (X/Y) = 80: starts={d2.StartChallenges}, done={d2.RoundsExitedNormal}");
    var hist = history.Load();
    Check(hist is not null && hist.Records["A"].AddedCasts == 50 && hist.Records["B"].AddedCasts == 50 && hist.Records["C"].AddedCasts == 50
        && hist.Records["X"].AddedCasts == 40 && hist.Records["Y"].AddedCasts == 40,
        "T11 history by name: " + string.Join(",", hist?.Records.Select(kv => $"{kv.Key}={kv.Value.AddedCasts}") ?? []));
    Check(d1.RoundsExitedNormal + d2.RoundsExitedNormal == 90, "T11 total rounds across runs = 10 + 80 = 90");
}

// ============ Test 12: 普通模式（未开图鉴过滤）也把完成轮次写入速刷历史，图志进度与战斗同步 ============
{
    var dir = Path.Combine(root, "t12");
    var history = new KiboFarmHistoryStore(Path.Combine(dir, "history.json"));
    var atlas = MakeAtlas("A", "B", "C");
    Func<TaskContext, CancellationToken, Task<KiboFarmAtlasFilter?>> prepareHistory =
        (_, _) => Task.FromResult<KiboFarmAtlasFilter?>(new KiboFarmAtlasFilter(atlas, history));
    var logs = new List<string>();
    var d = new FakeDriver { PageNames = Names("A", "B", "C") };
    var task = new KiboFarmTask(d, 1, 1, 1, 3, 3,
        delay: static (_, _) => Task.CompletedTask, prepareHistory: prepareHistory);
    var r = await task.ExecuteAsync(MakeContext(logs), CancellationToken.None);
    Check(r.Success && d.RoundsExitedNormal == 3, $"T12 plain mode still plays configured rounds: done={d.RoundsExitedNormal}");
    Check(logs.Any(l => l.Contains("未启用图鉴过滤模式") && l.Contains("图志进度随战斗同步")), "T12 logs history sync in plain mode");
    var hist = history.Load();
    Check(hist is not null && hist.Records["A"].AddedCasts == 3 && hist.Records["B"].AddedCasts == 3 && hist.Records["C"].AddedCasts == 3,
        "T12 plain mode records history: " + string.Join(",", hist?.Records.Select(kv => $"{kv.Key}={kv.Value.AddedCasts}") ?? []));
    var progress = AzurAssistant.Features.KiboAtlas.KiboAtlasProgress.Summarize(atlas, history);
    Check(progress.IncompleteSpecies == 3 && progress.RemainingCasts == 150 - 9, $"T12 atlas progress reflects battle: remaining={progress.RemainingCasts}");
}

// ============ Test 13: 每完成一轮就写速刷历史，图志进度不必等整段结束/停止才刷新 ============
{
    var dir = Path.Combine(root, "t13");
    var history = new KiboFarmHistoryStore(Path.Combine(dir, "history.json"));
    // A/B/C 各剩 4 次：本段共 4 轮
    var atlas = MakeAtlasCurrents(("A", 46), ("B", 46), ("C", 46));
    Func<TaskContext, CancellationToken, Task<KiboFarmAtlasFilter>> filter =
        (_, _) => Task.FromResult(new KiboFarmAtlasFilter(atlas, history));
    var midCounts = new Dictionary<int, (int A, int Total)>();
    var d = new FakeDriver { PageNames = Names("A", "B", "C") };
    // 每轮只有一次 HoldForward；第 N 轮开始（hold 第 N 次）时读盘：上一轮结束就该已写入历史。
    d.OnHold = n =>
    {
        var snap = history.Load();
        midCounts[n] = (snap?.Records.GetValueOrDefault("A")?.AddedCasts ?? 0, snap?.Records.Count ?? 0);
    };
    var logs = new List<string>();
    var r = await MakeTask(d, 1, 1, 1, 3, 50, null, filter).ExecuteAsync(MakeContext(logs), CancellationToken.None);
    Check(r.Success && d.RoundsExitedNormal == 4, $"T13 filter segment plays 4 rounds: done={d.RoundsExitedNormal}");
    Check(midCounts[1].A == 0 && midCounts[2].A == 1 && midCounts[3].A == 2 && midCounts[4].A == 3,
        "T13 history is written after every single round (mid-run file snapshots): " +
        string.Join(",", midCounts.OrderBy(kv => kv.Key).Select(kv => $"r{kv.Key}={kv.Value.A}")));
    var hist = history.Load();
    Check(hist is not null && hist.Records["A"].AddedCasts == 4 && hist.Records["B"].AddedCasts == 4 && hist.Records["C"].AddedCasts == 4,
        "T13 final history totals stay exact (no double count): " +
        string.Join(",", hist?.Records.Select(kv => $"{kv.Key}={kv.Value.AddedCasts}") ?? []));
    var progress = AzurAssistant.Features.KiboAtlas.KiboAtlasProgress.Summarize(atlas, history);
    Check(progress.IncompleteSpecies == 0 && progress.RemainingCasts == 0 && progress.HistoryUpdatedAt is not null,
        $"T13 atlas progress reaches complete with sync timestamp: incomplete={progress.IncompleteSpecies}, remaining={progress.RemainingCasts}");
}

// T14: 标题补全、长名高置信修正、短名与并列候选保持未知。
{
    var dir = Path.Combine(root, "t14");
    var store = new KiboAtlasStore(Path.Combine(dir, "atlas.json"));
    var atlas = new KiboAtlasSnapshot(KiboAtlasSnapshot.CurrentSchema, DateTimeOffset.Now, 50,
    [
        new KiboAtlasEntry("NO.175", true, "怯", null,
            [new KiboEcoTask("skill", "累计释放怯影之翼主动战斗技能50次", Current: 50, Target: 50, Completed: true)]),
        new KiboAtlasEntry("NO.186", true, "风翼狮鹫", null,
            [new KiboEcoTask("skill", "累计释放风翼狮莺主动战斗技能50次", Current: 50, Target: 50, Completed: true)]),
        new KiboAtlasEntry("NO.10", true, "嘟噜", null,
            [new KiboEcoTask("skill", "主动技", Current: 50, Target: 50, Completed: true)]),
        new KiboAtlasEntry("NO.1", true, "苗鸡", null,
            [new KiboEcoTask("skill", "主动技", Current: 20, Target: 50, Completed: false)]),
        new KiboAtlasEntry("NO.2", true, "椒鸡", null,
            [new KiboEcoTask("skill", "主动技", Current: 20, Target: 50, Completed: false)]),
    ]);
    Check(store.Save(atlas) && store.Load()?.FindByNo("NO.175")?.Name == "怯影之翼", "T14 truncated title restored from skill text");
    var history = new KiboFarmHistoryStore(Path.Combine(dir, "history.json"));
    var filter = new KiboFarmAtlasFilter(store.Load()!, history);
    Check(filter.ResolveName("星彩风翼狮驾") == "风翼狮鹫" && filter.ShouldSkip("星彩风翼狮驾", out _),
        "T14 unique long-name typo with rarity prefix resolves at threshold");
    foreach (var bad in new[] { "嘟噌", "嘟噜兽", "苹鸡", "###", "随机乱码XYZ" })
        Check(!filter.IsRecognized(bad) && filter.ResolveName(bad) == bad
            && !filter.ShouldSkip(bad, out var remaining) && remaining is null,
            "T14 uncertain name remains unknown: " + bad);
    var ambiguous = new KiboFarmAtlasFilter(MakeAtlas("风翼狮鹫", "风翼狮鹰"),
        new KiboFarmHistoryStore(Path.Combine(dir, "ambiguous.json")));
    Check(!ambiguous.IsRecognized("风翼狮驾") && ambiguous.FindBestMatch("风翼狮驾") is null,
        "T14 equal high-scoring long-name candidates are rejected");
    Check(filter.RecordBatchCompleted(["苗鸡", "苹鸡", "嘟噜兽", "###"], 3), "T14 mixed trusted and garbage history save succeeds");
    var saved = history.Load()!;
    Check(saved.Records.Count == 1 && saved.Records["苗鸡"].AddedCasts == 3,
        "T14 unrecognized names neither create history nor increment unrelated species");
    history.Save(saved with { Records = new Dictionary<string, KiboFarmHistoryEntry>
    {
        ["苗鸡"] = new(3, DateTimeOffset.Now), ["苹鸡"] = new(50, DateTimeOffset.Now),
        ["风翼狮驾"] = new(50, DateTimeOffset.Now), ["###"] = new(50, DateTimeOffset.Now)
    } });
    var historyAtlas = store.Load()!;
    historyAtlas = historyAtlas with { Entries = historyAtlas.Entries.Select(e => e.Name == "风翼狮鹫"
        ? e with { EcoTasks = [new KiboEcoTask("skill", "主动技", Current: 20, Target: 50, Completed: false)] }
        : e).ToArray() };
    var reloaded = new KiboFarmAtlasFilter(historyAtlas, history);
    Check(reloaded.GetRemainingCasts("苗鸡") == 27 && reloaded.GetRemainingCasts("椒鸡") == 30
        && reloaded.GetRemainingCasts("风翼狮鹫") == 30,
        "T14 old garbage and ambiguous history is not reinterpreted as canonical casts");
    Check(!reloaded.ShouldSkip("###", out _), "T14 garbage history reaching max never marks unknown complete");
}

// T15: 先重读，持续坏名跳过；缓存中的邻格坏名也要重读。
{
    var dir = Path.Combine(root, "t15");
    var history = new KiboFarmHistoryStore(Path.Combine(dir, "history.json"));
    var atlas = MakeAtlasCurrents(("嘟噜", 50), ("苗鸡", 20), ("椒鸡", 20));
    Func<TaskContext, CancellationToken, Task<KiboFarmAtlasFilter>> filter =
        (_, _) => Task.FromResult(new KiboFarmAtlasFilter(atlas, history));
    var logsA = new List<string>();
    var dA = new FakeDriver { PageNames = Names("嘟噜", "苗鸡") };
    dA.PageNameSequence = new Queue<Dictionary<int, string?>>([
        Names("嘟噜兽", "苗鸡"), Names("嘟噜", "苗鸡")
    ]);
    var rA = await MakeTask(dA, 1, 1, 1, 2, 2, null, filter).ExecuteAsync(MakeContext(logsA), CancellationToken.None);
    Check(rA.Success && dA.RoundsExitedNormal == 30 && dA.NameReadCalls >= 2
        && dA.Taps.All(t => t.Cell == 2), "T15 re-read corrects name before skip decision");
    var logsB = new List<string>();
    var dB = new FakeDriver { PageNames = Names("嘟噜兽", "椒鸡") };
    var rB = await MakeTask(dB, 1, 1, 1, 2, 2, null, filter).ExecuteAsync(MakeContext(logsB), CancellationToken.None);
    Check(rB.Success && dB.RoundsExitedNormal == 30 && dB.NameReadCalls >= KiboFarmTask.CellNameReadAttempts
        && dB.Taps.All(t => t.Cell == 2), "T15 persistent untrusted name skipped after retries");
    Check(logsB.Any(l => l.Contains("嘟噜兽") && l.Contains("跳过该栏位"))
        && !logsB.Any(l => l.Contains("按「嘟噜」处理")), "T15 persistent uncertain OCR never forces nearest match");
    Check(history.Load()!.Records.Keys.Order().SequenceEqual(new[] { "椒鸡", "苗鸡" }.Order()),
        "T15 only confirmed pet names are persisted");

    var cachedHistory = new KiboFarmHistoryStore(Path.Combine(dir, "cached.json"));
    var cachedAtlas = MakeAtlasCurrents(("嘟噜", 50), ("苗鸡", 49));
    var dC = new FakeDriver { PageNames = Names("嘟噜", "苗鸡"),
        PageNameSequence = new Queue<Dictionary<int, string?>>([Names("嘟噜", "###"), Names("嘟噜", "苗鸡")]) };
    var rC = await MakeTask(dC, 1, 1, 1, 2, 2, null,
        (_, _) => Task.FromResult(new KiboFarmAtlasFilter(cachedAtlas, cachedHistory)))
        .ExecuteAsync(MakeContext(new List<string>()), CancellationToken.None);
    Check(rC.Success && dC.NameReadCalls >= 2 && dC.RoundsExitedNormal == 1,
        "T15 invalid neighboring-row cache is re-read rather than accepted or silently skipped");
}

// ============ T16: 速刷结束提醒判定：正常完成 / 找不到可刷奇波 / 手动停止 / 意外中断 ============
{
    var noMore = KiboFarmEndNotice.FromResult(
        new TaskResult(true, "星临图志速刷完成：没有需要刷取的栏位（已启用图鉴过滤模式）"), resumeAvailable: false);
    Check(noMore.Kind == KiboFarmEndKind.NoMoreKibo && noMore.Success, "T16 no-more-kibo classified: " + noMore.Kind);
    Check(noMore.Title.Contains("速刷结束") && noMore.UiMessage.Contains("找不到可刷的奇波") && !noMore.UiMessage.Contains("不是") && !noMore.Body.Contains("不是"),
        "T16 no-more-kibo reads naturally: " + noMore.UiMessage);

    var done = KiboFarmEndNotice.FromResult(
        new TaskResult(true, "星临图志速刷完成：共 68 轮、3 段（已启用图鉴过滤模式）"), resumeAvailable: false);
    Check(done.Kind == KiboFarmEndKind.Completed && done.Success && done.UiMessage.Contains("68 轮") && done.UiMessage.StartsWith("速刷完成：") && !done.UiMessage.Contains("不是"),
        "T16 completed carries round detail: " + done.UiMessage);

    var plain = KiboFarmEndNotice.FromResult(new TaskResult(true, "星临图志速刷完成：共 2 组、每组 5 轮"), resumeAvailable: false);
    Check(plain.Kind == KiboFarmEndKind.Completed && plain.UiMessage.Contains("2 组"), "T16 unfiltered completion: " + plain.UiMessage);

    var timeout = KiboFarmEndNotice.FromResult(new TaskResult(false, "功能已达到运行时限"), resumeAvailable: false);
    Check(timeout.Kind == KiboFarmEndKind.Interrupted && !timeout.Success && timeout.Title.Contains("中断")
        && timeout.UiMessage.StartsWith("速刷中断：") && timeout.UiMessage.Contains("功能已达到运行时限") && timeout.Body.Contains("重新扫描"),
        "T16 timeout is an interruption: " + timeout.UiMessage);

    var interrupted = KiboFarmEndNotice.FromResult(new TaskResult(false, "持续移动未收到新定位，已自动松开W。"), resumeAvailable: true);
    Check(interrupted.Kind == KiboFarmEndKind.Interrupted && interrupted.UiMessage.Contains("中断")
        && interrupted.UiMessage.Contains("断点"), "T16 interruption with saved checkpoint mentions resume: " + interrupted.UiMessage);

    var stopped = KiboFarmEndNotice.FromResult(new TaskResult(false, "功能已取消") { Stopped = true }, resumeAvailable: false);
    Check(stopped.Kind == KiboFarmEndKind.Stopped && !stopped.Success && stopped.Title.Contains("已停止")
        && stopped.UiMessage.Contains("手动停止"), "T16 user stop is distinct from interruption: " + stopped.UiMessage);
}

// ============ T17: 视图模型在速刷结束后写回明确结论，并且只通知一次 ============
{
    var vm = new MainViewModel(new CapturePreviewService(() => null!));
    var field = typeof(MainViewModel).GetField("_kiboCompletion", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var handledField = typeof(MainViewModel).GetField("_kiboCompletionHandled", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var check = typeof(MainViewModel).GetMethod("CheckKiboFarmCompletion", BindingFlags.Instance | BindingFlags.NonPublic)!;

    var first = new TaskCompletionSource<TaskResult>();
    field.SetValue(vm, first.Task);
    handledField.SetValue(vm, false);
    first.SetResult(new TaskResult(true, "星临图志速刷完成：没有需要刷取的栏位（已启用图鉴过滤模式）"));
    check.Invoke(vm, null);
    Check(vm.LastKiboFarmNotice is { Kind: KiboFarmEndKind.NoMoreKibo } && handledField.GetValue(vm) is true,
        "T17 completion updates notice: " + vm.LastKiboFarmNotice?.Kind);
    var firstNotice = vm.LastKiboFarmNotice;
    var msg1 = vm.KiboMessage;
    Check(msg1.Contains("找不到可刷的奇波") && !msg1.Contains("不是"),
        "T17 KiboMessage says no farmable kibo: " + msg1);
    check.Invoke(vm, null);
    Check(vm.KiboMessage == msg1 && ReferenceEquals(vm.LastKiboFarmNotice, firstNotice), "T17 repeated refresh does not rewrite conclusion");

    var second = new TaskCompletionSource<TaskResult>();
    field.SetValue(vm, second.Task);
    handledField.SetValue(vm, false);
    second.SetResult(new TaskResult(false, "功能已达到运行时限"));
    check.Invoke(vm, null);
    Check(vm.LastKiboFarmNotice?.Kind == KiboFarmEndKind.Interrupted && vm.KiboMessage.StartsWith("速刷中断：")
        && vm.KiboMessage.Contains("功能已达到运行时限") && !vm.KiboMessage.Contains("。。"),
        "T17 interrupted run keeps the reason clean: " + vm.KiboMessage);
}

// T18: 切换速刷模式不能套用另一模式的轮次偏移。
{
    var dir = Path.Combine(root, "t18");
    var store = new KiboFarmProgressStore(Path.Combine(dir, "progress.json"));
    store.Save(new KiboFarmProgress(KiboFarmProgress.CurrentSchema, 1, 1, 1, 3, 5,
        0, 0, 4, DateTimeOffset.Now, ["A", "B", "C"], AtlasFilterEnabled: true));
    var plain = new FakeDriver();
    var result = await MakeTask(plain, 1, 1, 1, 3, 5, store)
        .ExecuteAsync(MakeContext(new List<string>()), CancellationToken.None);
    Check(result.Success && plain.RoundsExitedNormal == 5,
        "T18 filtered checkpoint never deducts rounds in ordinary mode");

    store.Save(new KiboFarmProgress(KiboFarmProgress.CurrentSchema, 1, 1, 1, 3, 5,
        1, 1, 4, DateTimeOffset.Now, AtlasFilterEnabled: false));
    var history = new KiboFarmHistoryStore(Path.Combine(dir, "history.json"));
    var atlas = MakeAtlasCurrents(("A", 47), ("B", 47), ("C", 47));
    var filtered = new FakeDriver { PageNames = Names("A", "B", "C") };
    result = await MakeTask(filtered, 1, 1, 1, 3, 5, store,
        (_, _) => Task.FromResult(new KiboFarmAtlasFilter(atlas, history)))
        .ExecuteAsync(MakeContext(new List<string>()), CancellationToken.None);
    Check(result.Success && filtered.RoundsExitedNormal == 3,
        "T18 ordinary checkpoint never deducts filtered rounds; atlas remains authoritative");

    foreach (var schema in new[] { 1, 2 })
    {
        store.Save(new KiboFarmProgress(schema, 1, 1, 1, 3, 5, 0, 0, 4, DateTimeOffset.Now));
        var driver = new FakeDriver();
        result = await MakeTask(driver, 1, 1, 1, 3, 5, store)
            .ExecuteAsync(MakeContext(new List<string>()), CancellationToken.None);
        Check(result.Success && driver.RoundsExitedNormal == 5,
            "T18 legacy checkpoint without mode starts ordinary group afresh: schema " + schema);
    }
    var valid = new KiboFarmProgress(KiboFarmProgress.CurrentSchema, 1, 1, 1, 3, 5,
        1, 1, 2, DateTimeOffset.Now, AtlasFilterEnabled: false);
    Check(valid.Matches(1, 1, 1, 3, 5, false) && !valid.Matches(1, 1, 1, 3, 5, true)
        && !(valid with { GroupStartPage = 0, GroupStartSlot = 0 }).Matches(1, 1, 1, 3, 5, false)
        && !(valid with { AtlasFilterEnabled = null }).Matches(1, 1, 1, 3, 5, false),
        "T18 mode flag and ordinary checkpoint coordinates are validated");
}

// T19: 未读到技能进度的奇波计入未知种数，保留已知剩余。
{
    var atlas = new KiboAtlasSnapshot(KiboAtlasSnapshot.CurrentSchema, DateTimeOffset.Now, 50,
    [
        new KiboAtlasEntry("N1", true, "未知", EcoTasks: []),
        new KiboAtlasEntry("N2", true, "已知", EcoTasks:
            [new KiboEcoTask("skill", "主动技", Current: 47, Target: 50, Completed: false)]),
        new KiboAtlasEntry("N3", true, "完成", EcoTasks:
            [new KiboEcoTask("skill", "主动技", Current: 50, Target: 50, Completed: true)])
    ]);
    var progress = KiboAtlasProgress.Summarize(atlas,
        new KiboFarmHistoryStore(Path.Combine(root, "t19", "history.json")));
    Check(progress.UnknownSpecies == 1 && progress.IncompleteSpecies == 2
        && progress.RemainingCasts == 3 && progress.CompleteSpecies == 1,
        "T19 unknown progress is explicit alongside known remaining casts");
}

// T20: 普通模式仍执行配置轮次，无法确认的名字不污染历史。
{
    var history = new KiboFarmHistoryStore(Path.Combine(root, "t20", "history.json"));
    var atlas = MakeAtlas("苗鸡", "椒鸡");
    var driver = new FakeDriver { PageNames = Names("###", "苹鸡", "苗鸡") };
    var task = new KiboFarmTask(driver, 1, 1, 1, 3, 2,
        delay: static (_, _) => Task.CompletedTask,
        prepareHistory: (_, _) => Task.FromResult<KiboFarmAtlasFilter?>(new KiboFarmAtlasFilter(atlas, history)));
    var result = await task.ExecuteAsync(MakeContext(new List<string>()), CancellationToken.None);
    var saved = history.Load();
    Check(result.Success && driver.RoundsExitedNormal == 2 && driver.Taps.Count == 3,
        "T20 ordinary mode still farms unrecognized names for configured rounds");
    Check(saved is not null && saved.Records.Count == 1 && saved.Records["苗鸡"].AddedCasts == 2,
        "T20 ordinary history excludes garbage and ambiguous names");
}

// T21: 旧截断标题补全后，合法历史按有来源的别名迁移，任意前缀不参与归并。
{
    var dir = Path.Combine(root, "t21");
    var atlasStore = new KiboAtlasStore(Path.Combine(dir, "atlas.json"));
    var rawAtlas = new KiboAtlasSnapshot(KiboAtlasSnapshot.CurrentSchema, DateTimeOffset.Now, 50,
    [new KiboAtlasEntry("NO.175", true, "怯", EcoTasks:
        [new KiboEcoTask("skill", "累计释放怯影之翼主动战斗技能50次", Current: 0, Target: 50, Completed: false)])]);
    Check(atlasStore.Save(rawAtlas), "T21 legacy atlas fixture saved");
    var upgraded = atlasStore.Load()!;
    Check(upgraded.Entries[0] is { Name: "怯影之翼", TruncatedName: "怯" },
        "T21 expansion retains the exact observed legacy title");
    var history = new KiboFarmHistoryStore(Path.Combine(dir, "history.json"));
    Check(history.Save(new KiboFarmHistorySnapshot(KiboFarmHistorySnapshot.CurrentSchema,
        rawAtlas.ScannedAt, DateTimeOffset.Now, new Dictionary<string, KiboFarmHistoryEntry>
        {
            ["怯"] = new(30, DateTimeOffset.Now), ["怯影"] = new(50, DateTimeOffset.Now),
            ["###"] = new(50, DateTimeOffset.Now)
        })), "T21 legacy history fixture saved");
    var filter = new KiboFarmAtlasFilter(upgraded, history);
    Check(filter.TryResolveExact("怯", out var fullName) && fullName == "怯影之翼"
        && !filter.IsRecognized("怯影") && filter.GetRemainingCasts("怯影之翼") == 20,
        "T21 observed old title retains 30 casts while unrelated prefixes and garbage remain excluded");
    Check(filter.RecordBatchCompleted(["怯影之翼"], 2), "T21 history update after migration succeeds");
    var migrated = history.Load()!;
    Check(migrated.Records.Count == 1 && migrated.Records["怯影之翼"].AddedCasts == 32,
        "T21 next history save retains old casts under the full canonical title");
    Check(atlasStore.Save(upgraded) && atlasStore.Load()!.Entries[0].TruncatedName == "怯",
        "T21 observed title provenance survives normalized atlas save and reload");
    var reloaded = new KiboFarmAtlasFilter(atlasStore.Load()!, history);
    Check(reloaded.GetRemainingCasts("怯影之翼") == 18
        && reloaded.RecordBatchCompleted(["怯影之翼"], 1)
        && history.Load()!.Records["怯影之翼"].AddedCasts == 33,
        "T21 repeated migration does not drop or double-count canonical history");

    var forged = upgraded with { Entries = [upgraded.Entries[0] with { TruncatedName = "垃圾" }] };
    var forgedFilter = new KiboFarmAtlasFilter(forged, history);
    Check(!forgedFilter.TryResolveExact("垃圾", out _) && !forgedFilter.TryResolveExact("怯", out _),
        "T21 non-prefix provenance and unobserved prefixes never become aliases");
    var collisionAtlas = upgraded with { Entries = [upgraded.Entries[0], new KiboAtlasEntry("NO.176", true, "怯",
        EcoTasks: [new KiboEcoTask("skill", "主动技", Current: 0, Target: 50, Completed: false)])] };
    var collision = new KiboFarmAtlasFilter(collisionAtlas, history);
    Check(!collision.TryResolveExact("怯", out _), "T21 observed-title alias collision is rejected");
}

// T22: 过滤模式的配置轮次限制单段，不限制刷满前的总段数；预算需覆盖全部分段。
{
    var method = typeof(AzurAssistant.Composition.AutomationController).GetMethod("KiboFarmBudgetMinutes",
        BindingFlags.NonPublic | BindingFlags.Static)!;
    double Budget(AssistantSettings settings, int max = 50) => (double)method.Invoke(null, [settings, max])!;
    var single = new AssistantSettings { KiboStartPage = 1, KiboStartSlot = 1, KiboEndPage = 1,
        KiboEndSlot = 1, KiboRounds = 1, KiboAtlasFilterEnabled = true };
    var history = new KiboFarmHistoryStore(Path.Combine(root, "t22", "history.json"));
    var driver = new FakeDriver { PageNames = Names("苗鸡") };
    var atlas = MakeAtlas("苗鸡");
    var result = await MakeTask(driver, 1, 1, 1, 1, 1, null,
        (_, _) => Task.FromResult(new KiboFarmAtlasFilter(atlas, history)))
        .ExecuteAsync(MakeContext(new List<string>()), CancellationToken.None);
    Check(result.Success && driver.StartChallenges == 50 && driver.RoundsExitedNormal == 50,
        "T22 one-round filtered setting still executes 50 segments to reach skill max");
    var minimumSeconds = driver.StartChallenges * 8.9 + driver.RoundsExitedNormal * 12;
    Check(Budget(single) * 60 >= minimumSeconds,
        "T22 filtered budget covers all round and per-segment driver time");
    Check(Budget(single) > Budget(single with { KiboRounds = 50 })
        && Budget(single with { KiboRounds = 50 }) * 60 >= 50 * 12 + 8.9,
        "T22 smaller configured chunks reserve more transition time without losing full-round allowance");
    Check(Budget(single, 100) > Budget(single) && Budget(single, 0) == Budget(single),
        "T22 budget respects snapshot skill max and invalid max falls back to default");
    var plain = single with { KiboAtlasFilterEnabled = false, KiboEndSlot = 6, KiboRounds = 5 };
    Check(Budget(plain) == 11 && Budget(plain, 100) == 11,
        "T22 ordinary mode retains two-group configured-round budget independent of atlas max");
    Check(Budget(single with { KiboEndPage = KiboFarmPlan.MaxPage, KiboEndSlot = KiboFarmPlan.SlotsPerPage })
        == AzurAssistant.Composition.AutomationController.KiboFarmBudgetCeilingMinutes,
        "T22 filtered long-range budget retains 12-hour cap");
}

Console.WriteLine($"ASSERTIONS: {assertions}; FAILURES: {failures}");
Console.WriteLine(failures == 0 ? "ALL TESTS PASSED" : $"{failures} TEST(S) FAILED");
return failures == 0 ? 0 : 1;

static string Describe(KiboFarmProgress? p) => p is null
    ? "null"
    : $"schema={p.SchemaVersion} range={p.StartPage}:{p.StartSlot}-{p.EndPage}:{p.EndSlot} rounds={p.Rounds} group={p.GroupStartPage}:{p.GroupStartSlot} done={p.CompletedRoundsInGroup} names={string.Join("/", p.GroupNames ?? [])}";

static KiboAtlasSnapshot MakeAtlas(params string[] names)
{
    var entries = new List<KiboAtlasEntry>();
    for (var i = 0; i < names.Length; i++)
        entries.Add(new KiboAtlasEntry($"N{i + 1}", true, names[i], null,
            [new KiboEcoTask("skill", "主动技 0/50", Current: 0, Target: 50, Completed: false)]));
    return new KiboAtlasSnapshot(KiboAtlasSnapshot.CurrentSchema, DateTimeOffset.Now, 50, entries);
}

static KiboAtlasSnapshot MakeAtlasCurrents(params (string Name, int Current)[] entries)
{
    var list = new List<KiboAtlasEntry>();
    for (var i = 0; i < entries.Length; i++)
        list.Add(new KiboAtlasEntry($"N{i + 1}", true, entries[i].Name, null,
            [new KiboEcoTask("skill", "主动技", Current: entries[i].Current, Target: 50, Completed: entries[i].Current >= 50)]));
    return new KiboAtlasSnapshot(KiboAtlasSnapshot.CurrentSchema, DateTimeOffset.Now, 50, list);
}

static Dictionary<int, string?> Names(params string[] names)
{
    var map = new Dictionary<int, string?>();
    for (var i = 0; i < names.Length; i++) map[i + 1] = names[i];
    return map;
}

sealed class FakeDriver : IKiboFarmDriver
{
    private readonly bool[] _filled = new bool[4];
    private int _editingSlot;
    private int _holdCalls;
    private int _returnCalls;
    public int FailOnHoldCall;
    public Action<int>? OnHold;
    public int FailOnReturnCall;
    public int SnapshotAfterRound;
    public string? ProgressPath;
    public KiboFarmProgress? MidProgress;
    public int StartChallenges;
    public int RoundsExitedNormal;
    public readonly List<(int TeamSlot, int Cell)> Taps = [];
    public Dictionary<int, string?> PageNames = [];
    /// <summary>按次出队的读名字结果（用于模拟第一次读错、重读后读对）。</summary>
    public Queue<Dictionary<int, string?>>? PageNameSequence;
    public int NameReadCalls;

    public int Page = 1;
    public int HoldCalls => _holdCalls;

    public Task EnsurePageAsync(KiboFarmPage page, CancellationToken token) => Task.CompletedTask;
    public Task WaitForPageAsync(KiboFarmPage page, CancellationToken token) => Task.CompletedTask;
    public Task<int?> ReadKiboPageNumberAsync(CancellationToken token) => Task.FromResult<int?>(Page);
    public Task TurnKiboPageAsync(bool next, CancellationToken token)
    {
        Page = Math.Clamp(Page + (next ? 1 : -1), 1, 20);
        return Task.CompletedTask;
    }
    public Task TapReplaceSlotAsync(int slot, CancellationToken token)
    {
        _editingSlot = slot;
        return Task.CompletedTask;
    }
    public Task<bool> TapCellAsync(int cell, CancellationToken token)
    {
        Taps.Add((_editingSlot, cell));
        _filled[_editingSlot] = true;
        return Task.FromResult(true);
    }
    public Task<string> SampleSlotIconAsync(int slot, CancellationToken token) => Task.FromResult("");
    public Task<bool> IsSlotEmptyAsync(int slot, CancellationToken token) => Task.FromResult(!_filled[slot]);
    public double SlotEmptyScore => 0.0;
    public Task TapStartChallengeAsync(CancellationToken token)
    {
        StartChallenges++;
        return Task.CompletedTask;
    }
    public Task DismissLevelIntroAsync(CancellationToken token) => Task.CompletedTask;
    public Task TapRestartAsync(CancellationToken token) => Task.CompletedTask;
    public Task ReturnFromLevelAsync(CancellationToken token)
    {
        _returnCalls++;
        if (FailOnReturnCall > 0 && _returnCalls == FailOnReturnCall)
            throw new InputUnavailableException("模拟退出关卡中断");
        return Task.CompletedTask;
    }
    public Task HoldForwardAsync(int milliseconds, CancellationToken token)
    {
        _holdCalls++;
        OnHold?.Invoke(_holdCalls);
        if (FailOnHoldCall > 0 && _holdCalls == FailOnHoldCall)
        {
            if (ProgressPath is not null) MidProgress = new KiboFarmProgressStore(ProgressPath).Load();
            throw new InputUnavailableException("模拟中断：持续移动未收到新定位，已自动松开W。");
        }
        return Task.CompletedTask;
    }
    public Task PressSkillAsync(CancellationToken token) => Task.CompletedTask;
    public Task PressTeamSlotAsync(int slot, CancellationToken token) => Task.CompletedTask;
    public Task EnsureShowNameEnabledAsync(CancellationToken token) => Task.CompletedTask;
    public Task<IReadOnlyDictionary<int, string?>> ReadVisibleRowNamesAsync(int targetCell, CancellationToken token)
    {
        NameReadCalls++;
        var map = PageNameSequence is { Count: > 0 } seq ? seq.Dequeue() : PageNames;
        return Task.FromResult<IReadOnlyDictionary<int, string?>>(map.ToDictionary(kv => kv.Key, kv => kv.Value));
    }
    public Task<KiboRoundExit> ExitRoundAsync(CancellationToken token)
    {
        RoundsExitedNormal++;
        return Task.FromResult(KiboRoundExit.Normal);
    }
}
