// Presentation only. Commands still check current permissions and authorization.
internal sealed class OperationView
{
    internal readonly bool Connect, Prepare, Restore, Stop, Force, Activate;
    internal readonly string StopCaption, AuthorizationCaption;

    internal OperationView(ConnectionStates.OperationPermissions rights, bool loading,
        bool locked, bool managing, bool verifying, bool mayActivate, bool canRecheck)
    {
        Activate = !managing && !verifying && mayActivate;
        Connect = !loading && (locked ? Activate : !managing && !verifying && rights.CanConnect);
        Prepare = !loading && !locked && !managing && !verifying && rights.CanSwitch;
        Restore = rights.CanSwitch;
        Stop = rights.Stop != ConnectionStates.StopIntent.None;
        Force = rights.Stop == ConnectionStates.StopIntent.ForceCore;
        if (locked)
            AuthorizationCaption = managing ? "核验中…" : canRecheck ? "重新核验授权" : "激活软件";
        switch (rights.Stop)
        {
            case ConnectionStates.StopIntent.CancelConnection: StopCaption = "取消连接"; break;
            case ConnectionStates.StopIntent.CancelRetry: StopCaption = "取消重试"; break;
            case ConnectionStates.StopIntent.ForceCore: StopCaption = "强制结束"; break;
            default:
                StopCaption = rights.Phase == ConnectionStates.OperationPhase.Stopping ? "正在停止…" : "停止认证";
                break;
        }
    }
}
