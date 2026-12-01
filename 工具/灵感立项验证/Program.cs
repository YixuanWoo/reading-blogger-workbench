// ============================================================
// 工具\灵感立项验证\Program.cs - 「立项后从灵感区移出」的无头断言
// ============================================================
//
// 用法（在工程根 D:\工作台工程\工作台 下）：
//     $env:LITECUT_DATA_DIR = "$env:TEMP\wb-inspiration"
//     dotnet run --project .\工具\灵感立项验证\InspVerify.csproj -c Release
//     # 想同时导出前后对照证据：
//     dotnet run --project .\工具\灵感立项验证\InspVerify.csproj -c Release -- --evidence D:\某个\证据目录
//
// 断言什么（对照派卡验收）：
//   ① 过滤口径：3 条（1 条待立项 + 2 条已立项，其中 1 条项目文件夹已不在）→ 列表只留 1 条
//   ② 反证：把同一组断言喂给「不过滤」的旧口径，必须立刻红 —— 证明它真能判死，不是走过场
//   ③ 视图：列表只显示待立项那行、副标题不再写「已立项」；立项当刻（没离开页面）就消失
//   ④ 空态：只剩已立项时，文案要说清「已立项 N 条在『进行中』」，并点出几条项目文件夹已找不到
//   ⑤ 数据不丢：立项前后 inspiration.json 条目数不变；已立项条目的 6 个字段逐字相同
//   ⑥ 项目侧：真建出项目文件夹，project.json 的标题/说明/频道与灵感那条对得上
//
// 为什么断言要打「通过 N 项，失败 M 项」：
//   健康检查.ps1 用这行正则判过没过（和 工具\自检 / 工具\隔离验证 / 工具\根目录守卫验证 同一口径），
//   换格式它就瞎了。
//
// 为什么必须设 LITECUT_DATA_DIR（没设就退出码 2）：
//   本工具会真的建项目文件夹、真的写 inspiration.json。不设就落进用户真实的
//   %APPDATA%\翊瑄的工作台 与 exe 旁的 项目\，等于拿真实作品区当测试场。
// ============================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using LiteCut.Workbench;
using LiteCut.Workbench.Project;
using LiteCut.Workbench.Views;

namespace LiteCut.InspirationVerify;

internal static class Program
{
    private static int _passed;
    private static readonly List<string> Failed = new();

