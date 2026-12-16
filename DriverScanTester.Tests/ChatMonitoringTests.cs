using System.Buffers.Binary;
using System.Text;
using DriverScanTester.Models;
using DriverScanTester.Services;
using Xunit;

namespace DriverScanTester.Tests;

public sealed class ChatMonitoringTests
{
    private const string Warning = "You've moved too far since your last connection to the server. Please return to (132,40) in order to continue moving.";

    [Theory]
    [InlineData(Warning, 132, 40)]
    [InlineData("You've moved too far since your last connection to the server. Please return to (-17,209) in order to continue moving.", -17, 209)]
    [InlineData("You’ve moved too far since your last connection to the\nserver.\r\nPlease return to ( 132 , 40 ) in order to continue moving.", 132, 40)]
    public void ParserRecognizesCompleteWarning(string message, int x, int y)
    {
        Assert.True(MovementDesyncDetector.TryParseMovementDesync(message, out int actualX, out int actualY));
        Assert.Equal((x, y), (actualX, actualY));
    }

    [Theory]
    [InlineData("Enjoy your time!")]
    [InlineData("Meet me at (132,40).")]
    [InlineData("Player : " + Warning)]
    [InlineData("Player says:\n" + Warning)]
    [InlineData("\"" + Warning + "\"")]
    [InlineData("You've moved too far since your last connection to the server.")]
    [InlineData("You've moved too far since your last connection to the server. Please return to (132,forty) in order to continue moving.")]
    [InlineData("You've moved too far since your last connection to the server. Please return to (2147483648,40) in order to continue moving.")]
    public void ParserRejectsUnrelatedQuotedAndMalformedText(string message)
    {
        Assert.False(MovementDesyncDetector.TryParseMovementDesync(message, out _, out _));
    }

    [Fact]
    public void SnapshotReadsInlineExternalAndEmptyRecordsAcrossBlockBoundary()
    {
        var fixture = new MemoryFixture();
        Assert.True(fixture.Service.TryReadChatSnapshot(out var snapshot));
        Assert.Equal(17U, snapshot.Session.ProcessId);
        Assert.Equal(MemoryFixture.Chat, snapshot.ChatAddress);
        Assert.Equal(3U, snapshot.FirstIndex);
        Assert.Equal(new[]
        {
            new ChatMessageRecord(MemoryFixture.InlineRecord, "Enjoy!"),
            new ChatMessageRecord(MemoryFixture.ExternalRecord, Warning),
            new ChatMessageRecord(MemoryFixture.EmptyRecord, "")
        }, snapshot.Messages);
    }

    [Theory]
    [InlineData("pointer")]
    [InlineData("partial")]
    [InlineData("count")]
    [InlineData("slots")]
    [InlineData("inline length")]
    [InlineData("external length")]
    [InlineData("external pointer")]
    [InlineData("header")]
    [InlineData("manager")]
    [InlineData("chat")]
    public void InvalidOrChangingMemoryDoesNotPublishASnapshot(string failure)
    {
        var fixture = new MemoryFixture();
        switch (failure)
        {
            case "pointer": fixture.WriteWords(MemoryFixture.Root, 0); break;
            case "partial": fixture.PartialAddress = MemoryFixture.ExternalText; break;
            case "count": fixture.WriteWords(MemoryFixture.Header + 12, 9); break;
            case "slots": fixture.WriteWords(MemoryFixture.Header + 4, 1025); break;
            case "inline length": fixture.WriteWords(MemoryFixture.InlineRecord + 0x14, 16, 15); break;
            case "external length": fixture.WriteWords(MemoryFixture.ExternalRecord + 0x14, 5000, 5000); break;
            case "external pointer": fixture.WriteWords(MemoryFixture.ExternalRecord + 4, 0); break;
            case "header": fixture.ChangeOnSecondRead = MemoryFixture.Header; break;
            case "manager": fixture.ChangeOnSecondRead = MemoryFixture.Root; break;
            case "chat": fixture.ChangeOnSecondRead = MemoryFixture.Manager + 0x80; break;
        }

        Assert.False(fixture.Service.TryReadChatSnapshot(out _));
    }

