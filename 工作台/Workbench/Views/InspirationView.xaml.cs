// ============================================================
// InspirationView.xaml.cs - 灵感池
// ============================================================
//
// 【为什么「灵感」不做成一级导航里一个空壳】
//   空壳菜单项是会骗人的：点进去什么都没有，就再也不点了。
//   所以这里让它真能干活：记一条 → 想做了 → 一键立项 → 进项目开工。
//   立项之后这条灵感就从灵感区移出（条目仍留在 inspiration.json 里，删除另算），不会重复立。
// ============================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using LiteCut.Workbench.Navigation;
using LiteCut.Workbench.Project;
using LiteCut.Workbench.Ui;

namespace LiteCut.Workbench.Views;

public partial class InspirationView : UserControl, INavPage
{
    private readonly List<InspirationItem> _items = new();
    private readonly List<InspirationRow> _rows = new();

    public InspirationView()
    {
        InitializeComponent();
        ListItems.ItemsSource = _rows;
        Loaded += (s, e) => Refresh();
    }

    public void OnEnter() => Refresh();

    public void OnLeave() { }

    // ========================================================
    // 刷新
    // ========================================================

    public void Refresh()
    {
        _items.Clear();
        _items.AddRange(InspirationStore.Load());
        Rebuild();
    }

