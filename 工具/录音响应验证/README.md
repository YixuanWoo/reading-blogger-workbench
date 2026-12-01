# 录音响应验证（RecordingLatencyVerify）

录音台"按下去多久才有反应"的度量工具。**它不评测功能好坏，只量毫秒。**

## 量的到底是什么

| 项 | 口径 |
|---|---|
| 起点 | 按键进入 `RecordingDeskView.OnPreviewKeyDown` 的那一行（本工具用**真 WPF 路由事件**打键，不调私有方法，走的是用户按下去的同一条路） |
| 终点 | 状态变化后的**下一帧** `CompositionTarget.Rendering` 回调（不是"命令返回时间"） |
| 单位 | 毫秒，1 位小数 |
| 三个动作 | 空格开始录音 / 空格停止（用户口中的"暂停"）/ R 重录 |

终点是"WPF 开始画这一帧"的时刻，后面还有一次上屏（vsync，60Hz 下最多 16.7ms）。
所以人眼感觉到的延迟 ≈ 表里的数字 + 最多一帧。

## 跑法

必须先把数据目录钉到 `%TEMP%` 下的隔离目录（不设的话工具直接拒绝运行，退出码 2）：

```powershell
cd D:\工作台工程\工作台
$env:LITECUT_DATA_DIR = "$env:TEMP\rl-iso-<自己起个名>"
dotnet build 工具\录音响应验证\RecordingLatencyVerify.csproj -c Release
工具\录音响应验证\bin\Release\net8.0-windows\RecordingLatencyVerify.exe --mode fake --samples 9 --out <CSV 绝对路径>
```

参数：`--mode real|fake`、`--samples N`（默认 9）、`--out <csv>`、`--start-delay 40`、`--stop-delay 60`。

跑完打印「通过 N 项，失败 M 项」，末行前还会打印三个动作的最小/中位/最大。

## 两种引擎口径

- `--mode real`：真 `RecorderEngine` + 本机麦克风（WO Mic Device）。看的是用户真实体验。
- `--mode fake`：注入假引擎（`Start`/`Stop` 按配置睡固定毫秒），把"设备耗时"和"界面耗时"分开算。
  生产默认仍然是真引擎，假引擎只在本工具里。

## 修复前 / 修复后怎么复跑

修复前的 HEAD 还没有 `IRecorderEngine` 接口，假引擎没地方挂，所以用 `NoFake` 开关把 `FakeEngine.cs` 摘掉：

```powershell
# 修复前（未改一行代码的 HEAD，只有 real 口径）
dotnet build 工具\录音响应验证\RecordingLatencyVerify.csproj -c Release -p:NoFake=true
工具\录音响应验证\bin\Release\net8.0-windows\RecordingLatencyVerify.exe --mode real --samples 9 --out <修复前.csv>

# 修复后（两种口径都行）
dotnet build 工具\录音响应验证\RecordingLatencyVerify.csproj -c Release
RecordingLatencyVerify.exe --mode fake --samples 9 --out <修复后.csv>
RecordingLatencyVerify.exe --mode real --samples 9 --out <修复后-real.csv>
```

同一个 `Program.cs`、同一套测量逻辑，只换编译开关 —— 这样"修复前"的数字不是另写的脚本量出来的。

## 输出

- 主 CSV：`mode,action,sample,key_to_first_frame_ms,handler_ms,note` + 每个动作的 min/median/max
- `-分段耗时.csv`：设备开 / 设备停 / 解码 / 写台账 的实测中位（直接计生产方法，各 5 次），
  修复后的代码还会带上页面内 `TimingProbe` 的分段打点，以及关键路径（纯内存 + 等帧）的数字。

## 断言都验了什么

1. 空格=开始 / 空格=停止（回候选态，不是直接空闲）/ R=重录 / 回车=绑定 / Esc=丢弃 —— 键位与状态机语义没变
2. 停止后台账 +1（说明写盘确实发生在设备真停之后）；绑定不改条数；Esc 丢弃会清掉那一条
3. wav 时长与台账 `DurSec` 差 ≤0.02s；文件时长与引擎时钟差 ≤0.15s（最后一包没被削掉）；台账重读一致
4. 每个动作样本 ≥5

## 安全边界

- 只在 `%TEMP%` 下造虚拟项目（120 句稿子 + 3 条已录），开头会打印路径
- 绝不打开 `D:\工作台\项目` 里的真实作品
- 用完全部按路径逐个删：`%TEMP%\record-latency-<时间戳>\`、`%TEMP%\record-latency-calib-<时间>\`、`$env:LITECUT_DATA_DIR` 指的目录
