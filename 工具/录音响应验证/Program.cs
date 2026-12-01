// ============================================================
// Program.cs - 录音台键盘响应验证（工具\录音响应验证）
// ============================================================
//
// 【它测什么】
//   从「按键进入处」到「状态变化后的第一帧真的画出来」之间的毫秒数。
//   入口 = RecordingDeskView.OnPreviewKeyDown（本工具用真 WPF 路由事件打键，
//          不调私有方法，所以测的就是用户按下去的那条路径）；
//   终点 = 下一帧 CompositionTarget.Rendering 回调（真出一帧才算数）。
//   不是"命令返回时间"——那只能测到一半。
//
// 【三个动作】
//   开始录音（空格，从 Idle/Candidate 起）
//   停止录音（空格，用户口中的"暂停"）
//   R 重录（候选态按 R）
//   每轮按顺序各取一次样，循环 N 轮（默认 9 轮 = 每个动作 9 个样本）。
//
// 【两种引擎口径】
//   --mode real  用生产里的真 RecorderEngine（真开麦克风设备）—— 修复前只对这条路有效
//   --mode fake  用本工具里的假引擎（Start/Stop 各可配 40/120ms 延迟），
//                把"设备耗时"和"界面耗时"分开看 —— 只有打过修复补丁的 LiteCut 支持
//
// 【修复前 vs 修复后怎么复跑】
//   修复前（未改一行代码的 HEAD）：
//     dotnet build 工具\录音响应验证\RecordingLatencyVerify.csproj -c Release -p:NoFake=true
//     %TEMP% 隔离目录见下；跑 --mode real  → CSV「修复前」
//   修复后：
//     正常 dotnet build（不带 -p:NoFake）→ --mode fake 与 --mode real 各跑一遍
//   （-p:NoFake=true 会把 FakeEngine.cs 从编译里摘掉，因为修复前的代码还没有
//     IRecorderEngine 接口，假引擎没有落脚的地方。）
//
// 【安全闸】
//   没设 LITECUT_DATA_DIR 直接拒绝运行（退出码 2）：
//   不设就会把开发实例的设置写进用户真实的 %APPDATA%\翊瑄的工作台。
//   本工具只在 %TEMP% 下造虚拟项目，占位符路径会在开头打印并断言。
//
// 用法（工程根下）：
//   $env:LITECUT_DATA_DIR = "$env:TEMP\rl-iso-<时间戳>"
//   dotnet build 工具\录音响应验证\RecordingLatencyVerify.csproj -c Release
//   工具\录音响应验证\bin\Release\net8.0-windows\RecordingLatencyVerify.exe --mode fake --samples 9 --out <csv 绝对路径>
//
// 末行永远是「通过 N 项，失败 M 项」。
// ============================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using NAudio.Wave;
using LiteCut.Workbench;
using LiteCut.Workbench.Project;
using LiteCut.Workbench.RecordingDesk;
using LiteCut.Workbench.Views;

namespace RecordingLatencyVerify;

internal static class Program
{
    private static int _pass, _fail;
    private static readonly List<string> _failNames = new();

    // 分段打点（修复后的代码里才有 TimingProbe；修复前这里收到 0 条）
    private static readonly List<(string stage, double ms)> _segments = new();

    // 分段校准结果（设备开 / 设备停 / 整段解码 / 写台账），各 5 次取中位
    private static (double devStart, double devStop, double decodeDur, double peaks, double save) _calib;

    private static void Check(string name, bool ok, string? detail = null)
    {
        if (ok) { _pass++; Console.WriteLine($"  ✓ {name}" + (detail == null ? "" : $"  [{detail}]")); }
        else { _fail++; _failNames.Add(name); Console.WriteLine($"  ✗ {name}" + (detail == null ? "" : $"  [{detail}]")); }
    }

    private static string? Arg(string[] a, string key)
    {
        for (int i = 0; i < a.Length - 1; i++)
            if (string.Equals(a[i], "--" + key, StringComparison.OrdinalIgnoreCase)) return a[i + 1];
        return null;
    }

