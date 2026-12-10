using System;
using System.Collections.Generic;
using DriverScanTester.Models;

namespace DriverScanTester.Services
{
    internal sealed class ExpCombatContextTracker
    {
        private static readonly TimeSpan DamageWindow = TimeSpan.FromSeconds(6);
        private static readonly TimeSpan MaxSampleGap = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan MaxSearchGap = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan MaxAnchorAge = TimeSpan.FromMinutes(2);
        private const float TrailSpacing = 7f;
        private const float MaxTrailGap = 25f;
        private const int MaxTrailPoints = 256;
        private const int MinimumTabAttempts = 2;
        private const float MinimumSearchDisplacement = 4f;
        private const int MinimumDamagePercent = 2;

        private readonly Queue<(TimeSpan Time, int? Hp, short X, short Y)> _searchSamples = new();
        private readonly Queue<TimeSpan> _failedTabs = new();
        private readonly List<PlayerStateSnapshot> _trail = new();
        private TimeSpan _anchorAt;
        private TimeSpan _lastSampleAt;
        private TimeSpan? _searchStartedAt;
        private TimeSpan _hpBaselineFrom;
        private PlayerStateSnapshot _searchPlayer;
        private TimeSpan? _pendingTabAt;

        public PlayerStateSnapshot? Anchor => _trail.Count > 0 ? _trail[0] : null;
        public TimeSpan EmptySearchWithProgress { get; private set; }

        public bool HadRecentCombat(TimeSpan now, TimeSpan window)
            => Anchor.HasValue && now - _anchorAt <= window;

        public void ConfirmCombat(PlayerStateSnapshot player, TimeSpan now)
        {
            ResetSearch();
            _trail.Clear();
            _trail.Add(player);
            _anchorAt = now;
        }

        public void TrackPosition(PlayerStateSnapshot player, TimeSpan now)
        {
            if (Anchor is not { } anchor)
                return;

            var last = _trail[^1];
            float distance = GeometryUtils.Distance(last.X, last.Y, player.X, player.Y);
            if (!SamePlayer(anchor, player))
            {
                Reset();
                return;
            }
            if (distance > MaxTrailGap)
            {
                _trail.Clear();
                ResetSearch();
                return;
            }
            if (now - _anchorAt > MaxAnchorAge || (_trail.Count >= MaxTrailPoints && distance >= TrailSpacing))
            {
                _trail.Clear();
                return;
            }

            if (distance >= TrailSpacing)
                _trail.Add(player);
        }

        public void RecordTabAttempt(TimeSpan now)
        {
            if (_searchSamples.Count > 0 && now == _lastSampleAt)
                _pendingTabAt = now;
        }

        public int ObserveSearch(PlayerStateSnapshot player, TimeSpan now, int? hp, int maxHp,
            bool trackEmptySearch = true)
        {
            if (!player.HasCoherentState || hp is <= 0)
            {
                ResetSearch();
                return 0;
            }

            if (_searchSamples.Count > 0 && (!SamePlayer(_searchPlayer, player) || now - _lastSampleAt > MaxSearchGap))
                ResetSearch();

            if (trackEmptySearch)
                _searchStartedAt ??= now;
            else
                ResetEmptySearch();

            if (hp > maxHp)
                hp = null;
            if (!hp.HasValue || now - _lastSampleAt > MaxSampleGap)
                _hpBaselineFrom = now;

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
            while (_searchSamples.TryPeek(out var oldest) && now - oldest.Time > DamageWindow)
                _searchSamples.Dequeue();

            int peakHp = hp.GetValueOrDefault();
            float displacement = 0f;
            foreach (var sample in _searchSamples)
            {
                if (sample.Time >= _hpBaselineFrom && sample.Hp is int sampleHp)
                    peakHp = Math.Max(peakHp, sampleHp);
                displacement = Math.Max(displacement, GeometryUtils.Distance(sample.X, sample.Y, player.X, player.Y));
            }
            _searchSamples.Enqueue((now, hp, player.X, player.Y));

            bool searchingWhileMoving = _failedTabs.Count >= MinimumTabAttempts &&
                                        displacement >= MinimumSearchDisplacement;
            EmptySearchWithProgress = searchingWhileMoving && _searchStartedAt is { } startedAt
                ? now - startedAt
                : TimeSpan.Zero;
            int loss = peakHp - hp.GetValueOrDefault();
            return searchingWhileMoving && hp.HasValue && loss * 100 >= maxHp * MinimumDamagePercent ? loss : 0;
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
            _searchSamples.Clear();
            _failedTabs.Clear();
            _pendingTabAt = null;
            _hpBaselineFrom = TimeSpan.Zero;
            ResetEmptySearch();
        }

        public void ResetEmptySearch()
        {
            _searchStartedAt = null;
            EmptySearchWithProgress = TimeSpan.Zero;
        }

        public void ResetDamageBaseline(TimeSpan now) => _hpBaselineFrom = now;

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
