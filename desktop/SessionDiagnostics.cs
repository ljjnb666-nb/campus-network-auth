using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Globalization;

// Receives allowlisted event names and phase names only. Never retain task credentials.
internal sealed class SessionDiagnostics
{
    private readonly Stopwatch attempt = new Stopwatch();
    private int revision;
    internal async Task<T> MeasureAsync<T>(Stage stage, Func<Task<T>> work, Func<bool> current)
    {
        int started = revision;
        long start = attempt.ElapsedMilliseconds;
        try { return await work(); }
        finally
        {
            if (started == revision && current()) AddDuration(stage,attempt.ElapsedMilliseconds-start);
        }
    }

    internal void MarkStage(string name)
    {
        if (attempt.IsRunning && !online) Mark(name,attempt.ElapsedMilliseconds,DateTime.Now);
    }

    internal enum Stage { Authorization, Environment, Core }
    private readonly long?[] durations = new long?[3];
    private bool automatic, online;
    internal int Recoveries { get; private set; }
    internal string LastRecovery { get; private set; }
    internal string LastFailure { get; private set; }
    private string durationText;
    internal string Durations { get { return durationText ?? "尚无耗时记录。"; } }

    internal void AddDuration(Stage stage, long milliseconds)
    {
        int index = (int)stage;
        durations[index] = (durations[index] ?? 0) + Math.Max(0,milliseconds);
        Func<int,string> display = i => durations[i].HasValue ? durations[i].Value + " ms" : "—";
        durationText = "授权核验 " + display(0) + "  ·  天翼环境 " + display(1) + "  ·  核心启动 " + display(2);
    }

    internal void Online(DateTime time)
    {
        if (online) return;
        if (attempt.IsRunning) Mark("首次可达",attempt.ElapsedMilliseconds,time);
        online = true;
        if (!automatic) return;
        Recoveries++;
        LastRecovery = time.ToString("MM-dd HH:mm:ss",CultureInfo.InvariantCulture);
    }

    private readonly Queue<string> incidents = new Queue<string>();
    private string incidentHistory;
    internal string IncidentHistory { get { return incidentHistory ?? "本次启动尚无中断记录。"; } }
    internal string Advice { get; private set; }
    internal int IncidentCount { get { return incidents.Count; } }

    // Keep incident history separate from the current attempt and from raw
    // heartbeat traffic. Only typed outcomes can enter this user-facing list.
    internal void RecordIncident(ConnectionStates.FailureKind failure, bool linkDown, int? code, DateTime time, bool changed = false)
    {
        string reason;
        if (failure == ConnectionStates.FailureKind.Authentication)
        {
            reason = "认证失败";
            Advice = "核对校园网账号、密码和运营商后手动连接。认证失败不会自动重试。";
        }
        else if (failure == ConnectionStates.FailureKind.Network)
        {
            reason = linkDown ? "网络探测耗尽，Windows 报告网络不可用" :
                changed ? "网络接口变化后探测耗尽" : "网络探测耗尽";
            Advice = linkDown ? "检查网线或 Wi-Fi，确认连接到校园网后再试。" :
                "点击“重新检测”核对网关和 DNS，再检查校园网认证状态。";
        }
        else
        {
            reason = code.HasValue ? "认证核心意外退出" : "认证核心启动失败";
            Advice = "重新打开客户端后手动连接。如反复出现，请预览并导出脱敏诊断报告。";
        }
        LastFailure = reason;
        if (incidents.Count == 5) incidents.Dequeue();
        incidents.Enqueue(time.ToString("MM-dd HH:mm:ss",CultureInfo.InvariantCulture) + "  " +
            reason + (code.HasValue ? "（退出码 " + code.Value + "）" : ""));
        incidentHistory = String.Join(Environment.NewLine, incidents.ToArray());
    }

    private readonly List<string> events = new List<string>();
    private readonly List<string> stages = new List<string>();
    private string heartbeat, firstHeartbeat;
    private long heartbeatCount;
    internal IEnumerable<string> Events { get { return events; } }
    internal long HeartbeatCount { get { return heartbeatCount; } }
    internal int Count { get { return events.Count; } }
    private string timeline;
    internal string Timeline { get { return timeline ?? "本次启动尚无连接记录。"; } }

    internal void BeginAttempt(bool automaticRetry = false)
    {
        revision++;
        attempt.Restart();
        automatic = automaticRetry;
        online = false;
        Array.Clear(durations,0,durations.Length);
        durationText = null;
        stages.Clear();
        timeline = null;
        heartbeat = null;
    }

    internal void Mark(string phase, long elapsed, DateTime time)
    {
        string entry = phase + " +" + elapsed + " ms";
        if (stages.Count == 12) stages.RemoveAt(0);
        stages.Add(entry);
        timeline = String.Join("  ·  ", stages.ToArray());
        Record("连接耗时 " + entry, time);
    }

    internal void Record(string line, DateTime time)
    {
        if (String.IsNullOrEmpty(line)) return;
        if (line.Length > 512) line = line.Substring(0,512);
        string stamp = time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        if (line == heartbeat && events.Count != 0)
        {
            events[events.Count-1] = firstHeartbeat + " ~ " + stamp + " " + line + " ×" + (++heartbeatCount);
            return;
        }
        heartbeat = line == "network_online" || line == "network_unknown" || line == "network_required" ? line : null;
        firstHeartbeat = stamp;
        heartbeatCount = 1;
        if (events.Count == 200) events.RemoveAt(0);
        events.Add(stamp + " " + line);
    }
}
