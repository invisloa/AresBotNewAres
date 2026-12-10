using System;
using System.Collections.Generic;
using DriverScanTester.Models;

namespace DriverScanTester.Services
{
    internal sealed class ExpCombatContextTracker
    {
        private static readonly TimeSpan DamageWindow = TimeSpan.FromSeconds(6);
        private static readonly TimeSpan MaxSampleGap = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan MaxAnchorAge = TimeSpan.FromMinutes(2);
        private const float TrailSpacing = 7f;
        private const float MaxTrailGap = 25f;
        private const int MaxTrailPoints = 96;
        private const int MinimumTabAttempts = 2;
        private const float MinimumSearchDisplacement = 4f;
        private const int MinimumDamagePercent = 2;

        private readonly Queue<(TimeSpan Time, int Hp, short X, short Y)> _health = new();
        private readonly Queue<TimeSpan> _failedTabs = new();
        private readonly List<PlayerStateSnapshot> _trail = new();
        private TimeSpan _anchorAt;
        private TimeSpan _lastSampleAt;
        private PlayerStateSnapshot _searchPlayer;
        private TimeSpan? _pendingTabAt;

        public PlayerStateSnapshot? Anchor => _trail.Count > 0 ? _trail[0] : null;

        public void ConfirmCombat(PlayerStateSnapshot player, TimeSpan now)
        {
            Reset();
            _trail.Add(player);
            _anchorAt = now;
        }

        public void TrackPosition(PlayerStateSnapshot player, TimeSpan now)
        {
            if (Anchor is not { } anchor)
                return;

            var last = _trail[^1];
            float distance = GeometryUtils.Distance(last.X, last.Y, player.X, player.Y);
            if (!SamePlayer(anchor, player) || now - _anchorAt > MaxAnchorAge || distance > MaxTrailGap ||
                (_trail.Count >= MaxTrailPoints && distance >= TrailSpacing))
            {
                Reset();
                return;
            }

            if (distance >= TrailSpacing)
                _trail.Add(player);
        }

        public void RecordTabAttempt()
        {
            if (_health.Count > 0)
                _pendingTabAt = _lastSampleAt;
        }

        public int ObserveSearch(PlayerStateSnapshot player, TimeSpan now, int? hp, int maxHp)
        {
            if (!player.HasCoherentState || hp is not > 0 || hp > maxHp)
            {
                ResetSearch();
                return 0;
            }

            if (_health.Count > 0 && (!SamePlayer(_searchPlayer, player) || now - _lastSampleAt > MaxSampleGap))
                ResetSearch();

            // A press counts only once we read the still-empty selection on a later tick.
            if (_pendingTabAt is { } tabAt && tabAt < now)
            {
                _failedTabs.Enqueue(tabAt);
                _pendingTabAt = null;
            }
            _searchPlayer = player;
            _lastSampleAt = now;
            while (_failedTabs.TryPeek(out var failedAt) && now - failedAt > DamageWindow)
                _failedTabs.Dequeue();
            while (_health.TryPeek(out var oldest) && now - oldest.Time > DamageWindow)
                _health.Dequeue();

            int peakHp = hp.Value;
            float displacement = 0f;
            foreach (var sample in _health)
            {
                peakHp = Math.Max(peakHp, sample.Hp);
                displacement = Math.Max(displacement, GeometryUtils.Distance(sample.X, sample.Y, player.X, player.Y));
            }
            _health.Enqueue((now, hp.Value, player.X, player.Y));

            int loss = peakHp - hp.Value;
            return _failedTabs.Count >= MinimumTabAttempts && displacement >= MinimumSearchDisplacement &&
                   loss * 100 >= maxHp * MinimumDamagePercent ? loss : 0;
        }

        public Queue<PlayerStateSnapshot> BuildReturnTrail()
        {
            var result = new Queue<PlayerStateSnapshot>(_trail.Count);
            for (int i = _trail.Count - 1; i >= 0; i--)
                result.Enqueue(_trail[i]);
            return result;
        }

        public void ResetSearch()
        {
            _health.Clear();
            _failedTabs.Clear();
            _pendingTabAt = null;
        }

        public void Reset()
        {
            _trail.Clear();
            ResetSearch();
        }

        public static bool SamePlayer(PlayerStateSnapshot first, PlayerStateSnapshot second)
            => first.HasCoherentState && second.HasCoherentState &&
               first.Map == second.Map && first.PlayerBase == second.PlayerBase;
    }
}