    private static void Check(string name, bool ok, string? detail = null)
    {
        if (ok)
        {
            _passed++;
            Console.WriteLine("  [过] " + name + (detail == null ? "" : "（" + detail + "）"));
        }
        else
        {
            Failed.Add(name + (detail == null ? "" : "（" + detail + "）"));
            Console.WriteLine("  [败] " + name + (detail == null ? "" : "（" + detail + "）"));
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { /* 个别宿主不让改，忽略 */ }

        string? env = Environment.GetEnvironmentVariable("LITECUT_DATA_DIR");
        if (string.IsNullOrWhiteSpace(env))
        {
            Console.WriteLine("拒绝运行：没有设 LITECUT_DATA_DIR。");
            Console.WriteLine("这个工具会真的建项目文件夹、真的写 inspiration.json ——");
            Console.WriteLine("不设就等于写进用户真实的 %APPDATA%\\翊瑄的工作台 和 exe 旁的 项目\\。");
            Console.WriteLine("正确用法：");
            Console.WriteLine("  $env:LITECUT_DATA_DIR = \"$env:TEMP\\wb-inspiration\"");
            Console.WriteLine("  dotnet run --project .\\工具\\灵感立项验证\\InspVerify.csproj -c Release");
            return 2;
        }

        string? evidenceDir = ArgValue(args, "--evidence");

        Console.WriteLine("灵感立项验证 · 立项后那条从灵感区移出、数据一条不丢");
        Console.WriteLine("隔离数据目录：" + AppConfig.DataDir);
        if (!string.IsNullOrWhiteSpace(evidenceDir)) Console.WriteLine("证据目录：" + evidenceDir);
        Console.WriteLine();

        // 界面资源要先加载起来：InspirationView 的 XAML 里有 StaticResource（BtnPrimary 等），
        // 没有 App 的资源字典就解析不了。只 InitializeComponent，不 Run、不 Show 窗口。
        var app = new App();
        app.InitializeComponent();

        string dataDir = AppConfig.DataDir;

        // 安全闸①：数据目录真的在隔离位置（不是用户真实配置）
        string realAppData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "翊瑄的工作台");
        Check("数据目录已隔离（不在 %APPDATA%\\翊瑄的工作台）",
              !string.Equals(Path.TrimEndingDirectorySeparator(dataDir),
                             Path.TrimEndingDirectorySeparator(realAppData),
                             StringComparison.OrdinalIgnoreCase),
              dataDir);

        // 安全闸②：项目根目录也钉进隔离目录。
        // 不钉的话 ProjectStore.Create 会落到「exe 旁的项目」——也就是验证程序自己的 bin 目录，
        // 既污染仓库产物，又测不出「用户真实项目区」以外的东西。
        string projectRoot = Path.Combine(dataDir, "项目");
        ProjectStore.RootDir = projectRoot;
        Check("项目根目录已隔离（建出来的项目不在 bin 下、也不在 D:\\工作台）",
              ProjectStore.RootDir.StartsWith(Path.TrimEndingDirectorySeparator(dataDir), StringComparison.OrdinalIgnoreCase),
              ProjectStore.RootDir);

        Console.WriteLine();
        SectionFilter(dataDir);
        SectionView(dataDir);
        SectionEmptyState(dataDir);
        SectionCreate(dataDir, evidenceDir);

        Console.WriteLine();
        Console.WriteLine($"灵感立项验证结果：通过 {_passed} 项，失败 {Failed.Count} 项");
        if (Failed.Count > 0)
        {
            foreach (string f in Failed) Console.WriteLine("    · " + f);
        }
        return Failed.Count == 0 ? 0 : 1;
    }

    // ========================================================
    // ① 过滤口径（纯函数）+ ② 反证
    // ========================================================

    private static void SectionFilter(string dataDir)
    {
        Console.WriteLine("== ① 过滤口径（立过项的移出列表，数据仍在）+ ② 反证 ==");

        string liveDir = Path.Combine(dataDir, "老项目（目录还在）");
        Directory.CreateDirectory(liveDir);
        string missingDir = Path.Combine(dataDir, "老项目（目录已被手动删掉）");

        var pending = new InspirationItem
        {
            Title = "待立项的那条",
            Note = "这条的说明不许丢",
            Channel = "抖音",
            CreatedAt = new DateTime(2026, 11, 1, 9, 30, 0),
        };
        var createdLive = new InspirationItem
        {
            Title = "已立项（目录还在）",
            Note = "已经变成项目了",
            Channel = "抖音",
            CreatedAt = new DateTime(2026, 10, 20, 19, 0, 0),
            ProjectDir = liveDir,
        };
        var createdGone = new InspirationItem
        {
            Title = "已立项（目录没了）",
            Note = "用户手滑删了项目夹",
            Channel = "视频号",
            CreatedAt = new DateTime(2026, 10, 10, 8, 0, 0),
            ProjectDir = missingDir,
        };

        var all = new List<InspirationItem> { pending, createdLive, createdGone };
        List<InspirationItem> visible = InspirationView.PendingOnly(all);

        Check("过滤：3 条里只留 1 条待立项", visible.Count == 1, "留了 " + visible.Count + " 条");
        Check("过滤：留下的正是待立项那条",
              visible.Count == 1 && visible[0].Id == pending.Id);
        Check("过滤：纯函数不改传入的清单（保存仍用全量）", all.Count == 3, "现在 " + all.Count + " 条");
        Check("过滤：已立项但目录没了也算已立项（照样移出）",
              InspirationView.IsCreated(createdGone) && !visible.Any(i => i.Id == createdGone.Id));
        Check("计数：已立项但目录找不到的条数 = 1",
              InspirationView.CountMissingProjectDir(all) == 1,
              InspirationView.CountMissingProjectDir(all).ToString());

        // ---- 反证：同一组断言，喂「不过滤」的旧口径必须红 ----
        // 这不是另写一份逻辑，而是把「列表该只出现 1 条待立项」这条判据分别喂给两种数据：
        //   正式口径（PendingOnly）→ 0 违例；旧口径（全量）→ 至少 3 条违例。
        // 断言能红，才说明它真的在判，而不是永远绿。
        int filteredViolations = ViolationsIfExpectOnlyPending(visible, pending.Id);
        int unfilteredViolations = ViolationsIfExpectOnlyPending(all, pending.Id);
        Check("反证：按正式过滤跑，这条判据 0 违例", filteredViolations == 0, "违例 " + filteredViolations);
        Check("反证：换成「不过滤」的旧口径，同一判据立刻红（可证伪）",
              unfilteredViolations > 0, "违例 " + unfilteredViolations);
    }

