using System;
using System.Text;

// Build once for preview and save. No window, auth task, registry path or raw process output.
internal sealed class DiagnosticReport
{
    internal string Build, Revision, Journal, Recent;
    internal string License { get; set; }
    internal string UpdateFailure { get; set; }
    internal string Work { get; set; }
    internal string Samples { get; set; }
    internal string Traffic { get; set; }
    internal string Stop { get; set; }
    internal string Retry { get; set; }
    internal float Dpi;

    internal string Render(ConnectionState state, ConnectionRecovery recovery,
        OperationCoordinator operations, SessionDiagnostics diagnostics)
    {
        var sb = new StringBuilder();
        sb.AppendLine("澈知科技诊断信息（脱敏，不含凭据）");
        sb.AppendLine("生成时间(UTC): " + DateTime.UtcNow.ToString("o"));
        sb.AppendLine("程序版本: " + Build + " · 提交 " + Revision);
        sb.AppendLine("认证状态: " + state.Auth + "  核心进程: " + state.Core + "  网络: " + state.Network + "  服务: " + state.Service + "  切换: " + state.Handoff);
        if (License!=null) sb.AppendLine(License);
        sb.AppendLine("自动恢复: 重试 " + recovery.Attempts + "/" + ConnectionRecovery.Limit + ", 用户已停止=" + operations.Cancelled + ", 本轮曾见网络=" + recovery.SawProgress);
        sb.AppendLine();
        sb.AppendLine("== 非法状态迁移记录（应恒为空） ==");
        foreach (string r in state.RejectedTransitions) sb.AppendLine(r);
        sb.AppendLine();
        sb.AppendLine(diagnostics.Timeline);
        sb.AppendLine(diagnostics.Durations);
        sb.AppendLine("自动重试后恢复联网 " + diagnostics.Recoveries + " 次，最近一次 " + (diagnostics.LastRecovery ?? "—"));
        sb.AppendLine("最近更新失败 " + UpdateFailure);
        sb.AppendLine("当前操作 " + Work);
        sb.AppendLine(Samples);
        sb.AppendLine("网卡来源 " + Traffic);
        sb.AppendLine(Stop);
        sb.AppendLine(Retry);
        sb.AppendLine("服务操作 " + operations.Service);
        sb.AppendLine("== 最近中断（本次启动） ==");
        sb.AppendLine(diagnostics.IncidentHistory);
        if (diagnostics.Advice != null) sb.AppendLine(diagnostics.Advice);
        sb.AppendLine("== 核心事件归档（最近 " + diagnostics.Count + " 条） ==");
        foreach (string ev in diagnostics.Events) sb.AppendLine(ev);
        sb.AppendLine();
        sb.AppendLine("== 服务事务记录 ==");
        sb.AppendLine(Journal ?? "读取失败，请在移动热点页核对服务状态。");
        if (Recent!=null)
        {
            sb.AppendLine("== 最近一次本机检测 ==");
            sb.AppendLine(Recent);
        }
        sb.AppendLine("== 环境 ==");
        sb.AppendLine("OS: " + Environment.OSVersion.VersionString);
        sb.AppendLine("DPI: " + Dpi);
        return sb.ToString();
    }
}
