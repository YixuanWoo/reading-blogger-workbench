// ============================================================
// FakeEngine.cs - 假录音引擎（只给验证用，不进产品）
// ============================================================
//
// 【为什么要它】
//   真设备的开关耗时是不可控的（驱动、USB、WO Mic 有没有连手机都会变）。
//   要判断"按键为什么不跟手"，必须把"设备耗时"和"界面耗时"分开量：
//   假引擎按配置睡固定毫秒（Start 40/120ms、Stop 60/150ms），
//   界面那边该有多少延迟，就只剩界面自己的账了。
//
// 【它照样写一个真 wav】
//   停止后的断言（时长一致、最后一包不丢）要读文件，所以假引擎按 50ms 一包
//   真往 wav 里写，跟真引擎的缓冲节奏一样。
//
// 只在带 IRecorderEngine 接口的 LiteCut 上编译（-p:NoFake=true 时本文件被摘掉）。
// ============================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using NAudio.Wave;
using LiteCut.Workbench.RecordingDesk;

namespace RecordingLatencyVerify;

internal sealed class FakeRecorderEngine : IRecorderEngine
{
    private readonly int _startDelayMs;
    private readonly int _stopDelayMs;

    private readonly Stopwatch _clock = new();
    private WaveFileWriter? _writer;
    private Thread? _feeder;
    private volatile bool _recording;
    private volatile bool _stopFeed;
    private volatile float _peak;
    private readonly List<float> _live = new();
    private readonly object _liveLock = new();
    private int _liveVersion;
    private long _written;                     // 已经写进 wav 的采样数（Stop 时补齐到时钟位置）

    private volatile bool _playing;

    public FakeRecorderEngine(int startDelayMs, int stopDelayMs)
    {
        _startDelayMs = startDelayMs;
        _stopDelayMs = stopDelayMs;
    }

    public event EventHandler? PlaybackEnded;

    public bool IsRecording => _recording;
    public bool IsPlaying => _playing;
    public string CurrentPath { get; private set; } = "";
    public double ElapsedSec => _recording || _clock.IsRunning ? _clock.Elapsed.TotalSeconds : 0;
    public double LevelDb => _recording ? Math.Max(-96, 20 * Math.Log10(Math.Max(_peak, 1e-5f))) : -96;
    public int LiveVersion => Volatile.Read(ref _liveVersion);
    public double PlayPositionSec => 0;
    public double PlayTotalSec => 0;
    public double LastDurationSec { get; private set; }
    public string? LastError { get; private set; }

    public float[] SnapshotLivePeaks()
    {
        lock (_liveLock) return _live.ToArray();
    }

    public void Start(string wavPath, int deviceIndex)
    {
        // ★ 这里就是"开设备"的代价：真引擎是 waveIn.StartRecording，
        //   假引擎按配置睡 —— 它必须发生在后台线程，不然界面就被它拖住。
        Thread.Sleep(_startDelayMs);

        string? dir = Path.GetDirectoryName(wavPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var fmt = new WaveFormat(44100, 16, 1);
        _writer = new WaveFileWriter(wavPath, fmt);
        CurrentPath = wavPath;

        lock (_liveLock) _live.Clear();
        _peak = 0;
        _stopFeed = false;
        _recording = true;
        _clock.Restart();

        _feeder = new Thread(FeedLoop) { IsBackground = true };
        _feeder.Start();
    }

    private void FeedLoop()
    {
        var chunk = new short[2205];                        // 50ms
        for (int i = 0; i < chunk.Length; i++) chunk[i] = (short)(2600 * Math.Sin(i * 2 * Math.PI * 220 / 44100));
        long written = 0;
        _written = 0;

        while (!_stopFeed)
        {
            Thread.Sleep(50);
            // ★ 按"引擎时钟走到了哪"补样本，而不是每轮固定塞一包：
            //   固定塞会因为 Sleep 抖动越积越少，文件时长就会比时钟短（假 bug，不能当成真 bug 报）。
            long target = (long)(_clock.Elapsed.TotalSeconds * 44100);
            while (written + chunk.Length <= target && !_stopFeed)
            {
                try { _writer?.WriteSamples(chunk, 0, chunk.Length); } catch (Exception ex) { LastError = ex.Message; }
                written += chunk.Length;
                _written = written;
            }
            _peak = 0.12f;
            lock (_liveLock)
            {
                _live.Add(0.12f);
                Interlocked.Increment(ref _liveVersion);
            }
        }
    }

    public double Stop()
    {
        if (!_recording) return 0;

        // ★ 真引擎在这里 done.Wait(1500) 等最后一包 —— 假引擎按配置睡
        Thread.Sleep(_stopDelayMs);

        _stopFeed = true;
        try { _feeder?.Join(200); } catch { }

        double dur = _clock.Elapsed.TotalSeconds;

        // 把最后剩下的样本补齐到"时钟停下的那一刻"（等于真引擎的最后一包）
        long target = (long)(dur * 44100);
        var tail = new short[2205];
        try
        {
            while (_written + tail.Length <= target)
            {
                _writer?.WriteSamples(tail, 0, tail.Length);
                _written += tail.Length;
            }
        }
        catch (Exception ex) { LastError = ex.Message; }

        _clock.Stop();

        try { _writer?.Dispose(); } catch { }
        _writer = null;
        _recording = false;
        _peak = 0;

        LastDurationSec = dur;
        return dur;
    }

    public void Play(string wavPath)
    {
        _playing = true;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            Thread.Sleep(50);
            _playing = false;
            PlaybackEnded?.Invoke(this, EventArgs.Empty);
        });
    }

    public void StopPlay() => _playing = false;

    public void Dispose()
    {
        try { if (_recording) Stop(); } catch { }
        StopPlay();
    }
}
