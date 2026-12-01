// ============================================================
// RecordingDeskView.xaml.cs - 录音台（V1.16.2 三栏重构）
// ============================================================
//
// 【布局】左：文案选择区 / 中：提词 / 右：已录列表 / 下：录音台
//
// 【一条录音 = 一块】（用户 2026-10-18 拍板）
//   · 块的标题只写「音频 N · 14.3s」，不写"第几段第几句"
//   · 块内所有句子同一个底色 —— Shift 只延长/缩短这一块，
//     不会出现"一段高亮 + 尾巴上一块光标"的怪样子
//   · 四种状态：绿=已录 / 蓝=选中 / 金=待确认 / 灰=没录
//   · 块与块之间留空，按"录音绑定的范围"自然隔开
//
// 【左右联动】点左栏已录块 ⇄ 右栏对应的「音频 N」同时高亮
//
// 【状态机】
//   Idle ──空格──► Recording ──空格──► Candidate（金色，待确认）
//                    Esc=扔掉          │
//         回车 ◄───────────────────────┘  绑定在这一刻才生效
//   · 候选态 Esc = 整条扔掉（wav+台账行一起清，旧绑定不动）
//   · 候选态空格 = 这条不要了重录（同上，然后重录）
//   · 回放只是背景音：回放中可点句子改范围，回车 = 停回放+绑定
//   · EditBind（✎ 改绑）：范围可调，回车保存 / Esc 取消
//
// 【绑定后自动推进】回车绑完 → 选区自动落到"下一句还没录的"，中栏提词跟着换
//
// 【为什么不自动开始下一段】
//   录完一段要听、要想、要喘口气。光标给你摆好，想继续自己按空格。
// ============================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LiteCut.Workbench.Diagnostics;
using LiteCut.Workbench.Navigation;
using LiteCut.Workbench.RecordingDesk;

using Path = System.IO.Path;

namespace LiteCut.Workbench.Views;

/// <summary>录音台：左选文案、中提词、右已录、下录音台。</summary>
public partial class RecordingDeskView : UserControl, INavPage
{
    private enum Mode { Idle, Recording, Playing, Candidate, EditBind }

    /// <summary>左栏里一段连续相同的状态（渲染成一块）。</summary>
    private enum RunKind { Plain, Recorded, Selected, SelTake, Pending }

    private sealed record Run(RunKind Kind, int A, int B, RecordingTake? Take);

    /// <summary>一步撤销的快照（只保留最近一次）。</summary>
    private sealed class UndoSnap
    {
        public string TakeId = "";
        public int PrevA, PrevB;
        public bool WasConfirm;

        /// <summary>★ 这一笔是"删除"：把被删的那条整个记下来，撤销 = 原样放回。</summary>
        public bool WasDelete;
        public RecordingTake? Deleted;
        public int DeletedIndex;
        public string MovedWav = "";       // wav 被挪到 _deleted 后的绝对路径（撤销时搬回来）

        public List<string> DeadIds = new();
    }

    // ========================================================
    // 状态
    // ========================================================

    private Mode _mode = Mode.Idle;

    private static readonly WorkbenchState _s = WorkbenchWindow.State;

    private string _projectDir = "";
    private ScriptDocument _doc = new();
    private RecordingStore? _store;

    /// <summary>
    /// ★ V1.21.0：引擎走接口，生产默认还是真 RecorderEngine。
    ///   为什么会变：按键处理里原来焊死着"开麦克风"这一步，
    ///   既量不出设备占多少、也换不掉它。换成接口之后验证工程可以注入假引擎。
    /// </summary>
    private IRecorderEngine _engine = new RecorderEngine();

    /// <summary>
    /// 给验证工程用的注入口（生产里没人调它）。
    /// ★ 必须把"试听完"这条线一起搬走：事件是在构造函数里挂在旧引擎上的，
    ///   只换引擎不搬事件，假引擎播完之后页面会一直停在"回放中"（状态机就走歪了）。
    /// </summary>
    public void AttachEngineForTest(IRecorderEngine engine)
    {
        _engine.PlaybackEnded -= _onPlaybackEnded;
        _engine = engine;
        _engine.PlaybackEnded += _onPlaybackEnded;
    }

    /// <summary>试听结束的回调（构造里挂、换引擎时搬）。</summary>
    private readonly EventHandler _onPlaybackEnded;

    /// <summary>
    /// ★ 分段时间探针（V1.21.0）：页面把"设备开关 / 解码 / 写盘 / 重排"各自的毫秒数报出来。
    ///   默认 null（一个判断都不要），验证工程挂上它才收数据。
    ///   存在的意义：以后再有人说"录音台有点卡"，拿它一跑就知道慢在哪一段。
    /// </summary>
    public static Action<string, double>? TimingProbe;

    private static void Probe(string stage, double ms) => TimingProbe?.Invoke(stage, ms);

    // ---- 异步开/停的三面旗子（都在 UI 线程上改，不用锁）----
    /// <summary>正在后台开设备（此时 _engine.IsRecording 还是 false）。</summary>
    private bool _startInFlight;
    /// <summary>正在后台停设备 + 解码 + 写台账。</summary>
    private bool _stopInFlight;
    /// <summary>启动还没回来，用户已经按了停止 —— 回来之后立刻停。</summary>
    private bool _stopPending;
    private bool _stopPendingDiscard;

    /// <summary>句子号 → 已采用它的录音编号。</summary>
    private Dictionary<int, string> _done = new();

    private int _cursor;
    private int? _selA, _selB;
    private int? _pendingA, _pendingB;
    private bool _rangeWasGuessed;

    private RecordingTake? _pendingTake;   // 刚录完、还没确认的那条
    private RecordingTake? _editTake;      // ✎ 正在改绑定的那条
    private RecordingTake? _activeTake;    // 当前"看着"的那条（波形/试听用）

    private string _recId = "";
    private string _recPath = "";

    private Mode _modeBeforePlay = Mode.Idle;
    private bool _suppressPlaybackEnd;

    private bool _loading;

    private readonly DispatcherTimer _uiTimer;
    private readonly Dictionary<string, float[]> _peakCache = new();

    /// <summary>上一次画波形时用的峰值版本号（版本没变就不再全量重采样）。</summary>
    private int _liveSeen = -1;

    /// <summary>句子号 → 它所在的块（滚动定位用）。</summary>
    private readonly Dictionary<int, FrameworkElement> _blocks = new();

    private UndoSnap? _undo;

    /// <summary>★ 删除要按两次（防手滑）：第一次只是"上膛"，4 秒不点自动收回。</summary>
    private string _armDeleteId = "";

    /// <summary>右栏每条的 ✕ 按钮（上膛时只改它自己，不重建列表、不跳滚动）。</summary>
    private readonly Dictionary<string, Button> _delBtns = new();
    private readonly DispatcherTimer _armTimer;

    // ========================================================
    // 配色
    // ========================================================

    private static readonly Brush InkNormal = Freeze(0xB9, 0xC1, 0xCC);

    private static readonly Brush RecBg = Freeze(0x15, 0x22, 0x1A);
    private static readonly Brush RecBorder = Freeze(0x23, 0x3A, 0x2B);
    private static readonly Brush RecFg = Freeze(0xA9, 0xC9, 0xB6);
    private static readonly Brush RecHead = Freeze(0x7F, 0xBF, 0x98);

    private static readonly Brush SelBg = Freeze(0x1B, 0x33, 0x50);
    private static readonly Brush SelBorder = Freeze(0x2F, 0x5B, 0x8C);
    private static readonly Brush SelFg = Freeze(0xCF, 0xE4, 0xF8);
    private static readonly Brush SelHead = Freeze(0x9E, 0xC5, 0xF0);

    private static readonly Brush PendBg = Freeze(0x2B, 0x24, 0x15);
    private static readonly Brush PendBorder = Freeze(0xD4, 0xAF, 0x37);
    private static readonly Brush PendFg = Freeze(0xF6, 0xEC, 0xD6);
    private static readonly Brush PendHead = Freeze(0xE8, 0xC4, 0x6A);

    private static readonly Brush BarIdle = Freeze(0x39, 0x41, 0x4C);
    private static readonly Brush BarRec = Freeze(0xE0, 0x5A, 0x4E);
    private static readonly Brush BarBlue = Freeze(0x4C, 0x8F, 0xE0);
    private static readonly Brush BarGreen = Freeze(0x2C, 0x8A, 0x5A);

    private static readonly Brush TagGreenFg = Freeze(0x86, 0xD6, 0xA5);
    private static readonly Brush TagGreenBg = Freeze(0x15, 0x22, 0x19);
    private static readonly Brush TagYellowFg = Freeze(0xE8, 0xC4, 0x6A);
    private static readonly Brush TagYellowBg = Freeze(0x2A, 0x22, 0x12);
    private static readonly Brush TagRedFg = Freeze(0xEB, 0x8E, 0x84);
    private static readonly Brush TagRedBg = Freeze(0x2A, 0x17, 0x15);
    private static readonly Brush TagBlueFg = Freeze(0x9E, 0xC5, 0xF0);
    private static readonly Brush TagBlueBg = Freeze(0x16, 0x26, 0x3A);

    private static Brush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    // ========================================================
    // 构造
    // ========================================================

    public RecordingDeskView()
    {
        InitializeComponent();

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        _uiTimer.Tick += UiTimer_Tick;

        _armTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _armTimer.Tick += (_, _) => DisarmDelete();

        _onPlaybackEnded = (_, _) => Dispatcher.BeginInvoke(new Action(OnPlaybackEnded));
        _engine.PlaybackEnded += _onPlaybackEnded;
        Loaded += (_, _) => Focus();
        Unloaded += (_, _) => StopEverything();
        PreviewMouseDown += (_, _) => { if (!IsKeyboardFocusWithin) Focus(); };
    }

    // ========================================================
    // INavPage
    // ========================================================

    public void OnEnter()
    {
        EnsureLoaded();
        Focus();
    }

    public void OnLeave() => StopEverything();

    private void StopEverything()
    {
        if (_engine.IsRecording) StopRecording(discard: false, quiet: true);
        if (_engine.IsPlaying) StopPlayback();
        _uiTimer.Stop();
    }

    // ========================================================
    // 载入项目
    // ========================================================