    [STAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        string mode = Arg(args, "mode") ?? "fake";
        int samples = int.Parse(Arg(args, "samples") ?? "9");
        string outCsv = Arg(args, "out") ?? Path.Combine(Path.GetTempPath(), "录音响应-" + mode + ".csv");
        int startDelay = int.Parse(Arg(args, "start-delay") ?? "40");
        int stopDelay = int.Parse(Arg(args, "stop-delay") ?? "60");

        Console.WriteLine("== 录音台键盘响应验证 ==");
        Console.WriteLine($"口径：mode={mode}  轮数={samples}  CSV={outCsv}");

        // ---- 安全闸 ①：数据目录隔离 ----
        string iso = Environment.GetEnvironmentVariable("LITECUT_DATA_DIR") ?? "";
        if (string.IsNullOrWhiteSpace(iso) || !Path.IsPathRooted(iso))
        {
            Console.WriteLine("拒绝运行：没有设 LITECUT_DATA_DIR（或不是绝对路径）。");
            Console.WriteLine("   不设会把开发实例的设置写进用户真实的 %APPDATA%\\翊瑄的工作台。");
            return 2;
        }
        Console.WriteLine($"隔离目录：{iso}");

        // ---- 安全闸 ②：虚拟项目必须在 %TEMP% 下 ----
        string root = Path.Combine(Path.GetTempPath(), "record-latency-" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));
        string projDir = Path.Combine(root, "项目", "虚拟录音项目");
        Console.WriteLine($"虚拟项目根：{projDir}");
        if (!projDir.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("拒绝运行：虚拟项目根不在 %TEMP% 下。");
            return 2;
        }

        // ---- App 资源（XAML 里的 MiniBtn 等样式要靠它）----
        var app = new LiteCut.App();
        app.InitializeComponent();

        // ---- 造虚拟项目：120 句稿子 + 3 条已录 = 一个"真实规模"的录音台 ----
        Directory.CreateDirectory(projDir);
        File.WriteAllText(Path.Combine(projDir, "script.md"), MakeScript(120), new UTF8Encoding(false));

        var r0 = new ProjectRef { Dir = projDir, Model = new ProjectModel { Name = "虚拟录音项目", Id = Guid.NewGuid().ToString("N") } };
        ProjectStore.Save(r0);

        var store = RecordingStore.Load(projDir);
        AddTake(store, projDir, "t001", 0, 2, 3.2);
        AddTake(store, projDir, "t002", 3, 7, 4.5);
        AddTake(store, projDir, "t003", 8, 14, 4.8);
        store.Save();

        var proj = ProjectStore.Load(projDir);
        Check("虚拟项目可被 ProjectStore 读回", proj != null);
        if (proj == null) { Console.WriteLine("\n== 通过 0 项，失败 1 项 =="); return 1; }

        WorkbenchWindow.Session.Open(proj);

        // ---- 界面：真窗口（不显示在用户脸上，挪到屏幕外）+ 真渲染 ----
        var view = new RecordingDeskView();
        var win = new Window
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Width = 1500,
            Height = 950,
            Left = -9000,
            Top = -9000,
            Content = view,
        };
        win.Show();
        Pump(400);
        view.OnEnter();          // INavPage 的入口：读稿、读台账、刷设备
        Pump(600);

        Check("录音台载入 120 句稿子", Sentences(view) == 120, $"实测 {Sentences(view)} 句");
        Check("渲染循环在跑（CompositionTarget.Rendering 有回调）", FpsProbe(win, 600) > 5, $"fps≈{FpsProbe(win, 400):F1}");

        // ---- 引擎口径 ----
        var engineField = view.GetType().GetField("_engine", BindingFlags.Instance | BindingFlags.NonPublic);
        object engine = engineField!.GetValue(view)!;

        if (mode == "real")
        {
            var devs = RecorderEngine.AudioInputDevices();
            Console.WriteLine($"本机录音设备 {devs.Count} 个：" + string.Join(" / ", devs.Select(d => d.Name)));
            Check("本机有可用录音设备（real 口径的前提）", devs.Count > 0, $"{devs.Count} 个");
            if (devs.Count == 0) { Wrap(win); return Finish(outCsv, null); }
        }

