using System;
using System.Collections.Generic;
using System.Globalization;

// Receives allowlisted event names and phase names only. Never retain task credentials.
internal sealed class SessionDiagnostics
{
    private readonly List<string> events = new List<string>();
    private readonly List<string> stages = new List<string>();
    private string heartbeat, firstHeartbeat;
    private long heartbeatCount;
    internal IEnumerable<string> Events { get { return events; } }
    internal long HeartbeatCount { get { return heartbeatCount; } }
    internal int Count { get { return events.Count; } }
    internal string Timeline { get { return stages.Count == 0 ? "本次启动尚无连接记录。" :
        String.Join("  ·  ", stages.ToArray()); } }

    internal void BeginAttempt()
    {
        stages.Clear();
        heartbeat = null;
    }

    internal void Mark(string phase, long elapsed, DateTime time)
    {
        string entry = phase + " +" + elapsed + " ms";
        if (stages.Count == 12) stages.RemoveAt(0);
        stages.Add(entry);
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

internal sealed class NoticePolicy
{
    private string last;
    private long lastAt;
    internal bool Admit(string text, long now)
    {
        if (String.IsNullOrEmpty(text) || (last == text && now >= lastAt && now-lastAt < 30000)) return false;
        last = text;
        lastAt = now;
        return true;
    }
}