    private void EnsureLoaded()
    {
        var proj = WorkbenchWindow.Session.Current;
        if (proj == null)
        {
            ShowEmpty("没有打开项目。先从「进行中」打开一个项目。");
            return;
        }

        bool sameProject = string.Equals(_projectDir, proj.Dir, StringComparison.OrdinalIgnoreCase);
        string scriptPath = Path.Combine(proj.Dir, "script.md");

        if (sameProject && _store != null)
        {
            var probe = ScriptDocument.Load(scriptPath);
            if (probe.Stamp == _doc.Stamp)
            {
                Focus();
                return;
            }
        }

        _projectDir = proj.Dir;
        _doc = ScriptDocument.Load(scriptPath);
        _store = RecordingStore.Load(proj.Dir);

        _loading = true;
        try
        {
            ChkAutoPlay.IsChecked = _store.Data.AutoPlay;
            ChkAutoGuess.IsChecked = _store.Data.AutoGuess;

            if (_doc.IsEmpty)
            {
                ShowEmpty(string.IsNullOrEmpty(_doc.LoadError)
                    ? "script.md 是空的 —— 去写作台写几段，或者把稿子贴进去保存。"
                    : _doc.LoadError);
                return;
            }

            EmptyHost.Visibility = Visibility.Collapsed;
            RefreshDevices();
        }
        finally
        {
            _loading = false;
        }

        _pendingTake = null;
        _editTake = null;
        _activeTake = null;
        _undo = null;
        _rangeWasGuessed = false;
        _pendingA = _pendingB = null;

        RebuildDoneMap();

        // 选区落在"下一句还没录的"
        _selA = _selB = NextUnrecorded(0);
        _cursor = _selA ?? 0;

        SetMode(Mode.Idle);
        PaintAll();
        ShowEmptyWave();

        if (!string.IsNullOrEmpty(_store.Data.ScriptStamp) &&
            _store.Data.ScriptStamp != _doc.Stamp)
        {
            SetVerdict("y", "稿子改过了", "句子可能重排过 —— 老录音的范围对不上，建议检查一下");
        }
        else if (_done.Count > 0)
        {
            SetVerdict("", "", $"已经录好 {_done.Count} / {_doc.Sentences.Count} 句 —— 接着往下念就行");
        }
        else
        {
            SetVerdict("", "", "左栏点一句 → 空格开始录；录完回车绑定，选区会自动跳到下一句");
        }

        ScrollTo(_cursor);
        UpdateDocStat();

        DebugLog.Write("record", "录音台载入", new
        {
            project = proj.Model.Name,
            sentences = _doc.Sentences.Count,
            takes = _store.Data.Takes.Count,
        });
    }

    private void ShowEmpty(string why)
    {
        EmptyHost.Visibility = Visibility.Visible;
        TxtEmptyWhy.Text = why;
        ScriptPanel.Children.Clear();
        TakeList.Children.Clear();
    }

    // ========================================================
    // 编号 / 排序
    // ========================================================

    /// <summary>所有活录音，按稿子顺序（起始句 → 结束句 → 录制时间）。</summary>
    private List<RecordingTake> OrderedAll()
    {
        if (_store == null) return new List<RecordingTake>();
        return _store.Data.Takes
            .Where(t => !t.Dead)
            .OrderBy(t => t.A).ThenBy(t => t.B).ThenBy(t => t.CreatedAt)
            .ToList();
    }

    /// <summary>已确认的录音（右侧列表用；待确认的不进列表）。</summary>
    private List<RecordingTake> OrderedConfirmed()
        => OrderedAll().Where(t => !ReferenceEquals(t, _pendingTake)).ToList();

    /// <summary>「音频 N」的 N —— 只按"已确认"的录音数，待确认的不占号。</summary>
    private int TakeNumber(RecordingTake? t)
    {
        if (t == null) return 0;
        var all = OrderedConfirmed();
        for (int i = 0; i < all.Count; i++)
            if (ReferenceEquals(all[i], t)) return i + 1;
        return 0;
    }

    private string TakeName(RecordingTake? t)
    {
        if (t == null) return "音频 ?";
        if (ReferenceEquals(t, _pendingTake)) return "新的一条";   // 还没确认，不占号
        int n = TakeNumber(t);
        return n <= 0 ? "音频 ?" : "音频 " + n;
    }

    /// <summary>覆盖这一句的已确认录音（没有 = null）。</summary>
    private RecordingTake? TakeAt(int index)
        => OrderedConfirmed().FirstOrDefault(t => t.Covers(index));

    /// <summary>找一条"范围和选区完全一致"的已确认录音（用于把它整块画成蓝色）。</summary>
    private RecordingTake? TakeForRange(int a, int b)
        => OrderedConfirmed().FirstOrDefault(t => t.A == a && t.B == b);

    private int? NextUnrecorded(int from)
    {
        int n = _doc.Sentences.Count;
        for (int i = Math.Clamp(from, 0, Math.Max(0, n - 1)); i < n; i++)
            if (!_done.ContainsKey(i)) return i;
        for (int i = 0; i < n; i++)
            if (!_done.ContainsKey(i)) return i;
        return null;
    }

    // ========================================================
    // 左栏：按"块"渲染
    // ========================================================

    private List<Run> BuildRuns()
    {
        int n = _doc.Sentences.Count;
        int lo = 0, hi = -1;
        if (_selA.HasValue && _selB.HasValue)
        {
            lo = Math.Min(_selA.Value, _selB.Value);
            hi = Math.Max(_selA.Value, _selB.Value);
        }

        var selTake = hi >= lo ? TakeForRange(lo, hi) : null;

        var runs = new List<Run>();
        for (int i = 0; i < n; i++)
        {
            RunKind kind;
            RecordingTake? take = null;

            if (_pendingTake != null && _pendingTake.Covers(i))
            {
                kind = RunKind.Pending;
                take = _pendingTake;
            }
            else if (hi >= lo && i >= lo && i <= hi)
            {
                if (selTake != null) { kind = RunKind.SelTake; take = selTake; }
                else kind = RunKind.Selected;
            }
            else if (_done.TryGetValue(i, out var id))
            {
                take = _store?.Data.Takes.FirstOrDefault(t => t.Id == id);
                kind = take != null ? RunKind.Recorded : RunKind.Plain;
            }
            else kind = RunKind.Plain;

            if (runs.Count > 0 && runs[^1].Kind == kind
                && ReferenceEquals(runs[^1].Take, take) && runs[^1].B == i - 1)
            {
                runs[^1] = runs[^1] with { B = i };
            }
            else runs.Add(new Run(kind, i, i, take));
        }
        return runs;
    }

    private void BuildScriptPanel()
    {
        double offset = ScriptScroll.VerticalOffset;
        ScriptPanel.Children.Clear();
        _blocks.Clear();

        foreach (var run in BuildRuns())
            ScriptPanel.Children.Add(MakeBlock(run));

        ScriptScroll.ScrollToVerticalOffset(offset);
    }