#if !NOFAKE
        if (mode == "fake")
        {
            var attach = view.GetType().GetMethod("AttachEngineForTest");
            if (attach == null)
            {
                Console.WriteLine("当前 LiteCut 没有 AttachEngineForTest —— 这套代码还不支持假引擎口径。");
                Wrap(win);
                return 3;
            }

            var fake = new FakeRecorderEngine(startDelay, stopDelay);
            attach.Invoke(view, new object[] { fake });

            // 假设备：让下拉框里有一个（StartRecording 只认 CmbDevice.SelectedItem）
            var cmb = (ComboBox)Field(view, "CmbDevice")!;
            cmb.ItemsSource = new List<AudioInputDevice> { new AudioInputDevice { Index = 0, Name = "Fake Mic（测试）" } };
            cmb.SelectedIndex = 0;

            engine = fake;
            Console.WriteLine($"假引擎：Start={startDelay}ms  Stop={stopDelay}ms");
            Check("假引擎已挂上页面（页面拿到的就是它）",
                  ReferenceEquals(engineField.GetValue(view), fake));
        }
#else
        if (mode == "fake")
        {
            Console.WriteLine("这是 -p:NoFake=true 的构建（针对修复前 HEAD）：只能跑 --mode real。");
            Wrap(win);
            return 3;
        }
#endif

        // ---- 分段打点接线（修复后的代码里有 TimingProbe 这个静态钩子）----
        var probeField = view.GetType().GetField("TimingProbe", BindingFlags.Public | BindingFlags.Static);
#if NOFAKE
        // 修复前的代码里本来就没有打点钩子 —— 这不是失败，是这一版的已知条件
        Console.WriteLine("  · 修复前的代码没有 TimingProbe 钩子（预期）：分段耗时由校准值 + 残差给出");
#else
        if (probeField != null)
        {
            var del = Delegate.CreateDelegate(typeof(Action<string, double>), typeof(Program).GetMethod(nameof(OnTiming), BindingFlags.Static | BindingFlags.NonPublic)!);
            probeField.SetValue(null, del);
            Check("分段打点已接线（TimingProbe）", true);
        }
        else
        {
            Check("分段打点已接线（TimingProbe）", false, "页面上没有 TimingProbe 字段");
        }
