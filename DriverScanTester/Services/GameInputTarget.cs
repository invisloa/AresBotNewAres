using System.Runtime.InteropServices;

namespace DriverScanTester.Services;

// Windows routes synthetic input globally. Validate at dispatch, even after a delay.
internal sealed class GameInputTarget
{
    private sealed record Attachment(uint Pid, BotPauseController Pause);
    private volatile Attachment? _attachment;
    private volatile bool _shutdown;

    public void Attach(uint pid, BotPauseController pause) => _attachment = new(pid, pause);
    public void Detach() => _attachment = null;
    public void Shutdown() => _shutdown = true;

    public bool CanSend()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out uint pid);
        return Allows(pid);
    }

    internal bool Allows(uint foregroundPid)
    {
        var target = _attachment;
        return !_shutdown && foregroundPid != 0 && target != null &&
               target.Pid == foregroundPid && !target.Pause.IsPaused;
    }

    internal bool IsShutdown => _shutdown;

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
}