    private FrameworkElement MakeBlock(Run run)
    {
        Brush bg, border, fg, headFg;
        switch (run.Kind)
        {
            case RunKind.Recorded: bg = RecBg; border = RecBorder; fg = RecFg; headFg = RecHead; break;
            case RunKind.SelTake:
            case RunKind.Selected: bg = SelBg; border = SelBorder; fg = SelFg; headFg = SelHead; break;
            case RunKind.Pending: bg = PendBg; border = PendBorder; fg = PendFg; headFg = PendHead; break;
            default: bg = Brushes.Transparent; border = Brushes.Transparent; fg = InkNormal; headFg = InkNormal; break;
        }

        var stack = new StackPanel();

        if (run.Kind != RunKind.Plain)
        {
            var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };

            string title;
            switch (run.Kind)
            {
                case RunKind.Pending:
                    title = TakeName(run.Take) + " · 待确认";
                    break;
                case RunKind.Selected:
                    title = "选中";
                    break;
                default:
                    title = TakeName(run.Take);
                    break;
            }

            head.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 10.5,
                FontWeight = FontWeights.Bold,
                Foreground = headFg,
                VerticalAlignment = VerticalAlignment.Center,
            });

            string meta;
            if (run.Take != null && run.Kind != RunKind.Selected)
            {
                meta = run.Take.DurSec.ToString("F1") + "s";
                if (run.Take.PeakDb < -50) meta += " · 无声音";
            }
            else
            {
                int chars = _doc.CharsBetween(run.A, run.B);
                double rate = _store?.LearnedRate(_doc) ?? 4.3;
                meta = $"{run.B - run.A + 1} 句 · 约 {Math.Max(2, (int)Math.Round(chars / rate))} 秒";
            }

            head.Children.Add(new TextBlock
            {
                Text = meta,
                FontSize = 10,
                Foreground = run.Kind == RunKind.Pending ? PendHead : Freeze(0x6E, 0x77, 0x83),
                Margin = new Thickness(7, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            });

            if (run.Take != null)
            {
                var play = new TextBlock
                {
                    Text = "▸",
                    FontSize = 12,
                    Foreground = headFg,
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Cursor = Cursors.Hand,
                    ToolTip = "试听这一条",
                };
                var captured = run.Take;
                play.MouseLeftButtonDown += (_, e) => { e.Handled = true; PlayTake(captured); };
                head.Children.Add(play);
            }

            if (run.Take != null)
            {
                var captured = run.Take;
                head.MouseLeftButtonDown += (_, e) =>
                {
                    SelectTake(captured);
                    e.Handled = true;
                };
            }

            stack.Children.Add(head);
        }

        for (int i = run.A; i <= run.B; i++)
        {
            int idx = i;
            var line = new TextBlock
            {
                Text = _doc.Sentences[i].Text,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                LineHeight = 22,
                Foreground = fg,
                Cursor = Cursors.Hand,
                Tag = i,
                Margin = new Thickness(0, 0, 0, 2),
            };
            line.MouseLeftButtonDown += (_, e) => { Sentence_Click(idx); e.Handled = true; };
            stack.Children.Add(line);
        }

        var block = new Border
        {
            Background = bg,
            BorderBrush = border,
            BorderThickness = run.Kind == RunKind.Plain ? new Thickness(0) : new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = run.Kind == RunKind.Plain ? new Thickness(6, 3, 6, 3) : new Thickness(9, 7, 9, 8),
            Margin = new Thickness(0, 0, 0, run.Kind == RunKind.Plain ? 2 : 7),
            Child = stack,
        };

        for (int i = run.A; i <= run.B; i++) _blocks[i] = block;
        return block;
    }

    // ========================================================
    // 选区 / 点击
    // ========================================================

    private static bool ShiftDown => (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

    private void Sentence_Click(int idx)
    {
        if (_mode == Mode.Recording) return;   // 录音中不改：范围在开录那一刻就定了

        // 候选态 / 改绑态（含被回放盖着的候选）：点=改终点，Shift+点=改起点
        bool rangeEdit = _mode == Mode.Candidate || _mode == Mode.EditBind
            || (_mode == Mode.Playing && _modeBeforePlay is Mode.Candidate or Mode.EditBind);

        if (rangeEdit && _selA.HasValue)
        {
            // ★ V1.19.1：先记住"没动的那一端"当锚点，再算 min/max。
            //   旧版先把 _selA 改了，又拿改过后的 _selA 去算 max —— 往回点一下
            //   整段范围会被压成一句（改绑定 / 待确认时改范围的隐形错）。
            int anchor = ShiftDown ? (_selB ?? _selA.Value) : _selA.Value;
            _selA = Math.Min(anchor, idx);
            _selB = Math.Max(anchor, idx);
            _cursor = _selA.Value;
            _rangeWasGuessed = false;

            if (_mode is Mode.Candidate or Mode.EditBind) ApplyRangeLive();
            else { PaintAll(); ScrollTo(idx); }
            return;
        }

        // 正常态
        if (ShiftDown && _selA.HasValue)
        {
            // ★ V1.19.1：以原来的起点为锚改终点。
            //   旧版先把 _selA 改成 min，再拿它算 max —— 往起点之前 Shift+点，
            //   选区会缩成光秃秃一句，而不是往前延长。
            int anchor = _selA.Value;
            _selA = Math.Min(anchor, idx);
            _selB = Math.Max(anchor, idx);
            _cursor = _selA.Value;
            _activeTake = null;
        }
        else
        {
            var take = TakeAt(idx);
            if (take != null)
            {
                // 点绿块里任意一句 = 整条选中（接着按空格就是重录这一条）
                _selA = take.A;
                _selB = take.B;
                _cursor = take.A;
                _activeTake = take;
            }
            else
            {
                _selA = idx;
                _selB = idx;
                _cursor = idx;
                _activeTake = null;
            }
        }

        PaintAll();
        if (_activeTake != null) ShowTakeWave(_activeTake);
        else ShowEmptyWave();
        ScrollTo(idx);
    }

    /// <summary>候选态 / 改绑态下改了范围：立即写进这一条（不动别的绑定）。</summary>
    private void ApplyRangeLive()
    {
        if (!_selA.HasValue || !_selB.HasValue) return;

        int a = Math.Min(_selA.Value, _selB.Value);
        int b = Math.Max(_selA.Value, _selB.Value);

        var target = _mode == Mode.EditBind ? _editTake : _pendingTake;
        if (target != null)
        {
            target.A = a;
            target.B = b;
            _store!.Save();
        }

        PaintAll();
        ScrollTo(a);
    }

    private void BtnClearSel_Click(object sender, RoutedEventArgs e)
    {
        if (_mode is Mode.Recording or Mode.Candidate or Mode.EditBind) return;
        if (_mode == Mode.Playing && _modeBeforePlay is Mode.Candidate or Mode.EditBind) return;

        _selA = _selB = null;
        _activeTake = null;
        PaintAll();
        ShowEmptyWave();
        SetVerdict("", "", "已清除选择 —— 直接按空格也能录，录完按语速猜范围");
    }

    private void SelectTake(RecordingTake take)
    {
        if (_mode == Mode.Recording) return;
        if (_mode == Mode.Playing) StopPlayback();
        if (_mode is Mode.Candidate or Mode.EditBind) return;   // 先把手里这条处理完

        _activeTake = take;
        _selA = take.A;
        _selB = take.B;
        _cursor = take.A;

        SetMode(Mode.Idle);
        ShowTakeWave(take);
        PaintAll();
        ScrollTo(take.A);

        SetVerdict("b", TakeName(take),
            "空格 = 重录这一条 · P = 试听 · 点右栏 ✎ = 改绑定");
    }

    // ========================================================
    // 中栏：提词
    // ========================================================

    private void PaintScript()
    {
        if (_doc.IsEmpty)
        {
            TxtCur.Text = "";
            TxtPrev.Text = "";
            TxtNext.Text = "";
            return;
        }

        int n = _doc.Sentences.Count;
        int lo, hi;

        if (_selA.HasValue && _selB.HasValue)
        {
            lo = Math.Clamp(Math.Min(_selA.Value, _selB.Value), 0, n - 1);
            hi = Math.Clamp(Math.Max(_selA.Value, _selB.Value), 0, n - 1);
        }
        else
        {
            // ★ V1.19.1：没有选区就只提词当前这一句，不再"默认多带一句"。
            //   旧版会顺着同段落把后面几句拼进主提词（至少多带一句，最多四句），
            //   用户会以为系统帮他多选了台词，照着念就多录、多绑一句。
            //   下一句本来就在 TxtNext 里单独预览，不需要塞进主提词。
            lo = Math.Clamp(_cursor, 0, n - 1);
            hi = lo;
        }

        string text = _doc.TextBetween(lo, hi);
        int chars = ScriptDocument.CountChars(text);

        TxtCur.Text = text;
        TxtCur.FontSize = chars <= 60 ? 30 : chars <= 100 ? 27 : chars <= 150 ? 24 : 21;
        TxtCur.LineHeight = TxtCur.FontSize * 1.7;

        TxtPrev.Text = lo > 0 ? _doc.Sentences[lo - 1].Text : "";
        TxtNext.Text = hi < n - 1 ? _doc.Sentences[hi + 1].Text : "";
        TxtPrev.Visibility = TxtPrev.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        TxtNext.Visibility = TxtNext.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        // 信息行：只说"这是哪条音频"，不再报第几段第几句
        string who;
        if (_mode == Mode.EditBind && _editTake != null) who = TakeName(_editTake) + " · 改绑定";
        else if (_mode == Mode.Candidate && _pendingTake != null) who = TakeName(_pendingTake) + " · 待确认";
        else if (_activeTake != null && _selA.HasValue && _selB.HasValue
                 && _activeTake.A == Math.Min(_selA.Value, _selB.Value)
                 && _activeTake.B == Math.Max(_selA.Value, _selB.Value))
            who = TakeName(_activeTake);
        else who = "下一段";

        TxtSegNow.Text = who;

        double rate = _store?.LearnedRate(_doc) ?? 4.3;
        int est = Math.Max(2, (int)Math.Round(chars / rate));
        TxtSegMeta.Text = $"{chars} 字 · 约 {est} 秒";

        switch (_mode)
        {
            case Mode.Recording:
                SetBadge("● 正在录", TagRedFg, TagRedBg);
                CurBar.Background = BarRec;
                break;
            case Mode.Playing:
                SetBadge("▶ 回放中", TagBlueFg, TagBlueBg);
                CurBar.Background = BarBlue;
                break;
            case Mode.Candidate:
                SetBadge(_rangeWasGuessed ? "猜的范围 · 可改" : "待确认 · 可改", TagYellowFg, TagYellowBg);
                CurBar.Background = Freeze(0xD4, 0xAF, 0x37);
                break;
            case Mode.EditBind:
                SetBadge("✎ 改绑定 · 回车保存", TagBlueFg, TagBlueBg);
                CurBar.Background = BarBlue;
                break;
            default:
                if (_selA.HasValue) SetBadge("已选中 · 待录", TagBlueFg, TagBlueBg);
                else SetBadge("待录", Freeze(0x8B, 0x93, 0xA1), Freeze(0x23, 0x2A, 0x33));
                CurBar.Background = _selA.HasValue ? BarBlue : BarIdle;
                break;
        }
    }

    private void SetBadge(string text, Brush fg, Brush bg)
    {
        TxtBadge.Text = text;
        TxtBadge.Foreground = fg;
        BadgeHost.Background = bg;
    }

    private void ScrollTo(int index)
    {
        if (_blocks.TryGetValue(index, out var block))
        {
            try { block.BringIntoView(); } catch { }
        }
    }

    // ========================================================
    // 右栏：已录列表
    // ========================================================

    private void BuildTakeList()
    {
        if (TakeList == null || _store == null) return;

        TakeList.Children.Clear();
        _delBtns.Clear();
        var list = OrderedConfirmed();
        TxtTakeCount.Text = list.Count + " 条";

        if (list.Count == 0)
        {
            TakeList.Children.Add(new TextBlock
            {
                Text = "还没有录好的\n录完一条、按回车绑定，它就出现在这里",
                FontSize = 11.5,
                LineHeight = 20,
                Foreground = Freeze(0x5F, 0x67, 0x72),
                Margin = new Thickness(2, 8, 0, 8),
            });
            return;
        }

        int no = 0;
        foreach (var t in list)
        {
            no++;
            bool active = ReferenceEquals(_activeTake, t) || ReferenceEquals(_editTake, t);

            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var line1 = new Grid();
            line1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            line1.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var name = new TextBlock
            {
                Text = "音频 " + no,
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                Foreground = active ? Freeze(0xF4, 0xE7, 0xB8) : Freeze(0xE6, 0xE9, 0xEF),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var dur = new TextBlock
            {
                Text = t.DurSec.ToString("F1") + "s" + (t.PeakDb < -50 ? " · 无声音" : ""),
                FontSize = 10,
                Foreground = t.PeakDb < -50 ? TagRedFg : Freeze(0x78, 0x82, 0x8F),
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(dur, 1);
            line1.Children.Add(name);
            line1.Children.Add(dur);

            var line2 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 0) };

            var play = new Button
            {
                Content = "▸ 试听",
                Style = (Style)FindResource("MiniBtn"),
                Tag = t,
                Margin = new Thickness(0, 0, 4, 0),
            };
            play.Click += (o, _) =>
            {
                if (o is Button b && b.Tag is RecordingTake tk) PlayTake(tk);
            };

            var edit = new Button
            {
                Content = "✎ 改绑",
                Style = (Style)FindResource("MiniBtn"),
                Tag = t,
            };
            edit.Click += (o, _) =>
            {
                if (o is Button b && b.Tag is RecordingTake tk) BeginEditBind(tk);
            };

            // ★ 删除：第一次点只是"上膛"（变成「确认删除」），再点一次才真删
            bool armed = _armDeleteId == t.Id;
            var del = new Button
            {
                Content = armed ? "确认删除？" : "✕",
                Style = (Style)FindResource("MiniBtnDanger"),
                Tag = t,
                Foreground = armed ? Freeze(0xFF, 0x9A, 0x8C) : Freeze(0x8E, 0x82, 0x80),
                ToolTip = "删掉这条录音（文件挪到 素材\\录音\\_deleted，Ctrl+Z 可找回）",
            };
            del.Click += (o, _) =>
            {
                if (o is Button b && b.Tag is RecordingTake tk) OnDeleteClicked(tk);
            };
            _delBtns[t.Id] = del;

            line2.Children.Add(play);
            line2.Children.Add(edit);
            line2.Children.Add(del);

            Grid.SetRow(line1, 0);
            Grid.SetRow(line2, 1);
            grid.Children.Add(line1);
            grid.Children.Add(line2);

            var item = new Border
            {
                Background = active ? Freeze(0x1F, 0x1B, 0x10) : Freeze(0x16, 0x1A, 0x20),
                BorderBrush = active ? Freeze(0xD4, 0xAF, 0x37) : Freeze(0x26, 0x2C, 0x35),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(9, 6, 9, 7),
                Margin = new Thickness(0, 0, 0, 6),
                Cursor = Cursors.Hand,
                Child = grid,
                Tag = t,
                ToolTip = "点一下 = 选中这条（左栏同步高亮）",
            };
            item.MouseLeftButtonDown += (o, e) =>
            {
                if (o is Border bd && bd.Tag is RecordingTake tk)
                {
                    SelectTake(tk);
                    e.Handled = true;
                }
            };

            TakeList.Children.Add(item);
        }
    }

    private void PlayTake(RecordingTake take)
    {
        if (_mode == Mode.Recording) return;
        if (_mode == Mode.Playing) StopPlayback();

        _activeTake = take;
        PlayActive();
    }

    // ========================================================
    // 删除（按两下确认 / Ctrl+Z 能找回）
    // ========================================================

    private void OnDeleteClicked(RecordingTake take)
    {
        if (_mode == Mode.Recording) return;
        if (ReferenceEquals(take, _pendingTake)) return;     // 待确认的那条走 Esc，不进列表

        if (_armDeleteId == take.Id) { DeleteTake(take); return; }
        ArmDelete(take);
    }

    /// <summary>第一次点 = 上膛（按钮字变成「确认删除？」），4 秒不点自己收回。</summary>
    private void ArmDelete(RecordingTake take)
    {
        _armDeleteId = take.Id;
        PaintDeleteButtons();

        _armTimer.Stop();
        _armTimer.Start();

        SetVerdict("y", "删掉 " + TakeName(take) + "？",
            "再点一次 ✕ 就删 · 文件只是挪到 素材\\录音\\_deleted，Ctrl+Z 能找回");
        DebugLog.Write("record", "删除待确认 " + take.Id, new { take.A, take.B });
    }

    private void DisarmDelete()
    {
        _armTimer.Stop();
        if (_armDeleteId.Length == 0) return;
        _armDeleteId = "";
        PaintDeleteButtons();
        SetVerdict("", "", "删除已取消");
    }

    private void PaintDeleteButtons()
    {
        foreach (var kv in _delBtns)
        {
            bool on = kv.Key == _armDeleteId;
            kv.Value.Content = on ? "确认删除？" : "✕";
            kv.Value.Foreground = on ? Freeze(0xFF, 0x9A, 0x8C) : Freeze(0x8E, 0x82, 0x80);
        }
    }

    /// <summary>
    /// 真删：台账里去掉这条，wav **挪进 `素材\录音\_deleted\`**（不真删，撤销要能搬回来）。
    /// 删完把这段句子选回去 —— 直接空格就能就着重录。
    /// </summary>
    private void DeleteTake(RecordingTake take)
    {
        if (_store == null) return;
        if (_mode == Mode.Playing) StopPlayback();

        string name = TakeName(take);                  // 删完就取不到号了，先记下
        int idx = _store.Data.Takes.IndexOf(take);

        string src = TakePath(take);
        string moved = "";
        try
        {
            if (File.Exists(src))
            {
                string dir = Path.Combine(_store.Dir, "_deleted");
                Directory.CreateDirectory(dir);
                string dst = Path.Combine(dir, Path.GetFileName(src));
                if (File.Exists(dst))
                    dst = Path.Combine(dir, take.Id + "_" + DateTime.Now.ToString("HHmmss") + ".wav");
                File.Move(src, dst);
                moved = dst;
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write("record", "删除时挪 wav 失败", new { take.Id, msg = ex.Message });
        }

        _peakCache.Remove(src);
        _store.Data.Takes.Remove(take);
        _store.Save();

        _undo = new UndoSnap
        {
            TakeId = take.Id,
            WasDelete = true,
            Deleted = take,
            DeletedIndex = idx,
            MovedWav = moved,
        };

        _armTimer.Stop();
        _armDeleteId = "";

        bool wasEditing = ReferenceEquals(_editTake, take);
        if (wasEditing) _editTake = null;
        if (ReferenceEquals(_activeTake, take)) _activeTake = null;

        // 候选 / 改绑各自有选区，删别的条目时别把它们夺走
        bool keepMode = !wasEditing && _mode is Mode.Candidate or Mode.EditBind;

        if (!keepMode)
        {
            // 删掉的地方就地选回去 —— 空格可以直接重录这一段
            _selA = take.A;
            _selB = take.B;
            _cursor = take.A;
            _rangeWasGuessed = false;
        }

        RebuildDoneMap();
        if (!keepMode) SetMode(Mode.Idle);
        PaintAll();

        if (!keepMode)
        {
            ShowEmptyWave();
            SetVerdict("y", "已删除 " + name,
                "文件只是挪到 素材\\录音\\_deleted（Ctrl+Z 能找回）· 这段已选回去，空格就地重录");
        }
        else
        {
            SetVerdict("y", "已删除 " + name, "Ctrl+Z 能找回");
        }

        DebugLog.Write("record", "删除 " + take.Id, new { take.A, take.B });
    }

    // ========================================================
    // 改绑定（✎）
    // ========================================================

    private void BeginEditBind(RecordingTake take)
    {
        if (_mode == Mode.Recording) return;
        if (_mode != Mode.Idle) return;      // 候选/改绑/回放先收尾

        _editTake = take;
        _activeTake = take;
        _selA = take.A;
        _selB = take.B;
        _cursor = take.A;

        SetMode(Mode.EditBind);
        PaintAll();
        ShowTakeWave(take);
        ScrollTo(take.A);

        SetVerdict("b", TakeName(take) + " · 改绑定",
            "点句子 / Shift+点 调范围 · 回车保存 · Esc 取消");
    }

    private void SaveEditBind()
    {
        if (_mode != Mode.EditBind || _editTake == null || !_selA.HasValue || !_selB.HasValue) return;

        int a = Math.Min(_selA.Value, _selB.Value);
        int b = Math.Max(_selA.Value, _selB.Value);
        var take = _editTake;

        _undo = new UndoSnap
        {
            TakeId = take.Id,
            PrevA = take.A,
            PrevB = take.B,
            WasConfirm = false,
            DeadIds = _store!.Data.Takes
                .Where(x => !x.Dead && x.Id != take.Id && x.Overlaps(a, b))
                .Select(x => x.Id).ToList(),
        };

        take.A = a;
        take.B = b;
        _store.Activate(take);
        _store.Save();
        RebuildDoneMap();

        _editTake = null;
        SetMode(Mode.Idle);
        PaintAll();
        ShowTakeWave(take);
        SetVerdict("g", "绑好了", TakeName(take) + " 已改到新的位置（Ctrl+Z 可撤销）");

        DebugLog.Write("record", "改绑定 " + take.Id, new { a, b });
    }

    private void CancelEditBind()
    {
        _editTake = null;
        _selA = _selB = null;
        SetMode(Mode.Idle);
        PaintAll();
        ShowEmptyWave();
        SetVerdict("", "", "改绑已取消");
    }

    // ========================================================
    // 应用到下游（V1.17.0）
    // ========================================================
    //
    // 【这一下到底做了什么】
    //   ① 把每条录音按稿子顺序拼成一条母带 `素材\录音\vo.wav`（一个采样都不动）
    //   ② 生成转写稿 `stages\01-transcript\transcript.json`（时间码 = 母带第几秒）
    //   ③ 铺一层决策：一条录音 = 一个保留段（精剪打开就是"一块一句"）
    //   ④ 把状态里的源素材切到这条母带，然后跳去精剪
    //
    // 【为什么"应用"必须是一次明确的点击】
    //   它会把下游的源素材整个换掉：精剪的时间轴要重铺、分镜的秒数会整体错位。
    //   这种"牵一发动全身"的动作不能顺手做（比如录完就自动做）——
    //   否则用户只是改了一条绑定，精剪里挪了半小时的块就没了，还不知道是谁弄的。
    //
    // 【为什么母带要重拼整条，而不是"只接上新录的那条"】
    //   改一次绑定，某条录音在母带里的位置就变了，后面的全部要顺移。
    //   重拼是 O(总时长) 的一遍内存拷贝，几秒钟的事；而"增量拼接"要维护一堆
    //   偏移表，出错时最难查的就是偏移。宁可整条重来。

    private WorkbenchWindow? Win => WorkbenchWindow.FindOwner(this);

    private void BtnApply_Click(object sender, RoutedEventArgs e) => ApplyDownstream();

    private void ApplyDownstream()
    {
        if (_store == null || _doc.IsEmpty) return;

        if (_mode == Mode.Recording)
        {
            SetVerdict("y", "还在录", "先按空格停下来，再应用");
            return;
        }
        if (_mode == Mode.Candidate)
        {
            SetVerdict("y", "还有一条没确认", "先按回车绑定、或按 Esc 扔掉，再应用");
            return;
        }
        if (_mode == Mode.EditBind)
        {
            SetVerdict("y", "正在改绑", "先按回车保存、或按 Esc 取消，再应用");
            return;
        }

        var takes = OrderedConfirmed();
        if (takes.Count == 0)
        {
            SetVerdict("y", "还是空的", "先录一条、按回车绑定，再应用");
            return;
        }

        // ---- 摊开代价（一次问清，不要连弹三个框）----
        var warns = new List<string>();

        int total = _doc.Sentences.Count;
        int done = _done.Count;
        if (done < total)
            warns.Add($"· 还有 {total - done} 句没录（共 {total} 句），这些句子不会出现在成片里。");

        bool hasFine = (_s.FineCutKeeps is { Count: > 0 }) || _s.TimelineSnapshot.Count > 0;
        if (hasFine)
            warns.Add("· 精剪里已经有时间轴，会被按新母带重铺（挪过的块、裁过的边界会丢）。");

        if (_s.Shots.Count > 0)
            warns.Add($"· 分镜表已有 {_s.Shots.Count} 个镜头，是按上一版音频切的，应用后要回分镜页重做。");

        if (warns.Count > 0)
        {
            string text = string.Join("\n", warns) + "\n\n还要应用吗？";
            if (MessageBox.Show(text, "应用到下游", MessageBoxButton.OKCancel,
                                MessageBoxImage.Warning) != MessageBoxResult.OK)
            {
                SetVerdict("", "", "已取消应用");
                return;
            }
        }

        // ---- 拼母带 ----
        BtnApply.IsEnabled = false;
        SetVerdict("b", "正在拼母带", $"把 {takes.Count} 条录音接成一条…");
        Mouse.OverrideCursor = Cursors.Wait;

        VoiceMasterResult master;
        try
        {
            // 精剪页可能一直活着并压着上一版母带的样本缓存 → 先让它松手，
            // 不然重铺完听着还是旧音频（这种"静默用旧数据"最难查）
            StepFineCutView.PrepareForNewMaster();
            master = VoiceMaster.Build(_store.Dir, takes);
        }
        catch (Exception ex)
        {
            Mouse.OverrideCursor = null;
            UpdateApplyButton();
            SetVerdict("r", "应用失败", "母带没写成功 —— " + ex.Message);
            MessageBox.Show(ex.Message, "应用到下游", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }

        if (master.Pieces.Count == 0)
        {
            UpdateApplyButton();
            SetVerdict("r", "应用失败", "一条音频也没读到 —— takes 目录里的 wav 不见了？");
            return;
        }

        // ---- 转写稿 + 决策 + 状态 ----
        var tr = VoiceMaster.MakeTranscript(_doc, master, master.WavPath);
        string trPath = VoiceMaster.SaveTranscript(_projectDir, tr);

        string projName = WorkbenchWindow.Session.Current?.Model?.Name ?? "";
        var plan = VoiceMaster.MakePlan(_doc, master, master.WavPath, projName);

        _s.ApplyVoiceMaster(master.WavPath, master.DurationSec, trPath);
        _s.Plan = plan;
        _s.Transcript = tr;
        _s.ScriptText = string.Join("\n", _doc.Sentences.Select(x => x.Text));

        // 成片口播稿按旧母带算的，作废；下次进分镜页会按新母带重算
        _s.FinalScriptDoc = null;
        _s.FinalScriptSource = "";

        // 记下"这一版已经交出去了"，界面据此判断母带是不是过期
        _store.Data.AppliedStamp = _store.Stamp();
        _store.Data.AppliedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        _store.Data.ScriptStamp = _doc.Stamp;
        SaveStore();

        // 立刻落盘：万一用户应用完就关程序，这一版不能白做
        try { WorkbenchWindow.Session.Save(force: true); } catch { }

        string msg = $"已应用：{master.Pieces.Count} 条录音 → 母带 {Fmt(master.DurationSec)} · {tr.Segments.Count} 句";
        if (master.Skipped.Count > 0)
            msg += $"　⚠ {master.Skipped.Count} 条读不出来（{master.Skipped[0]}）";

        SetVerdict("g", "已交给精剪",
            msg + " —— 精剪里已按「一条录音一块」铺好，拖块边界就是调气口");

        UpdateApplyButton();
        Win?.Status(msg);
        Win?.GoTo(NavTree.Ids.StepFineCut);
    }

    /// <summary>
    /// 应用按钮的可用状态与文案。
    ///
    /// 【为什么要区分"应用到下游 / 应用更新 / 已是最新"】
    ///   这一页的节奏是"录几条 → 应用 → 去精剪调"。用户回来再录一条之后，
    ///   如果按钮还写着"应用到下游"，他根本看不出来现在下游那份是不是旧的。
    ///   判据是**磁盘上的台账签名**（RecordFile.AppliedStamp），不是内存标记 ——
    ///   重开程序照样准。
    /// </summary>
    private void UpdateApplyButton()
    {
        if (BtnApply == null) return;

        int n = OrderedConfirmed().Count;
        bool canClick = n > 0 && _mode != Mode.Recording;

        bool never = _s.Plan == null;
        bool stale = _store == null || _store.IsApplyStale();

        TxtApplyLabel.Text = n == 0 ? "应用到下游"
            : never ? "应用到下游"
            : stale ? "应用更新"
            : "已是最新";

        BtnApply.IsEnabled = canClick;
        BtnApply.Background = stale && !never ? Freeze(0x25, 0x63, 0xEB) : Freeze(0x2A, 0x30, 0x38);

        BtnApply.ToolTip = n == 0
            ? "还没有绑定好的录音 —— 录一条、回车绑定之后才能应用"
            : stale
                ? "这批录音跟下游的母带不一样了 —— 点一下重拼母带，交给精剪"
                : "下游就是这一版（点一下也会安全地重拼一次）";
    }

    // ========================================================
    // 模式 / 按钮
    // ========================================================

    private void PaintAll()
    {
        BuildScriptPanel();
        BuildTakeList();
        PaintScript();
        UpdateButtons();
        UpdateDocStat();
    }

    private void SetMode(Mode m)
    {
        _mode = m;
        UpdateButtons();
        PaintScript();

        if (m == Mode.Recording)
        {
            Wave.Dim = false;
            Wave.ShowPlayhead = true;
            Wave.Progress = 1;
            WaveLabel.Text = "录音中…";
        }
        else if (m == Mode.Playing)
        {
            Wave.Dim = false;
            Wave.ShowPlayhead = true;
        }
        else if (m == Mode.Idle && _activeTake == null)
        {
            ShowEmptyWave();
        }
    }

    private void UpdateButtons()
    {
        bool rec = _mode == Mode.Recording;
        bool play = _mode == Mode.Playing;

        if (rec)
        {
            TxtMainDot.Text = "■";
            TxtMainLabel.Text = "停止";
            BtnMain.Background = BarRec;
        }
        else
        {
            TxtMainDot.Text = "●";
            TxtMainLabel.Text = _mode switch
            {
                Mode.Playing => "停止回放",
                Mode.Candidate => "重录这条",
                Mode.EditBind => "改绑定中",
                _ => "开始录音",
            };
            BtnMain.Background = _mode is Mode.Playing or Mode.EditBind
                ? Freeze(0x39, 0x41, 0x4C)
                : Freeze(0xC7, 0x44, 0x3A);
        }

        bool hasTake = _activeTake != null && File.Exists(TakePath(_activeTake));

        bool candPending = _mode == Mode.Candidate
            || (_mode == Mode.Playing && _modeBeforePlay == Mode.Candidate);

        BtnPlay.IsEnabled = !rec && hasTake;
        BtnRedo.IsEnabled = !rec && _mode != Mode.EditBind && (hasTake || _selA.HasValue);
        BtnOk.IsEnabled = (candPending && _pendingTake != null) || _mode == Mode.EditBind;
        TxtOkLabel.Text = _mode == Mode.EditBind ? "保存改绑" : "就绑这段";
        BtnDiscard.IsEnabled = _mode is Mode.Candidate or Mode.EditBind
            || (_mode == Mode.Playing && _modeBeforePlay is Mode.Candidate or Mode.EditBind);
        BtnMain.IsEnabled = _mode != Mode.EditBind;
        BtnClearSel.IsEnabled = !rec && _mode == Mode.Idle && _selA.HasValue;
        BtnUndo.IsEnabled = _undo != null && !rec;

        RecDot.Fill = rec ? BarRec : BarIdle;

        if (rec) TxtTime.Text = Fmt(_engine.ElapsedSec);
        else if (play) TxtTime.Text = Fmt(_engine.PlayPositionSec);
        else TxtTime.Text = _activeTake != null ? Fmt(_activeTake.DurSec) : "00:00.0";

        UpdateApplyButton();
    }

    // ========================================================
    // 录音
    // ========================================================

    private void StartRecording()
    {
        if (_doc.IsEmpty || _store == null) return;
        if (_engine.IsRecording || _mode == Mode.EditBind) return;
        if (_startInFlight || _stopInFlight) return;   // 上一步还在后台跑，按键算连击，丢掉比乱写好

        // ★★ V1.19.1：重录 bug 的根子在这一刻 —— 先把"这一条要绑哪几句"锁死。
        //   旧版在候选态先 DiscardCandidate()（它顺手把 _selA/_selB 清成 null），
        //   再把清空的选区抄进 _pendingA/_pendingB。于是"重录这条"表面上还选着
        //   原来那几句，实际已经没有范围了：录完只能按语速猜，猜出来常常多一句，
        //   台词就这么越绑越多（用户 2026-11-13 报）。
        //   锁范围要放在所有可能改选区的动作之前，且候选态优先用那条自己的 A/B。
        int? lockA = _selA, lockB = _selB;
        if (_mode == Mode.Candidate && _pendingTake != null)
        {
            lockA = _pendingTake.A;
            lockB = _pendingTake.B;
        }

        if (CmbDevice.SelectedItem is not AudioInputDevice dev)
        {
            SetVerdict("r", "没有麦克风", "先连上手机 / 插上麦克风，再点右上角「刷新」");
            return;                       // ★ 没麦克风就直接退出，别把手里那条候选扔了
        }

        // ==================================================
        // ★ V1.21.0 第一帧优先：这一段全是纯内存，一个字节都不写盘、一块面板都不重建。
        //   以前这里先 DiscardCandidate()（删 wav + 写台账 + 整块重建稿件面板），
        //   再 engine.Start()（真开麦克风），最后才 SetMode —— 用户按下去到看见反应，
        //   中间夹着"删文件 + 写盘 + 开设备 + 重建 120 句面板"。实测：那一串 100~170ms。
        // ==================================================
        Mode prevMode = _mode == Mode.Candidate ? Mode.Idle : _mode;

        string? staleWav = null;
        if (_mode == Mode.Candidate && _pendingTake != null)
        {
            // 候选态重录 = 手里这条不要了（V1.19.1 的语义不变：范围留着）
            staleWav = TakePath(_pendingTake);
            _peakCache.Remove(staleWav);
            _store.Data.Takes.Remove(_pendingTake);   // 只动内存，写盘留给下面已经要写的那次
            _pendingTake = null;
            _activeTake = null;
            _rangeWasGuessed = false;
            RebuildDoneMap();
        }

        _pendingA = lockA;
        _pendingB = lockB;
        _selA = lockA;
        _selB = lockB;
        if (lockA.HasValue) _cursor = lockA.Value;

        _recId = _store.NextId();
        _recPath = _store.NewWavPath(_recId);

        // ---- 首帧：按钮、红条、状态行、波形，全部在这一帧里变 ----
        _stopPending = false;
        _stopPendingDiscard = false;
        _startInFlight = true;
        _liveSeen = -1;
        SetMode(Mode.Recording);
        _uiTimer.Start();

        Wave.Peaks = Array.Empty<float>();
        Wave.Progress = 0;
        Wave.Dim = false;
        Wave.ShowPlayhead = true;
        WaveLabel.Text = "启动中…";
        WaveTime.Text = "00:00.0";
        TxtTime.Text = "00:00.0";

        // 候选块没了 → 面板结构变了，但重建排到首帧之后（Background 优先级比 Render 低）
        if (staleWav != null) RepaintScriptSoon();

        string recPath = _recPath;
        string recId = _recId;
        string devName = dev.Name;
        int devIndex = dev.Index;

        // ---- 慢动作（删旧文件 + 开设备）全部挪到后台 ----
        Task.Run(() =>
        {
            if (staleWav != null)
            {
                try { if (File.Exists(staleWav)) File.Delete(staleWav); } catch { }
            }

            var sw = Stopwatch.StartNew();
            Exception? err = null;
            try { _engine.Start(recPath, devIndex); }
            catch (Exception ex) { err = ex; }
            Probe("设备开(Start)", sw.Elapsed.TotalMilliseconds);

            Dispatcher.BeginInvoke(new Action(() => OnStartDone(recId, devName, prevMode, err)));
        });
    }

    /// <summary>后台"开设备"回来了：接上后面的事（异常原样带回主线程弹同样的话）。</summary>
    private void OnStartDone(string recId, string devName, Mode prevMode, Exception? err)
    {
        _startInFlight = false;

        if (err != null)
        {
            // ★ 异常路径不变：文案还是"打不开麦克风"，只是从后台搬回主线程
            _uiTimer.Stop();
            SetMode(prevMode);
            SetVerdict("r", "打不开麦克风", err.Message);
            DebugLog.Error("录音台：打不开麦克风", err);
            ShowEmptyWave();
            RepaintScriptSoon();
            return;
        }

        DebugLog.Write("record", "开始录音 " + recId, new
        {
            bindA = _pendingA, bindB = _pendingB, device = devName, file = _recPath,
        });

        // 启动还没回来用户就按了停止 —— 现在设备真开了，立刻收
        if (_stopPending)
        {
            bool d = _stopPendingDiscard;
            _stopPending = false;
            _stopPendingDiscard = false;
            StopRecording(d);
        }
    }

    private void StopRecording(bool discard, bool quiet = false)
    {
        // 启动还在路上：记一笔"回来立刻停"，界面已经先给了"停止中"的反馈
        if (_startInFlight)
        {
            _stopPending = true;
            _stopPendingDiscard |= discard;
            TxtMainDot.Text = "■";
            TxtMainLabel.Text = "停止中…";
            BtnMain.Background = BarIdle;
            return;
        }

        if (!_engine.IsRecording) return;
        if (_stopInFlight) return;

        // ==================================================
        // ★ V1.21.0：先把"停止中"画出来（纯内存），再去设备停 + 解码 + 写台账。
        //   以前这三件全在 UI 线程上按顺序做，正好卡在"按下去到看见反应"之间：
        //   实测设备停 5ms、解码 6ms、写台账 9ms，剩下 140ms 是整块重建面板 + 等一帧。
        // ==================================================
        _stopInFlight = true;
        _uiTimer.Stop();

        TxtMainDot.Text = "■";
        TxtMainLabel.Text = "停止中…";
        BtnMain.Background = BarIdle;
        TxtTime.Text = Fmt(_engine.ElapsedSec);
        Wave.ShowPlayhead = false;
        Wave.Progress = 1;
        WaveLabel.Text = "停止中…";

        string recPath = _recPath;
        string recId = _recId;

        Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            double dur = 0;
            try { dur = _engine.Stop(); } catch (Exception ex) { DebugLog.Error("录音台：停设备失败", ex); }
            Probe("设备停(Stop)", sw.Elapsed.TotalMilliseconds);

            // ★ 时序不变：设备真停 + writer 关闭之后才解码、才写台账
            sw.Restart();
            double fileDur = RecorderEngine.DurationOf(recPath);
            Probe("解码 DurationOf", sw.Elapsed.TotalMilliseconds);

            sw.Restart();
            var peaks = RecorderEngine.PeaksOf(recPath, 260);
            Probe("解码 PeaksOf", sw.Elapsed.TotalMilliseconds);

            double peakDb = -96;
            if (peaks.Length > 0)
            {
                float mx = peaks.Max();
                peakDb = mx <= 1e-5f ? -96 : 20 * Math.Log10(mx);
            }

            Dispatcher.BeginInvoke(new Action(() =>
                FinishStop(recId, recPath, dur, fileDur, peaks, peakDb, discard, quiet)));
        });
    }

    /// <summary>后台"停设备 + 解码"回来了：写台账、切候选态、放首帧。</summary>
    private void FinishStop(string recId, string recPath, double dur, double fileDur,
                            float[] peaks, double peakDb, bool discard, bool quiet)
    {
        _stopInFlight = false;

        if (discard || dur < 0.35)
        {
            try { if (File.Exists(recPath)) File.Delete(recPath); } catch { }
            _peakCache.Remove(recPath);
            _pendingA = _pendingB = null;
            _recPath = "";
            SetMode(Mode.Idle);
            ShowEmptyWave();
            RepaintScriptSoon();
            if (!quiet) SetVerdict("y", "这条太短", discard ? "已丢弃" : "不到 0.3 秒，已丢弃 —— 按空格重来");
            DebugLog.Write("record", "录音取消 " + recId, new { dur });
            return;
        }

        if (fileDur > 0.05) dur = fileDur;

        _peakCache[recPath] = peaks;

        int a, b;
        _rangeWasGuessed = false;

        if (_pendingA.HasValue && _pendingB.HasValue)
        {
            a = Math.Min(_pendingA.Value, _pendingB.Value);
            b = Math.Max(_pendingA.Value, _pendingB.Value);
        }
        else if (_selA.HasValue && _selB.HasValue)
        {
            // ★ V1.19.1 兜底：开录那一刻界面上选中的范围不许被"猜"顶掉。
            //   万一以后又有一条路径把 _pendingA/B 弄丢了，也先认看得见的选区。
            a = Math.Min(_selA.Value, _selB.Value);
            b = Math.Max(_selA.Value, _selB.Value);
        }
        else if (ChkAutoGuess.IsChecked == true)
        {
            (a, b) = GuessRange(dur);
            _rangeWasGuessed = true;
        }
        else
        {
            a = b = Math.Clamp(_cursor, 0, _doc.Sentences.Count - 1);
        }

        int n = _doc.Sentences.Count;
        a = Math.Clamp(a, 0, n - 1);
        b = Math.Clamp(b, 0, n - 1);

        var take = new RecordingTake
        {
            Id = recId,
            A = a,
            B = b,
            File = "takes/" + recId + ".wav",
            DurSec = Math.Round(dur, 2),
            PeakDb = Math.Round(peakDb, 1),
            CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
        };

        // 还没确认：挂进台账当"候选"，不动任何已有绑定
        _store!.Data.Takes.Add(take);
        _store.Data.ScriptStamp = _doc.Stamp;

        var sw = Stopwatch.StartNew();
        _store.Save();
        Probe("写台账 Save", sw.Elapsed.TotalMilliseconds);

        _pendingTake = take;
        _activeTake = take;
        _selA = a;
        _selB = b;
        _cursor = a;
        _pendingA = _pendingB = null;

        RebuildDoneMap(take.Id);
        SetMode(Mode.Candidate);        // 按钮/提词在这一帧就变（很便宜）
        UpdateDocStat();
        UpdateVerdict(take);

        Wave.Peaks = peaks;
        Wave.Dim = false;
        Wave.Progress = 1;
        Wave.ShowPlayhead = false;
        WaveLabel.Text = TakeName(take) + " · 待确认 · " + dur.ToString("F1") + " 秒";
        WaveTime.Text = Fmt(dur);
        ScrollTo(a);

        // ★ 全量重建（120 句面板 + 已录列表）排到首帧之后：它才是那 140ms 的大头
        RepaintScriptSoon();

        DebugLog.Write("record", "录完 " + take.Id, new
        {
            a, b, dur = take.DurSec, peakDb = take.PeakDb, guessed = _rangeWasGuessed,
        });

        if (ChkAutoPlay.IsChecked == true) PlayActive();
    }

    /// <summary>
    /// 把"整块重建"排到首帧之后（DispatcherPriority.Background 比 Render 低一级）。
    /// 用户按下去要的第一帧是"状态变了"，不是"120 句全画好了"。
    /// </summary>
    private void RepaintScriptSoon()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_loading || _doc.IsEmpty) return;
            var sw = Stopwatch.StartNew();
            BuildScriptPanel();
            PaintScript();
            BuildTakeList();
            UpdateDocStat();
            Probe("界面重排(BuildScriptPanel+BuildTakeList)", sw.Elapsed.TotalMilliseconds);
        }));
    }

    private (int a, int b) GuessRange(double dur)
    {
        int n = _doc.Sentences.Count;
        int start = Math.Clamp(_cursor, 0, n - 1);

        if (_done.ContainsKey(start))
        {
            int probe = start;
            while (probe < n && _done.ContainsKey(probe)) probe++;
            if (probe < n) start = probe;
        }

        double rate = _store?.LearnedRate(_doc) ?? 4.3;
        double budget = Math.Max(1, dur * rate);

        double acc = 0;
        int end = start;
        for (int i = start; i < n; i++)
        {
            int c = _doc.Sentences[i].Chars;

            // ★ V1.19.1：只有"加上这一句更接近预算"才把它算进来。
            //   旧版是"一直累加到超过预算才停"，最后那句常常是被硬塞进来的：
            //   念了 1 句 20 字、按语速预算 21.5 字 → 第一句还差一点点，
            //   于是再吞第二句（+15 字）→ 莫名多绑一句。这正是"重录台词变多"的放大器。
            if (i > start && Math.Abs(acc + c - budget) > Math.Abs(acc - budget)) break;

            acc += c;
            end = i;
            if (acc >= budget) break;
        }
        return (start, end);
    }

    private void UpdateVerdict(RecordingTake take)
    {
        int chars = _doc.CharsBetween(take.A, take.B);
        double speed = take.DurSec > 0.1 ? chars / take.DurSec : 0;

        if (take.PeakDb < -50)
        {
            SetVerdict("r", "没声音", $"{take.PeakDb:F0} dB · 检查 WO Mic 客户端是不是连上了");
            return;
        }

        if (speed < 2.6)
        {
            SetVerdict("y", "听一下", $"语速 {speed:F1} 字/秒 偏慢 —— 停顿多，或者念漏了");
            return;
        }

        if (speed > 6.5)
        {
            SetVerdict("y", "听一下", $"语速 {speed:F1} 字/秒 偏快 —— 可能漏字或口胡");
            return;
        }

        string tail = _rangeWasGuessed ? " · 范围是猜的，可改" : "";
        SetVerdict("g", "这段可以", $"{chars} 字 · 语速 {speed:F1} 字/秒 · {take.DurSec:F1} 秒{tail}");
    }

    private void SetVerdict(string kind, string tag, string text)
    {
        TxtVerdict.Text = text;

        if (string.IsNullOrEmpty(tag))
        {
            VerdictTagHost.Visibility = Visibility.Collapsed;
            return;
        }

        VerdictTagHost.Visibility = Visibility.Visible;
        TxtVerdictTag.Text = tag;

        switch (kind)
        {
            case "g":
                TxtVerdictTag.Foreground = TagGreenFg;
                VerdictTagHost.Background = TagGreenBg;
                break;
            case "y":
                TxtVerdictTag.Foreground = TagYellowFg;
                VerdictTagHost.Background = TagYellowBg;
                break;
            case "r":
                TxtVerdictTag.Foreground = TagRedFg;
                VerdictTagHost.Background = TagRedBg;
                break;
            case "b":
                TxtVerdictTag.Foreground = TagBlueFg;
                VerdictTagHost.Background = TagBlueBg;
                break;
            default:
                TxtVerdictTag.Foreground = Freeze(0x8B, 0x93, 0xA1);
                VerdictTagHost.Background = Freeze(0x23, 0x2A, 0x33);
                break;
        }
    }

    // ========================================================
    // 试听
    // ========================================================

    private void PlayActive()
    {
        if (_mode == Mode.Recording || _activeTake == null) return;

        string path = TakePath(_activeTake);
        if (!File.Exists(path)) return;

        try
        {
            _modeBeforePlay = _mode;
            _engine.Play(path);
        }
        catch (Exception ex)
        {
            SetVerdict("r", "放不出来", ex.Message);
            return;
        }

        SetMode(Mode.Playing);
        Wave.Peaks = GetPeaks(_activeTake);
        Wave.Dim = false;
        Wave.Progress = 0;
        Wave.ShowPlayhead = true;
        WaveLabel.Text = TakeName(_activeTake) + " · 回放中 · " + _activeTake.DurSec.ToString("F1") + " 秒";
        _uiTimer.Start();
    }

    private void StopPlayback()
    {
        _suppressPlaybackEnd = true;
        _engine.StopPlay();
        _uiTimer.Stop();

        if (_mode == Mode.Playing) SetMode(_modeBeforePlay);
        _suppressPlaybackEnd = false;

        Wave.ShowPlayhead = false;
        Wave.Progress = 1;
        UpdateButtons();
    }

    private void OnPlaybackEnded()
    {
        if (_suppressPlaybackEnd) return;
        if (_mode != Mode.Playing) return;

        _engine.StopPlay();
        _uiTimer.Stop();

        SetMode(_modeBeforePlay);
        Wave.Progress = 1;
        Wave.ShowPlayhead = false;
        WaveLabel.Text = _activeTake != null
            ? TakeName(_activeTake) + " · " + _activeTake.DurSec.ToString("F1") + " 秒"
            : "还没有录";
        UpdateButtons();
    }

    private void UiTimer_Tick(object? sender, EventArgs e)
    {
        if (_mode == Mode.Recording)
        {
            double db = _engine.LevelDb;
            TxtTime.Text = Fmt(_engine.ElapsedSec);
            WaveTime.Text = Fmt(_engine.ElapsedSec);
            PaintMeter(db);

            // ★ V1.21.0：峰值序列没变就不重采样。以前每 90ms 复制一遍上万 float 再全量
            //   重采样，纯属和按键抢 UI 线程（录音时打键的"顿一下"有它一份）。
            int version = _engine.LiveVersion;
            if (version != _liveSeen)
            {
                _liveSeen = version;
                var live = _engine.SnapshotLivePeaks();
                Wave.Peaks = RecorderEngine.Resample(live, 260);
                Wave.Dim = false;
                Wave.Progress = 1;
                Wave.ShowPlayhead = true;
            }        }
        else if (_mode == Mode.Playing)
        {
            double pos = _engine.PlayPositionSec;
            double total = _engine.PlayTotalSec;
            TxtTime.Text = Fmt(pos);
            WaveTime.Text = Fmt(pos);
            Wave.Progress = total > 0.05 ? pos / total : 0;
            Wave.ShowPlayhead = true;

            double db = _engine.LevelDb;
            if (db > -90) PaintMeter(db);
        }
        else
        {
            _uiTimer.Stop();
        }
    }

    private void PaintMeter(double db)
    {
        TxtDb.Text = db <= -95 ? "-96" : db.ToString("F0");

        double ratio = Math.Clamp((db + 60) / 60, 0, 1);
        MeterFill.Width = Math.Max(0, ratio * MeterHost.Width);
        MeterFill.Background = db < -45 ? BarRec : BarGreen;
    }

    // ========================================================
    // 确认 / 扔掉 / 撤销
    // ========================================================

    private void ConfirmBind()
    {
        if (_mode != Mode.Candidate || _pendingTake == null) return;

        var take = _pendingTake;

        _undo = new UndoSnap
        {
            TakeId = take.Id,
            PrevA = take.A,
            PrevB = take.B,
            WasConfirm = true,
            DeadIds = _store!.Data.Takes
                .Where(x => !x.Dead && x.Id != take.Id && x.Overlaps(take.A, take.B))
                .Select(x => x.Id).ToList(),
        };

        _store.Activate(take);
        _store.Save();

        _pendingTake = null;
        _activeTake = take;
        _rangeWasGuessed = false;
        RebuildDoneMap();

        // ★ 绑定后自动推进：选区落到"下一句还没录的"
        var next = NextUnrecorded(take.B + 1);
        if (next.HasValue)
        {
            _selA = _selB = next.Value;
            _cursor = next.Value;
        }
        else
        {
            _selA = _selB = null;
            _cursor = _doc.Sentences.Count - 1;
        }

        SetMode(Mode.Idle);
        PaintAll();
        ShowTakeWave(take);

        if (next.HasValue)
            SetVerdict("g", "绑好了", TakeName(take) + " · 选区已跳到下一句，按空格接着录");
        else
            SetVerdict("g", "全部录完了", $"{_done.Count} / {_doc.Sentences.Count} 句 —— 都绑好了");

        ScrollTo(_cursor);
        DebugLog.Write("record", "确认绑定 " + take.Id, new { take.A, take.B, cursor = _cursor });
    }

    private void DiscardCandidate()
    {
        if (_mode != Mode.Candidate || _pendingTake == null || _store == null) return;

        // ★ V1.19.1：扔掉的是"声音"，不是"台词"。
        //   先把这条原本绑的几句记下来 —— 旧版连选区一起清成 null，
        //   于是按 Esc 之后「按空格重录」、或候选态直接点「重录这条」，
        //   都变成没有范围，只能靠猜，猜出来就多绑一句。
        int keepA = _pendingTake.A, keepB = _pendingTake.B;

        string wav = TakePath(_pendingTake);
        _peakCache.Remove(wav);
        try { if (File.Exists(wav)) File.Delete(wav); } catch { }

        _store.Data.Takes.Remove(_pendingTake);
        _store.Save();

        _pendingTake = null;
        _activeTake = null;
        _rangeWasGuessed = false;
        _selA = keepA;
        _selB = keepB;
        _cursor = keepA;
        RebuildDoneMap();

        SetMode(Mode.Idle);
        PaintAll();
        ShowEmptyWave();
        DebugLog.Write("record", "扔掉候选录音（未确认，无痕迹）", new { keepA, keepB });
    }

    private void UndoLast()
    {
        if (_undo == null || _store == null) return;

        // ★ 撤销"删除"：那条整个放回去（wav 从 _deleted 搬回 takes）
        if (_undo.WasDelete && _undo.Deleted != null)
        {
            var dt = _undo.Deleted;

            if (_undo.MovedWav.Length > 0 && File.Exists(_undo.MovedWav))
            {
                try
                {
                    Directory.CreateDirectory(_store.TakesDir);
                    File.Move(_undo.MovedWav, TakePath(dt));
                }
                catch (Exception ex)
                {
                    DebugLog.Write("record", "撤销删除时搬 wav 失败", new { dt.Id, msg = ex.Message });
                }
            }

            if (!_store.Data.Takes.Contains(dt))
            {
                int at = Math.Clamp(_undo.DeletedIndex, 0, _store.Data.Takes.Count);
                _store.Data.Takes.Insert(at, dt);
            }
            dt.Dead = false;

            _undo = null;
            _armTimer.Stop();
            _armDeleteId = "";
            _store.Save();
            RebuildDoneMap();

            _activeTake = dt;
            _selA = dt.A;
            _selB = dt.B;
            _cursor = dt.A;

            SetMode(Mode.Idle);
            PaintAll();
            ShowTakeWave(dt);
            SetVerdict("b", "已撤销", TakeName(dt) + " 回来了");
            DebugLog.Write("record", "撤销删除 " + dt.Id);
            return;
        }

        var take = _store.Data.Takes.FirstOrDefault(t => t.Id == _undo.TakeId);
        if (take == null) { _undo = null; UpdateButtons(); return; }

        foreach (var id in _undo.DeadIds)
        {
            var dead = _store.Data.Takes.FirstOrDefault(t => t.Id == id);
            if (dead != null) dead.Dead = false;
        }

        if (_undo.WasConfirm)
        {
            // 回到"待确认"：这条重新挂起，计数和已录列表都退回去
            _pendingTake = take;
            _activeTake = take;
            _selA = take.A;
            _selB = take.B;
            _cursor = take.A;
            RebuildDoneMap(take.Id);
            _undo = null;
            _store.Save();

            SetMode(Mode.Candidate);
            PaintAll();
            ShowTakeWave(take);
            SetVerdict("b", "已撤销", "回到待确认 —— 回车重新绑，或 Esc 扔掉");
        }
        else
        {
            take.A = _undo.PrevA;
            take.B = _undo.PrevB;
            RebuildDoneMap();
            _undo = null;
            _store.Save();

            SetMode(Mode.Idle);
            PaintAll();
            ShowTakeWave(take);
            SetVerdict("b", "已撤销", TakeName(take) + " 的绑定已回到上一步");
        }

        DebugLog.Write("record", "撤销 " + take.Id);
    }

    // ========================================================
    // 重录
    // ========================================================

    private void Redo()
    {
        if (_mode == Mode.Recording || _mode == Mode.EditBind) return;
        if (_mode == Mode.Playing) StopPlayback();

        int a, b;
        if (_mode == Mode.Candidate && _pendingTake != null) { a = _pendingTake.A; b = _pendingTake.B; }
        else if (_selA.HasValue && _selB.HasValue) { a = Math.Min(_selA.Value, _selB.Value); b = Math.Max(_selA.Value, _selB.Value); }
        else if (_activeTake != null) { a = _activeTake.A; b = _activeTake.B; }
        else { a = _cursor; b = _cursor; }

        _selA = a;
        _selB = b;
        _cursor = a;
        _rangeWasGuessed = false;     // ★ 重录是明确范围，不再挂"猜的"标记

        // ★ V1.21.0：这里原来 PaintAll()（整块重建 120 句面板）再 StartRecording()，
        //   两笔重活叠在按键当口。现在只刷"便宜的那几样"，整块重建排到首帧之后。
        UpdateButtons();
        PaintScript();
        UpdateDocStat();
        RepaintScriptSoon();

        DebugLog.Write("record", "重录", new { a, b, from = _mode.ToString() });
        StartRecording();
    }

    // ========================================================
    // 波形
    // ========================================================

    private void ShowTakeWave(RecordingTake take)
    {
        Wave.Peaks = GetPeaks(take);
        Wave.Dim = false;
        Wave.Progress = 1;
        Wave.ShowPlayhead = false;
        WaveLabel.Text = TakeName(take) + " · " + take.DurSec.ToString("F1") + " 秒";
        WaveTime.Text = Fmt(take.DurSec);
        UpdateButtons();
    }

    private void ShowEmptyWave()
    {
        Wave.Peaks = Array.Empty<float>();
        Wave.Dim = true;
        Wave.Progress = 1;
        Wave.ShowPlayhead = false;
        WaveLabel.Text = "还没有录";
        WaveTime.Text = "00:00.0";
    }

    private float[] GetPeaks(RecordingTake take)
    {
        string path = TakePath(take);
        if (_peakCache.TryGetValue(path, out var cached)) return cached;
        if (!File.Exists(path)) return Array.Empty<float>();

        var peaks = RecorderEngine.PeaksOf(path, 260);
        _peakCache[path] = peaks;
        return peaks;
    }

    private string TakePath(RecordingTake take)
        => _store == null ? "" : _store.WavPath(take);

    // ========================================================
    // 映射 / 计数
    // ========================================================

    private void RebuildDoneMap(string? excludeId = null)
    {
        _done = _store?.BuildDoneMap(_doc.Sentences.Count, excludeId) ?? new Dictionary<int, string>();
        UpdateDocStat();
    }

    private void UpdateDocStat()
    {
        if (TxtDocStat == null) return;
        TxtDocStat.Text = $"{_done.Count} / {_doc.Sentences.Count} 句";
    }

    private static string Fmt(double sec)
    {
        if (sec < 0) sec = 0;
        int m = (int)(sec / 60);
        double s = sec - m * 60;
        return $"{m:00}:{s:00.0}";
    }

    // ========================================================
    // 设备 / 开关
    // ========================================================

    private void RefreshDevices()
    {
        var list = RecorderEngine.AudioInputDevices();

        CmbDevice.ItemsSource = null;
        CmbDevice.ItemsSource = list;

        if (list.Count == 0)
        {
            SetVerdict("r", "没找到麦克风", "插上麦克风或连上 WO Mic 客户端，再点「刷新」");
            return;
        }

        string want = _store?.Data.LastDevice ?? "";
        int idx = list.FindIndex(d => string.Equals(d.Name, want, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) idx = list.FindIndex(d => d.Name.Contains("WO Mic", StringComparison.OrdinalIgnoreCase));
        if (idx < 0) idx = 0;

        CmbDevice.SelectedIndex = idx;
    }

    private void CmbDevice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _store == null || CmbDevice.SelectedItem is not AudioInputDevice dev) return;
        if (_store.Data.LastDevice == dev.Name) return;

        _store.Data.LastDevice = dev.Name;
        SaveStore();
        DebugLog.Write("record", "选中麦克风：" + dev.Name);
    }

    private void BtnRefreshDevices_Click(object sender, RoutedEventArgs e)
    {
        RefreshDevices();
        SetVerdict("", "", "已刷新设备列表");
    }

    private void ChkAutoPlay_Changed(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        _store.Data.AutoPlay = ChkAutoPlay.IsChecked == true;
        SaveStore();
    }

    private void ChkAutoGuess_Changed(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        _store.Data.AutoGuess = ChkAutoGuess.IsChecked == true;
        SaveStore();
    }

    private void SaveStore()
    {
        if (_loading) return;
        try { _store?.Save(); }
        catch (Exception ex) { DebugLog.Error("录音台：写 record.json 失败", ex); }
    }

    private void BtnReloadScript_Click(object sender, RoutedEventArgs e)
    {
        if (_mode == Mode.Recording) return;

        _projectDir = "";
        EnsureLoaded();

        if (!_doc.IsEmpty)
            SetVerdict("", "", $"稿子已重读：{_doc.Sentences.Count} 句");
    }

    private void BtnGoScript_Click(object sender, RoutedEventArgs e)
    {
        WorkbenchWindow.FindOwner(this)?.GoTo(NavTree.Ids.Script);
    }

    // ========================================================
    // 按钮 / 快捷键
    // ========================================================

    private void BtnMain_Click(object sender, RoutedEventArgs e)
    {
        if (_mode == Mode.Recording) StopRecording(false);
        else if (_mode == Mode.Playing) StopPlayback();
        else if (_mode == Mode.EditBind) return;
        else StartRecording();
    }

    private void BtnPlay_Click(object sender, RoutedEventArgs e)
    {
        if (_mode == Mode.Playing) StopPlayback();
        else PlayActive();
    }

    private void BtnRedo_Click(object sender, RoutedEventArgs e) => Redo();

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        if (_mode == Mode.EditBind) SaveEditBind();
        else ConfirmBind();
    }

    private void BtnDiscard_Click(object sender, RoutedEventArgs e) => DiscardCurrent();

    private void BtnUndo_Click(object sender, RoutedEventArgs e) => UndoLast();

    private void DiscardCurrent()
    {
        if (_mode == Mode.Recording) { StopRecording(discard: true); return; }
        if (_mode == Mode.Playing && _modeBeforePlay is Mode.Candidate or Mode.EditBind) StopPlayback();

        if (_mode == Mode.EditBind) { CancelEditBind(); return; }

        if (_mode == Mode.Candidate)
        {
            DiscardCandidate();
            SetVerdict("", "", "这条扔掉了 —— 按空格重录");
        }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (_doc.IsEmpty) { base.OnPreviewKeyDown(e); return; }

        switch (e.Key)
        {
            case Key.Space:
                if (_mode == Mode.Recording) StopRecording(false);
                else if (_mode == Mode.Playing) StopPlayback();
                else if (_mode == Mode.EditBind) { /* 改绑中不录 */ }
                else StartRecording();
                e.Handled = true;
                break;

            case Key.Enter:
                if (_mode == Mode.Candidate) ConfirmBind();
                else if (_mode == Mode.EditBind) SaveEditBind();
                else if (_mode == Mode.Playing && _modeBeforePlay == Mode.Candidate && _pendingTake != null)
                {
                    StopPlayback();
                    ConfirmBind();
                }
                e.Handled = true;
                break;

            case Key.R:
                if (_mode != Mode.Recording) Redo();
                e.Handled = true;
                break;

            case Key.P:
                if (_mode == Mode.Playing) StopPlayback();
                else if (_mode != Mode.Recording) PlayActive();
                e.Handled = true;
                break;

            case Key.Escape:
                if (_armDeleteId.Length > 0) { DisarmDelete(); e.Handled = true; break; }
                if (_mode == Mode.Recording) StopRecording(discard: true);
                else if (_mode == Mode.Playing) StopPlayback();
                else DiscardCurrent();
                e.Handled = true;
                break;

            case Key.Z when Keyboard.Modifiers == ModifierKeys.Control:
                UndoLast();
                e.Handled = true;
                break;

            // ★ Delete 键 = 删掉当前选中的那条（同样按两下；Esc 可以取消这次删除）
            case Key.Delete:
                if (_mode == Mode.Idle && _activeTake != null) OnDeleteClicked(_activeTake);
                e.Handled = true;
                break;

            case Key.Down:
                if (_mode is Mode.Idle) MoveCursor(1);
                e.Handled = true;
                break;

            case Key.Up:
                if (_mode is Mode.Idle) MoveCursor(-1);
                e.Handled = true;
                break;

            default:
                base.OnPreviewKeyDown(e);
                break;
        }
    }

    private void MoveCursor(int delta)
    {
        if (_doc.IsEmpty || _mode != Mode.Idle) return;

        int n = _doc.Sentences.Count;
        int next = Math.Clamp(_cursor + delta, 0, n - 1);

        _cursor = next;
        _selA = _selB = next;

        var take = TakeAt(next);
        _activeTake = take is null ? null : take;

        PaintAll();
        if (take != null) ShowTakeWave(take);
        else ShowEmptyWave();
        ScrollTo(next);
    }
}