    [Fact]
    public void EmptyDequeStillRequiresAStableHeader()
    {
        var fixture = new MemoryFixture();
        fixture.WriteWords(MemoryFixture.Header, 0, 0, 0, 0);
        Assert.True(fixture.Service.TryReadChatSnapshot(out var snapshot));
        Assert.Empty(snapshot.Messages);
        fixture.ChangeOnSecondRead = MemoryFixture.Header;
        fixture.ChangedAddressReads = 1;
        Assert.False(fixture.Service.TryReadChatSnapshot(out _));
    }

    [Fact]
    public void MonitorBaselinesHistoryAndReturnsEachNewWarningExactlyOnce()
    {
        var feed = new Feed();
        using var monitor = feed.CreateMonitor();
        var old = new ChatMessageRecord(1, Warning);
        var repeat = new ChatMessageRecord(2, Warning);
        var normal = new ChatMessageRecord(3, "Tip : Enjoy your time!");
        var repeatAgain = new ChatMessageRecord(4, Warning);
        feed.Set(0, old);
        Assert.Empty(monitor.PollOnce());
        Assert.False(monitor.TryDequeueMovementDesync(out _));

        feed.Set(0, old, repeat, normal, repeatAgain);
        Assert.Equal(new[] { repeat, normal, repeatAgain }, monitor.PollOnce());
        Assert.Empty(monitor.PollOnce());
        for (int i = 0; i < 2; i++)
        {
            Assert.True(monitor.TryDequeueMovementDesync(out var result));
            Assert.Equal((132, 40, Warning), (result.TargetX, result.TargetY, result.RawMessage));
            Assert.Equal(DateTimeKind.Utc, result.DetectedAtUtc.Kind);
        }
        Assert.False(monitor.TryDequeueMovementDesync(out _));
        Assert.Equal(2, feed.Logs.Count(line => line == "[MovementDesync] Detected. Return position=(132,40)."));
    }