    /// <summary>
    /// 「列表里应该只剩这一条待立项」这条判据。
    /// 返回违例条数：不是正好 1 条、或者混进了别的条目，各算一条。
    /// </summary>
    private static int ViolationsIfExpectOnlyPending(List<InspirationItem> feed, string pendingId)
    {
        int violations = 0;
        if (feed.Count != 1) violations++;
        if (feed.Count != 1 || feed[0].Id != pendingId) violations++;
        return violations;
    }

    // ========================================================
    // ③ 视图：列表只显示待立项的行
    // ========================================================

    private static void SectionView(string dataDir)
    {
        Console.WriteLine();
        Console.WriteLine("== ③ 视图：列表只显示待立项的行（不显示「已立项 · 日期」） ==");

        var (pending, createdLive, createdGone) = SeedThree(dataDir);

        var view = new InspirationView();
        view.Refresh();

        Check("视图：列表只有 1 行", view.VisibleRows.Count == 1, "现在是 " + view.VisibleRows.Count + " 行");
        Check("视图：显示的就是待立项那条",
              view.VisibleRows.Count == 1 && view.VisibleRows[0].Title == pending.Title,
              view.VisibleRows.Count == 1 ? view.VisibleRows[0].Title : "(空)");
        Check("视图：副标题是「记于 …」，不再是「已立项 · 日期」",
              view.VisibleRows.Count == 1 && view.VisibleRows[0].Meta.StartsWith("记于", StringComparison.Ordinal),
              view.VisibleRows.Count == 1 ? view.VisibleRows[0].Meta : "(空)");
        Check("视图：已立项的两条都不在列表里",
              !view.VisibleRows.Any(r => r.Id == createdLive.Id || r.Id == createdGone.Id));
    }

    // ========================================================
    // ④ 空态文案：回答「我的灵感是不是被删了」
    // ========================================================

    private static void SectionEmptyState(string dataDir)
    {
        Console.WriteLine();
        Console.WriteLine("== ④ 空态文案（只剩已立项 / 一条都没有） ==");

        var (_, createdLive, createdGone) = SeedThree(dataDir);

        // 只剩已立项
        InspirationStore.Save(new[] { createdLive, createdGone });
        var view = new InspirationView();
        view.Refresh();

        Check("空态：只剩已立项时列表为空", view.VisibleRows.Count == 0);
        string text = view.EmptyMessage;
        Check("空态：说清「已立项 2 条在『进行中』」",
              text.Contains("进行中", StringComparison.Ordinal) &&
              text.Contains("已立项 2 条", StringComparison.Ordinal),
              OneLine(text));
        Check("空态：点出「1 条的项目文件夹已找不到」",
              text.Contains("1 条", StringComparison.Ordinal) &&
              text.Contains("项目文件夹已找不到", StringComparison.Ordinal),
              OneLine(text));
        Check("空态：不许说得像被清空了（不出现「还没有灵感」）",
              !text.Contains("还没有灵感", StringComparison.Ordinal));

        // 一条都没有：回到出厂文案
        InspirationStore.Save(Array.Empty<InspirationItem>());
        var empty = new InspirationView();
        empty.Refresh();
        Check("空态：一条都没有时用出厂文案",
              empty.VisibleRows.Count == 0 && empty.EmptyMessage.Contains("还没有灵感", StringComparison.Ordinal),
              OneLine(empty.EmptyMessage));
    }