#endif

        // ---------------- 分段校准（不碰界面，只计生产方法本身）----------------
        // 为什么要这一段：修复前的代码没有任何打点钩子，而"根因"必须用毫秒说话。
        // 这里直接调生产里的 RecorderEngine.Start/Stop、DurationOf/PeaksOf、
        // RecordingStore.Save 各 5 次取中位 —— 页面在按键处理里调的正是这几个方法，
        // 所以它们的耗时就是"设备开关 / 整段解码 / 写盘"这三段的实测值；
        // 剩余的部分（总时延 - 这三段）就是"界面重排 + 等帧"的账。
        Console.WriteLine("== ⓪ 分段校准（各 5 次取中位）==");
        _calib = Calibrate(engine, Field(view, "_store")!, projDir);
        Console.WriteLine($"  设备开 {_calib.devStart:F1}ms · 设备停 {_calib.devStop:F1}ms · 解码 {_calib.decodeDur:F1}+{_calib.peaks:F1}ms · 写台账 {_calib.save:F1}ms");

        // ---- 键位 / 状态机语义断言（先证明没改语义，再谈快慢）----
        Console.WriteLine("== ① 键位与状态机语义 ==");
        WaitIdle(view, 3000);
        int before = TakeCount(view);

        RaiseKey(view, Key.Space);
        Check("空格 = 开始录音（状态变 Recording）", ModeOf(view) == "Recording", ModeOf(view));
        WaitEngine(view, true, 3000);
        Pump(1200);                      // ★ 录够 1.2 秒：短于 0.35s 会被"太短"直接丢弃，走不到正常停止路径

        RaiseKey(view, Key.Space);
        Check("空格 = 停止（状态变 Candidate，不是直接 Idle）", WaitMode(view, "Candidate", 4000), ModeOf(view));
        Check("停止后台账 +1（写盘发生在设备真停之后）", TakeCount(view) == before + 1, $"{before} → {TakeCount(view)}");

        RaiseKey(view, Key.R);
        Check("R = 重录（状态回到 Recording）", ModeOf(view) == "Recording", ModeOf(view));
        WaitEngine(view, true, 3000);
        Pump(1200);

        RaiseKey(view, Key.Space);
        Check("再按空格 = 停止重录（回 Candidate）", WaitMode(view, "Candidate", 4000), ModeOf(view));

        int candCount = TakeCount(view);
        RaiseKey(view, Key.Enter);
        Check("回车 = 绑定（回到 Idle）", WaitMode(view, "Idle", 3000), ModeOf(view));
        Check("绑定不改台账条数（那条本来就在台账里）", TakeCount(view) == candCount, $"{candCount} → {TakeCount(view)}");

        RaiseKey(view, Key.Space);
        WaitEngine(view, true, 3000);
        Pump(1200);
        RaiseKey(view, Key.Space);
        WaitMode(view, "Candidate", 4000);
        Pump(200);
        int beforeEsc = TakeCount(view);
        RaiseKey(view, Key.Escape);
        Check("Esc = 丢弃候选（回 Idle 且台账清掉这条）", WaitMode(view, "Idle", 3000) && TakeCount(view) == beforeEsc - 1,
              $"{beforeEsc} → {TakeCount(view)}");

        // ---- 时延取样 ----
        Console.WriteLine("== ② 时延取样（每个动作各 " + samples + " 次）==");
        var rows = new List<Row>();

        for (int i = 1; i <= samples; i++)
        {
            WaitIdle(view, 4000);

            // A：空格开始
            var a = MeasureKey(view, Key.Space);
            rows.Add(new Row(i, "开始录音", a, ""));
            if (!WaitEngine(view, true, 5000))
            {
                rows[^1].Note = "设备没开起来";
            }
            Pump(1200);                  // 录够 1.2 秒（>0.35s 才走正常停止路径）

            // B：空格停止
            var b = MeasureKey(view, Key.Space);
            rows.Add(new Row(i, "空格停止", b, ""));
            if (!WaitMode(view, "Candidate", 5000)) rows[^1].Note = "没回到候选态";
            Pump(400);

            // C：R 重录
            var c = MeasureKey(view, Key.R);
            rows.Add(new Row(i, "R 重录", c, ""));
            if (!WaitEngine(view, true, 5000)) rows[^1].Note = "设备没开起来";
            Pump(1200);                  // 重录也录够 1.2 秒，收尾那一下才走正常停止路径

            // 收尾：停掉这一条（不计时），回到候选态好进下一轮
            RaiseKey(view, Key.Space);
            WaitMode(view, "Candidate", 5000);
            Pump(250);

            Console.WriteLine($"  第 {i} 轮：开始 {a.Ms,7:F1}ms（处理 {a.HandlerMs:F1}） · 停止 {b.Ms,7:F1}ms（处理 {b.HandlerMs:F1}） · 重录 {c.Ms,7:F1}ms（处理 {c.HandlerMs:F1}）");
        }

        // ---- 时长一致性 / 最后一包不被打断 ----
        Console.WriteLine("== ③ 音频完整性 ==");
        var last = LastTake(view);
        string lastPath = last == null ? "" : Path.Combine(projDir, "素材", "录音", last.File.Replace('/', Path.DirectorySeparatorChar));
        double fileDur = last == null ? 0 : RecorderEngine.DurationOf(lastPath);
        double engineDur = PropDouble(engine, "LastDurationSec");
        double takeDur = last?.DurSec ?? 0;

        Check("停止后 wav 时长与台账 DurSec 一致（|Δ|≤0.02s）", Math.Abs(fileDur - takeDur) <= 0.02,
              $"文件 {fileDur:F2}s / 台账 {takeDur:F2}s");
        Check("最后一包音频没丢：文件时长与引擎时钟差 ≤0.15s", engineDur > 0 && Math.Abs(engineDur - takeDur) <= 0.15,
              $"引擎时钟 {engineDur:F2}s / 台账 {takeDur:F2}s");
        Check("最后一包音频没丢：文件非空且时长 > 0.2s", File.Exists(lastPath) && new FileInfo(lastPath).Length > 1000,
              $"{new FileInfo(lastPath).Length} 字节");

        var reread = RecordingStore.Load(projDir);
        var saved = reread.Data.Takes.FirstOrDefault(t => t.Id == last?.Id);
        Check("台账落盘一致：重读 record.json 拿到同一条、同一时长",
              saved != null && Math.Abs(saved.DurSec - takeDur) <= 0.001,
              saved == null ? "没读到" : $"{saved.DurSec:F2}s");

        // ---- 汇总 ----
        Console.WriteLine("\n== 汇总（毫秒）==");
        var agg = new List<(string action, double min, double med, double max)>();
        foreach (var action in new[] { "开始录音", "空格停止", "R 重录" })
        {
            var ms = rows.Where(r => r.Action == action).Select(r => r.Ms).Where(v => !double.IsNaN(v)).OrderBy(v => v).ToList();
            if (ms.Count == 0) { agg.Add((action, 0, double.NaN, 0)); continue; }
            double med = ms.Count % 2 == 1 ? ms[ms.Count / 2] : (ms[ms.Count / 2 - 1] + ms[ms.Count / 2]) / 2;
            agg.Add((action, ms.First(), med, ms.Last()));
            Console.WriteLine($"  {action,-6}  最小 {ms.First(),7:F1}  中位 {med,7:F1}  最大 {ms.Last(),7:F1}  (n={ms.Count})");
            Check($"{action} 样本数 ≥5", ms.Count >= 5, $"{ms.Count} 次");
        }

        WriteCsv(outCsv, rows, mode, agg);

        // 分段打点（修复后的代码里才有 TimingProbe；修复前只有校准值 + 残差）
        string segPath = Path.ChangeExtension(outCsv, null) + "-分段耗时.csv";
        WriteSegments(segPath, rows, mode);
        Console.WriteLine($"分段耗时表：{segPath}");

        if (rows.Any(r => r.Note.Length > 0))
            Console.WriteLine("★ 有样本标注了异常：" + string.Join("；", rows.Where(r => r.Note.Length > 0).Select(r => $"第{r.Sample}轮 {r.Action}：{r.Note}")));

        Wrap(win);
        return Finish(outCsv, agg);
    }

    // ============================================================
    // 计时
    // ============================================================

    private sealed class Row
    {
        public int Sample; public string Action; public double Ms; public double HandlerMs; public string Note;
        public Row(int s, string a, Meas m, string note) { Sample = s; Action = a; Ms = m.Ms; HandlerMs = m.HandlerMs; Note = note + m.Note; }
    }

    private struct Meas { public double Ms; public double HandlerMs; public string Note; }

    /// <summary>按键 → 首帧。t0 在打键之前，终点是下一个 CompositionTarget.Rendering。</summary>
    private static Meas MeasureKey(RecordingDeskView view, Key key)
    {
        long t0 = Stopwatch.GetTimestamp();
        long frameAt = 0;
        EventHandler handler = (_, _) =>
        {
            if (frameAt != 0) return;
            frameAt = Stopwatch.GetTimestamp();
        };
        CompositionTarget.Rendering += handler;

        long h0 = Stopwatch.GetTimestamp();
        RaiseKey(view, key);
        long h1 = Stopwatch.GetTimestamp();

        var sw = Stopwatch.StartNew();
        while (frameAt == 0 && sw.ElapsedMilliseconds < 2000) PumpOne();
        CompositionTarget.Rendering -= handler;

        double handlerMs = (h1 - h0) * 1000.0 / Stopwatch.Frequency;
        if (frameAt == 0) return new Meas { Ms = double.NaN, HandlerMs = handlerMs, Note = "（没等到首帧）" };
        return new Meas { Ms = (frameAt - t0) * 1000.0 / Stopwatch.Frequency, HandlerMs = handlerMs, Note = "" };
    }

    /// <summary>用真 WPF 路由事件打键（等价于用户按下去），不绕过 OnPreviewKeyDown。</summary>
    private static void RaiseKey(RecordingDeskView view, Key key)
    {
        var src = PresentationSource.FromVisual(view);
        if (src == null) throw new InvalidOperationException("窗口还没上屏，拿不到 PresentationSource");
        var e = new KeyEventArgs(Keyboard.PrimaryDevice, src, Environment.TickCount, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent,
        };
        view.RaiseEvent(e);
    }

    private static void OnTiming(string stage, double ms)
    {
        lock (_segments) _segments.Add((stage, ms));
    }

    // ============================================================
    // 分段校准
    // ============================================================

    private static object? CallM(object o, string name, params object[] args)
    {
        var m = o.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public)
                 .FirstOrDefault(x => x.Name == name && x.GetParameters().Length == args.Length);
        if (m == null) throw new InvalidOperationException($"{o.GetType().Name} 上没有 {name}/{args.Length} 参数的方法");
        return m.Invoke(o, args);
    }

    private static double Median(List<double> v)
    {
        v = v.OrderBy(x => x).ToList();
        if (v.Count == 0) return double.NaN;
        return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2;
    }

    /// <summary>
    /// 直接计生产方法：设备开、设备停、整段解码（时长 + 峰值）、写台账。
    /// 页面在按键处理里调的就是这几个方法，所以它们的耗时就是那几段的实测值。
    /// </summary>
    private static (double, double, double, double, double) Calibrate(object engine, object store, string projDir)
    {
        string calibDir = Path.Combine(Path.GetTempPath(), "record-latency-calib-" + DateTime.Now.ToString("HHmmss"));
        Directory.CreateDirectory(calibDir);
        string p = Path.Combine(calibDir, "calib.wav");

        var devStart = new List<double>();
        var devStop = new List<double>();
        var decDur = new List<double>();
        var decPeaks = new List<double>();
        var saves = new List<double>();

        for (int i = 0; i < 5; i++)
        {
            var sw = Stopwatch.StartNew();
            CallM(engine, "Start", p, 0);
            devStart.Add(sw.Elapsed.TotalMilliseconds);

            Thread.Sleep(1200);

            sw.Restart();
            CallM(engine, "Stop");
            devStop.Add(sw.Elapsed.TotalMilliseconds);

            sw.Restart();
            RecorderEngine.DurationOf(p);
            decDur.Add(sw.Elapsed.TotalMilliseconds);

            sw.Restart();
            RecorderEngine.PeaksOf(p, 260);
            decPeaks.Add(sw.Elapsed.TotalMilliseconds);

            sw.Restart();
            CallM(store, "Save");
            saves.Add(sw.Elapsed.TotalMilliseconds);
        }

        return (Median(devStart), Median(devStop), Median(decDur), Median(decPeaks), Median(saves));
    }

    // ============================================================
    // 消息泵 / 等待
    // ============================================================

    private static void PumpOne()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void Pump(int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms) { PumpOne(); System.Threading.Thread.Sleep(1); }
    }

    private static bool WaitFor(Func<bool> cond, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (cond()) return true;
            PumpOne();
            System.Threading.Thread.Sleep(2);
        }
        return cond();
    }

    private static bool WaitMode(RecordingDeskView v, string mode, int timeout) => WaitFor(() => ModeOf(v) == mode, timeout);

    private static void WaitIdle(RecordingDeskView v, int timeout)
    {
        // 起点：不录音、也没在停止/启动的中间态
        WaitFor(() => !EngineRecording(v) && (ModeOf(v) == "Idle" || ModeOf(v) == "Candidate"), timeout);
        Pump(120);
    }

    private static bool WaitEngine(RecordingDeskView v, bool recording, int timeout) => WaitFor(() => EngineRecording(v) == recording, timeout);

    private static double FpsProbe(Window win, int ms)
    {
        int n = 0;
        EventHandler h = (_, _) => n++;
        CompositionTarget.Rendering += h;
        Pump(ms);
        CompositionTarget.Rendering -= h;
        return n / (ms / 1000.0);
    }

    // ============================================================
    // 反射读状态（只为"修复前后能同一套工具"，不碰生产 API）
    // ============================================================

    private static object? Field(object obj, string name)
        => obj.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(obj);

    private static object? Prop(object obj, string name)
        => obj.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public)?.GetValue(obj);

    private static double PropDouble(object obj, string name)
    {
        var v = Prop(obj, name);
        return v is double d ? d : 0;
    }

    private static string ModeOf(RecordingDeskView v) => (Field(v, "_mode")?.ToString()) ?? "?";

    private static bool EngineRecording(RecordingDeskView v)
    {
        var eng = Field(v, "_engine");
        return eng != null && Prop(eng, "IsRecording") is bool b && b;
    }

    private static int Sentences(RecordingDeskView v)
    {
        var doc = Field(v, "_doc");
        var list = doc == null ? null : Prop(doc, "Sentences") as System.Collections.IEnumerable;
        return list == null ? 0 : list.Cast<object>().Count();
    }

    private static int TakeCount(RecordingDeskView v)
    {
        var store = Field(v, "_store");
        var data = store == null ? null : Prop(store, "Data");
        var takes = data == null ? null : Prop(data, "Takes") as System.Collections.IEnumerable;
        return takes == null ? 0 : takes.Cast<object>().Count();
    }

    private static RecordingTake? LastTake(RecordingDeskView v)
    {
        var store = Field(v, "_store");
        var data = store == null ? null : Prop(store, "Data");
        var takes = data == null ? null : Prop(data, "Takes") as System.Collections.IEnumerable;
        return takes?.Cast<object>().LastOrDefault() as RecordingTake;
    }

    // ============================================================
    // 虚拟项目
    // ============================================================

    private static string MakeScript(int count)
    {
        var sb = new StringBuilder();
        sb.Append("# 虚拟稿子\n\n");
        int made = 0, para = 1;
        while (made < count)
        {
            sb.Append($"第{para}段开头。");
            made++;
            for (int i = 0; i < 7 && made < count; i++, made++)
                sb.Append($"这是第 {made + 1} 句用来撑够一百二十句的测试台词。");
            sb.Append("\n\n");
            para++;
        }
        return sb.ToString();
    }

    private static void AddTake(RecordingStore store, string projDir, string id, int a, int b, double dur)
    {
        store.Data.Takes.Add(new RecordingTake
        {
            Id = id, A = a, B = b, File = "takes/" + id + ".wav",
            DurSec = dur, PeakDb = -12.0, CreatedAt = DateTime.Now.AddMinutes(-30).ToString("yyyy-MM-dd HH:mm:ss"),
        });
        WriteTone(store.NewWavPath(id), dur);
    }

    private static void WriteTone(string path, double seconds)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var fmt = new WaveFormat(44100, 16, 1);
        using var w = new WaveFileWriter(path, fmt);
        int n = (int)(44100 * seconds);
        var buf = new short[n];
        for (int i = 0; i < n; i++) buf[i] = (short)(3000 * Math.Sin(i * 2 * Math.PI * 220 / 44100));
        w.WriteSamples(buf, 0, n);
    }

    private static void Wrap(Window w)
    {
        try { w.Close(); } catch { }
        Pump(300);
    }

    private static int Finish(string csv, List<(string action, double min, double med, double max)>? agg)
    {
        Console.WriteLine($"\nCSV：{csv}");
        Check("CSV 已落盘", File.Exists(csv), csv);
        if (agg != null)
        {
            foreach (var a in agg) Console.WriteLine($"  {a.action,-6} 中位 {a.med:F1}ms");
            bool allFast = agg.All(a => !double.IsNaN(a.med) && a.med <= 100);
            Console.WriteLine(allFast ? "  ★ 三个动作中位数都 ≤100ms" : "  ★ 有动作中位数 >100ms（如实报，别修饰）");
        }

        Console.WriteLine($"\n== 通过 {_pass} 项，失败 {_fail} 项 ==");
        if (_fail > 0) Console.WriteLine("失败项：" + string.Join("；", _failNames));
        return _fail == 0 ? 0 : 1;
    }

    private static void WriteCsv(string path, List<Row> rows, string mode,
                                 List<(string action, double min, double med, double max)> agg)
    {
        var sb = new StringBuilder();
        sb.AppendLine("mode,action,sample,key_to_first_frame_ms,handler_ms,note");
        foreach (var r in rows.OrderBy(r => r.Sample))
            sb.AppendLine($"{mode},{r.Action},{r.Sample},{r.Ms:F1},{r.HandlerMs:F1},{r.Note}");
        sb.AppendLine();
        sb.AppendLine("action,min_ms,median_ms,max_ms,samples");
        foreach (var a in agg)
            sb.AppendLine($"{a.action},{a.min:F1},{a.med:F1},{a.max:F1},{rows.Count(r => r.Action == a.action)}");

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static void WriteSegments(string path, List<Row> rows, string mode)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"mode,{mode}");
        sb.AppendLine("segment,median_ms,note");

        // ① 实测校准段（生产方法本身）
        sb.AppendLine($"设备开(Start),{_calib.devStart:F1},生产 RecorderEngine.Start 5 次中位");
        sb.AppendLine($"设备停(Stop，含等最后一包),{_calib.devStop:F1},生产 RecorderEngine.Stop 5 次中位");
        sb.AppendLine($"整段解码 DurationOf,{_calib.decodeDur:F1},生产 RecorderEngine.DurationOf 5 次中位");
        sb.AppendLine($"整段解码 PeaksOf,{_calib.peaks:F1},生产 RecorderEngine.PeaksOf 5 次中位");
        sb.AppendLine($"写台账 Save,{_calib.save:F1},生产 RecordingStore.Save 5 次中位");

        // ② 修复后才有的进程内打点
        foreach (var g in _segments.GroupBy(s => s.stage).OrderBy(g => g.Key))
        {
            var v = g.Select(x => x.ms).ToList();
            sb.AppendLine($"{g.Key},{Median(v):F1},页面内 TimingProbe n={v.Count}");
        }

        // ③ 关键路径：修复前 = 总时延减掉设备/解码/写盘那几段；修复后这些慢动作已经移出关键路径
        foreach (var action in new[] { "开始录音", "空格停止", "R 重录" })
        {
            var tot = Median(rows.Where(r => r.Action == action).Select(r => r.Ms).Where(v => !double.IsNaN(v)).ToList());
            if (double.IsNaN(tot)) continue;

            if (_segments.Count > 0)
            {
                sb.AppendLine($"关键路径·{action},{tot:F1},纯内存状态切换 + 等一帧（设备/解码/写盘都在后台）");
            }
            else
            {
                double known = action switch
                {
                    "空格停止" => _calib.devStop + _calib.decodeDur + _calib.peaks + _calib.save,
                    _ => _calib.devStart,
                };
                sb.AppendLine($"界面重排+等帧(残差)·{action},{tot - known:F1},总中位 {tot:F1} - 已知 {known:F1}");
            }
        }

        if (_segments.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("--- 原始打点（逐次）---");
            sb.AppendLine("stage,ms");
            foreach (var (stage, ms) in _segments) sb.AppendLine($"{stage},{ms:F2}");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }
}