    [Theory]
    [InlineData(2U, 3U)]
    [InlineData(31U, 0U)]
    [InlineData(uint.MaxValue, 0U)]
    public void MonitorRecognizesTruncationAndRollover(uint previousFirst, uint currentFirst)
    {
        var feed = new Feed();
        using var monitor = feed.CreateMonitor();
        var kept = new ChatMessageRecord(2, "Welcome");
        var warning = new ChatMessageRecord(3, Warning);
        feed.Set(previousFirst, new ChatMessageRecord(1, "old"), kept);
        monitor.PollOnce();
        feed.Set(currentFirst, kept, warning);
        Assert.Equal(warning, Assert.Single(monitor.PollOnce()));
        Assert.True(monitor.TryDequeueMovementDesync(out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RelogOrRestartClearsPendingWarningsAndBaselinesNewHistory(bool restart)
    {
        var feed = new Feed();
        using var monitor = feed.CreateMonitor();
        feed.Set(0);
        monitor.PollOnce();
        feed.Set(0, new ChatMessageRecord(1, Warning));
        monitor.PollOnce();

        if (restart)
            feed.Session = new ChatSessionIdentity(21, 0x400000, 11);
        else
            feed.ChatAddress++;
        feed.Set(0, new ChatMessageRecord(2, Warning));
        Assert.Empty(monitor.PollOnce());
        Assert.False(monitor.TryDequeueMovementDesync(out _));
    }

    [Fact]
    public void FailedReadKeepsContinuityAndAmbiguousReplacementRebaselines()
    {
        var feed = new Feed();
        using var monitor = feed.CreateMonitor();
        var kept = new ChatMessageRecord(1, "Welcome");
        feed.Set(0, kept);
        monitor.PollOnce();
        feed.Current = null;
        Assert.Empty(monitor.PollOnce());
        feed.Set(0, kept, new ChatMessageRecord(2, Warning));
        Assert.Single(monitor.PollOnce());
        Assert.True(monitor.TryDequeueMovementDesync(out _));
        feed.Set(4, new ChatMessageRecord(3, Warning));
        Assert.Empty(monitor.PollOnce());
        Assert.False(monitor.TryDequeueMovementDesync(out _));
        Assert.Contains(feed.Logs, line => line.Contains("continuity"));
    }

    [Fact]
    public void DisposalClearsPendingResultsAndStopsReads()
    {
        var feed = new Feed();
        using var monitor = feed.CreateMonitor();
        feed.Set(0);
        monitor.PollOnce();
        feed.Set(0, new ChatMessageRecord(1, Warning));
        monitor.PollOnce();
        monitor.Dispose();

        Assert.Empty(monitor.PollOnce());
        Assert.Equal(2, feed.Reads);
        Assert.False(monitor.TryDequeueMovementDesync(out _));
    }

    private sealed class Feed
    {
        public readonly List<string> Logs = new();
        public ChatSessionIdentity Session = new(20, 0x400000, 10);
        public uint ChatAddress = 0x500000;
        public ChatSnapshot? Current;
        public int Reads;

        public void Set(uint first, params ChatMessageRecord[] records) =>
            Current = new ChatSnapshot(Session, ChatAddress, first, 8, records);

        public ChatMonitorService CreateMonitor() => new((out ChatSnapshot snapshot) =>
        {
            Reads++;
            snapshot = Current!;
            return Current != null;
        }, Logs.Add);
    }

    private sealed class MemoryFixture
    {
        private const ulong Module = 0x400000;
        public const ulong Root = Module + BotConstants.MemoryOffsets.UiWindowM;
        public const uint Manager = 0x100000;
        public const uint Chat = 0x110000;
        public const uint Header = Chat + 0x11C;
        public const uint InlineRecord = 0x150000;
        public const uint ExternalRecord = 0x160000;
        public const uint EmptyRecord = 0x170000;
        public const uint ExternalText = 0x180000;
        private readonly Dictionary<ulong, byte> _bytes = new();
        public ulong PartialAddress;
        public ulong ChangeOnSecondRead;
        public int ChangedAddressReads;
        public GameMemoryService Service { get; }

        public MemoryFixture()
        {
            WriteWords(Root, Manager);
            WriteWords(Manager + 0x80, Chat);
            WriteWords(Header, 0x120000, 2, 3, 3);
            WriteWords(0x120000, 0x130000, 0x140000);
            WriteWords(0x130000, 0, 0, 0, InlineRecord);
            WriteWords(0x140000, ExternalRecord, EmptyRecord, 0, 0);
            WriteWords(InlineRecord, 0, 0, 0, 0, 0, 6, 15);
            WriteBytes(InlineRecord + 4, Encoding.ASCII.GetBytes("Enjoy!"));
            WriteWords(ExternalRecord, 0, ExternalText, 0, 0, 0, (uint)Warning.Length, 127);
            WriteBytes(ExternalText, Encoding.ASCII.GetBytes(Warning));
            WriteWords(EmptyRecord, 0, 0, 0, 0, 0, 0, 15);
            Service = new GameMemoryService(17, Read, Write, Module, 8, _ => { });
        }

        public void WriteWords(ulong address, params uint[] words)
        {
            var bytes = new byte[words.Length * sizeof(uint)];
            for (int i = 0; i < words.Length; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * sizeof(uint)), words[i]);
            WriteBytes(address, bytes);
        }

        private void WriteBytes(ulong address, byte[] bytes)
        {
            for (int i = 0; i < bytes.Length; i++)
                _bytes[address + (uint)i] = bytes[i];
        }

        private bool Read(uint pid, ulong address, byte[] destination, out uint bytesRead)
        {
            bytesRead = 0;
            for (int i = 0; i < destination.Length; i++)
            {
                if (!_bytes.TryGetValue(address + (uint)i, out destination[i]))
                    return false;
                bytesRead++;
            }
            if (address == ChangeOnSecondRead && ++ChangedAddressReads == 2)
                destination[0] ^= 0x10;
            if (address == PartialAddress)
                bytesRead--;
            return true;
        }

        private static bool Write(uint pid, ulong address, byte[] buffer, out uint bytesWritten) =>
            throw new InvalidOperationException("The chat reader attempted a memory write.");
    }
}