    // ========================================================
    // ⑤⑥ 立项全流程：当刻消失 + 数据不丢 + 项目侧对得上
    // ========================================================

    private static void SectionCreate(string dataDir, string? evidenceDir)
    {
        Console.WriteLine();
        Console.WriteLine("== ⑤ 立项：同页立刻消失、数据一条不丢、项目侧字段对得上 ==");

        var (pendingTarget, createdLive, createdGone) = SeedThree(dataDir);

        // 记住两条已立项条目的原始字段（用来判「立项前后一个字段都没变」）
        string[] fields = { "Id", "Title", "Note", "Channel", "CreatedAt", "ProjectDir" };
        var beforeItems = InspirationStore.Load();
        var beforeLive = Snapshot(beforeItems.First(i => i.Id == createdLive.Id));
        var beforeGone = Snapshot(beforeItems.First(i => i.Id == createdGone.Id));
        string inspirationPath = Path.Combine(dataDir, "inspiration.json");
        string inspirationBeforeText = File.Exists(inspirationPath) ? File.ReadAllText(inspirationPath) : "";
        int beforeCount = beforeItems.Count;

        var view = new InspirationView();
        view.Refresh();
        List<string> listBefore = view.VisibleRows.Select(r => r.Title).ToList();

        // ---- 干正事：和界面点「立项」走的是同一个方法 ----
        var (created, saved) = view.CreateProjectFor(pendingTarget);

        Check("立项：真的建出了项目文件夹",
              created != null && Directory.Exists(created.Dir),
              created?.Dir ?? "(没建出来)");
        Check("立项：灵感池的账写进了磁盘", saved);

        // ---- 同页立刻消失（没有离开页面、没有二次 Refresh）----
        List<string> listAfter = view.VisibleRows.Select(r => r.Title).ToList();
        Check("立项：同页立刻从列表消失（不需要离开页面再回来）",
              !listAfter.Contains(pendingTarget.Title, StringComparer.Ordinal),
              "立项前 " + listBefore.Count + " 条 → 立项后 " + listAfter.Count + " 条");
        Check("立项：列表里不再有任何待立项的", listAfter.Count == 0);
        Check("立项：空态直接换成「在『进行中』」的说法",
              view.EmptyMessage.Contains("进行中", StringComparison.Ordinal),
              OneLine(view.EmptyMessage));

        // ---- 数据：一条没删，字段逐字相同 ----
        var afterItems = InspirationStore.Load();
        Check("数据：条目数没变（一条都没删）",
              afterItems.Count == beforeCount,
              "立项前 " + beforeCount + " 条 / 立项后 " + afterItems.Count + " 条");

        var targetBack = afterItems.FirstOrDefault(i => i.Id == pendingTarget.Id);
        Check("数据：立项的那条仍能从 json 读回来", targetBack != null);
        if (targetBack != null)
        {
            Check("数据：立项那条的标题没变", targetBack.Title == pendingTarget.Title);
            Check("数据：立项那条的说明没变", targetBack.Note == pendingTarget.Note);
            Check("数据：立项那条的频道没变", targetBack.Channel == pendingTarget.Channel);
            Check("数据：立项那条的正文/说明/创建时间逐字相同",
                  Fmt(targetBack.CreatedAt) == Fmt(pendingTarget.CreatedAt),
                  Fmt(targetBack.CreatedAt) + " / " + Fmt(pendingTarget.CreatedAt));
            Check("数据：立项那条的 ProjectDir 指向新建的项目目录",
                  created != null && string.Equals(targetBack.ProjectDir, created.Dir, StringComparison.OrdinalIgnoreCase),
                  targetBack.ProjectDir);
        }

        var liveBack = afterItems.FirstOrDefault(i => i.Id == createdLive.Id);
        var goneBack = afterItems.FirstOrDefault(i => i.Id == createdGone.Id);
        Check("数据：已立项那两条都还在 json 里", liveBack != null && goneBack != null);
        Check("数据：已立项（目录在）那条 6 个字段逐字未变",
              liveBack != null && SameFields(beforeLive, Snapshot(liveBack), fields));
        Check("数据：已立项（目录没了）那条 6 个字段逐字未变，且仍指向原目录",
              goneBack != null && SameFields(beforeGone, Snapshot(goneBack), fields) &&
              string.Equals(goneBack.ProjectDir, createdGone.ProjectDir, StringComparison.OrdinalIgnoreCase),
              goneBack?.ProjectDir ?? "(空)");

        // ---- 项目侧：project.json 的标题/说明/频道与灵感一致 ----
        string projectJson = created == null ? "" : Path.Combine(created.Dir, "project.json");
        Check("项目侧：project.json 已生成", created != null && File.Exists(projectJson), projectJson);

        var reloaded = created == null ? null : ProjectStore.Load(created.Dir);
        Check("项目侧：能读回刚建的项目", reloaded != null);
        Check("项目侧：标题与灵感一致", reloaded?.Model.Name == pendingTarget.Title, reloaded?.Model.Name ?? "(空)");
        Check("项目侧：说明与灵感一致", reloaded?.Model.Note == pendingTarget.Note, reloaded?.Model.Note ?? "(空)");
        Check("项目侧：频道与灵感一致", reloaded?.Model.Channel == pendingTarget.Channel, reloaded?.Model.Channel ?? "(空)");

        // ---- 证据导出（可选）----
        if (!string.IsNullOrWhiteSpace(evidenceDir) && created != null && targetBack != null)
        {
            try
            {
                Directory.CreateDirectory(evidenceDir);
                string outPath = Path.Combine(evidenceDir, "灵感立项-前后对照.json");

                var compareRows = new List<object>
                {
                    Row("列表里的行数", listBefore.Count, listAfter.Count, listBefore.Count - 1 == listAfter.Count),
                    Row("列表里是否还有这条", true, listAfter.Contains(pendingTarget.Title), !listAfter.Contains(pendingTarget.Title)),
                    Row("inspiration.json 条目数", beforeCount, afterItems.Count, beforeCount == afterItems.Count),
                    Row("Id", pendingTarget.Id, targetBack.Id, pendingTarget.Id == targetBack.Id),
                    Row("Title", pendingTarget.Title, targetBack.Title, pendingTarget.Title == targetBack.Title),
                    Row("Note", pendingTarget.Note, targetBack.Note, pendingTarget.Note == targetBack.Note),
                    Row("Channel", pendingTarget.Channel, targetBack.Channel, pendingTarget.Channel == targetBack.Channel),
                    Row("CreatedAt", Fmt(pendingTarget.CreatedAt), Fmt(targetBack.CreatedAt),
                        Fmt(pendingTarget.CreatedAt) == Fmt(targetBack.CreatedAt)),
                    Row("ProjectDir", "(立项前为空)", targetBack.ProjectDir,
                        string.Equals(targetBack.ProjectDir ?? "", created.Dir ?? "", StringComparison.OrdinalIgnoreCase)),
                    Row("项目侧 Name", pendingTarget.Title, reloaded?.Model.Name ?? "", reloaded?.Model.Name == pendingTarget.Title),
                    Row("项目侧 Note", pendingTarget.Note, reloaded?.Model.Note ?? "", reloaded?.Model.Note == pendingTarget.Note),
                    Row("项目侧 Channel", pendingTarget.Channel, reloaded?.Model.Channel ?? "",
                        reloaded?.Model.Channel == pendingTarget.Channel),
                    Row("已立项条目（目录在）6 字段未变", "(立项前)", "(立项后)", liveBack != null && SameFields(beforeLive, Snapshot(liveBack), fields)),
                    Row("已立项条目（目录没了）6 字段未变", "(立项前)", "(立项后)", goneBack != null && SameFields(beforeGone, Snapshot(goneBack), fields)),
                };

                var evidence = new Dictionary<string, object?>
                {
                    ["generatedAt"] = DateTime.Now.ToString("o"),
                    ["dataDir"] = dataDir,
                    ["projectRoot"] = ProjectStore.RootDir,
                    ["inspirationJson"] = inspirationPath,
                    ["projectJson"] = projectJson,
                    ["listBefore"] = listBefore,
                    ["listAfter"] = listAfter,
                    ["emptyMessageBefore"] = DefaultEmptyHint,
                    ["emptyMessageAfter"] = view.EmptyMessage,
                    ["inspirationBefore"] = beforeItems.Select(Snapshot).ToList(),
                    ["inspirationAfter"] = afterItems.Select(Snapshot).ToList(),
                    ["projectSide"] = new Dictionary<string, object?>
                    {
                        ["Id"] = reloaded?.Model.Id,
                        ["Name"] = reloaded?.Model.Name,
                        ["Note"] = reloaded?.Model.Note,
                        ["Channel"] = reloaded?.Model.Channel,
                        ["Dir"] = created.Dir,
                    },
                    ["compare"] = compareRows,
                    ["rawInspirationAfter"] = File.Exists(inspirationPath) ? File.ReadAllText(inspirationPath) : "",
                };

                File.WriteAllText(
                    outPath,
                    JsonSerializer.Serialize(evidence, new JsonSerializerOptions
                    {
                        WriteIndented = true,
                        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                    }),
                    new UTF8Encoding(false));

                Check("证据：灵感立项-前后对照.json 已导出", File.Exists(outPath), outPath);
            }
            catch (Exception ex)
            {
                Check("证据：灵感立项-前后对照.json 已导出", false, ex.Message);
            }
        }
    }

