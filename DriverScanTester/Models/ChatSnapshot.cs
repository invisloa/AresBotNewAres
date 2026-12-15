namespace DriverScanTester.Models
{
    public readonly record struct ChatSessionIdentity(uint ProcessId, ulong ModuleBase, long StartTicks);

    public sealed record ChatMessageRecord(uint Address, string Text);

    public sealed record ChatSnapshot(ChatSessionIdentity Session, uint ChatAddress,
        uint FirstIndex, uint MapSlotCount, IReadOnlyList<ChatMessageRecord> Messages);

    public sealed record MovementDesyncInfo(int TargetX, int TargetY, string RawMessage, DateTime DetectedAtUtc);
}
