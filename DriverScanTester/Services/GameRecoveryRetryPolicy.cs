using System;
using System.Threading;
using System.Threading.Tasks;

namespace DriverScanTester.Services
{
    internal sealed class GameRecoveryRetryPolicy(Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        private const int MaxAttempts = 10;
        private const int ImmediateAttempts = 2;
        private const int DelayStepMinutes = 5;

        private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync = delayAsync ?? Task.Delay;
        private int _attemptsWithoutProgress;

        public void Reset() => Interlocked.Exchange(ref _attemptsWithoutProgress, 0);

        // The game-operation gate admits only one recovery at a time. A successful login
        // leaves this count in place until the workflow completes a hunting cycle.
        public async Task<bool> TryBeginAttemptAsync(Action<string> log, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            int failedAttempts = Volatile.Read(ref _attemptsWithoutProgress);
            if (failedAttempts >= MaxAttempts)
            {
                log($"[GameRecovery] Automatic recovery stopped after {MaxAttempts} attempts without workflow progress.");
                return false;
            }

            if (failedAttempts > ImmediateAttempts)
            {
                int delayMinutes = (failedAttempts - ImmediateAttempts) * DelayStepMinutes;
                log($"[GameRecovery] Attempt {failedAttempts}/{MaxAttempts} made no workflow progress. Waiting {delayMinutes} minutes before the next attempt.");
                await _delayAsync(TimeSpan.FromMinutes(delayMinutes), token);
                token.ThrowIfCancellationRequested();
            }

            int attempt = Interlocked.Increment(ref _attemptsWithoutProgress);
            log($"[GameRecovery] Starting automatic recovery attempt {attempt}/{MaxAttempts}.");
            return true;
        }
    }
}
