using System;

namespace DriverScanTester.Services
{
    /// <summary>
    /// Thrown by bot services when the bot must stop immediately — e.g. the game
    /// window is no longer the selected (foreground) window while an NPC scan is
    /// sweeping the game window. The workflow coordinator cleans up the current run
    /// and hands the failure to recovery when the workflow was started automatically.
    /// </summary>
    public sealed class BotStopRequestedException : Exception
    {
        public BotStopRequestedException(string message) : base(message) { }
    }
}
