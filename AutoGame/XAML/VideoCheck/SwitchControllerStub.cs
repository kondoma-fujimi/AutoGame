namespace AutoGameApprication;

/// <summary>共有しているファイルをビルドするためだけの、何も送らないコントローラー（本物は WPF が要る）。</summary>
public sealed class SwitchController
{
    public void SendAutomaticReport(ushort buttons, byte leftX = 0x80, byte leftY = 0x80)
    {
    }

    public void ReleaseAutomaticInputs()
    {
    }
}