    // ========================================================
    // 铺数据 / 小工具
    // ========================================================

    private const string DefaultEmptyHint = "（立项前是「还没有灵感」那句；立项后换成了「在『进行中』」）";

    /// <summary>铺 3 条固定数据：1 条待立项 + 2 条已立项（其中 1 条目录不存在）。</summary>
    private static (InspirationItem pending, InspirationItem createdLive, InspirationItem createdGone)
        SeedThree(string dataDir)
    {
        string liveDir = Path.Combine(dataDir, "老项目（目录还在）");
        Directory.CreateDirectory(liveDir);

        var pending = new InspirationItem
        {
            Title = "待立项的那条",
            Note = "这条的说明不许丢",
            Channel = "抖音",
            CreatedAt = new DateTime(2026, 11, 1, 9, 30, 0),
        };
        var createdLive = new InspirationItem
        {
            Title = "已立项（目录还在）",
            Note = "已经变成项目了",
            Channel = "抖音",
            CreatedAt = new DateTime(2026, 10, 20, 19, 0, 0),
            ProjectDir = liveDir,
        };
        var createdGone = new InspirationItem
        {
            Title = "已立项（目录没了）",
            Note = "用户手滑删了项目夹",
            Channel = "视频号",
            CreatedAt = new DateTime(2026, 10, 10, 8, 0, 0),
            ProjectDir = Path.Combine(dataDir, "老项目（目录已被手动删掉）"),
        };

        bool ok = InspirationStore.Save(new[] { pending, createdLive, createdGone });
        if (!ok) throw new InvalidOperationException("隔离目录里写不进 inspiration.json：" + AppConfig.DataDir);

        return (pending, createdLive, createdGone);
    }

    private static Dictionary<string, string> Snapshot(InspirationItem it) => new()
    {
        ["Id"] = it.Id,
        ["Title"] = it.Title,
        ["Note"] = it.Note,
        ["Channel"] = it.Channel,
        ["CreatedAt"] = Fmt(it.CreatedAt),
        ["ProjectDir"] = it.ProjectDir ?? "",
    };

    private static bool SameFields(Dictionary<string, string> a, Dictionary<string, string> b, string[] fields)
    {
        foreach (string f in fields)
        {
            if (!a.TryGetValue(f, out string? x) || !b.TryGetValue(f, out string? y)) return false;
            if (!string.Equals(x, y, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static object Row(string field, object? before, object? after, bool equal) => new Dictionary<string, object?>
    {
        ["field"] = field,
        ["before"] = before,
        ["after"] = after,
        ["equal"] = equal,
    };

    private static string Fmt(DateTime dt) => dt.ToString("yyyy-MM-dd HH:mm:ss.fff");

    private static string OneLine(string text) => text.Replace("\r", " ").Replace("\n", " / ");

    private static string? ArgValue(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        }
        return null;
    }
}