    private void Rebuild()
    {
        _rows.Clear();

        // ★ 只把「待立项」的放进列表。
        //   _items 仍是全量（保存时已立项的条目不会丢），但立过项的不该再占灵感区一行 ——
        //   它已经在「进行中」里是个正经项目了。以前这条靠 BuildRow 把副标题改成
        //   「已立项 · 日期」硬留着，于是用户看到的就是「立项了还挂在灵感区」。
        foreach (var it in PendingOnly(_items)) _rows.Add(BuildRow(it));

        ListItems.ItemsSource = null;
        ListItems.ItemsSource = _rows;

        bool empty = _rows.Count == 0;
        TxtEmpty.Text = empty ? EmptyTextOf(_items) : DefaultEmptyText;
        TxtEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ScrollList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    private static InspirationRow BuildRow(InspirationItem it)
    {
        // 走到这里的只可能是待立项的条目（过滤在 Rebuild 里），所以副标题统一是「记于 …」。
        return new InspirationRow
        {
            Id = it.Id,
            Title = it.Title,
            Note = string.IsNullOrWhiteSpace(it.Note) ? "" : it.Note,
            NoteVisibility = string.IsNullOrWhiteSpace(it.Note)
                ? Visibility.Collapsed : Visibility.Visible,
            Meta = $"记于 {it.CreatedAt:yyyy-MM-dd HH:mm}",
        };
    }

    // ========================================================
    // 过滤口径（纯函数：列表只吃 PendingOnly 那一份，保存仍用全量 _items）
    // ========================================================

    /// <summary>待立项 = 还没指向任何项目目录。</summary>
    public static bool IsPending(InspirationItem it)
        => string.IsNullOrWhiteSpace(it.ProjectDir);

    /// <summary>已立项（哪怕项目文件夹后来被用户手动删了 —— 数据还在，只是目录没了）。</summary>
    public static bool IsCreated(InspirationItem it) => !IsPending(it);

    /// <summary>
    /// 只留待立项的条目。
    /// ★ 只影响「显示」，不碰数据：inspiration.json 里一条都不删，已立项的条目连 ProjectDir 一起原样留着。
    ///   （删了正文/说明就找不回来，也没法回退；「移动不是删除」的落地方式就是「数据留着、列表里移出」。）
    /// </summary>
    public static List<InspirationItem> PendingOnly(IEnumerable<InspirationItem> items)
        => items.Where(IsPending).ToList();

    /// <summary>已立项、但项目文件夹已经找不到的条数。</summary>
    public static int CountMissingProjectDir(IEnumerable<InspirationItem> items)
        => items.Count(i => IsCreated(i) && !Directory.Exists(i.ProjectDir));

    // ========================================================
    // 空态文案
    // ========================================================
    //
    // 列表空了，用户心里只有一个问题：「我的灵感是不是被删了？」
    // 所以文案不许只说「没有灵感了」：要说清还剩几条、在哪儿能看到，文件夹没了也别含糊过去。

    /// <summary>一条灵感都没有时的原话（和 XAML 里的出厂文案一致）。</summary>
    private const string DefaultEmptyText = "还没有灵感。\n\n点右上角「＋ 记一条灵感」开始。";

    private static string EmptyTextOf(IReadOnlyCollection<InspirationItem> items)
    {
        int created = items.Count(IsCreated);
        if (created == 0) return DefaultEmptyText;

        int missing = CountMissingProjectDir(items);
        string text = $"没有待立项的灵感了。\n\n已立项 {created} 条在「进行中」，去那边打开或继续做 —— 灵感池里一条都没删。";
        if (missing > 0)
            text += $"\n\n其中 {missing} 条的项目文件夹已找不到（正文还在灵感池里，没丢）。";
        return text;
    }

    // ========================================================
    // 给无头验证读的只读出口
    // ========================================================
    //
    // 为什么开这两个属性：x:Name 生成的控件字段默认 internal，工程外的验证程序读不到；
    // 把整个控件提 public 又太宽。只开「结果」，不开控件 —— 和 工具\根目录守卫验证 同一做法。

    /// <summary>当前列表里真正显示的几行（只读快照，给断言用）。</summary>
    public IReadOnlyList<InspirationRow> VisibleRows => _rows;

    /// <summary>当前空态文案（列表非空时是出厂那句，不影响）。</summary>
    public string EmptyMessage => TxtEmpty.Text;

    // ========================================================
    // 操作
    // ========================================================

    private WorkbenchWindow? Shell => WorkbenchWindow.FindOwner(this);

    /// <summary>
    /// 写回灵感池，失败时**说清它没成功**。返回是否真的写进了磁盘。
    ///
    /// 【为什么要有这一个私有方法】
    ///   以前三处（记一条 / 立项 / 删除）都是 <c>InspirationStore.Save(_items);</c> 裸调：
    ///   写失败（磁盘满、文件被网盘/杀毒占着）界面照样说"已记下这条灵感"，
    ///   下次打开却是空的 —— 用户以为存住了。现在统一在这里判结果、统一文案。
    ///
    /// 【文案要说清三件事】
    ///   ① 没保存成功（不是"稍后再试"这种含糊话）；
    ///   ② 常见原因（磁盘空间 / 文件被占用）；
    ///   ③ 清单还在界面上没丢 —— 这是用户最关心的，也确实是事实（内存里的 _items 没动）。
    /// </summary>
    /// <param name="action">这一次想干什么（"这条灵感" / "立项记录" / "这次删除"），用于拼话。</param>
    private bool SaveAll(string action)
    {
        if (InspirationStore.Save(_items)) return true;

        const string detail =
            "灵感池文件（%APPDATA%\\翊瑄的工作台\\inspiration.json）没能写进磁盘。\n\n" +
            "常见原因有两个：\n" +
            "  ① 磁盘空间不够（尤其是系统盘 / C 盘）；\n" +
            "  ② 文件被别的程序占着：网盘同步（OneDrive / 坚果云）、杀毒软件、正在编辑它的 Obsidian。\n\n" +
            "清单还在界面上，没有丢 —— 但现在它只在内存里。\n" +
            "处理完上面任意一条之后再操作一次，就能存进去了；在这之前别关程序。";

        MessageBox.Show(
            $"{action}没保存成功。\n\n{detail}",
            "灵感池没保存", MessageBoxButton.OK, MessageBoxImage.Warning);

        Shell?.Status($"⚠ 灵感池保存失败 —— {action}只在内存里，清单还在界面上没丢，别关程序");

        return false;
    }

    private void BtnAdd_Click(object sender, RoutedEventArgs e)
    {
        string? title = TextPrompt.Show(Shell, "记一条灵感", "想法是什么：");
        if (title == null) return;

        string? note = TextPrompt.Show(Shell, "补充说明", "想细说点什么（可以留空直接确定）：", "");

        _items.Insert(0, new InspirationItem
        {
            Title = title,
            Note = note ?? "",
            CreatedAt = DateTime.Now,
        });

        // 先刷界面再判结果：写失败时这条也得留在列表上（"清单没丢"才不是空话）
        bool saved = SaveAll("这条灵感");
        Rebuild();

        // 写失败时不许说"已记下" —— 那是在骗人
        if (saved) Shell?.Status("已记下这条灵感");
    }

    private void BtnCreate_Click(object sender, RoutedEventArgs e)
    {
        var it = ItemOf(sender);
        if (it == null) return;

        // 立项（建项目 + 记下 ProjectDir + 写回 + 立刻刷新列表）。点按钮与无头验证走同一条路。
        var (created, saved) = CreateProjectFor(it);
        if (created == null) return;

        // 项目文件夹是真的建好了 —— 先把用户带进去，别让他以为"没立成"再点一次。
        try
        {
            Shell?.OpenProject(created);
        }
        catch (Exception ex)
        {
            // 目录已经建好、账也记了，打开失败不等于没立项 —— 文案要说清，别让用户重立一次变「项目 (2)」
            MessageBox.Show("项目文件夹建好了，但打开它时出错：" + ex.Message, "立项",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // 再判账本：写失败时"已立项"这句不能说，红字会盖掉上面那句"已打开项目"
        if (saved) Shell?.Status($"已立项：{created.Name}");
    }

    /// <summary>
    /// 把一条灵感变成项目，并**立刻**把它从灵感区列表里移出。返回建成的项目与"账有没有真写进磁盘"。
    ///
    /// 【为什么单独抽成一个方法】
    ///   这张卡要证的就是「立项当刻那条就从列表消失、不用离开页面再回来」，而这句话
    ///   只有把「建项目 → 记 ProjectDir → 写回 → Rebuild」当成一个整体才说得清：
    ///   以前 BtnCreate_Click 里少了最后那步 Rebuild，同页停留时那一行还挂着，只能靠离开再回来才变。
    ///   抽出来之后，界面点「立项」和无头验证调的是同一段代码，验证不是另写一份假流程。
    ///
    /// 【顺序为什么是「先写回、再刷新」】
    ///   刷新只改内存里的行，不看磁盘；先写回才能保证刷新出去的状态和 JSON 一致。
    ///   写失败也照样刷新：项目目录已经建出来了，这时候还留着「立项」按钮，用户再点一次就会变成「项目 (2)」。
    ///   写失败由 SaveAll 弹框说清「没保存成功、清单还在」，不在这里重复。
    ///
    /// 【对已立项条目返回 null】
    ///   立过项的不再出现在列表里（Rebuild 已过滤），正常点不到；这里做兜底，绝不重复立项。
    /// </summary>
    /// <param name="it">要立项的那条灵感（必须还没立过项）。</param>
    public (ProjectRef? created, bool saved) CreateProjectFor(InspirationItem it)
    {
        if (it == null) return (null, false);

        // ★ 按 Id 拿「列表里的那一条」，不要直接改传进来的对象。
        //   界面点按钮时传的就是 _items 里的同一个对象，所以这步等于没变；
        //   但调用方给的也可能是刚从磁盘读出来的副本（无头验证就是这样）——
        //   改副本不会进 SaveAll 写的那份 _items，结果就是「项目建出来了、账没记上」。
        InspirationItem? target = _items.FirstOrDefault(i => i.Id == it.Id);
        if (target == null || !IsPending(target)) return (null, false);

        ProjectRef r;
        try
        {
            r = ProjectStore.Create(target.Title, target.Channel, target.Note);
            target.ProjectDir = r.Dir;
        }
        catch (Exception ex)
        {
            MessageBox.Show("立项失败：" + ex.Message, "立项",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
            return (null, false);
        }

        bool saved = SaveAll("这条灵感的立项记录");

        // ★ 立项当刻就刷：不需要离开这一页再回来
        Rebuild();

        return (r, saved);
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        var it = ItemOf(sender);
        if (it == null) return;

        _items.Remove(it);
        SaveAll("这次删除");
        Rebuild();
    }

    private InspirationItem? ItemOf(object sender)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not InspirationRow row) return null;
        return _items.FirstOrDefault(i => i.Id == row.Id);
    }

    // ========================================================
    // 列表行（只用于绑定显示）
    // ========================================================

    public sealed class InspirationRow
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string Note { get; set; } = "";
        public Visibility NoteVisibility { get; set; } = Visibility.Collapsed;
        public string Meta { get; set; } = "";
    }
}
