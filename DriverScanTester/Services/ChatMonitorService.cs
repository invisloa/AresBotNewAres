using DriverScanTester.Models;

namespace DriverScanTester.Services
{
    public sealed class ChatMonitorService : IDisposable
    {
        internal delegate bool ReadSnapshot(out ChatSnapshot snapshot);

        private readonly object _gate = new();
        private readonly ReadSnapshot _read;
        private readonly Action<string> _log;
        private readonly Queue<MovementDesyncInfo> _pending = new();
        private ChatSnapshot? _previous;
        private System.Threading.Timer? _timer;
        private bool _disposed;
        private bool _readExceptionLogged;

        internal ChatMonitorService(ReadSnapshot read, Action<string> log)
        {
            _read = read;
            _log = log;
        }

        internal void Start(TimeSpan pollingInterval)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _timer ??= new System.Threading.Timer(_ => PollOnce(), null, TimeSpan.Zero, pollingInterval);
            }
        }

        public bool TryDequeueMovementDesync(out MovementDesyncInfo result)
        {
            lock (_gate)
                return _pending.TryDequeue(out result!);
        }

        internal IReadOnlyList<ChatMessageRecord> PollOnce()
        {
            // The timer can tick again while a driver read is still in progress.
            if (!System.Threading.Monitor.TryEnter(_gate))
                return Array.Empty<ChatMessageRecord>();

            var notices = new List<string>();
            IReadOnlyList<ChatMessageRecord> appended = Array.Empty<ChatMessageRecord>();
            try
            {
                if (!_disposed && _read(out var current))
                {
                    _readExceptionLogged = false;
                    appended = ApplySnapshot(current, notices);
                }
            }
            catch (Exception ex)
            {
                if (!_readExceptionLogged)
                {
                    notices.Add($"[ChatMonitor] Snapshot unavailable. {ex.Message}");
                    _readExceptionLogged = true;
                }
            }
            finally
            {
                System.Threading.Monitor.Exit(_gate);
            }

            foreach (string notice in notices)
            {
                try { _log(notice); }
                catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
            }
            return appended;
        }

        private IReadOnlyList<ChatMessageRecord> ApplySnapshot(ChatSnapshot current, List<string> notices)
        {
            var previous = _previous;
            _previous = current;
            if (previous == null)
                return Array.Empty<ChatMessageRecord>();

            if (previous.Session != current.Session || previous.ChatAddress != current.ChatAddress)
            {
                _pending.Clear();
                notices.Add("[ChatMonitor] Chat session or window changed. Established a new baseline.");
                return Array.Empty<ChatMessageRecord>();
            }

            if (!TryFindOverlap(previous, current, out int overlap))
            {
                notices.Add("[ChatMonitor] Chat history continuity could not be established. Established a new baseline.");
                return Array.Empty<ChatMessageRecord>();
            }

            if (overlap == current.Messages.Count)
                return Array.Empty<ChatMessageRecord>();

            var appended = new List<ChatMessageRecord>();
            for (int i = overlap; i < current.Messages.Count; i++)
            {
                var record = current.Messages[i];
                appended.Add(record);
                if (MovementDesyncDetector.TryParseMovementDesync(record.Text, out int x, out int y))
                {
                    _pending.Enqueue(new MovementDesyncInfo(x, y, record.Text, DateTime.UtcNow));
                    notices.Add(FormattableString.Invariant($"[MovementDesync] Detected. Return position=({x},{y})."));
                }
            }

            return appended;
        }

        private static bool TryFindOverlap(ChatSnapshot previous, ChatSnapshot current, out int overlap)
        {
            uint removed = unchecked(current.FirstIndex - previous.FirstIndex);
            if (MatchesOverlap(previous, current, removed, out overlap))
                return true;

            // The deque may normalize its logical offset at the circular map boundary.
            uint capacity = previous.MapSlotCount * BotConstants.Chat.RecordsPerBlock;
            return capacity > 0 && current.MapSlotCount == previous.MapSlotCount
                && current.FirstIndex < previous.FirstIndex
                && MatchesOverlap(previous, current,
                    (current.FirstIndex % capacity + capacity - previous.FirstIndex % capacity) % capacity, out overlap);
        }

        private static bool MatchesOverlap(ChatSnapshot previous, ChatSnapshot current, uint removed, out int overlap)
        {
            overlap = 0;
            if (previous.Messages.Count == 0)
                return removed == 0;
            if (removed >= previous.Messages.Count)
                return false;

            overlap = previous.Messages.Count - (int)removed;
            if (overlap > current.Messages.Count)
                return false;

            for (int i = 0; i < overlap; i++)
            {
                if (previous.Messages[(int)removed + i] != current.Messages[i])
                    return false;
            }

            return true;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                _timer?.Dispose();
                _timer = null;
                _previous = null;
                _pending.Clear();
            }
        }
    }
}
