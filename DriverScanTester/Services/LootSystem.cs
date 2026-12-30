using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DriverScanTester.Models;
using DriverScanTester.Utils;

namespace DriverScanTester.Services
{
    public class LootSystem : IDisposable
    {
        internal enum LootScanPassResult
        {
            Collected,
            NoItem,
            CaptureFailed,
            CameraVerificationFailed,
            InvalidGeometry,
            Incomplete,
            Cancelled,
            PickupUnconfirmed,
            ProbeBudgetExhausted
        }
        internal enum LootProbeResult { Miss, Collected, CaptureInvalid, Cancelled, PickupUnconfirmed }

        /// <summary>
        /// Outcome of one normal combined-loot pass. The result preserves the distinction
        /// between a verified empty pass, a collected item, a capture failure and a
        /// cancelled/invalid scan so failures can never be reported as "no items".
        /// </summary>
        internal readonly record struct LootScanPassOutcome(
            LootScanPassResult Result,
            LootScanPassResult SmallScan,
            LootScanPassResult? BigScan,
            bool CameraVerified,
            string Detail)
        {
            /// <summary>Only this state may complete a mandatory loot request.</summary>
            public bool IsValidComplete =>
                Result == LootScanPassResult.NoItem &&
                SmallScan == LootScanPassResult.NoItem &&
                BigScan == LootScanPassResult.NoItem &&
                CameraVerified;
        }

        private sealed class MandatoryLootRequest
        {
            public long Id { get; init; }
            public LootBarrierReason Reason { get; set; }
            public LootRequestState State { get; set; }
            public bool CameraVerified { get; set; }
            public int ItemsCollected { get; set; }
            public string Detail { get; set; } = string.Empty;
            public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
            public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
            public bool NeedsFreshCycle { get; set; } = true;
            public int CaptureAttempts { get; set; }
            public int ProbePasses { get; set; }
            public int CameraAttempts { get; set; }
            public bool PickupRetryUsed { get; set; }

            /// <summary>
            /// True once MovementSystem has released W/steering for this request. The
            /// stationary cycle must never move the camera before this acknowledgement
            /// (or the bounded grace fallback) to avoid zooming while the player walks.
            /// </summary>
            public bool NavigationHeld { get; set; }

            public LootRequestStatus Snapshot() => new(
                Id, Reason, State, CameraVerified, ItemsCollected,
                Detail ?? string.Empty, UpdatedAtUtc);
        }

        /// <summary>Result of one lightweight passive pre-scan of the current game view.</summary>
        internal enum LootPreScanOutcome
        {
            /// <summary>Nothing loot-like was visible; navigation must continue.</summary>
            NoCandidate,

            /// <summary>Plausible aquamarine or SOD/SOP pink pixels were found;
            /// verify with the loot camera.</summary>
            PotentialCandidate,

            /// <summary>The frame could not be captured/analyzed; never treated as a candidate.</summary>
            CaptureUnavailable
        }

        /// <summary>
        /// Candidate evidence from the passive pre-scan. Bounds are bitmap-local screen
        /// coordinates and are used only for duplicate suppression of repeated false
        /// positives; they are not a definitive loot result.
        /// </summary>
        internal readonly record struct LootPreScanResult(
            LootPreScanOutcome Outcome,
            int CandidateComponents,
            int LootPixels,
            Rectangle CandidateBounds,
            string Detail,
            IReadOnlyList<TypedLootCandidate>? Candidates = null);

        /// <summary>Loot operation exercised by the Tools tab diagnostics.</summary>
        public enum LootDiagnosticMode { SodSopPink, NormalLoot }

        /// <summary>Outcome of one manual diagnostic loot run.</summary>
        public enum LootDiagnosticOutcome
        {
            Collected,
            NoItem,
            CaptureFailed,
            Cancelled,
            NotAttached,
            NotFocused,
            InCity,
            Busy,
            Error,
            PickupUnconfirmed
        }

        /// <summary>
        /// Result of a manual diagnostic loot run started from the Tools tab.
        /// <see cref="ItemsCollected"/> is the number of inventory-confirmed pickups;
        /// <see cref="Passes"/> is the number of scan passes performed.
        /// </summary>
        public readonly record struct LootDiagnosticResult(
            LootDiagnosticMode Mode,
            LootDiagnosticOutcome Outcome,
            int ItemsCollected,
            int Passes,
            string Detail)
        {
            /// <summary>True when the scan itself completed (even if no item was found).</summary>
            public bool ScanCompleted =>
                Outcome is LootDiagnosticOutcome.Collected or LootDiagnosticOutcome.NoItem;
        }

        internal enum LootScanMode { NormalCombined, PinkOnly }
        internal enum LootCandidateKind { NormalAquamarine, SodSopPink }
        internal readonly record struct TypedLootCandidate(LootComponent Component, LootCandidateKind Kind);

        internal static bool IsLootScanModeAuthorized(LootScanMode scanMode, bool pinkLootOnlyMode)
            => scanMode == LootScanMode.NormalCombined ||
               (scanMode == LootScanMode.PinkOnly && pinkLootOnlyMode);

        private bool IsPinkScanAuthorized =>
            _pinkLootOnlyMode || Volatile.Read(ref _diagnosticScanActive) != 0;

        internal static int MouseOverSettleMsForCandidate(LootCandidateKind candidateKind)
            => candidateKind == LootCandidateKind.SodSopPink
                ? BotConstants.Delays.SodSopMouseOverSettleMs
                : BotConstants.Delays.NormalLootMouseOverSettleMs;

        internal static bool UsesExtraMouseOverPolls(LootCandidateKind candidateKind)
            => candidateKind == LootCandidateKind.NormalAquamarine;

        internal readonly record struct PixelCollectionStats(
            int PixelsExamined,
            int RawPinkPixels,
            int MarkerPixelsRejected,
            int MaskPixels);

        internal sealed record PinkComponentSummary(
            Rectangle Bounds,
            int PixelCount,
            float FillRatio,
            bool IsLootCandidate,
            IReadOnlyList<Point> ProbePoints);

        internal sealed class PinkFrameAnalysisResult
        {
            internal int Width { get; init; }
            internal int Height { get; init; }
            internal int TotalPixelsExamined { get; init; }
            internal int RawPinkPixels { get; init; }
            internal int MarkerPixelsRejected { get; init; }
            internal int PinkPixels { get; init; }
            internal int Components { get; init; }
            internal int LootCandidates { get; init; }
            internal int SizeOrShapeRejectedComponents { get; init; }
            internal int MobMarkerRings { get; init; }
            internal int TinyComponents { get; init; }
            internal int FinalProbeCount { get; init; }
            internal IReadOnlyList<PinkComponentSummary> CandidateDetails { get; init; } = Array.Empty<PinkComponentSummary>();
            internal IReadOnlyList<LootComponent> CandidateComponents { get; init; } = Array.Empty<LootComponent>();
            internal IReadOnlyList<LootComponent> AllComponents { get; init; } = Array.Empty<LootComponent>();
        }

        private const int MaxDiagnosticPinkComponentDetails = 8;
        private readonly GameMemoryService _memoryService;
        private readonly LootScanCameraSettings _cameraSettings;
        private readonly Action<string> _log;
        private readonly WKeyCameraController? _wKeyCameraController;
        private readonly object _wKeyCameraOwner = new();

        // Pixel Scan Constants
        private static readonly int[] smallX = BotConstants.Loot.SmallScanX;
        private static readonly int[] smallY = BotConstants.Loot.SmallScanY;
        private static readonly int[] bigX = BotConstants.Loot.BigScanX;
        private static readonly int[] bigY = BotConstants.Loot.BigScanY;

        private Bitmap _bitmap;
        private Graphics _graphics;
        private readonly object _captureGate = new();
        private readonly object _cameraCursorOwnershipGate = new();
        private int _lootUpdatesInProgress;
        private bool _autoBuffInputReserved;
        private object? _dotSweepInputOwner;
        private StableLootCaptureResult _lastCaptureResult;
        private LootClientGeometry? _lastStableCaptureGeometry;
        private string _lastLoggedCaptureFailure = string.Empty;
        private DateTime _lastCaptureFailureLogAt = DateTime.MinValue;
        private bool _focusCaptureSkipLogged;

        // ── Scan-phase spacebar pickup ──
        // A background task spams spacebar while the pixel scan is running so items
        // under the character are collected even if the character sprite occludes them.
        // The pixel scan prioritizes SOD/SOP. Optional spacebar pickup follows an
        // exhausted scan and returns to the pixel scan before the next spacebar round.
        // PostKillSodSopLoot tracks the post-kill request in MoveAndAttack, using the same
        // scan and candidate order with pickup limited to SOD/SOP.
        private enum LootMachineState { Idle, PostMobTab, AreaLoot, AreaLootWait, Scan, PostKillSodSopLoot, ScanComplete }
        private volatile LootMachineState _lootState = LootMachineState.Idle;
        private DateTime _nextActionTime = DateTime.MinValue;
        private GameMemoryService.InventorySnapshot _areaLootInventoryBefore;
        private bool _areaLootInventoryBeforeValid;
        private long _areaLootRequestId;
        private int _consecutiveEmptySpacePresses;
        private int _consecutivePinkCaptureFailures;
        private bool _pinkPickupRetryUsed;
        private const int UnconfirmedPickupHoldMs = 10000;
        private const int MaxEmptySpacebarRounds = 3;
        private const int MaxImmediatePinkCaptureFailures = 3;

        /// <summary>Until this time the ScanComplete state holds (no area-loot/scan).</summary>
        private DateTime _scanCompleteUntil = DateTime.MinValue;

        /// <summary>Last time an item was actually collected (spacebar pickup or pixel-scan click).</summary>
        private DateTime _lastItemCollectedAt = DateTime.MinValue;

        // MoveAndAttack requests a shared scan after the close-camera TAB check
        // finds no nearby mob. MoveAndAttackAndLoot uses the mandatory loot request.
        private CancellationToken _scanToken;

        /// <summary>0 = idle, 1 = a manual diagnostic scan owns the capture and cursor.</summary>
        private int _diagnosticScanActive;

        /// <summary>Maximum number of pickup passes in one manual diagnostic run.</summary>
        private const int MaxDiagnosticPickupPasses = 10;

        /// <summary>Delay after the diagnostic camera zoom before the first capture.</summary>
        private const int DiagnosticCameraSettleMs = 250;

        /// <summary>
        /// Reusable raw-pixel buffer for the bulk LockBits region scan (Phase A).
        /// Kept between scans so the captured frame is read in one copy instead of a
        /// <see cref="Bitmap.GetPixel"/> call per pixel.
        /// </summary>
        private byte[] _scanBuffer = Array.Empty<byte>();

        // ── Normal-loot probe continuation (bounded multi-pass coverage) ──
        // Coordinates already probed during an Incomplete pass. They are skipped only
        // while the screen/candidate key is unchanged; the key is reset whenever the
        // capture geometry or the accepted component geometry changes.
        private readonly HashSet<Point> _probedLootProbeProgress = new HashSet<Point>();
        private string _lootProbeProgressKey = string.Empty;
        private const int OtherPlayerMarkerRequiredChecks = 3;
        private readonly PlayerMarkerPixelDetector _playerMarkerPixelDetector = new();
        private bool _otherPlayerMarkerWasVisible;
        private string _ignoredPlayerMarkerFaction = string.Empty;
        private bool _playerMarkerConfirmationPending;
        private int _playerMarkerChecksConfirmed;
        private DateTime _playerMarkerCandidateDetectedAt = DateTime.MinValue;
        private bool _playerMarkerScanEnabled;
        private volatile bool _pinkScanRequested;
        private DateTime _pinkScanRequestedAt = DateTime.MinValue;
        private bool _pinkScanOwnsCameraCursor;
        private volatile bool _pinkLootOnlyMode;

        // Automatic item MouseOver discovery and its persisted agreement.
        private ItemMouseOverCalibration? _itemCalibration;
        private string _itemCalibrationReason = string.Empty;
        private DateTime _itemCalibrationStartedUtc = DateTime.MinValue;
        private bool _canFinishInitialItemCalibrationEarly;
        private bool _itemCalibrationNeedsConfirmationPass;
        private int _failedItemCandidates;
        private readonly HashSet<Point> _failedItemAnchors = new();
        private long _currentScanRequestId;
        private bool _itemCalibrationAttemptedForNpcTrigger;
        private bool _itemValueDiscoveryPending;

        /// <summary>
        /// A hover candidate is used locally until a real pickup proves its value.
        /// </summary>
        private bool _itemCalibrationTrialSelectedThisScan;
        private int? _itemCalibrationTrialValue;
        private int? _pickupVerifiedItemValue;
        private int? _unconfirmedPickupValue;
        private int _unconfirmedPickupCount;
        private readonly HashSet<int> _rejectedItemMouseOverValues = new();

        /// <summary>
        /// Mandatory loot request that already cast an item-calibration vote. A retry of the
        /// same request can confirm the saved value with a stable live hover in a fresh scan.
        /// It cannot contribute another end-of-pass vote.
        /// </summary>
        private long _lastItemCalibrationVotedRequestId;

        /// <summary>Cross-scan agreement values restored from the previous run.</summary>
        private ItemMouseOverScanAgreement? _itemScanAgreement;
        private (uint ProcessId, ulong ModuleBase) _itemScanAgreementIdentity;
        private int _itemScanAgreementActiveValue;
        private int _itemScanAgreementNpcGeneration;
        private bool _itemScanProgressSaveFailedLogged;

        // ── Automatic-loot disable policy (profile/path) ──
        // One authoritative switch for every automatic loot operation. It is set by the
        // host from the effective profile/path policy before any automatic work may run.
        // Safety notifications (ReportImmediateOtherPlayerMarker) remain available while
        // this is true: Disable All Loot must never disable player detection.
        private volatile bool _automaticLootDisabled;
        private readonly Func<long> _tickCountMs;
        private long _nearbyPlayerLootPauseUntilMs;
        private long _nextNearbyPlayerCheckMs;

        internal bool IsNearbyPlayerLootPaused =>
            Interlocked.Read(ref _nearbyPlayerLootPauseUntilMs) > _tickCountMs();

        private bool IsAutomaticLootSuppressed => _automaticLootDisabled || IsNearbyPlayerLootPaused;

        private string AutomaticLootSuppressionReason => _automaticLootDisabled
            ? "automatic loot disabled by profile/path policy"
            : "automatic loot paused due to a nearby player";

        internal void RefreshNearbyPlayerLootPause()
        {
            if (_automaticLootDisabled || !IsOtherPlayerDetectionAllowed)
                return;

            long now = _tickCountMs();
            long deadline = now + BotConstants.Delays.NearbyPlayerLootPauseMs;
            long previous;
            do
            {
                previous = Interlocked.Read(ref _nearbyPlayerLootPauseUntilMs);
                if (previous >= deadline)
                    return;
            }
            while (Interlocked.CompareExchange(ref _nearbyPlayerLootPauseUntilMs, deadline, previous) != previous);

            if (previous <= now)
                _log("[Loot] Automatic loot paused for 30 seconds after detecting a nearby player.");
        }

        // ── Mandatory loot requests (MoveAndAttackAndLoot navigation barrier) ──
        // The movement system owns the navigation obligation; these requests are the
        // authoritative lifecycle. Only a verified complete empty scan transitions a
        // request to Completed. "Loot cycle inactive" is never treated as success.
        private long _nextMandatoryLootRequestId;
        private volatile bool _awaitingPostKillHandoff;
        private long _mobSelectionGeneration;
        private long _freshPostKillRequestSelectionGeneration = -1;

        /// <summary>
        /// Environment.TickCount64 stamp of the moment <see cref="_awaitingPostKillHandoff"/> was
        /// armed. The handoff is a one-tick ordering guard between the death observation here and
        /// MovementSystem arming the fresh post-kill request; if a later selection change re-arms
        /// the guard after that request already exists, nothing would ever clear it and the
        /// mandatory obligation would stay Deferred forever (the bot stands still with the
        /// loot barrier blocking navigation). The stamp bounds that window.
        /// </summary>
        private long _awaitingPostKillHandoffSinceTick;

        internal bool IsPostKillHandoffPending =>
            _awaitingPostKillHandoff && !IsPostKillHandoffExpired();

        private void MarkPostKillHandoffIfNeeded()
        {
            // MovementSystem and LootSystem run on separate ticks. Their death
            // observations may arrive in either order.
            bool handoffRequired =
                System.Threading.Interlocked.Read(ref _freshPostKillRequestSelectionGeneration) !=
                System.Threading.Interlocked.Read(ref _mobSelectionGeneration);
            if (!handoffRequired)
            {
                ClearPostKillHandoff();
                return;
            }

            if (!_awaitingPostKillHandoff)
            {
                System.Threading.Volatile.Write(
                    ref _awaitingPostKillHandoffSinceTick, Environment.TickCount64);
                _awaitingPostKillHandoff = true;
            }
        }

        private void ClearPostKillHandoff()
        {
            _awaitingPostKillHandoff = false;
            System.Threading.Volatile.Write(ref _awaitingPostKillHandoffSinceTick, 0);
        }

        private bool IsPostKillHandoffExpired()
        {
            if (!_awaitingPostKillHandoff)
                return false;

            long since = System.Threading.Volatile.Read(ref _awaitingPostKillHandoffSinceTick);
            if (since <= 0)
                return true;

            return Environment.TickCount64 - since > BotConstants.Loot.PostKillHandoffTtlMs;
        }
        private MandatoryLootRequest? _activeMandatoryLootRequest;
        private MandatoryLootRequest? _lastMandatoryLootRequest;
        private readonly Dictionary<long, MandatoryLootRequest> _mandatoryLootRequestHistory = new();
        private readonly Queue<long> _mandatoryLootRequestHistoryOrder = new();
        private const int MaxMandatoryLootRequestHistory = 32;

        // Combat-owned physical recovery movement (RepositionAndRetry / combat unstuck)
        // under a Deferred loot obligation. While this holds the id of the active
        // Deferred request, the request stays Deferred and no stationary loot cycle may
        // start (the character is physically walking under combat ownership). Guarded by
        // _cameraCursorOwnershipGate; 0 = no combat-owned recovery movement is active.
        private long _combatRecoveryMovementRequestId;

        // Exclusive camera ownership for normal loot scans. This is set under
        // _cameraCursorOwnershipGate before camera writes and included in
        // LootOwnsCameraOrCursorLocked, so no movement/retarget write can interleave
        // with the verified scan view. The lock is never held across a wait.
        private volatile bool _lootScanCameraOwned;
        private bool _lootCameraReady;
        private short _lootCameraRequestedDistance;
        private DateTime _lootCameraSettledAtUtc = DateTime.MinValue;
        private bool _wKeyCameraOwnerHeld;

        // ── Passive moving pre-scan (MoveAndAttackAndLoot travel) ──
        // This is a lightweight candidate detector, never a collection operation. It
        // captures the current view without touching the camera/cursor/navigation and
        // only decides whether a stationary verification is worth starting.
        private volatile bool _moveAndAttackAndLootMode;
        private DateTime _nextPassivePreScanAt = DateTime.MinValue;
        private DateTime _lastPassivePreScanLogAt = DateTime.MinValue;
        private DateTime _lastPassivePreScanFailureLogAt = DateTime.MinValue;
        private string _lastPassivePreScanFailure = string.Empty;

        /// <summary>Evidence from the travel-candidate request that is currently executing.</summary>
        private TravelCandidateContext? _activeTravelCandidate;

        /// <summary>Bounded duplicate suppression for travel candidates that failed verification.</summary>
        private readonly CandidateSuppressionTracker _candidateSuppression = new();

        private sealed class TravelCandidateContext
        {
            public long RequestId { get; init; }
            public Rectangle Bounds { get; init; }
            public int CandidateComponents { get; init; }
            public float PlayerX { get; init; }
            public float PlayerY { get; init; }
            public DateTime ObservedAtUtc { get; init; }
            public bool ItemCollected { get; set; }
        }

        /// <summary>
        /// Evidence-based duplicate suppression for pre-scan candidates. A candidate is
        /// suppressed only while the same screen region keeps failing verification; a
        /// candidate whose bounds move is new evidence and is allowed to stop navigation.
        /// Repeated failures grow a bounded backoff, so a static UI artifact cannot
        /// produce a stop/start loop, but no location is blacklisted permanently.
        /// </summary>
        internal sealed class CandidateSuppressionTracker
        {
            private readonly object _gate = new();
            private Rectangle _bounds;
            private DateTime _suppressedUntilUtc = DateTime.MinValue;
            private int _failureCount;

            public int FailureCount
            {
                get { lock (_gate) return _failureCount; }
            }

            public bool IsSuppressed(Rectangle bounds, DateTime now)
            {
                lock (_gate)
                {
                    if (_failureCount <= 0)
                        return false;
                    if (now >= _suppressedUntilUtc)
                    {
                        _failureCount = 0;
                        return false;
                    }
                    if (!IsSameRegion(_bounds, bounds))
                    {
                        // The visual evidence moved: this may be a different drop.
                        _failureCount = 0;
                        return false;
                    }
                    return true;
                }
            }

            public (int FailureCount, int DurationMs) RecordFailure(Rectangle bounds, DateTime now)
            {
                lock (_gate)
                {
                    bool sameRegion = _failureCount > 0 &&
                                      now < _suppressedUntilUtc &&
                                      IsSameRegion(_bounds, bounds);
                    _failureCount = sameRegion ? _failureCount + 1 : 1;
                    _bounds = bounds;
                    int shift = Math.Min(_failureCount - 1, 5);
                    int durationMs = Math.Min(
                        BotConstants.Loot.PassivePreScanSuppressionBaseMs * (1 << shift),
                        BotConstants.Loot.PassivePreScanSuppressionMaxMs);
                    _suppressedUntilUtc = now.AddMilliseconds(durationMs);
                    return (_failureCount, durationMs);
                }
            }

            public void Clear()
            {
                lock (_gate)
                {
                    _failureCount = 0;
                    _suppressedUntilUtc = DateTime.MinValue;
                }
            }

            private static bool IsSameRegion(Rectangle a, Rectangle b)
                => LootSystem.IsSameCandidateRegion(a, b);
        }

        /// <summary>
        /// Time since the last item was collected. Used by the movement system to extend
        /// its post-combat loot wait while the loot system is still making progress
        /// (TimeSpan.MaxValue when nothing was collected yet this session).
        /// </summary>
        public TimeSpan TimeSinceLastItemCollected =>
            _lastItemCollectedAt == DateTime.MinValue
                ? TimeSpan.MaxValue
                : DateTime.UtcNow - _lastItemCollectedAt;

        /// <summary>
        /// True while the loot machine is actively collecting (area-loot / pixel scan).
        /// False when idle or after a full scan pass completed with no confirmed items.
        /// The movement system waits for this to become false after a kill, so it does
        /// not walk away before all drops are collected.
        /// </summary>
        public bool IsLootCycleActive =>
            _lootState == LootMachineState.PostMobTab ||
            _lootState == LootMachineState.AreaLoot ||
            _lootState == LootMachineState.AreaLootWait ||
            _lootState == LootMachineState.Scan ||
            _lootState == LootMachineState.PostKillSodSopLoot;

        internal bool TryReserveInputForAutoBuff()
        {
            lock (_cameraCursorOwnershipGate)
            {
                if (_autoBuffInputReserved || _dotSweepInputOwner != null || _lootUpdatesInProgress != 0 || _diagnosticScanActive != 0 ||
                    _lootScanCameraOwned || _isCollecting || IsLootCycleActive || IsPinkScanPendingOrActive ||
                    HasActiveMandatoryLootRequest)
                    return false;

                _autoBuffInputReserved = true;
                return true;
            }
        }

        internal void ReleaseInputForAutoBuff()
        {
            lock (_cameraCursorOwnershipGate)
                _autoBuffInputReserved = false;
        }

        internal bool TryReserveInputForDotSweep(object owner)
        {
            lock (_cameraCursorOwnershipGate)
            {
                if ((_dotSweepInputOwner != null && _dotSweepInputOwner != owner) ||
                    _autoBuffInputReserved || _diagnosticScanActive != 0 ||
                    LootOwnsCameraOrCursorLocked() ||
                    (!IsAutomaticLootSuppressed && (_lootUpdatesInProgress != 0 ||
                    _activeMandatoryLootRequest?.State is LootRequestState.Pending or LootRequestState.Running)))
                    return false;

                _dotSweepInputOwner = owner;
                return true;
            }
        }

        internal void ReleaseInputForDotSweep(object owner)
        {
            lock (_cameraCursorOwnershipGate)
            {
                if (_dotSweepInputOwner == owner)
                    _dotSweepInputOwner = null;
            }
        }

        /// <summary>
        /// True while the effective waypoint mode is MoveAndAttackAndLoot. In this mode
        /// the normal-loot collector is request-driven: it never starts a full
        /// stationary cycle on a timer. While travelling it runs only the passive
        /// pre-scan; a mandatory post-kill request or a travel-candidate verification
        /// explicitly starts the full scan.
        /// </summary>
        public bool MoveAndAttackAndLootMode
        {
            get => _moveAndAttackAndLootMode;
            set
            {
                lock (_cameraCursorOwnershipGate)
                {
                    _moveAndAttackAndLootMode = value;
                    if (!value)
                        ClearPostKillHandoff();
                }
            }
        }

        /// <summary>Defers the combined post-kill scan while MovementSystem checks for nearby mobs.</summary>
        public Func<bool>? ShouldWithholdPostKillNormalLoot { get; set; }
        internal Func<bool>? SuppressTargetCycle { get; set; }
        internal Func<int, bool>? ShouldIgnoreCombatTarget { get; set; }

        /// <summary>
        /// Effective profile/path automatic-loot policy. When true, no automatic loot
        /// work may start: no normal or SOD/SOP scans, no passive pre-scan, no mandatory
        /// request, no loot camera/screenshot ownership and no item collection. Enabling
        /// it cancels pending/queued work, releases the loot camera/cursor and cancels
        /// any mandatory navigation obligation without ever marking it completed.
        /// Player-marker safety notifications stay functional.
        /// </summary>
        public bool AutomaticLootDisabled
        {
            get => _automaticLootDisabled;
            set
            {
                lock (_cameraCursorOwnershipGate)
                {
                    if (_automaticLootDisabled == value)
                        return;
                    _automaticLootDisabled = value;
                }

                if (value)
                {
                    ClearPostKillHandoff();
                    ResetPlayerMarkerConfirmation();
                    CancelAllLootWork("automatic loot disabled by profile/path policy");
                    _log("[Loot] Automatic loot DISABLED by profile/path policy — no scans, loot camera changes, loot screenshots or collection; movement/combat continue.");
                }
                else
                {
                    _log("[Loot] Automatic loot enabled by profile/path policy.");
                }
            }
        }

        /// <summary>True when a mandatory request still owns the navigation obligation.</summary>
        public bool HasActiveMandatoryLootRequest
        {
            get
            {
                lock (_cameraCursorOwnershipGate)
                {
                    return _activeMandatoryLootRequest != null &&
                           IsMandatoryRequestActiveLocked(_activeMandatoryLootRequest);
                }
            }
        }

        /// <summary>
        /// Reads the request that currently blocks navigation (if any). Movement uses
        /// this to adopt a travel-candidate request created by the passive pre-scan;
        /// it never needs to create a second obligation for the same evidence.
        /// </summary>
        public bool TryGetActiveMandatoryLootRequest(
            out long requestId,
            out LootBarrierReason reason)
        {
            lock (_cameraCursorOwnershipGate)
            {
                if (_activeMandatoryLootRequest != null &&
                    IsMandatoryRequestActiveLocked(_activeMandatoryLootRequest))
                {
                    requestId = _activeMandatoryLootRequest.Id;
                    reason = _activeMandatoryLootRequest.Reason;
                    return true;
                }
            }

            requestId = 0;
            reason = default;
            return false;
        }

        /// <summary>
        /// MovementSystem confirms that W and ordinary steering were released for this
        /// request. The stationary camera is only applied after this acknowledgement (or
        /// the bounded fallback) so the loot zoom can never race a walking character.
        /// </summary>
        public void NotifyNavigationHeld(long requestId)
        {
            if (requestId <= 0)
                return;

            lock (_cameraCursorOwnershipGate)
            {
                if (_activeMandatoryLootRequest == null ||
                    _activeMandatoryLootRequest.Id != requestId ||
                    _activeMandatoryLootRequest.NavigationHeld)
                    return;

                _activeMandatoryLootRequest.NavigationHeld = true;
                _activeMandatoryLootRequest.UpdatedAtUtc = DateTime.UtcNow;
                _log($"[LootVerify] Navigation held request={requestId} reason={_activeMandatoryLootRequest.Reason}.");
            }
        }

        /// <summary>
        /// Creates or coalesces a mandatory loot request. With freshPostKill, each new
        /// kill supersedes any older pending/running/deferred request and starts a new
        /// generation. Other callers still coalesce active requests. A post-kill reason
        /// always wins over a travel candidate.
        /// </summary>
        public long BeginMandatoryLootRequest(LootBarrierReason reason, bool freshPostKill = false)
        {
            lock (_cameraCursorOwnershipGate)
            {
                if (IsAutomaticLootSuppressed)
                    return 0;

                // A kill starts a new loot generation at the player's current position.
                // A deferred request from an earlier kill (or a travel candidate) must
                // never start collecting after this kill's target check is finished.
                if (freshPostKill && reason == LootBarrierReason.PostKill &&
                    _activeMandatoryLootRequest != null &&
                    IsMandatoryRequestActiveLocked(_activeMandatoryLootRequest))
                {
                    MandatoryLootRequest previous = _activeMandatoryLootRequest;
                    previous.State = LootRequestState.Cancelled;
                    previous.Detail = "superseded by a new kill";
                    previous.UpdatedAtUtc = DateTime.UtcNow;
                    _activeMandatoryLootRequest = null;
                    _activeTravelCandidate = null;
                    _combatRecoveryMovementRequestId = 0;
                    _candidateSuppression.Clear();
                    ClearLootProbeProgress();
                    _log($"[LootBarrier] Superseded request={previous.Id} after a new kill; previous scan results discarded.");
                }
                if (freshPostKill && reason == LootBarrierReason.PostKill)
                {
                    System.Threading.Interlocked.Exchange(
                        ref _freshPostKillRequestSelectionGeneration,
                        System.Threading.Interlocked.Read(ref _mobSelectionGeneration));
                    ClearPostKillHandoff();
                }

                if (_activeMandatoryLootRequest != null &&
                    IsMandatoryRequestActiveLocked(_activeMandatoryLootRequest))
                {
                    if (reason == LootBarrierReason.PostKill ||
                        _activeMandatoryLootRequest.Reason != LootBarrierReason.PostKill)
                        _activeMandatoryLootRequest.Reason = reason;
                    if (reason == LootBarrierReason.PostKill)
                        _activeTravelCandidate = null;
                    _activeMandatoryLootRequest.UpdatedAtUtc = DateTime.UtcNow;
                    _log($"[LootBarrier] obligation preserved request={_activeMandatoryLootRequest.Id} " +
                         $"state={_activeMandatoryLootRequest.State} reason={_activeMandatoryLootRequest.Reason}.");
                    return _activeMandatoryLootRequest.Id;
                }

                var request = new MandatoryLootRequest
                {
                    Id = ++_nextMandatoryLootRequestId,
                    Reason = reason,
                    State = LootRequestState.Pending,
                    Detail = "request armed",
                    CreatedAtUtc = DateTime.UtcNow,
                    UpdatedAtUtc = DateTime.UtcNow,
                    NeedsFreshCycle = true
                };
                _activeMandatoryLootRequest = request;
                _lastMandatoryLootRequest = request;
                // A brand new generation can never be owned by a stale combat-recovery handoff.
                _combatRecoveryMovementRequestId = 0;
                RememberMandatoryRequestLocked(request);
                _log($"[LootBarrier] Armed reason={reason} request={request.Id}");
                return request.Id;
            }
        }

        /// <summary>Reads the authoritative lifecycle snapshot for one request id.</summary>
        public bool TryGetMandatoryLootRequestStatus(long requestId, out LootRequestStatus status)
        {
            lock (_cameraCursorOwnershipGate)
            {
                if (requestId > 0 && _mandatoryLootRequestHistory.TryGetValue(requestId, out MandatoryLootRequest? request))
                {
                    status = request.Snapshot();
                    return true;
                }
            }

            status = default;
            return false;
        }

        /// <summary>
        /// Cancels one request without ever producing a success state. Used for host
        /// stop/mode changes; movement must keep navigation blocked on this result.
        /// </summary>
        public void CancelMandatoryLootRequest(long requestId, string reason)
        {
            lock (_cameraCursorOwnershipGate)
            {
                if (requestId <= 0 || _activeMandatoryLootRequest == null ||
                    _activeMandatoryLootRequest.Id != requestId ||
                    !IsMandatoryRequestActiveLocked(_activeMandatoryLootRequest))
                    return;

                MandatoryLootRequest request = _activeMandatoryLootRequest;
                request.State = LootRequestState.Cancelled;
                request.Detail = reason ?? "cancelled";
                request.UpdatedAtUtc = DateTime.UtcNow;
                _activeMandatoryLootRequest = null;
                if (_activeTravelCandidate?.RequestId == requestId)
                    _activeTravelCandidate = null;
                if (_combatRecoveryMovementRequestId == requestId)
                    _combatRecoveryMovementRequestId = 0;
                ReleaseLootScanCameraLocked($"request {requestId} cancelled");
                _log($"[LootBarrier] Cancelled request={requestId} reason={request.Detail}");
            }
        }

        /// <summary>
        /// Atomically hands the character to a combat-owned physical recovery for one
        /// Deferred loot request. While the handoff is held the request stays
        /// Deferred and no stationary loot cycle/camera may start, so a zoom can never
        /// race the recovery walk. The exact Deferred generation can be either a post-kill
        /// request or a travel candidate interrupted by combat.
        /// </summary>
        internal bool TryBeginCombatRecoveryMovement(long requestId)
        {
            if (requestId <= 0)
                return false;

            lock (_cameraCursorOwnershipGate)
            {
                MandatoryLootRequest? request = _activeMandatoryLootRequest;
                if (request == null || request.Id != requestId ||
                    request.State != LootRequestState.Deferred)
                    return false;

                if (_combatRecoveryMovementRequestId != 0)
                    return false;

                // Never begin the handoff while a capture/collection still drives the
                // character or the camera.
                if (_isCollecting || _lootState == LootMachineState.PostKillSodSopLoot)
                    return false;

                _combatRecoveryMovementRequestId = requestId;
                _log($"[LootBarrier] Combat recovery movement authorized request={requestId} — obligation stays Deferred.");
                return true;
            }
        }

        /// <summary>
        /// Releases the combat-owned recovery handoff. The obligation is untouched: it
        /// stays Deferred with its original id and resumes normally once combat ends.
        /// Idempotent and safe to call for an already released/foreign generation.
        /// </summary>
        internal void EndCombatRecoveryMovement(long requestId)
        {
            lock (_cameraCursorOwnershipGate)
            {
                if (_combatRecoveryMovementRequestId == 0 ||
                    (requestId > 0 && _combatRecoveryMovementRequestId != requestId))
                    return;

                long released = _combatRecoveryMovementRequestId;
                _combatRecoveryMovementRequestId = 0;
                _log($"[LootBarrier] Combat recovery movement released request={released} — obligation preserved.");
            }
        }

        /// <summary>True while combat-owned recovery movement holds the character for this request.</summary>
        internal bool IsCombatRecoveryMovementActiveFor(long requestId)
        {
            lock (_cameraCursorOwnershipGate)
                return requestId > 0 && _combatRecoveryMovementRequestId == requestId;
        }

        /// <summary>Most recently resolved game window handle.</summary>
        private nint _hwnd;

        /// <summary>Cached process-scoped game window handle (fallback when no title matches).</summary>
        private nint _processGameWindow;

        /// <summary>Throttles the "loot work cleared" log so a persistent state cannot spam.</summary>
        private string _lastLootWorkClearedReason = string.Empty;
        private DateTime _lastLootWorkClearedAt = DateTime.MinValue;
        private const int LootWorkClearedLogCooldownMs = 5000;

        /// <summary>
        /// Loot-priority mode (profile flag "Loot Priority"): when a mob is killed, loot
        /// starts immediately instead of TABbing to check for more mobs first. The loot
        /// machine waits ~200ms for the drops to appear, then area-loots / pixel-scans
        /// until everything is collected (<see cref="IsLootingActive"/>); only then may
        /// the combat system select the next target and movement resume. While a mob is
        /// TARGETED the loot machine pauses completely (no scans during combat — it just
        /// waits), and a mob selected mid-loot interrupts the loot phase so combat takes
        /// over; the next kill re-arms it.
        /// </summary>
        public bool LootPriorityMode { get; set; } = false;

        /// <summary>
        /// Limits automatic pickups in MoveAndAttack to SOD/SOP. Its post-kill
        /// request uses the shared loot scan and camera.
        /// </summary>
        public bool PinkLootOnlyMode
        {
            get => _pinkLootOnlyMode;
            set
            {
                lock (_cameraCursorOwnershipGate)
                {
                    bool changed = _pinkLootOnlyMode != value;
                    _pinkLootOnlyMode = value;
                    if (!value &&
                        (changed || _pinkScanRequested || _pinkScanOwnsCameraCursor ||
                         _lootState == LootMachineState.PostKillSodSopLoot))
                    {
                        CancelPinkModeWorkLocked();
                    }
                }
            }
        }

        /// <summary>
        /// Enables player-marker pixel checks during loot scan passes. The host sets this
        /// for MoveAndAttack and MoveAndAttackAndLoot waypoints; loot scanning also
        /// requires that the player is outside the city.
        /// </summary>
        public bool PlayerMarkerScanEnabled
        {
            get => _playerMarkerScanEnabled;
            set
            {
                _playerMarkerScanEnabled = value;
                if (!value)
                    ResetPlayerMarkerConfirmation();
            }
        }

        /// <summary>
        /// Live movement-mode gate for other-player detection. The host wires this to the
        /// active <see cref="MovementSystem.CurrentMode"/> so OnlyMove never scans. Null keeps
        /// the existing behavior (detection allowed) for standalone/manual loot instances.
        /// Evaluated immediately before each scan/report, so a delayed result from a previous
        /// combat waypoint cannot trigger the city response after the mode switched.
        /// </summary>
        public Func<bool>? IsPlayerDetectionEnabled { get; set; }

        private bool IsOtherPlayerDetectionAllowed => IsPlayerDetectionEnabled?.Invoke() ?? true;

        /// <summary>Called when a confirmed other-player marker should trigger bot safety behavior.</summary>
        public Action? OtherPlayerMarkerDetected { get; set; }

        /// <summary>
        /// Optional live setting for whether a confirmed marker should trigger bot safety
        /// behavior. Null preserves the default behavior (stop/return to city).
        /// </summary>
        public Func<bool>? ShouldStopOnOtherPlayerMarker { get; set; }

        /// <summary>
        /// Optional live faction-ignore policy. When it returns true for a detected marker,
        /// that marker does not trigger the stop/return-to-city behavior (and no repeated
        /// diagnostic screenshots are written for it). Null uses the process-wide
        /// <see cref="OtherPlayerIgnoreSettings"/> policy set from the bot window.
        /// </summary>
        public Func<PlayerMarkerCandidate, bool>? ShouldIgnoreOtherPlayerMarker { get; set; }

        private bool IsIgnoredOtherPlayerMarker(PlayerMarkerCandidate candidate)
            => (ShouldIgnoreOtherPlayerMarker ?? OtherPlayerIgnoreSettings.ShouldIgnore)(candidate);

        /// <summary>
        /// Runs the confirmed-marker safety behavior for a marker detected outside the
        /// periodic loot scan — the MovementSystem attack-start player-pixel check. The
        /// caller has already saved the annotated diagnostic screenshot.
        /// </summary>
        internal void ReportImmediateOtherPlayerMarker(PlayerMarkerCandidate candidate, string source)
        {
            if (!IsOtherPlayerDetectionAllowed)
            {
                ResetPlayerMarkerConfirmation();
                _log($"[PlayerPixels] {source}: other-player marker ignored — detection is disabled " +
                     "for the active movement mode (OnlyMove).");
                return;
            }

            _log($"[PlayerPixels] {source}: other-player marker detected — " +
                 $"{candidate.Faction} bounds={FormatRectangle(candidate.Bounds)} " +
                 $"pixels={candidate.PixelCount} fill={candidate.FillRatio:P0} aspect={candidate.AspectRatio:F2}.");
            if (IsIgnoredOtherPlayerMarker(candidate))
            {
                _log($"[PlayerPixels] {candidate.Faction} faction is ignored by the other-player ignore option; " +
                     "continuing normally.");
                return;
            }

            if (ShouldStopOnOtherPlayerMarker?.Invoke() ?? true)
            {
                try
                {
                    OtherPlayerMarkerDetected?.Invoke();
                }
                catch (ObjectDisposedException)
                {
                    // The EXP loop may already have been torn down between the detection and
                    // this callback; the safety decision itself is unaffected.
                    _log("[PlayerPixels] Other-player response ignored — the owning workflow is already stopped.");
                }
                catch (Exception ex)
                {
                    _log($"[PlayerPixels] Other-player response failed: {ex.Message}");
                }
            }
            else
            {
                _log("[PlayerPixels] Stop/return-to-city behavior is disabled; continuing normally.");
            }
        }

        /// <summary>Requests a shared post-kill scan for SOD/SOP in MoveAndAttack.</summary>
        public void RequestPinkScan()
        {
            DateTime now = DateTime.UtcNow;
            lock (_cameraCursorOwnershipGate)
            {
                if (IsAutomaticLootSuppressed)
                    return;

                if (!_pinkLootOnlyMode)
                    return;

                _pinkScanRequestedAt = now;
                _pinkScanRequested = true;
            }
            _log("[Loot] Post-kill loot scan requested with SOD/SOP pickup enabled.");
        }

        /// <summary>
        /// True while the post-kill SOD/SOP pink scan is requested or running. The
        /// movement system holds combat/movement while this is true, so the drop check
        /// always finishes before the bot walks away or starts the next fight.
        /// </summary>
        public bool IsPinkScanPendingOrActive =>
            _pinkScanRequested || _lootState == LootMachineState.PostKillSodSopLoot;

        /// <summary>
        /// Runs a movement camera write only when loot does not own the camera. The
        /// shared gate makes the ownership check and write atomic with scan startup.
        /// </summary>
        internal bool TryRunMovementCameraAction(Action action)
        {
            ArgumentNullException.ThrowIfNull(action);
            lock (_cameraCursorOwnershipGate)
            {
                if (LootOwnsCameraOrCursorLocked())
                    return false;
                action();
                return true;
            }
        }

        /// <summary>
        /// Runs a movement cursor write only when loot does not own the cursor. The
        /// shared gate prevents fast-turn mouse positioning from racing a loot probe.
        /// </summary>
        internal bool TryRunMovementCursorAction(Action action)
        {
            ArgumentNullException.ThrowIfNull(action);
            lock (_cameraCursorOwnershipGate)
            {
                if (LootOwnsCameraOrCursorLocked())
                    return false;
                action();
                return true;
            }
        }

        internal bool TryRunMovementTargetAction(Action action)
        {
            ArgumentNullException.ThrowIfNull(action);
            lock (_cameraCursorOwnershipGate)
            {
                bool pinkOwnsTargeting = !_automaticLootDisabled &&
                    (_pinkScanOwnsCameraCursor || _isCollecting ||
                     (!IsNearbyPlayerLootPaused &&
                      (_pinkScanRequested || _lootState == LootMachineState.PostKillSodSopLoot)));
                bool mandatoryLootOwnsTargeting = !IsAutomaticLootSuppressed &&
                    _activeMandatoryLootRequest != null &&
                    (_activeMandatoryLootRequest.State == LootRequestState.Pending ||
                     _activeMandatoryLootRequest.State == LootRequestState.Running);
                if (pinkOwnsTargeting || _lootScanCameraOwned || mandatoryLootOwnsTargeting)
                    return false;
                action();
                return true;
            }
        }

        private bool LootOwnsCameraOrCursorLocked()
            => !_automaticLootDisabled &&
               (_pinkScanOwnsCameraCursor || _lootScanCameraOwned || _isCollecting ||
                (!IsNearbyPlayerLootPaused && (_pinkScanRequested || IsLootCycleActive)));

        private void CancelPinkModeWorkLocked()
        {
            _pinkScanRequested = false;
            _pinkScanRequestedAt = DateTime.MinValue;

            if (_pinkScanOwnsCameraCursor || _lootState == LootMachineState.PostKillSodSopLoot)
                ReleaseLootScanCameraLocked("post-kill pickup cancelled by mode change");
            _pinkScanOwnsCameraCursor = false;
            if (_lootState == LootMachineState.PostKillSodSopLoot)
            {
                _lootState = LootMachineState.Idle;
                _nextActionTime = DateTime.MinValue;
                _isCollecting = false;
                IsLootingActive = false;
            }
            _consecutivePinkCaptureFailures = 0;
        }

        /// <summary>
        /// True while the loot machine is in its post-kill looting phase (loot priority
        /// mode only): set the moment a mob dies (mob selected → no target) and cleared
        /// when a full scan pass finds no more items (everything looted) or the loot is
        /// cancelled (city entered / focus lost). While true, the movement system must
        /// NOT select the next target (no TAB / no attack) and must NOT move to the next
        /// waypoint — loot is the priority.
        /// </summary>
        public bool IsLootingActive { get; private set; } = false;

        /// <summary>
        /// True while the loot machine is in the pixel-scan state (Scan): it is actively
        /// looking for, clicking and walking to ground items.
        /// </summary>
        public bool IsScanActive => _lootState == LootMachineState.Scan ||
                                    _lootState == LootMachineState.PostKillSodSopLoot;

        /// <summary>
        /// True while the loot system is actually collecting a found item (mouseover
        /// confirmed): it left-clicked and the character is auto-walking to the item.
        /// The movement system suspends combat and waypoint movement ONLY while this is
        /// true — scanning alone never interrupts the attack.
        /// </summary>
        public bool IsCollecting => _isCollecting;
        private volatile bool _isCollecting = false;

        /// <summary>Previous tick's IsMobSelected value — used to detect mob death.</summary>
        private bool _wasMobSelectedPrev = false;

        /// <summary>When the last mob-kill was detected (UtcNow) — for elapsed-time logging through the loot chain.</summary>
        private DateTime _lastKillAt = DateTime.MinValue;

        /// <summary>Elapsed-time suffix for loot-chain logs ("" when no recent kill).</summary>
        private string KillElapsed()
        {
            if (_lastKillAt == DateTime.MinValue) return "";
            return $" (+{(DateTime.UtcNow - _lastKillAt).TotalMilliseconds:F0}ms since kill)";
        }

        // ── Client-area tracking (window-position independent) ──
        private int _clientOriginX;
        private int _clientOriginY;
        private int _clientWidth;
        private int _clientHeight;
        private bool _hasClientOrigin;
        private LootClientGeometry? _lastLoggedGeometry;

        // ── Coordinate offset from reference window position ──
        // The hardcoded scan coordinates in BotConstants.Loot are SCREEN-ABSOLUTE values
        // from the old bot, designed for when the game window was at reference position
        // (ExpectedWindowX=447, ExpectedWindowY=77).  The reference client origin (what
        // GetClientRect+ClientToScreen returned at that reference position) is stored in
        // _referenceClientOriginX/Y.  The difference between the CURRENT client origin and
        // the REFERENCE client origin is _coordOffsetX/Y.
        //
        // To convert old screen-absolute coords → current screen coords:
        //     screenX = oldScreenAbsX + _coordOffsetX
        //
        // To convert old screen-absolute coords → bitmap-local (capture-relative) coords:
        //     bitmapX = oldScreenAbsX - _referenceClientOriginX
        private int _referenceClientOriginX;
        private int _referenceClientOriginY;
        private int _coordOffsetX;
        private int _coordOffsetY;

        /// <summary>Startup time — skip scans for the first 5s so loot doesn't run before movement.</summary>
        private readonly DateTime _createdAt = DateTime.UtcNow;

        public LootSystem(
            GameMemoryService memoryService,
            Action<string> log,
            WKeyCameraController? wKeyCameraController = null)
            : this(memoryService, log, wKeyCameraController, LootScanCameraSettings.Shared)
        {
        }

        internal LootSystem(
            GameMemoryService memoryService,
            Action<string> log,
            WKeyCameraController? wKeyCameraController,
            LootScanCameraSettings cameraSettings,
            Func<long>? tickCountMs = null)
        {
            _memoryService = memoryService;
            _log = log;
            _wKeyCameraController = wKeyCameraController;
            _cameraSettings = cameraSettings;
            _tickCountMs = tickCountMs ?? (() => Environment.TickCount64);

            // Bitmap will be created with actual client dimensions once ResolveClientOrigin succeeds.
            _clientWidth = 0;
            _clientHeight = 0;
            _bitmap = null!;
            _graphics = null!;

            // Resolve once for startup diagnostics. CaptureScreen refreshes all geometry
            // before every frame, even when this initial resolution succeeded.
            RefreshClientOrigin();
        }

        // ════════════════════════════════════════════════════════════════
        //  WINDOW CLIENT-AREA RESOLUTION
        //  Uses GetClientRect + ClientToScreen to find where the game
        //  window's client area sits on screen. All scan coordinates in
        //  BotConstants.Loot are treated as client-relative; they are
        //  converted to absolute screen coordinates at capture/click time.
        // ════════════════════════════════════════════════════════════════

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetClientRect(nint hWnd, out RECT lpRect);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool ClientToScreen(nint hWnd, ref POINT lpPoint);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern nint FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern nint GetForegroundWindow();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(nint hWnd);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        /// <summary>
        /// Refreshes the game handle, window rectangle, client origin and client size.
        /// Failed geometry is invalidated; no screen-origin fallback is allowed for a loot
        /// capture because it would turn a bad capture into a false empty scan.
        /// </summary>
        private LootClientGeometry? RefreshClientOrigin()
        {
            LootClientGeometry? resolved = ReadClientGeometry();
            if (resolved is not { IsValid: true } geometry)
            {
                InvalidateClientGeometry(resolved?.WindowHandle ?? nint.Zero);
                return resolved;
            }

            try
            {
                ApplyClientGeometry(geometry);
            }
            catch
            {
                InvalidateClientGeometry(geometry.WindowHandle);
                throw;
            }
            if (_lastLoggedGeometry != geometry)
            {
                _lastLoggedGeometry = geometry;
                _log($"[LootSystem] Game window at screen ({geometry.WindowRectangle.Left}, {geometry.WindowRectangle.Top}), " +
                     $"client area ({_clientOriginX}, {_clientOriginY}) size {_clientWidth}x{_clientHeight}");
                _log($"[LootSystem] Coord offset from reference: ({_coordOffsetX}, {_coordOffsetY}), " +
                     $"reference client origin: ({_referenceClientOriginX}, {_referenceClientOriginY})");
            }
            return geometry;
        }

        private LootClientGeometry? ReadClientGeometry()
        {
            nint hwnd = FindGameWindow();
            if (hwnd == nint.Zero)
                return null;

            POINT topLeft = new() { X = 0, Y = 0 };
            if (!GetClientRect(hwnd, out RECT clientRect) ||
                !GetWindowRect(hwnd, out RECT windowRect) ||
                !ClientToScreen(hwnd, ref topLeft))
                return new LootClientGeometry(hwnd, Rectangle.Empty, Point.Empty, Size.Empty);

            return new LootClientGeometry(
                hwnd,
                Rectangle.FromLTRB(windowRect.Left, windowRect.Top, windowRect.Right, windowRect.Bottom),
                new Point(topLeft.X, topLeft.Y),
                new Size(clientRect.Right - clientRect.Left, clientRect.Bottom - clientRect.Top));
        }

        /// <summary>
        /// Resolves the game window. The known window titles are tried first (they keep the
        /// capture geometry identical to the historical behaviour); when none matches, the
        /// attached game process's main window is used so a changed/localized caption can
        /// never break loot capture and focus checks.
        /// </summary>
        private nint FindGameWindow()
        {
            nint hwnd = FindWindow(null, "Legend of Ares");
            if (hwnd == nint.Zero) hwnd = FindWindow(null, "Ares");
            if (hwnd == nint.Zero) hwnd = FindWindow(null, "Nostalgia");
            if (hwnd == nint.Zero) hwnd = FindWindow(null, "Epic Of Ares Client");
            if (hwnd != nint.Zero)
                return hwnd;

            // Fallback: process-scoped resolution (same source of truth the movement system
            // uses). Cached while the window is still alive.
            if (_processGameWindow != nint.Zero && IsWindow(_processGameWindow))
                return _processGameWindow;

            _processGameWindow = nint.Zero;
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById((int)GameProcessId);
                _processGameWindow = process.MainWindowHandle;
            }
            catch
            {
                _processGameWindow = nint.Zero;
            }
            return _processGameWindow;
        }

        /// <summary>Attached game process id (0 when it is unknown).</summary>
        private uint GameProcessId
        {
            get
            {
                try { return _memoryService.GameSessionIdentity.ProcessId; }
                catch { return 0; }
            }
        }

        private void ApplyClientGeometry(LootClientGeometry geometry)
        {
            _hwnd = geometry.WindowHandle;
            _clientOriginX = geometry.ClientScreenOrigin.X;
            _clientOriginY = geometry.ClientScreenOrigin.Y;
            _clientWidth = geometry.ClientSize.Width;
            _clientHeight = geometry.ClientSize.Height;

            Point offset = geometry.CoordinateOffset;
            Point referenceOrigin = geometry.ReferenceClientOrigin;
            _coordOffsetX = offset.X;
            _coordOffsetY = offset.Y;
            _referenceClientOriginX = referenceOrigin.X;
            _referenceClientOriginY = referenceOrigin.Y;

            // Keep the capture resources when the client size is unchanged. Build the
            // replacement before disposing the previous bitmap so a failed allocation
            // cannot leave a partially initialized capture pair.
            if (_bitmap == null || _bitmap.Width != _clientWidth || _bitmap.Height != _clientHeight)
            {
                var replacement = new Bitmap(_clientWidth, _clientHeight, PixelFormat.Format32bppArgb);
                Graphics replacementGraphics;
                try
                {
                    replacementGraphics = Graphics.FromImage(replacement);
                }
                catch
                {
                    replacement.Dispose();
                    throw;
                }

                _graphics?.Dispose();
                _bitmap?.Dispose();
                _bitmap = replacement;
                _graphics = replacementGraphics;
                _log($"[LootSystem] Bitmap resized to actual client area: {_clientWidth} x {_clientHeight}");
            }

            _hasClientOrigin = true;
        }

        private void InvalidateClientGeometry(nint hwnd = default)
        {
            _hwnd = hwnd;
            _clientOriginX = 0;
            _clientOriginY = 0;
            _clientWidth = 0;
            _clientHeight = 0;
            _referenceClientOriginX = 0;
            _referenceClientOriginY = 0;
            _coordOffsetX = 0;
            _coordOffsetY = 0;
            _hasClientOrigin = false;
        }

        // ── Coordinate conversion helpers ──
        // The hardcoded values in BotConstants.Loot are screen-absolute coordinates
        // from the old bot, designed for reference client origin (450, 103).

        /// <summary>
        /// Converts a hardcoded-old-screen-absolute X to bitmap-local X coordinate
        /// (relative to the current capture origin).
        /// </summary>
        private int OldScreenXToBitmapLocal(int oldScreenAbsX) =>
            oldScreenAbsX - _referenceClientOriginX;

        /// <summary>
        /// Converts a hardcoded-old-screen-absolute Y to bitmap-local Y coordinate
        /// (relative to the current capture origin).
        /// </summary>
        private int OldScreenYToBitmapLocal(int oldScreenAbsY) =>
            oldScreenAbsY - _referenceClientOriginY;

        /// <summary>
        /// Converts bitmap-local coordinates BACK to screen-absolute coordinates
        /// by applying the reference-to-current offset.
        /// Equivalent to: oldScreenAbs + _coordOffset.
        /// </summary>
        private (int ScreenX, int ScreenY) BitmapLocalToScreen(int bitmapLocalX, int bitmapLocalY)
        {
            // The stable capture geometry owns the current origin; this is equivalent
            // to legacy reference-origin + current offset, without stale-offset drift.
            return (bitmapLocalX + _clientOriginX, bitmapLocalY + _clientOriginY);
        }

        /// <summary>
        /// Checks whether the game window is the foreground (focused) window.
        /// If it is not, the loot bot must NOT scan or click to avoid acting on other windows.
        ///
        /// The check accepts any window that belongs to the attached game process, not just
        /// the exact handle of the resolved title: game clients create overlay/child windows
        /// and can change their caption, and a handle-only comparison then reports
        /// "not foreground" while the player is visibly in the game (which used to clear the
        /// loot work on every tick and freeze the bot).
        /// </summary>
        private bool IsGameWindowFocused()
        {
            nint currentGameWindow = FindGameWindow();
            if (currentGameWindow != nint.Zero)
                _hwnd = currentGameWindow;

            return IsGameWindowForeground(_hwnd);
        }

        /// <summary>True when the window belongs to the attached game process.</summary>
        private bool IsGameProcessWindow(nint hwnd)
        {
            uint gameProcessId = GameProcessId;
            if (hwnd == nint.Zero || gameProcessId == 0)
                return false;

            _ = GetWindowThreadProcessId(hwnd, out uint windowProcessId);
            return windowProcessId != 0 && windowProcessId == gameProcessId;
        }

        /// <summary>
        /// True when the game window owns the foreground (input-safe). MovementSystem uses it
        /// to avoid sending TAB/other input to whatever window happens to be on top.
        ///
        /// It is only enforced once a real game frame was captured (that is when the game
        /// window is known and input could actually land somewhere): without a resolved
        /// capture the legacy behaviour applies instead of inventing a focus loss.
        /// </summary>
        internal bool IsGameWindowForegroundForInput
        {
            get
            {
                try
                {
                    if (!_lastStableCaptureGeometry.HasValue)
                        return true;

                    nint gameWindow = FindGameWindow();
                    if (gameWindow != nint.Zero)
                        _hwnd = gameWindow;
                    if (_hwnd == nint.Zero)
                        return true;
                    return IsGameWindowForeground(_hwnd);
                }
                catch
                {
                    return true;
                }
            }
        }

        /// <summary>
        /// True when the foreground window belongs to the game: either the expected handle
        /// itself or any other window owned by the attached game process (overlay/child
        /// windows created by the client). Never treat a different process's window as the
        /// game: input would be sent to it.
        /// </summary>
        private bool IsGameWindowForeground(nint expectedHwnd)
        {
            nint foreground = GetForegroundWindow();
            if (foreground == nint.Zero)
                return false;
            if (expectedHwnd != nint.Zero && foreground == expectedHwnd)
                return true;
            return IsGameProcessWindow(foreground);
        }

        /// <summary>
        /// Logs the scan region details: client origin and all scan ranges
        /// in both client-relative and absolute screen coordinates.
        /// </summary>
        private void LogScanArea()
        {
            _log($"[LootSystem] === Scan Area Report ===");
            _log($"[LootSystem] Client origin (screen): ({_clientOriginX}, {_clientOriginY})");
            _log($"[LootSystem] Client area (actual): {_clientWidth} x {_clientHeight}");
            _log($"[LootSystem] Bitmap size: {(_bitmap?.Width ?? 0)} x {(_bitmap?.Height ?? 0)}");

            LogRegion("SmallScan", smallX, smallY);
            LogRegion("BigScan", bigX, bigY);
            LogRegion("UnderCharScan",
                new[] { BotConstants.Loot.UnderCharScanStartX, BotConstants.Loot.UnderCharScanEndX },
                new[] { BotConstants.Loot.UnderCharScanStartY, BotConstants.Loot.UnderCharScanEndY });
            _log($"[LootSystem] === End Scan Area Report ===");
        }

        private void LogRegion(string name, int[] xRange, int[] yRange)
        {
            int x1 = xRange[0], x2 = xRange[1];
            int y1 = yRange[0], y2 = yRange[1];
            // Convert hardcoded screen-absolute ranges → bitmap-local intervals
            int bx1 = OldScreenXToBitmapLocal(x1), bx2 = OldScreenXToBitmapLocal(x2);
            int by1 = OldScreenYToBitmapLocal(y1), by2 = OldScreenYToBitmapLocal(y2);
            // Convert bitmap-local → current screen
            var (sx1, sy1) = BitmapLocalToScreen(bx1, by1);
            var (sx2, sy2) = BitmapLocalToScreen(bx2, by2);
            _log($"[LootSystem] {name}: (old screen-abs X=[{x1}..{x2}) Y=[{y1}..{y2}))  →  " +
                 $"(bitmap-local X=[{bx1}..{bx2}) Y=[{by1}..{by2}))  →  " +
                 $"(screen X=[{sx1}..{sx2}) Y=[{sy1}..{sy2}))");
        }

        public void Stop()
        {
            CancelAllLootWork("loot loop stopped");
        }

        /// <summary>
        /// Quiesces in-flight pixel scanning before recovery movement/camera takes
        /// exclusive ownership (ReverseDiagonal, waypoint special recovery, map-transition
        /// hold). Any active scan pass or camera/cursor lock is released
        /// synchronously under the ownership gate. A pending mandatory post-kill
        /// obligation is only Deferred — it is never marked Completed or silently lost,
        /// and the ownership remains blocked until the recovery releases it.
        /// </summary>
        public void SuspendForRecovery(string reason)
        {
            CancelAllLootWork(reason, deferMandatoryRequest: true);
        }

        internal bool IsInputQuiescentForMovementDesync
        {
            get
            {
                lock (_cameraCursorOwnershipGate)
                    return _lootUpdatesInProgress == 0 && _diagnosticScanActive == 0
                        && !_autoBuffInputReserved && _dotSweepInputOwner == null
                        && !LootOwnsCameraOrCursorLocked();
            }
        }

        /// <summary>
        /// Releases the capture bitmap/graphics used by a short-lived diagnostic
        /// <see cref="LootSystem"/>. Long-running loot systems live for the whole bot session.
        /// </summary>
        public void Dispose()
        {
            try { Stop(); }
            catch (Exception ex) { _log($"[LootTest] Dispose stop failed: {ex.Message}"); }

            lock (_captureGate)
            {
                _graphics?.Dispose();
                _graphics = null!;
                _bitmap?.Dispose();
                _bitmap = null!;
            }
        }

        /// <summary>
        /// Runs one manual loot diagnostic from the Tools tab: zooms the loot camera,
        /// captures the game client, scans only pink SOD/SOP pixels or scans both pink
        /// SOD/SOP and aquamarine pixels in NormalLoot mode, probes the candidates and
        /// performs the same mouseover-confirmed click as the running bot. This does not
        /// start or alter the loot state machine.
        /// </summary>
        public async Task<LootDiagnosticResult> RunDiagnosticScanAsync(
            LootDiagnosticMode mode, CancellationToken token)
        {
            bool pinkOnly = mode == LootDiagnosticMode.SodSopPink;
            lock (_cameraCursorOwnershipGate)
            {
                if (_autoBuffInputReserved || _dotSweepInputOwner != null ||
                    Interlocked.CompareExchange(ref _diagnosticScanActive, 1, 0) != 0)
                    return BuildDiagnosticResult(mode, LootDiagnosticOutcome.Busy, 0, 0,
                        "Another loot scan or an automatic buff cast owns input.");
            }

            bool diagnosticCameraOwnerHeld = false;
            object diagnosticCameraOwner = new();
            if (_wKeyCameraController != null)
            {
                if (!_wKeyCameraController.TryAcquireExternalCameraOwner(diagnosticCameraOwner))
                {
                    Interlocked.Exchange(ref _diagnosticScanActive, 0);
                    return BuildDiagnosticResult(mode, LootDiagnosticOutcome.Busy, 0, 0,
                        "A bot W input currently owns the camera.");
                }
                diagnosticCameraOwnerHeld = true;
            }

            bool previousCaptureEnabled = ScreenshotService.LootScanCaptureEnabled;
            bool previousProjectScreenshotCapture = ScreenshotService.LootScanCaptureToProjectScreenshots;
            short previousCamera = BotConstants.Camera.DefaultDistanceLock;
            if (_memoryService.TryGetCameraDistance(out short readDistance))
                previousCamera = readDistance;
            else
                _log("[LootTest] Previous camera distance unreadable; the default lock will be restored after the test.");

            short previousVerticalLock = BotConstants.Camera.StationaryVerticalLock;
            bool havePreviousVerticalLock = _memoryService.TryGetCameraVerticalLock(out short readVerticalLock);
            if (havePreviousVerticalLock)
                previousVerticalLock = readVerticalLock;
            else
                _log($"[LootTest] Previous camera vertical lock unreadable; normal loot view {BotConstants.Camera.StationaryVerticalLock} will be left in place.");

            short scanCamera = 0;
            short scanVerticalLock = BotConstants.Camera.StationaryVerticalLock;
            bool cameraSet = false;
            bool cursorSaved = MouseOperations.TryGetCursorPosition(out int cursorX, out int cursorY);
            int items = 0;
            int passes = 0;

            _scanToken = token;
            try
            {
                // Manual diagnostics always keep the analyzed frame(s) so a failed
                // pickup can be inspected in LootSSFolder afterwards.
                ScreenshotService.LootScanCaptureEnabled = true;
                ScreenshotService.LootScanCaptureToProjectScreenshots = true;

                if (!IsGameWindowFocused())
                    return BuildDiagnosticResult(mode, LootDiagnosticOutcome.NotFocused, 0, 0,
                        "Game window is not in the foreground — focus the game and retry.");

                if (_memoryService.GetIsInCity())
                    return BuildDiagnosticResult(mode, LootDiagnosticOutcome.InCity, 0, 0,
                        "Player is in the city — loot scans are disabled there.");

                if (RefreshClientOrigin() is null)
                    return BuildDiagnosticResult(mode, LootDiagnosticOutcome.CaptureFailed, 0, 0,
                        "Game window/client geometry could not be resolved.");

                scanCamera = _cameraSettings.GetDistance(_memoryService.GetCurrentMap(), _log);
                int mouseOverCalibration = BotConstants.GameMagicValues.LootMouseOverValue;
                _log($"[LootTest] {DiagnosticModeName(mode)}: manual scan starting " +
                     $"(client {_clientWidth}x{_clientHeight}, camera {scanCamera}, verticalLock {scanVerticalLock}, " +
                     $"mode={(pinkOnly ? "pink-only" : "normal-loot")}, " +
                     $"item mouseover calibration={mouseOverCalibration} (0x{(uint)mouseOverCalibration:X8})" +
                     (mouseOverCalibration == 0
                         ? " — CAPTURE IT with 'Capture Item Mouseover' or no probe can ever confirm a pickup)."
                         : ")."));
                _log($"[LootTest] Diagnostic screenshots will be saved to: {ScreenshotService.GetDiagnosticLootScanOutputDirectory()}");

                // Match the verified stationary loot view exactly. Waypoint distance
                // updates no longer change the vertical lock while W is held.
                _memoryService.SetCameraDistance(scanCamera);
                _memoryService.SetCameraVerticalLock(scanVerticalLock);
                cameraSet = true;
                if (!_memoryService.TryGetCameraDistance(out short appliedDistance) ||
                    appliedDistance != scanCamera)
                {
                    _log($"[LootTest] WARNING: camera distance {scanCamera} could not be verified; the scan view may differ from normal loot.");
                }
                if (!_memoryService.TryGetCameraVerticalLock(out short appliedVerticalLock) ||
                    appliedVerticalLock != scanVerticalLock)
                {
                    _log($"[LootTest] WARNING: camera vertical lock {scanVerticalLock} could not be verified; the scan view may differ from normal loot.");
                }
                await Task.Delay(DiagnosticCameraSettleMs, token).ConfigureAwait(false);

                var scanMode = pinkOnly ? LootScanMode.PinkOnly : LootScanMode.NormalCombined;
                while (passes < MaxDiagnosticPickupPasses)
                {
                    token.ThrowIfCancellationRequested();
                    passes++;
                    LootScanPassResult pass = ScanRegion(
                        bigX, bigY, "BigScan-Diag", scanMode, scanReason: "manual-diagnostic");
                    if (pass != LootScanPassResult.Collected)
                        return CompleteDiagnosticPass(mode, pass, items, passes);

                    items++;
                }

                return BuildDiagnosticResult(mode, LootDiagnosticOutcome.Collected, items, passes,
                    $"Collected {items} item(s) in {passes} pass(es); manual pickup pass limit reached.");
            }
            catch (OperationCanceledException)
            {
                return BuildDiagnosticResult(mode, LootDiagnosticOutcome.Cancelled, items, passes,
                    "Scan cancelled (timeout or stop request).");
            }
            catch (Exception ex)
            {
                return BuildDiagnosticResult(mode, LootDiagnosticOutcome.Error, items, passes,
                    $"Scan error: {ex.Message}");
            }
            finally
            {
                try
                {
                    if (cameraSet &&
                        (!_memoryService.TryGetCameraDistance(out short currentDistance) ||
                         currentDistance == scanCamera))
                    {
                        RestoreCameraDistance(previousCamera);
                    }

                    // Restore the vertical lock only if the diagnostic still owns the
                    // value it set; a human/movement camera change is left untouched.
                    if (cameraSet &&
                        havePreviousVerticalLock &&
                        (!_memoryService.TryGetCameraVerticalLock(out short currentVerticalLock) ||
                         currentVerticalLock == scanVerticalLock))
                    {
                        if (!_memoryService.TrySetCameraVerticalLock(previousVerticalLock))
                            _memoryService.SetCameraVerticalLock(previousVerticalLock);
                    }

                    if (cursorSaved)
                        MouseOperations.SetCursorPositionAbsolute(cursorX, cursorY);
                }
                catch (Exception ex)
                {
                    _log($"[LootTest] Cleanup failed (camera/cursor restore): {ex.Message}");
                }
                ScreenshotService.LootScanCaptureEnabled = previousCaptureEnabled;
                ScreenshotService.LootScanCaptureToProjectScreenshots = previousProjectScreenshotCapture;
                _scanToken = default;
                if (diagnosticCameraOwnerHeld && _wKeyCameraController != null)
                    _wKeyCameraController.ReleaseExternalCameraOwner(diagnosticCameraOwner, restoreStationary: false);
                Interlocked.Exchange(ref _diagnosticScanActive, 0);
            }
        }

        internal LootDiagnosticResult CompleteDiagnosticPass(
            LootDiagnosticMode mode, LootScanPassResult pass, int items, int passes)
        {
            return pass switch
            {
                LootScanPassResult.NoItem when items > 0 => BuildDiagnosticResult(
                    mode, LootDiagnosticOutcome.Collected, items, passes,
                    $"Collected {items} item(s) in {passes} pass(es); final scan found no remaining loot."),
                LootScanPassResult.NoItem => BuildDiagnosticResult(
                    mode, LootDiagnosticOutcome.NoItem, items, passes,
                    $"Scan completed with no matching item collected ({passes} pass(es), {items} item(s) already collected)."),
                LootScanPassResult.CaptureFailed => BuildDiagnosticResult(
                    mode, LootDiagnosticOutcome.CaptureFailed, items, passes,
                    "Game-client capture failed — see the [LootCapture] log lines above."),
                LootScanPassResult.CameraVerificationFailed => BuildDiagnosticResult(
                    mode, LootDiagnosticOutcome.CaptureFailed, items, passes,
                    "Loot scan camera could not be verified — the frame was not analyzed."),
                LootScanPassResult.InvalidGeometry => BuildDiagnosticResult(
                    mode, LootDiagnosticOutcome.CaptureFailed, items, passes,
                    "Loot scan geometry was invalid — the scan was not treated as empty."),
                LootScanPassResult.Incomplete or LootScanPassResult.ProbeBudgetExhausted => BuildDiagnosticResult(
                    mode, LootDiagnosticOutcome.CaptureFailed, items, passes,
                    "Loot scan pass was incomplete — the scan was not treated as empty."),
                LootScanPassResult.Cancelled => BuildDiagnosticResult(
                    mode, LootDiagnosticOutcome.Cancelled, items, passes,
                    "Scan cancelled (timeout, focus loss, or city entry)."),
                LootScanPassResult.PickupUnconfirmed => BuildDiagnosticResult(
                    mode, LootDiagnosticOutcome.PickupUnconfirmed, items, passes,
                    $"Pickup unconfirmed in the final pass ({items} item(s) already collected)."),
                _ => BuildDiagnosticResult(
                    mode, LootDiagnosticOutcome.CaptureFailed, items, passes,
                    $"Scan ended without a valid empty result ({passes} pass(es)).")
            };
        }

        private LootDiagnosticResult BuildDiagnosticResult(
            LootDiagnosticMode mode, LootDiagnosticOutcome outcome,
            int items, int passes, string detail)
        {
            _log($"[LootTest] {DiagnosticModeName(mode)}: {detail}");
            return new LootDiagnosticResult(mode, outcome, items, passes, detail);
        }

        private static string DiagnosticModeName(LootDiagnosticMode mode) =>
            mode == LootDiagnosticMode.SodSopPink ? "SOD/SOP" : "Normal";

        public async Task Update(CancellationToken token)
        {
            bool dotSweepActive;
            lock (_cameraCursorOwnershipGate)
            {
                if (_autoBuffInputReserved)
                    return;

                dotSweepActive = _dotSweepInputOwner != null;
                if (!dotSweepActive)
                    _lootUpdatesInProgress++;
            }

            if (dotSweepActive)
            {
                // A scheduled other-player confirmation only captures the current frame.
                // It can still trigger the existing safety response while loot input is held.
                if (!token.IsCancellationRequested && !_automaticLootDisabled && IsGameWindowFocused())
                {
                    if (IsNearbyPlayerLootPaused)
                        PollNearbyPlayerPresence();
                    ConfirmPlayerMarkerIfDue();
                }
                return;
            }

            try
            {
                await UpdateCore(token);
            }
            catch (OperationCanceledException)
            {
                CancelAllLootWork("stop/cancellation during scan");
                throw;
            }
            finally
            {
                lock (_cameraCursorOwnershipGate)
                    _lootUpdatesInProgress--;
            }
        }

        private async Task UpdateCore(CancellationToken token)
        {
            _scanToken = token;
            if (token.IsCancellationRequested)
            {
                CancelAllLootWork("stop/cancellation");
                return;
            }

            // ── Authoritative profile/path policy gate ──
            // No automatic work may start here: no capture, no camera write, no scan, no
            // collection and no mandatory request. Releasing any residual ownership is
            // permitted cleanup, never a completed scan.
            if (_automaticLootDisabled)
            {
                CancelAllLootWork("automatic loot disabled by profile/path policy");
                await Task.Delay(BotConstants.Delays.LootUpdateMs, token);
                return;
            }

            // ── Focus guard: resolve the current game handle before checking focus.
            //    Do not capture or click if another window is foreground. ──
            if (!IsGameWindowFocused())
            {
                ResetPlayerMarkerConfirmation();
                CancelAllLootWork("game window is not foreground", deferMandatoryRequest: true);
                if (!_focusCaptureSkipLogged)
                {
                    _focusCaptureSkipLogged = true;
                    _log("[LootCapture] CAPTURE SKIPPED status=NotForeground (no scan result recorded).");
                }
                await Task.Delay(BotConstants.Delays.LootUpdateMs, token);
                return;
            }
            _focusCaptureSkipLogged = false;

            // ── Startup guard: skip scans for the first 5 seconds so loot
            //    doesn't start before the movement bot begins moving. ──
            if ((DateTime.UtcNow - _createdAt).TotalSeconds < 5.0)
            {
                await Task.Delay(BotConstants.Delays.LootUpdateMs, token);
                return;
            }

            // ── If in city, NEVER scan — cancel any loot in progress. ──
            if (_memoryService.GetIsInCity())
            {
                ResetPlayerMarkerConfirmation();
                CancelAllLootWork("city entry");
                await Task.Delay(BotConstants.Delays.LootUpdateMs, token);
                return;
            }

            if (!PinkLootOnlyMode &&
                _lootState == LootMachineState.PostKillSodSopLoot)
                CancelPinkScanWork("waypoint mode changed");

            if (IsNearbyPlayerLootPaused)
                PollNearbyPlayerPresence();
            if (ConfirmPlayerMarkerIfDue())
            {
                if (!token.IsCancellationRequested)
                    await Task.Delay(BotConstants.Delays.LootUpdateMs, token);
                return;
            }

            if (IsNearbyPlayerLootPaused)
            {
                ClearPostKillHandoff();
                CancelAllLootWork("automatic loot paused due to a nearby player");
                await Task.Delay(BotConstants.Delays.LootUpdateMs, token);
                return;
            }

            // ── Track mob selection to detect mob death ──
            bool isMobSelected = HasSelectedCombatMob(out bool ignoredTarget);
            // Disengaging from a stalled target must not look like a kill.
            if (ignoredTarget || SuppressTargetCycle?.Invoke() == true)
                _wasMobSelectedPrev = false;

            // ── Post-kill SOD/SOP pink-scan request ──
            // Keep a fresh request marked pending until it is atomically transferred to
            // the post-kill state so movement cannot take camera ownership in the handoff.
            bool pinkScanRequested = false;
            bool droppedPinkRequest = false;
            bool modeChangedPinkRequest = false;
            lock (_cameraCursorOwnershipGate)
            {
                if (_pinkScanRequested)
                {
                    bool fresh = (DateTime.UtcNow - _pinkScanRequestedAt).TotalMilliseconds <=
                                 BotConstants.Loot.PinkScanRequestTtlMs;
                    bool modeAllowsPinkScan = _pinkLootOnlyMode;
                    if (!modeAllowsPinkScan || !fresh)
                    {
                        _pinkScanRequested = false;
                        _pinkScanRequestedAt = DateTime.MinValue;
                        droppedPinkRequest = !fresh;
                        modeChangedPinkRequest = fresh && !modeAllowsPinkScan;
                    }
                    else
                    {
                        pinkScanRequested = true;
                    }
                }
            }
            if (modeChangedPinkRequest)
                _log("[Loot] Pink scan request cancelled because SOD/SOP mode changed.");
            else if (droppedPinkRequest)
                _log("[Loot] Stale pink-scan request dropped (expired before it could start).");

            // Mob just died (was selected → no longer selected). Movement owns the
            // close-camera TAB check in SOD/SOP mode: the immediate pink scan is only
            // started when that check found no nearby mob. Loot-priority and normal loot
            // modes retain their existing behavior.
            if (_wasMobSelectedPrev && !isMobSelected)
            {
                _wasMobSelectedPrev = false;
                _lastKillAt = DateTime.UtcNow;
                if (PinkLootOnlyMode)
                {
                    _log("[Loot] Mob killed — immediate SOD/SOP scan deferred until the close-camera mob check finishes.");
                }
                else if (MoveAndAttackAndLootMode)
                {
                    // Loot.Update can observe the death one tick before MovementSystem
                    // opens the fresh post-kill request. Do not start a travel scan or
                    // service an old request in that handoff window.
                    // Movement may already have opened this kill's fresh request.
                    // Only wait when the latest request predates the mob we just saw.
                    MarkPostKillHandoffIfNeeded();
                    // The mandatory post-kill request belongs to MovementSystem.
                    // Never start the legacy timer-driven collector here: that was the
                    // source of repeated stationary scans during ordinary travel.
                    _lootState = LootMachineState.Idle;
                    _nextActionTime = DateTime.UtcNow;
                    _consecutiveEmptySpacePresses = 0;
                    IsLootingActive = false;
                    _log("[Loot] Mob killed — waiting for the mandatory post-kill loot request (reason=PostKillMandatory); the combined scan follows the close-mob check.");
                }
                else if (LootPriorityMode)
                {
                    _log($"[Loot] Mob killed (loot priority) — waiting {BotConstants.Delays.LootPostKillDelayMs}ms for drops, then scanning with SOD/SOP priority.");
                    IsLootingActive = true;
                    _lootState = LootMachineState.Scan;
                    _nextActionTime = DateTime.UtcNow.AddMilliseconds(BotConstants.Delays.LootPostKillDelayMs);
                    _consecutiveEmptySpacePresses = 0;
                }
                else
                {
                    _log("[Loot] Mob killed — pressing TAB to check for more mobs.");
                    _lootState = LootMachineState.PostMobTab;
                    _nextActionTime = DateTime.UtcNow;
                    _consecutiveEmptySpacePresses = 0;
                }
            }

            // ── Start the post-kill SOD/SOP pink scan ──
            // Transfer request ownership atomically. Re-requests during an existing pass
            // are coalesced.
            bool pinkScanStarted = false;
            if (pinkScanRequested)
            {
                lock (_cameraCursorOwnershipGate)
                {
                    bool modeAllowsPinkScan = _pinkLootOnlyMode;
                    if (modeAllowsPinkScan && _pinkScanRequested &&
                        _lootState != LootMachineState.PostKillSodSopLoot)
                    {
                        _pinkScanRequested = false;
                        _pinkScanRequestedAt = DateTime.MinValue;
                        _pinkScanOwnsCameraCursor = true;
                        IsLootingActive = true;
                        _lootState = LootMachineState.PostKillSodSopLoot;
                        _pinkPickupRetryUsed = false;
                        _nextActionTime = DateTime.UtcNow.AddMilliseconds(BotConstants.Delays.LootPostKillDelayMs);
                        _consecutiveEmptySpacePresses = 0;
                        pinkScanStarted = true;
                    }
                    else if (_lootState == LootMachineState.PostKillSodSopLoot)
                    {
                        _pinkScanRequested = false;
                        _pinkScanRequestedAt = DateTime.MinValue;
                    }
                }
            }
            if (pinkScanStarted)
                _log($"[Loot] Shared post-kill scan requested for SOD/SOP, waiting {BotConstants.Delays.LootPostKillDelayMs} ms for drops.");

            ServiceMandatoryLootRequest(isMobSelected);

            // ── Passive moving pre-scan (MoveAndAttackAndLoot) ──
            // This is the ONLY loot activity during ordinary travel. It observes the
            // current view, never changes the camera/cursor/input, and never starts a
            // full cycle by itself: a PotentialCandidate creates a travel-verification
            // request that MovementSystem turns into a navigation hold.
            if (MoveAndAttackAndLootMode &&
                !_awaitingPostKillHandoff &&
                !isMobSelected &&
                !PinkLootOnlyMode &&
                !HasActiveMandatoryLootRequest &&
                _lootState == LootMachineState.Idle)
            {
                RunPassiveLootPreScanIfDue();
            }

            // ── A selected mob pauses loot ──
            // While a mob is targeted (combat in progress) the loot machine does NOT
            // scan — it just waits for the fight to end. Looting while fighting looks
            // unnatural. Loot resumes when the mob dies (death detection above) or the
            // target is lost. An active MoveAndAttack post-kill scan may finish.
            if (isMobSelected)
            {
                if (!_wasMobSelectedPrev)
                    System.Threading.Interlocked.Increment(ref _mobSelectionGeneration);
                // Remember the selection for mob-death detection.
                _wasMobSelectedPrev = true;

                if (_lootState != LootMachineState.PostKillSodSopLoot)
                {
                    if (_lootState != LootMachineState.Idle)
                    {
                        _lootState = LootMachineState.Idle;
                        _consecutiveEmptySpacePresses = 0;
                    }

                    // A mob selected mid-loot interrupts the loot phase — combat takes
                    // over and the next kill re-arms the phase. The mandatory request (if
                    // any) is only Deferred: it is never completed by this interruption.
                    IsLootingActive = false;
                    lock (_cameraCursorOwnershipGate)
                        ReleaseLootScanCameraLocked("combat target selected — loot deferred");

                    await Task.Delay(BotConstants.Delays.LootUpdateMs, token);
                    return;
                }
            }

            if (IsAutomaticLootSuppressed)
                return;

            switch (_lootState)
            {
                case LootMachineState.Idle:
                    if (PinkLootOnlyMode)
                    {
                        // SOD/SOP-only mode scans solely after a kill. While walking
                        // there is nothing to do — no area-loot, no normal-loot scan.
                        break;
                    }

                    if (MoveAndAttackAndLootMode)
                    {
                        // Request-driven only: the passive pre-scan runs while walking,
                        // and a mandatory request starts the full cycle. Idle must never
                        // start the legacy timer-based collector.
                        break;
                    }

                    // Start the loot cycle.
                    _lootState = LootMachineState.Scan;
                    _nextActionTime = DateTime.UtcNow;
                    _consecutiveEmptySpacePresses = 0;
                    goto case LootMachineState.Scan;

                case LootMachineState.PostMobTab:
                    if (DateTime.UtcNow >= _nextActionTime)
                    {
                        // Press TAB (best-effort to check for more mobs), then immediately
                        // start the shared scan. If the combat bot acquires a new target, the
                        // IsMobSelected check at the top of Update() will cancel loot.
                        // Do NOT wait and check the result — that would conflict with
                        // the combat bot's own TAB cycle and might keep loot stuck in Idle.
                        if (SuppressTargetCycle?.Invoke() != true)
                        {
                            GameInput.PressKey(GameInput.VK_TAB, GameInput.SCAN_TAB);
                            _log("[Loot] TAB pressed, starting loot cycle.");
                        }
                        _lootState = LootMachineState.Scan;
                        _nextActionTime = DateTime.UtcNow;
                    }
                    break;

                case LootMachineState.AreaLoot:
                    if (DateTime.UtcNow >= _nextActionTime)
                    {
                        if (!LootRuntimeSettings.SpacebarLootEnabled)
                        {
                            _log("[Loot] Spacebar loot disabled — skipping area-loot and starting pixel scan.");
                            _consecutiveEmptySpacePresses = 0;
                            _lootState = LootMachineState.Scan;
                            _nextActionTime = DateTime.UtcNow;
                            goto case LootMachineState.Scan;
                        }

                        PollNearbyPlayerPresence();
                        if (GetLootInputAbortReason() != null)
                            break;

                        // Snapshot inventory before pressing spacebar.
                        _areaLootRequestId = GetRunningMandatoryRequestForScan()?.Id ?? 0;
                        _areaLootInventoryBeforeValid = TryCaptureInventorySnapshot(
                            "BeforeAreaLoot", out _areaLootInventoryBefore);
                        if (GetLootInputAbortReason() != null)
                            break;

                        // Press spacebar THREE times with 30ms gap.
                        // Check input safety between presses.
                        if (LootRuntimeSettings.SpacebarLootEnabled)
                            GameInput.PressKey(GameInput.VK_SPACE, GameInput.SCAN_SPACE);
                        Thread.Sleep(30);
                        if (GetLootInputAbortReason() != null) break;
                        if (LootRuntimeSettings.SpacebarLootEnabled)
                            GameInput.PressKey(GameInput.VK_SPACE, GameInput.SCAN_SPACE);
                        Thread.Sleep(30);
                        if (GetLootInputAbortReason() != null) break;
                        if (LootRuntimeSettings.SpacebarLootEnabled)
                            GameInput.PressKey(GameInput.VK_SPACE, GameInput.SCAN_SPACE);
                        _log($"[Loot] Spacebar x3 (round {_consecutiveEmptySpacePresses + 1}/3{KillElapsed()}).");

                        // Wait ~100ms for the game to process the pickup,
                        // then check if anything was collected.
                        _nextActionTime = DateTime.UtcNow.AddMilliseconds(100);
                        _lootState = LootMachineState.AreaLootWait;
                    }
                    break;

                case LootMachineState.AreaLootWait:
                    if (DateTime.UtcNow >= _nextActionTime)
                    {
                        bool inventoryAfterValid = TryCaptureInventorySnapshot("AfterAreaLoot", out var inventoryAfter);
                        if (DetermineItemCollected(_areaLootInventoryBeforeValid, _areaLootInventoryBefore,
                            inventoryAfterValid, inventoryAfter) == true)
                        {
                            _log($"[Loot] Spacebar pickup confirmed in inventory{KillElapsed()}.");
                            _lastItemCollectedAt = DateTime.UtcNow;
                            if (_areaLootRequestId > 0)
                                RecordMandatoryItemCollected(_areaLootRequestId);
                            _consecutiveEmptySpacePresses = 0;
                        }
                        else
                        {
                            _consecutiveEmptySpacePresses++;
                        }

                        _nextActionTime = DateTime.UtcNow;
                        _lootState = LootMachineState.Scan;
                    }
                    break;

                case LootMachineState.Scan:
                {
                    if (DateTime.UtcNow < _nextActionTime)
                        break;

                    // A pass belongs to the mandatory request only when that exact
                    // request was already Running when the pass started. A request
                    // created while a pass is in flight must start a fresh cycle.
                    MandatoryLootRequest? mandatoryRequest = GetRunningMandatoryRequestForScan();
                    long mandatoryRequestId = mandatoryRequest?.Id ?? 0;

                    _log($"[Loot] PixelScan starting (request={(mandatoryRequestId > 0 ? mandatoryRequestId.ToString() : "none")}).");
                    LootScanPassOutcome outcome = PixelScan(
                        mandatoryRequestId, allowPickupRecovery: mandatoryRequest?.PickupRetryUsed != true);

                    if (outcome.Result == LootScanPassResult.Collected)
                    {
                        // Item was found and collected — rescan next tick to drain remaining items.
                        _lastItemCollectedAt = DateTime.UtcNow;
                        _nextActionTime = DateTime.UtcNow.AddMilliseconds(50);
                        if (mandatoryRequestId > 0)
                        {
                            RecordMandatoryItemCollected(mandatoryRequestId);
                            _log($"[Loot] Item collected — mandatory request={mandatoryRequestId} requires another scan.");
                        }
                    }
                    else if (mandatoryRequestId > 0 && outcome.Result == LootScanPassResult.ProbeBudgetExhausted)
                    {
                        HandleMandatoryProbeBudget(mandatoryRequestId);
                    }
                    else if (outcome.Result == LootScanPassResult.PickupUnconfirmed)
                    {
                        if (mandatoryRequestId > 0)
                            HandleUnconfirmedMandatoryPickup(mandatoryRequestId);
                        else
                        {
                            lock (_cameraCursorOwnershipGate)
                                EndUnconfirmedPickupCycleLocked("standalone pickup unconfirmed");
                            _log("[Loot] Standalone scan ended after an unconfirmed pickup.");
                        }
                    }
                    else if (outcome.Result == LootScanPassResult.NoItem && outcome.IsValidComplete)
                    {
                        if (LootRuntimeSettings.SpacebarLootEnabled &&
                            _consecutiveEmptySpacePresses < MaxEmptySpacebarRounds)
                        {
                            _lootState = LootMachineState.AreaLoot;
                            _nextActionTime = DateTime.UtcNow;
                            break;
                        }

                        if (mandatoryRequestId > 0)
                        {
                            CompleteMandatoryLootRequest(mandatoryRequestId, outcome);
                        }
                        else
                        {
                            // Full scan pass finished with no items — enter ScanComplete and
                            // hold briefly so the movement system can walk away before the
                            // next area-loot cycle restarts.
                            _log($"[Loot] Scan complete — no more visible items{KillElapsed()}.");
                            IsLootingActive = false;
                            _lastKillAt = DateTime.MinValue;
                            _lootState = LootMachineState.ScanComplete;
                            _scanCompleteUntil = DateTime.UtcNow.AddMilliseconds(
                                BotConstants.Delays.LootScanCompleteHoldMs);
                            _consecutiveEmptySpacePresses = 0;
                            lock (_cameraCursorOwnershipGate)
                                ReleaseLootScanCameraLocked("normal scan complete");
                        }
                    }
                    else if (outcome.Result == LootScanPassResult.Cancelled)
                    {
                        if (mandatoryRequestId > 0)
                        {
                            DeferMandatoryLootRequest(mandatoryRequestId, outcome.Detail ?? "scan cancelled");
                        }
                        else
                        {
                            _log("[Loot] Scan cancelled — not treated as an empty result.");
                            _lootState = LootMachineState.Idle;
                            _nextActionTime = DateTime.UtcNow;
                            _consecutiveEmptySpacePresses = 0;
                            lock (_cameraCursorOwnershipGate)
                                ReleaseLootScanCameraLocked("scan cancelled");
                        }
                    }
                    else
                    {
                        // Capture failures, camera verification failures, invalid
                        // geometry and incomplete passes are never empty results.
                        string failureDetail = $"SmallScan={outcome.SmallScan}, BigScan={outcome.BigScan?.ToString() ?? "not-run"}, detail={outcome.Detail}";
                        _log($"[Loot] Scan pass invalid status={outcome.Result} ({failureDetail}) — not treating as no items.");

                        if (mandatoryRequestId > 0)
                        {
                            bool retry;
                            int attempt;
                            if (outcome.Result == LootScanPassResult.CameraVerificationFailed)
                            {
                                retry = IncrementMandatoryCameraAttempt(
                                    mandatoryRequestId,
                                    BotConstants.Loot.BarrierCameraVerificationAttempts,
                                    out attempt);
                            }
                            else
                            {
                                retry = IncrementMandatoryCaptureAttempt(
                                    mandatoryRequestId,
                                    BotConstants.Loot.BarrierCaptureAttempts,
                                    out attempt);
                            }

                            if (retry)
                            {
                                _log($"[Loot] Mandatory request={mandatoryRequestId} retrying after invalid pass " +
                                     $"({attempt}/{BotConstants.Loot.BarrierCaptureAttempts}).");
                                _nextActionTime = DateTime.UtcNow.AddMilliseconds(
                                    Math.Max(BotConstants.Delays.LootUpdateMs,
                                             BotConstants.Camera.LootScanCameraSettleMs));
                            }
                            else if (mandatoryRequest?.Reason == LootBarrierReason.TravelCandidateVerification)
                            {
                                MarkTravelVerificationUnavailable(
                                    mandatoryRequestId,
                                    $"scan failed status={outcome.Result} after {attempt} attempts ({failureDetail})");
                            }
                            else
                            {
                                FailMandatoryLootRequest(
                                    mandatoryRequestId,
                                    $"scan failed status={outcome.Result} after {attempt} attempts ({failureDetail})");
                            }
                        }
                        else
                        {
                            _lootState = LootMachineState.Idle;
                            _nextActionTime = DateTime.UtcNow.AddMilliseconds(100);
                            _consecutiveEmptySpacePresses = 0;
                            lock (_cameraCursorOwnershipGate)
                                ReleaseLootScanCameraLocked($"scan failed status={outcome.Result}");
                        }
                    }
                    break;
                }

                case LootMachineState.PostKillSodSopLoot:
                    if (DateTime.UtcNow < _nextActionTime)
                        break;

                    LootScanPassResult pinkResult = PixelScan(
                        mandatoryRequestId: 0, allowPickupRecovery: !_pinkPickupRetryUsed,
                        scanMode: LootScanMode.PinkOnly).Result;
                    if (pinkResult == LootScanPassResult.Collected)
                    {
                        _consecutivePinkCaptureFailures = 0;
                        _pinkPickupRetryUsed = false;
                        _lastItemCollectedAt = DateTime.UtcNow;
                        _nextActionTime = DateTime.UtcNow.AddMilliseconds(50);
                    }
                    else if (pinkResult == LootScanPassResult.PickupUnconfirmed)
                    {
                        if (!_pinkPickupRetryUsed)
                        {
                            _pinkPickupRetryUsed = true;
                            _nextActionTime = DateTime.UtcNow.AddMilliseconds(50);
                            _log("[Loot] SOD/SOP pickup unconfirmed; rescanning once.");
                        }
                        else
                        {
                            CompleteImmediatePinkScan("[Loot] Immediate pink scan ended after two unconfirmed pickups.");
                        }
                    }
                    else if (pinkResult == LootScanPassResult.NoItem)
                    {
                        string elapsed = KillElapsed();
                        _lastKillAt = DateTime.MinValue;
                        CompleteImmediatePinkScan(
                            $"[Loot] Pink scan complete — valid frame had no remaining collectable SOD/SOP{elapsed}.");
                    }
                    else if (pinkResult is LootScanPassResult.CaptureFailed or
                             LootScanPassResult.CameraVerificationFailed or LootScanPassResult.InvalidGeometry)
                    {
                        _consecutivePinkCaptureFailures++;
                        if (_consecutivePinkCaptureFailures < MaxImmediatePinkCaptureFailures)
                        {
                            _log($"[Loot] SOD/SOP scan failed ({pinkResult}) " +
                                 $"({_consecutivePinkCaptureFailures}/{MaxImmediatePinkCaptureFailures}); retrying, not treating it as empty.");
                            _nextActionTime = DateTime.UtcNow.AddMilliseconds(
                                Math.Max(BotConstants.Delays.LootUpdateMs, BotConstants.Camera.LootScanCameraSettleMs));
                        }
                        else
                        {
                            _log($"[Loot] Immediate pink scan released after {MaxImmediatePinkCaptureFailures} capture failures; " +
                                 "no empty result was recorded.");
                            CompleteImmediatePinkScan("[Loot] Immediate pink scan ended as unavailable; no empty result was recorded.");
                        }
                    }
                    else
                    {
                        CancelPinkScanWork("scan cancelled");
                    }
                    break;

                case LootMachineState.ScanComplete:
                    // Full scan found nothing. Hold (no spacebar pickup / no captures) until
                    // the hold expires, then restart the cycle from Idle.
                    if (DateTime.UtcNow >= _scanCompleteUntil)
                    {
                        _lootState = LootMachineState.Idle;
                        _nextActionTime = DateTime.UtcNow;
                        _consecutiveEmptySpacePresses = 0;
                    }
                    break;
            }

            await Task.Delay(BotConstants.Delays.LootUpdateMs, token);
        }

        /// <summary>
        /// True when the loot machine must abort its current action immediately:
        /// the player entered the city. A selected mob never reaches this point —
        /// the top of <see cref="Update"/> pauses the loot machine entirely while a
        /// mob is targeted.
        /// </summary>
        private bool ShouldAbortLoot() => _memoryService.GetIsInCity();

        private static bool IsMandatoryRequestActiveLocked(MandatoryLootRequest request)
            => request.State == LootRequestState.Pending ||
               request.State == LootRequestState.Running ||
               request.State == LootRequestState.Deferred;

        private void RememberMandatoryRequestLocked(MandatoryLootRequest request)
        {
            _mandatoryLootRequestHistory[request.Id] = request;
            _mandatoryLootRequestHistoryOrder.Enqueue(request.Id);
            while (_mandatoryLootRequestHistoryOrder.Count > MaxMandatoryLootRequestHistory)
            {
                long evicted = _mandatoryLootRequestHistoryOrder.Dequeue();
                _mandatoryLootRequestHistory.Remove(evicted);
            }
        }

        /// <summary>
        /// One passive pre-scan tick. Captures the CURRENT view, classifies aquamarine and
        /// pink SOD/SOP candidates with the production pixel/shape/text filters, and arms
        /// at most one travel-verification request. It never changes the camera, cursor or
        /// navigation input and never starts the stationary collector by itself.
        /// </summary>
        private void RunPassiveLootPreScanIfDue()
        {
            if (IsAutomaticLootSuppressed)
                return;

            DateTime now = DateTime.UtcNow;
            if (now < _nextPassivePreScanAt)
                return;
            _nextPassivePreScanAt = now.AddMilliseconds(BotConstants.Loot.PassivePreScanIntervalMs);

            if (!HasActiveMandatoryLootRequest && _lootState != LootMachineState.Idle)
                return;

            LootPreScanResult result = CaptureAndAnalyzePassiveLootFrame();
            if (IsAutomaticLootSuppressed)
                return;

            if (result.Outcome == LootPreScanOutcome.CaptureUnavailable)
            {
                LogPassivePreScanFailure(result.Detail);
                return;
            }

            if (result.Outcome == LootPreScanOutcome.NoCandidate)
            {
                LogPassivePreScan($"[LootPreScan] NoCandidate lootPixels={result.LootPixels} " +
                                 $"components={result.CandidateComponents} detail={result.Detail}");
                return;
            }

            if (IsCandidateSuppressed(result.CandidateBounds, now))
            {
                LogPassivePreScan($"[LootPreScan] Candidate suppressed (same region previously failed " +
                                 $"verification) bounds={FormatRectangle(result.CandidateBounds)}");
                return;
            }

            if (HasActiveMandatoryLootRequest)
                return;

            long requestId = BeginMandatoryLootRequest(LootBarrierReason.TravelCandidateVerification);
            if (requestId <= 0)
                return;

            bool isTravelRequest = TryGetMandatoryLootRequestStatus(requestId, out LootRequestStatus status) &&
                                   status.Reason == LootBarrierReason.TravelCandidateVerification;
            if (isTravelRequest)
            {
                var (playerX, playerY) = GetPlayerPositionForSuppression();
                _activeTravelCandidate = new TravelCandidateContext
                {
                    RequestId = requestId,
                    Bounds = result.CandidateBounds,
                    CandidateComponents = result.CandidateComponents,
                    PlayerX = playerX,
                    PlayerY = playerY,
                    ObservedAtUtc = now
                };
                _log($"[LootPreScan] PotentialCandidate detected components={result.CandidateComponents} " +
                     $"lootPixels={result.LootPixels} bounds={FormatRectangle(result.CandidateBounds)}");
                _log($"[LootVerify] Starting stationary verification request={requestId} " +
                     "reason=TravelCandidateVerification");
            }
        }

        private LootPreScanResult CaptureAndAnalyzePassiveLootFrame()
        {
            if (IsAutomaticLootSuppressed)
            {
                return new LootPreScanResult(
                    LootPreScanOutcome.CaptureUnavailable, 0, 0, Rectangle.Empty,
                    AutomaticLootSuppressionReason);
            }

            int xStart = Math.Clamp(bigX[0] - _referenceClientOriginX, 0, Math.Max(_clientWidth - 1, 0));
            int xEnd = Math.Clamp(bigX[1] - _referenceClientOriginX, 0, _clientWidth);
            int yStart = Math.Clamp(bigY[0] - _referenceClientOriginY, 0, Math.Max(_clientHeight - 1, 0));
            int yEnd = Math.Clamp(bigY[1] - _referenceClientOriginY, 0, _clientHeight);
            if (xStart >= xEnd || yStart >= yEnd)
            {
                return new LootPreScanResult(
                    LootPreScanOutcome.CaptureUnavailable, 0, 0, Rectangle.Empty,
                    "invalid scan geometry");
            }

            if (!CaptureScreen())
            {
                return new LootPreScanResult(
                    LootPreScanOutcome.CaptureUnavailable, 0, 0, Rectangle.Empty,
                    $"capture failed status={_lastCaptureResult.Status}");
            }

            if (IsAutomaticLootSuppressed)
            {
                return new LootPreScanResult(
                    LootPreScanOutcome.CaptureUnavailable, 0, 0, Rectangle.Empty,
                    AutomaticLootSuppressionReason);
            }

            if (_bitmap == null || _lastStableCaptureGeometry == null)
            {
                return new LootPreScanResult(
                    LootPreScanOutcome.CaptureUnavailable, 0, 0, Rectangle.Empty,
                    "capture frame unavailable");
            }

            ScanForOtherPlayerPixels();
            if (IsAutomaticLootSuppressed)
            {
                return new LootPreScanResult(
                    LootPreScanOutcome.CaptureUnavailable, 0, 0, Rectangle.Empty,
                    "automatic loot suppressed after checking for nearby players");
            }

            var scanRegion = new Rectangle(xStart, yStart, xEnd - xStart, yEnd - yStart);
            try
            {
                // Passive travel checks are candidate-only; saved screenshots are
                // reserved for actual loot-scan passes.
                return AnalyzeNormalLootCandidatesCore(
                    _bitmap,
                    scanRegion,
                    BotConstants.Loot.PassivePreScanMaxCandidateComponents,
                    ref _scanBuffer);
            }
            catch (Exception ex)
            {
                return new LootPreScanResult(
                    LootPreScanOutcome.CaptureUnavailable, 0, 0, Rectangle.Empty,
                    $"analysis failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Pure passive candidate classifier. It reuses the exact full-scan pixel masks,
        /// independently labels aquamarine and pink components, and applies their production
        /// shape filters plus the aquamarine-only text-glyph filter. It never probes, moves
        /// the cursor or validates mouseover. Aquamarine is clipped to the configured region;
        /// pink is checked across the captured client, with no excluded area around the player.
        /// </summary>
        internal static LootPreScanResult AnalyzeNormalLootCandidates(
            Bitmap bitmap,
            Rectangle scanRegion,
            int maxCandidateComponents)
        {
            byte[] reusableBuffer = Array.Empty<byte>();
            return AnalyzeNormalLootCandidatesCore(
                bitmap, scanRegion, maxCandidateComponents, ref reusableBuffer);
        }

        private static LootPreScanResult AnalyzeNormalLootCandidatesCore(
            Bitmap bitmap,
            Rectangle scanRegion,
            int maxCandidateComponents,
            ref byte[] reusableBuffer)
        {
            ArgumentNullException.ThrowIfNull(bitmap);

            int xStart = Math.Clamp(scanRegion.Left, 0, bitmap.Width - 1);
            int xEnd = Math.Clamp(scanRegion.Right, 0, bitmap.Width);
            int yStart = Math.Clamp(scanRegion.Top, 0, bitmap.Height - 1);
            int yEnd = Math.Clamp(scanRegion.Bottom, 0, bitmap.Height);
            if (xStart >= xEnd || yStart >= yEnd)
            {
                return new LootPreScanResult(
                    LootPreScanOutcome.CaptureUnavailable, 0, 0, Rectangle.Empty,
                    "invalid scan geometry");
            }

            var aquamarinePoints = new List<Point>();
            var pinkPoints = new List<Point>();
            PixelCollectionStats pixelStats = CollectBitmapTargetPoints(
                bitmap, 0, bitmap.Width, 0, bitmap.Height,
                pinkOnly: false, aquamarinePoints, ref reusableBuffer, out _, out _,
                pinkPoints, new Rectangle(xStart, yStart, xEnd - xStart, yEnd - yStart));

            int lootPixels = aquamarinePoints.Count + pinkPoints.Count;
            var pinkStats = new PixelCollectionStats(
                pixelStats.PixelsExamined, pixelStats.RawPinkPixels,
                pixelStats.MarkerPixelsRejected, pinkPoints.Count);
            List<TypedLootCandidate> typedCandidates = AnalyzeLootCandidateMasks(
                bitmap, aquamarinePoints, pinkPoints, pinkStats, LootScanMode.NormalCombined,
                out _, out _, out _, out _);
            List<LootComponent> candidates = typedCandidates
                .Select(candidate => candidate.Component)
                .ToList();

            if (candidates.Count == 0)
            {
                return new LootPreScanResult(
                    LootPreScanOutcome.NoCandidate, 0, lootPixels, Rectangle.Empty,
                    $"scanRegion={FormatRectangle(scanRegion)}");
            }

            int left = candidates.Min(c => c.XMin);
            int top = candidates.Min(c => c.YMin);
            int right = candidates.Max(c => c.XMax);
            int bottom = candidates.Max(c => c.YMax);
            var bounds = Rectangle.FromLTRB(left, top, right + 1, bottom + 1);

            if (candidates.Count > maxCandidateComponents)
            {
                return new LootPreScanResult(
                    LootPreScanOutcome.NoCandidate, candidates.Count, lootPixels, bounds,
                    "candidate count looks like UI/effect clutter", typedCandidates);
            }

            return new LootPreScanResult(
                LootPreScanOutcome.PotentialCandidate, candidates.Count, lootPixels, bounds,
                "plausible combined loot candidates (aquamarine and SOD/SOP pink)", typedCandidates);
        }

        private (float X, float Y) GetPlayerPositionForSuppression()
        {
            var (x, y, success) = _memoryService.GetPlayerPosition();
            return success ? (x, y) : (0f, 0f);
        }

        private bool IsCandidateSuppressed(Rectangle bounds, DateTime now)
            => _candidateSuppression.IsSuppressed(bounds, now);

        private static bool IsSameCandidateRegion(Rectangle a, Rectangle b)
        {
            if (a.IsEmpty || b.IsEmpty)
                return false;

            float ax = a.Left + a.Width / 2f;
            float ay = a.Top + a.Height / 2f;
            float bx = b.Left + b.Width / 2f;
            float by = b.Top + b.Height / 2f;
            float dx = ax - bx;
            float dy = ay - by;
            float tolerance = BotConstants.Loot.PassivePreScanSuppressionRegionTolerancePx;
            return dx * dx + dy * dy <= tolerance * tolerance;
        }

        private void RecordTravelCandidateVerificationResult(long requestId, bool unavailable)
        {
            TravelCandidateContext? context;
            lock (_cameraCursorOwnershipGate)
            {
                context = _activeTravelCandidate;
                if (context == null || context.RequestId != requestId)
                    return;
                _activeTravelCandidate = null;
            }

            if (context.ItemCollected)
            {
                _candidateSuppression.Clear();
                return;
            }

            (int failureCount, int durationMs) = _candidateSuppression.RecordFailure(
                context.Bounds, DateTime.UtcNow);

            _log($"[LootVerify] Candidate not confirmed request={requestId} " +
                 $"unavailable={unavailable} — suppressing the same screen region for {durationMs}ms " +
                 $"(failure {failureCount}).");
        }

        private void LogPassivePreScan(string message)
        {
            DateTime now = DateTime.UtcNow;
            if ((now - _lastPassivePreScanLogAt).TotalMilliseconds < 1000)
                return;
            _lastPassivePreScanLogAt = now;
            _log(message);
        }

        private void LogPassivePreScanFailure(string detail)
        {
            DateTime now = DateTime.UtcNow;
            bool changed = !string.Equals(detail, _lastPassivePreScanFailure, StringComparison.Ordinal);
            if (!changed && (now - _lastPassivePreScanFailureLogAt).TotalSeconds < 5)
                return;
            _lastPassivePreScanFailure = detail;
            _lastPassivePreScanFailureLogAt = now;
            _log($"[LootPreScan] CaptureUnavailable detail={detail} — navigation continues.");
        }

        internal bool HasSelectedCombatMob(out bool ignoredTarget)
        {
            int targetId = _memoryService.GetSelectedTargetId();
            bool isMob = GameMemoryService.IsMobTargetId(targetId);
            ignoredTarget = isMob && ShouldIgnoreCombatTarget?.Invoke(targetId) == true;
            return isMob && !ignoredTarget;
        }

        /// <summary>
        /// Starts the fresh area-loot + verified scan cycle for the active mandatory
        /// request. A request created while a scan/collection is already running is
        /// never satisfied by that older pass: it starts a fresh cycle afterwards.
        /// </summary>
        private void ServiceMandatoryLootRequest(bool isMobSelected)
        {
            if (_awaitingPostKillHandoff)
            {
                if (!IsPostKillHandoffExpired())
                    return;

                // The ordering guard outlived its purpose with no fresh post-kill request to
                // hand off to. Keeping it armed would park a Deferred obligation forever while
                // the navigation barrier suppresses every target cycle.
                ClearPostKillHandoff();
                _log($"[LootBarrier] Post-kill handoff guard expired after {BotConstants.Loot.PostKillHandoffTtlMs}ms " +
                     "without a fresh post-kill request — servicing the obligation.");
            }
            if (IsAutomaticLootSuppressed)
            {
                lock (_cameraCursorOwnershipGate)
                {
                    if (_activeMandatoryLootRequest != null &&
                        IsMandatoryRequestActiveLocked(_activeMandatoryLootRequest))
                    {
                        MandatoryLootRequest cancelledRequest = _activeMandatoryLootRequest;
                        cancelledRequest.State = LootRequestState.Cancelled;
                        cancelledRequest.Detail = AutomaticLootSuppressionReason;
                        cancelledRequest.UpdatedAtUtc = DateTime.UtcNow;
                        _activeMandatoryLootRequest = null;
                        if (_activeTravelCandidate?.RequestId == cancelledRequest.Id)
                            _activeTravelCandidate = null;
                        if (_combatRecoveryMovementRequestId == cancelledRequest.Id)
                            _combatRecoveryMovementRequestId = 0;
                        ReleaseLootScanCameraLocked(cancelledRequest.Detail);
                        _log($"[LootBarrier] Cancelled request={cancelledRequest.Id} reason={cancelledRequest.Detail}");
                    }
                }
                return;
            }

            MandatoryLootRequest? request;
            lock (_cameraCursorOwnershipGate)
            {
                // Combat-owned recovery movement currently walks the character under this
                // obligation. It stays Deferred and no stationary cycle/camera may start —
                // the loot zoom must never race the recovery walk.
                if (_activeMandatoryLootRequest != null &&
                    _combatRecoveryMovementRequestId == _activeMandatoryLootRequest.Id)
                    return;

                request = _activeMandatoryLootRequest;
            }

            if (request == null || !IsMandatoryRequestActiveLocked(request))
                return;

            if (PinkLootOnlyMode)
            {
                CancelMandatoryLootRequest(request.Id, "mode changed to MoveAndAttack (SOD/SOP only)");
                return;
            }

            if (isMobSelected)
            {
                DeferMandatoryLootRequest(request.Id, "combat target selected");
                return;
            }

            // The post-kill request runs one combined scan once the close-mob check ends.
            if (request.Reason == LootBarrierReason.PostKill &&
                ShouldWithholdPostKillNormalLoot?.Invoke() == true)
            {
                DeferMandatoryLootRequest(request.Id, "close-mob check pending (combined scan withheld)");
                return;
            }

            if (!request.NavigationHeld &&
                (DateTime.UtcNow - request.CreatedAtUtc).TotalMilliseconds <
                BotConstants.Loot.PassivePreScanNavigationStopGraceMs)
            {
                // Give MovementSystem one tick to release W before the camera moves.
                return;
            }

            // Update services the request between passes. A pass already in flight
            // keeps its original request ID and cannot satisfy a newer request.
            lock (_cameraCursorOwnershipGate)
            {
                if (_isCollecting || _lootState == LootMachineState.PostKillSodSopLoot)
                    return;

                request = _activeMandatoryLootRequest;
                if (request == null || !IsMandatoryRequestActiveLocked(request) ||
                    _combatRecoveryMovementRequestId == request.Id)
                    return;

                bool needsFreshStart = request.NeedsFreshCycle ||
                                       request.State != LootRequestState.Running ||
                                       _lootState == LootMachineState.Idle ||
                                       _lootState == LootMachineState.ScanComplete ||
                                       _lootState == LootMachineState.PostMobTab;
                if (!needsFreshStart)
                    return;

                request.State = LootRequestState.Running;
                request.NeedsFreshCycle = false;
                request.Detail = "fresh mandatory loot cycle running";
                request.UpdatedAtUtc = DateTime.UtcNow;
                _lootState = LootMachineState.Scan;
                _nextActionTime = request.Reason == LootBarrierReason.PostKill
                    ? request.CreatedAtUtc.AddMilliseconds(BotConstants.Delays.LootPostKillDelayMs)
                    : DateTime.UtcNow;
                _consecutiveEmptySpacePresses = 0;
                _lastKillAt = DateTime.UtcNow;
                _log($"[LootVerify] Starting stationary verification request={request.Id} " +
                     $"reason={(request.Reason == LootBarrierReason.PostKill ? "PostKillMandatory" : "TravelCandidateVerification")} " +
                     "— area loot starting.");
            }
        }

        private MandatoryLootRequest? GetRunningMandatoryRequestForScan()
        {
            lock (_cameraCursorOwnershipGate)
            {
                if (_activeMandatoryLootRequest != null &&
                    _activeMandatoryLootRequest.State == LootRequestState.Running &&
                    !_activeMandatoryLootRequest.NeedsFreshCycle)
                    return _activeMandatoryLootRequest;
            }
            return null;
        }

        private void DeferMandatoryLootRequest(long requestId, string reason)
        {
            lock (_cameraCursorOwnershipGate)
            {
                if (_activeMandatoryLootRequest == null ||
                    _activeMandatoryLootRequest.Id != requestId ||
                    !IsMandatoryRequestActiveLocked(_activeMandatoryLootRequest))
                    return;

                MandatoryLootRequest request = _activeMandatoryLootRequest;
                bool changed = request.State != LootRequestState.Deferred;
                request.State = LootRequestState.Deferred;
                request.NeedsFreshCycle = true;
                request.Detail = reason ?? "loot deferred";
                request.UpdatedAtUtc = DateTime.UtcNow;
                ReleaseLootScanCameraLocked($"request {requestId} deferred");
                if (_lootState != LootMachineState.PostKillSodSopLoot)
                    _lootState = LootMachineState.Idle;
                _consecutiveEmptySpacePresses = 0;
                IsLootingActive = false;
                if (changed)
                    _log($"[LootBarrier] Deferred request={requestId} reason={request.Detail} — obligation preserved.");
            }
        }

        private void RecordMandatoryItemCollected(long requestId)
        {
            lock (_cameraCursorOwnershipGate)
            {
                if (_activeMandatoryLootRequest != null &&
                    _activeMandatoryLootRequest.Id == requestId &&
                    _activeMandatoryLootRequest.State == LootRequestState.Running)
                {
                    _activeMandatoryLootRequest.ItemsCollected++;
                    _activeMandatoryLootRequest.PickupRetryUsed = false;
                    _activeMandatoryLootRequest.CaptureAttempts = 0;
                    _activeMandatoryLootRequest.ProbePasses = 0;
                    _activeMandatoryLootRequest.CameraAttempts = 0;
                    _activeMandatoryLootRequest.UpdatedAtUtc = DateTime.UtcNow;
                    if (_activeTravelCandidate != null &&
                        _activeTravelCandidate.RequestId == requestId)
                        _activeTravelCandidate.ItemCollected = true;
                    _candidateSuppression.Clear();
                }
            }
        }

        private void HandleMandatoryProbeBudget(long requestId)
            => HandleBoundedLootRetry(requestId, probeBudget: true);

        private void HandleUnconfirmedMandatoryPickup(long requestId)
            => HandleBoundedLootRetry(requestId, probeBudget: false);

        private void HandleBoundedLootRetry(long requestId, bool probeBudget)
        {
            bool travelCandidate;
            string detail;
            lock (_cameraCursorOwnershipGate)
            {
                MandatoryLootRequest? request = _activeMandatoryLootRequest;
                if (request == null || request.Id != requestId || request.State != LootRequestState.Running)
                    return;

                if (probeBudget)
                {
                    if (++request.ProbePasses < BotConstants.Loot.BarrierCaptureAttempts)
                    {
                        _nextActionTime = DateTime.UtcNow.AddMilliseconds(BotConstants.Delays.LootUpdateMs);
                        _log($"[LootBarrier] Continuing probe sweep request={requestId} after pass {request.ProbePasses}.");
                        return;
                    }
                    ClearLootProbeProgress();
                    detail = $"probe budget exhausted after {request.ProbePasses} passes, scan incomplete";
                }
                else if (!request.PickupRetryUsed)
                {
                    request.PickupRetryUsed = true;
                    _nextActionTime = DateTime.UtcNow.AddMilliseconds(50);
                    _log($"[LootBarrier] Pickup unconfirmed request={requestId}; rescanning once.");
                    return;
                }
                else
                    detail = "pickup unconfirmed after two attempts";

                travelCandidate = request.Reason == LootBarrierReason.TravelCandidateVerification;
                request.State = LootRequestState.PickupAbandoned;
                request.Detail = detail;
                request.UpdatedAtUtc = DateTime.UtcNow;
                _activeMandatoryLootRequest = null;
                if (_combatRecoveryMovementRequestId == requestId)
                    _combatRecoveryMovementRequestId = 0;
                EndUnconfirmedPickupCycleLocked($"request {requestId} pickup abandoned");
            }

            if (travelCandidate)
                RecordTravelCandidateVerificationResult(requestId, unavailable: false);
            _log($"[LootBarrier] Pickup abandoned request={requestId}; {detail}; navigation released.");
        }

        private void EndUnconfirmedPickupCycleLocked(string reason)
        {
            IsLootingActive = false;
            _lastKillAt = DateTime.MinValue;
            _consecutiveEmptySpacePresses = 0;
            _lootState = LootMachineState.ScanComplete;
            _scanCompleteUntil = DateTime.UtcNow.AddMilliseconds(UnconfirmedPickupHoldMs);
            _nextPassivePreScanAt = _scanCompleteUntil;
            ReleaseLootScanCameraLocked(reason);
        }

        private bool IncrementMandatoryCaptureAttempt(long requestId, int maxAttempts, out int attempt)
        {
            lock (_cameraCursorOwnershipGate)
            {
                attempt = 0;
                if (_activeMandatoryLootRequest == null ||
                    _activeMandatoryLootRequest.Id != requestId ||
                    _activeMandatoryLootRequest.State != LootRequestState.Running)
                    return false;

                attempt = ++_activeMandatoryLootRequest.CaptureAttempts;
                _activeMandatoryLootRequest.UpdatedAtUtc = DateTime.UtcNow;
                return attempt < maxAttempts;
            }
        }

        /// <summary>
        /// Resumes a Deferred post-kill request after movement confirms that it has no owner.
        /// Clearing the ordering guard and requesting a fresh cycle lets the next loot tick
        /// service the obligation.
        ///
        /// It never completes, cancels or fails the request and never releases navigation: the
        /// regular camera-verified scan result still decides. Idempotent and safe to call for a
        /// stale or foreign generation.
        /// </summary>
        internal bool RequestPostKillLootResume(long requestId, string reason)
        {
            if (requestId <= 0)
                return false;

            lock (_cameraCursorOwnershipGate)
            {
                MandatoryLootRequest? request = _activeMandatoryLootRequest;
                if (request == null ||
                    request.Id != requestId ||
                    request.Reason != LootBarrierReason.PostKill ||
                    request.State != LootRequestState.Deferred ||
                    _combatRecoveryMovementRequestId == requestId)
                    return false;

                bool handoffPending = _awaitingPostKillHandoff;
                ClearPostKillHandoff();
                request.NeedsFreshCycle = true;
                // A resume starts a fresh cycle: the bounded capture/camera budgets belong to
                // the interrupted pass, not to the obligation (a partially used budget would
                // otherwise fail the request without ever capturing a full frame).
                request.CaptureAttempts = 0;
                request.CameraAttempts = 0;
                request.Detail = reason ?? "resume requested";
                request.UpdatedAtUtc = DateTime.UtcNow;
                _log($"[LootBarrier] Resume requested request={requestId} reason={request.Detail}" +
                     (handoffPending ? " (ordering guard cleared)." : "."));
                return true;
            }
        }

        private bool IncrementMandatoryCameraAttempt(long requestId, int maxAttempts, out int attempt)
        {
            lock (_cameraCursorOwnershipGate)
            {
                attempt = 0;
                if (_activeMandatoryLootRequest == null ||
                    _activeMandatoryLootRequest.Id != requestId ||
                    _activeMandatoryLootRequest.State != LootRequestState.Running)
                    return false;

                attempt = ++_activeMandatoryLootRequest.CameraAttempts;
                _activeMandatoryLootRequest.UpdatedAtUtc = DateTime.UtcNow;
                return attempt < maxAttempts;
            }
        }

        private void CompleteMandatoryLootRequest(long requestId, LootScanPassOutcome outcome)
        {
            bool completed = false;
            bool travelCandidate = false;
            int itemsCollected = 0;
            lock (_cameraCursorOwnershipGate)
            {
                if (_activeMandatoryLootRequest != null &&
                    _activeMandatoryLootRequest.Id == requestId &&
                    _activeMandatoryLootRequest.State == LootRequestState.Running &&
                    outcome.IsValidComplete)
                {
                    MandatoryLootRequest request = _activeMandatoryLootRequest;
                    travelCandidate = request.Reason == LootBarrierReason.TravelCandidateVerification;
                    itemsCollected = request.ItemsCollected;
                    request.State = LootRequestState.Completed;
                    request.CameraVerified = true;
                    request.Detail = travelCandidate
                        ? "travel candidate verified empty (combined nearest-first scan)"
                        : "verified full scan pass (combined nearest-first scan)";
                    request.UpdatedAtUtc = DateTime.UtcNow;
                    _activeMandatoryLootRequest = null;
                    if (_combatRecoveryMovementRequestId == requestId)
                        _combatRecoveryMovementRequestId = 0;
                    IsLootingActive = false;
                    if (!travelCandidate)
                        _lastKillAt = DateTime.MinValue;
                    _consecutiveEmptySpacePresses = 0;

                    // Only a real post-kill scan keeps the legacy ScanComplete hold.
                    // A travel verification immediately returns to the passive pre-scan.
                    _lootState = travelCandidate ? LootMachineState.Idle : LootMachineState.ScanComplete;
                    _scanCompleteUntil = travelCandidate
                        ? DateTime.UtcNow
                        : DateTime.UtcNow.AddMilliseconds(BotConstants.Delays.LootScanCompleteHoldMs);
                    _nextPassivePreScanAt = DateTime.UtcNow.AddMilliseconds(
                        BotConstants.Loot.PassivePreScanIntervalMs);
                    ReleaseLootScanCameraLocked($"request {requestId} completed");
                    completed = true;
                }
            }

            if (!completed)
                return;

            if (travelCandidate)
            {
                RecordTravelCandidateVerificationResult(requestId, unavailable: false);
                _log($"[LootVerify] No confirmed item request={requestId} — navigation released.");
                return;
            }

            _log($"[LootBarrier] PostKill completed request={requestId} items={itemsCollected} " +
                 "cameraVerified=True.");
            _log("[Loot] Full scan completed: valid empty pass");
        }

        /// <summary>
        /// Travel verification could not run (capture/camera unavailable after bounded
        /// retries). This is NOT an empty scan: the candidate is suppressed for a
        /// bounded window and navigation is released. Mandatory post-kill requests
        /// never use this path — they fail closed instead.
        /// </summary>
        private void MarkTravelVerificationUnavailable(long requestId, string reason)
        {
            bool marked = false;
            lock (_cameraCursorOwnershipGate)
            {
                if (_activeMandatoryLootRequest != null &&
                    _activeMandatoryLootRequest.Id == requestId &&
                    _activeMandatoryLootRequest.Reason == LootBarrierReason.TravelCandidateVerification &&
                    IsMandatoryRequestActiveLocked(_activeMandatoryLootRequest))
                {
                    MandatoryLootRequest request = _activeMandatoryLootRequest;
                    request.State = LootRequestState.Unavailable;
                    request.Detail = reason ?? "travel verification unavailable";
                    request.UpdatedAtUtc = DateTime.UtcNow;
                    _activeMandatoryLootRequest = null;
                    if (_combatRecoveryMovementRequestId == requestId)
                        _combatRecoveryMovementRequestId = 0;
                    _lootState = LootMachineState.Idle;
                    _consecutiveEmptySpacePresses = 0;
                    IsLootingActive = false;
                    _nextPassivePreScanAt = DateTime.UtcNow.AddMilliseconds(
                        BotConstants.Loot.PassivePreScanIntervalMs);
                    ReleaseLootScanCameraLocked($"request {requestId} unavailable");
                    marked = true;
                }
            }

            if (!marked)
                return;

            RecordTravelCandidateVerificationResult(requestId, unavailable: true);
            _log($"[LootVerify] Verification unavailable request={requestId} reason={reason} — " +
                 "not treated as an empty result; navigation released.");
        }

        private void FailMandatoryLootRequest(long requestId, string reason)
        {
            lock (_cameraCursorOwnershipGate)
            {
                if (_activeMandatoryLootRequest == null ||
                    _activeMandatoryLootRequest.Id != requestId)
                    return;

                MandatoryLootRequest request = _activeMandatoryLootRequest;
                request.State = LootRequestState.Failed;
                request.Detail = reason ?? "loot operation failed";
                request.UpdatedAtUtc = DateTime.UtcNow;
                _activeMandatoryLootRequest = null;
                if (_combatRecoveryMovementRequestId == requestId)
                    _combatRecoveryMovementRequestId = 0;
                _lootState = LootMachineState.Idle;
                _consecutiveEmptySpacePresses = 0;
                IsLootingActive = false;
                ReleaseLootScanCameraLocked($"request {requestId} failed");
                _log($"[LootBarrier] Failed request={requestId} reason={request.Detail} — " +
                     "no empty result was recorded; navigation stays blocked.");
            }
        }

        private void LogMandatoryCameraFailure(long requestId, string detail)
        {
            if (requestId > 0)
                _log($"[LootCamera] Verification failed request={requestId}: {detail}");
            else
                _log($"[LootCamera] Verification failed: {detail}");
        }

        /// <summary>
        /// Pure capture-authorization rule: the requested and actual camera values must
        /// match, stabilization must have elapsed and loot must still own the camera.
        /// </summary>
        internal static bool IsLootCaptureAuthorized(
            short requestedDistance,
            short actualDistance,
            short requestedVerticalLock,
            short actualVerticalLock,
            bool stabilizationElapsed,
            bool ownershipHeld)
            => ownershipHeld &&
               stabilizationElapsed &&
               actualDistance == requestedDistance &&
               actualVerticalLock == requestedVerticalLock;

        /// <summary>
        /// Combines the two normal scan regions into one pass result. An empty small
        /// region alone is never a complete pass, and any invalid big-region result
        /// cannot be ignored because the small region was empty.
        /// </summary>
        internal static LootScanPassResult CombineNormalLootScanResults(
            LootScanPassResult small,
            LootScanPassResult? big,
            bool cameraVerified)
        {
            if (!cameraVerified)
                return LootScanPassResult.CameraVerificationFailed;
            if (small == LootScanPassResult.Collected)
                return LootScanPassResult.Collected;
            if (small != LootScanPassResult.NoItem)
                return small;
            if (!big.HasValue)
                return LootScanPassResult.Incomplete;
            if (big.Value == LootScanPassResult.Collected)
                return LootScanPassResult.Collected;
            if (big.Value != LootScanPassResult.NoItem)
                return big.Value;
            return LootScanPassResult.NoItem;
        }

        /// <summary>
        /// Acquires exclusive ownership of the loot camera and applies + verifies the
        /// configured scan distance and vertical lock. Retries are bounded; a failure
        /// never authorizes a scan.
        /// </summary>
        private bool EnsureLootScanCamera(LootScanMode scanMode, out string detail)
        {
            short requestedVerticalLock = BotConstants.Camera.StationaryVerticalLock;
            detail = string.Empty;

            long requestId = _activeMandatoryLootRequest?.Id ?? 0;
            lock (_cameraCursorOwnershipGate)
            {
                if (IsAutomaticLootSuppressed)
                {
                    detail = AutomaticLootSuppressionReason;
                    return false;
                }

                if (!_lootScanCameraOwned && _wKeyCameraController != null)
                {
                    if (!_wKeyCameraController.TryAcquireExternalCameraOwner(_wKeyCameraOwner))
                    {
                        detail = "camera is currently owned by a bot W input";
                        _log($"[LootCamera] Camera acquisition blocked request={requestId}: {detail}.");
                        return false;
                    }
                    _wKeyCameraOwnerHeld = true;
                }

                if (!_lootScanCameraOwned)
                    _log($"[LootCamera] Acquiring camera for loot scan (request={requestId}).");
                _lootScanCameraOwned = true;
                _lootCameraReady = false;
                _lootCameraSettledAtUtc = DateTime.MinValue;
            }

            bool learningItemValue = scanMode == LootScanMode.NormalCombined &&
                (_itemCalibration != null || _itemCalibrationTrialValue.HasValue);
            short requestedDistance = learningItemValue
                ? BotConstants.Camera.CombatRetargetVeryLowDistance
                : _cameraSettings.GetDistance(_memoryService.GetCurrentMap(), _log);
            const int maxAttempts = BotConstants.Loot.BarrierCameraVerificationAttempts;
            short actualDistance = 0;
            short actualVerticalLock = 0;

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                lock (_cameraCursorOwnershipGate)
                {
                    if (IsAutomaticLootSuppressed)
                    {
                        detail = AutomaticLootSuppressionReason;
                        return false;
                    }

                    _memoryService.SetCameraDistance(requestedDistance);
                    if (!_memoryService.TryGetCameraVerticalLock(out short currentVerticalLock) ||
                        currentVerticalLock != requestedVerticalLock)
                        _memoryService.SetCameraVerticalLock(requestedVerticalLock);
                }

                bool distanceRead = _memoryService.TryGetCameraDistance(out actualDistance);
                bool lockRead = _memoryService.TryGetCameraVerticalLock(out actualVerticalLock);
                bool matches = distanceRead && lockRead &&
                    actualDistance == requestedDistance &&
                    actualVerticalLock == requestedVerticalLock;

                _log($"[LootCamera] Requested distance={requestedDistance} actual={(distanceRead ? actualDistance.ToString() : "unreadable")}; " +
                     $"requested verticalLock={requestedVerticalLock} actual={(lockRead ? actualVerticalLock.ToString() : "unreadable")} " +
                     $"(attempt {attempt}/{maxAttempts}, request={requestId}).");

                if (matches)
                    break;

                if (attempt >= maxAttempts)
                {
                    detail = $"camera readback mismatch after {maxAttempts} attempts " +
                             $"(distance requested={requestedDistance} actual={(distanceRead ? actualDistance.ToString() : "unreadable")}, " +
                             $"verticalLock requested={requestedVerticalLock} actual={(lockRead ? actualVerticalLock.ToString() : "unreadable")})";
                    LogMandatoryCameraFailure(requestId, detail);
                    return false;
                }

                _log($"[LootCamera] Readback mismatch — reapplying scan camera (attempt {attempt}/{maxAttempts}, request={requestId}).");
                if (_scanToken.WaitHandle.WaitOne(BotConstants.Camera.LootScanCameraSettleMs))
                {
                    detail = "cancelled while retrying the loot camera";
                    return false;
                }
            }

            // Let the client render the verified view. The capture path re-reads the
            // camera immediately before the frame is taken.
            if (_scanToken.WaitHandle.WaitOne(BotConstants.Camera.LootScanCameraSettleMs))
            {
                detail = "cancelled during loot-camera stabilization";
                return false;
            }

            lock (_cameraCursorOwnershipGate)
            {
                _lootCameraRequestedDistance = requestedDistance;
                _lootCameraReady = true;
                _lootCameraSettledAtUtc = DateTime.UtcNow;
            }

            if (!VerifyLootScanCamera(out actualDistance, out actualVerticalLock, out string verifyDetail))
            {
                detail = verifyDetail;
                LogMandatoryCameraFailure(requestId, detail);
                return false;
            }

            _log($"[LootCamera] Camera settled — distance={actualDistance}, verticalLock={actualVerticalLock}, request={requestId}.");
            return true;
        }

        /// <summary>Reads the live camera and applies the mandatory capture gate.</summary>
        private bool VerifyLootScanCamera(
            out short actualDistance,
            out short actualVerticalLock,
            out string detail)
        {
            short requestedVerticalLock = BotConstants.Camera.StationaryVerticalLock;

            bool distanceRead = _memoryService.TryGetCameraDistance(out actualDistance);
            bool lockRead = _memoryService.TryGetCameraVerticalLock(out actualVerticalLock);

            bool ownershipHeld;
            bool stabilizationElapsed;
            short requestedDistance;
            lock (_cameraCursorOwnershipGate)
            {
                requestedDistance = _lootCameraRequestedDistance;
                ownershipHeld = _lootScanCameraOwned;
                stabilizationElapsed = _lootCameraReady &&
                                       DateTime.UtcNow >= _lootCameraSettledAtUtc;
            }

            bool authorized = distanceRead && lockRead &&
                IsLootCaptureAuthorized(
                    requestedDistance, actualDistance,
                    requestedVerticalLock, actualVerticalLock,
                    stabilizationElapsed, ownershipHeld);

            detail = authorized
                ? string.Empty
                : $"requested distance={requestedDistance} actual={(distanceRead ? actualDistance.ToString() : "unreadable")}; " +
                  $"requested verticalLock={requestedVerticalLock} actual={(lockRead ? actualVerticalLock.ToString() : "unreadable")}; " +
                  $"stabilized={stabilizationElapsed}; owned={ownershipHeld}";
            return authorized;
        }

        private void ReleaseLootScanCameraLocked(string reason)
        {
            // A deferred request may resume with the same ID after movement or combat.
            _lootProbeProgressKey = string.Empty;
            if (!_lootScanCameraOwned && !_lootCameraReady && !_wKeyCameraOwnerHeld)
                return;

            _lootScanCameraOwned = false;
            _lootCameraReady = false;
            _lootCameraSettledAtUtc = DateTime.MinValue;
            if (_wKeyCameraOwnerHeld && _wKeyCameraController != null)
            {
                _wKeyCameraOwnerHeld = false;
                _wKeyCameraController.ReleaseExternalCameraOwner(_wKeyCameraOwner, restoreStationary: true);
            }
            _log($"[LootCamera] Camera ownership released — {reason}.");
        }

        // ════════════════════════════════════════════════════════════════
        //  AUTOMATIC ITEM MOUSEOVER RE-DISCOVERY (AUTO CALIBRATION)
        //
        private (uint ProcessId, ulong ModuleBase) CalibrationSessionIdentity
            => _memoryService.GameSessionIdentity;

        /// <summary>
        /// Decides whether THIS loot scan runs the slow item MouseOver discovery and, when
        /// it does, creates the per-scan probe tracker. Called at the start of every bot loot
        /// pass.
        /// </summary>
        private void BeginItemCalibrationIfNeeded(long mandatoryRequestId)
        {
            _itemCalibration = null;
            _itemCalibrationReason = string.Empty;
            _itemCalibrationStartedUtc = DateTime.MinValue;
            _canFinishInitialItemCalibrationEarly = false;
            _itemCalibrationNeedsConfirmationPass = false;

            if (_diagnosticScanActive != 0 || IsAutomaticLootSuppressed)
                return;

            int locked = MouseOverCalibrationSession.Current.ResolveItemValue(_memoryService.CalibrationLaunch, 0, _log);
            if (locked != 0)
            {
                _pickupVerifiedItemValue = locked;
                _itemCalibrationTrialValue = null;
                _itemValueDiscoveryPending = false;
                _rejectedItemMouseOverValues.Clear();
                return;
            }
            if (_itemCalibrationTrialValue.HasValue)
                return;

            ItemMouseOverScanAgreement agreement = GetOrCreateItemScanAgreement();

            // A previous run may have recorded the agreeing scans without trying a pickup.
            if (agreement.IsComplete)
            {
                SelectItemMouseOverTrial(
                    agreement.ConfirmedValue!.Value,
                    $"already confirmed by {agreement.RequiredScans} separate loot scans",
                    DateTime.MinValue);
                return;
            }

            // Saved progress exists for this game session: continue the accumulation on this
            // scan even when the failed-item threshold or NPC trigger would not request it.
            if (agreement.HasPendingObservations)
                _itemValueDiscoveryPending = true;

            var identity = CalibrationSessionIdentity;
            int activeValue = BotConstants.GameMagicValues.LootMouseOverValue;
            if (!TryGetItemCalibrationReason(
                    activeValue,
                    _failedItemCandidates,
                    MouseOverCalibrationSession.Current.NeedsItemValueDiscovery(identity),
                    _itemCalibrationAttemptedForNpcTrigger,
                    _itemValueDiscoveryPending,
                    out string reason,
                    out bool consumeNpcTrigger))
            {
                reason = "the configured item MouseOver value is unverified in this game session";
            }

            if (consumeNpcTrigger)
                _itemCalibrationAttemptedForNpcTrigger = true;

            // From now on the active value is known to be unproven for this session: keep
            // probing on every scan until one attempt actually confirms a value.
            if (_failedItemCandidates >= BotConstants.Loot.ItemCalibrationAfterFailedItems)
                ClearLootProbeProgress();
            _itemValueDiscoveryPending = true;

            _itemCalibration = new ItemMouseOverCalibration(
                BotConstants.Loot.ItemCalibrationRequiredDistinctItems,
                MaxLootProbesPerRegion,
                BotConstants.Loot.ItemCalibrationMinItemSeparationPx);
            _canFinishInitialItemCalibrationEarly = mandatoryRequestId > 0 &&
                ShouldCountItemCalibrationVote(false, mandatoryRequestId, _lastItemCalibrationVotedRequestId) &&
                !agreement.HasPendingObservations;
            _itemCalibrationReason = reason;
            _itemCalibrationStartedUtc = DateTime.UtcNow;

            _log($"[Item Calibration] Starting slow item MouseOver discovery: {reason}. " +
                 $"Active value {MouseOverValueDiscovery.Describe(activeValue)}; each loot scan records its value and " +
                 $"{agreement.RequiredScans} separate scans must publish the same value " +
                 $"(saved progress: {agreement.DescribeProgress()}; settle {BotConstants.Delays.ItemCalibrationMouseOverSettleMs}ms, " +
                 $"max {MaxLootProbesPerRegion} probes).");
        }

        /// <summary>
        /// Returns the cross-scan agreement tracker for the CURRENT game session and active
        /// item value. Progress persisted by an earlier bot run is restored once; a different
        /// game session (or a re-calibrated active value) starts from zero so stale values can
        /// never be confirmed.
        /// </summary>
        private ItemMouseOverScanAgreement GetOrCreateItemScanAgreement()
        {
            (uint ProcessId, ulong ModuleBase) identity = CalibrationSessionIdentity;
            int activeValue = BotConstants.GameMagicValues.LootMouseOverValue;
            int npcGeneration = MouseOverCalibrationSession.Current.NpcCalibrationGeneration(identity);

            if (_itemScanAgreement != null &&
                _itemScanAgreementIdentity == identity &&
                _itemScanAgreementActiveValue == activeValue &&
                _itemScanAgreementNpcGeneration == npcGeneration)
            {
                return _itemScanAgreement;
            }

            if (_itemScanAgreement != null)
            {
                _failedItemCandidates = 0;
                _failedItemAnchors.Clear();
                _itemValueDiscoveryPending = false;
                _itemCalibrationAttemptedForNpcTrigger = false;
                _lastItemCalibrationVotedRequestId = 0;
            }

            _itemScanAgreementIdentity = identity;
            _itemScanAgreementActiveValue = activeValue;
            _itemScanAgreementNpcGeneration = npcGeneration;

            int requiredScans = BotConstants.Loot.ItemCalibrationRequiredScans;
            if (MouseCalibrationStore.LoadItemScanProgress(
                    identity.ProcessId, identity.ModuleBase, activeValue, out Dictionary<int, int> persisted))
            {
                _itemScanAgreement = new ItemMouseOverScanAgreement(requiredScans, persisted);
                _log($"[Item Calibration] Restored saved item MouseOver discovery progress for this game session: " +
                     $"{_itemScanAgreement.DescribeProgress()}.");
            }
            else
            {
                _itemScanAgreement = new ItemMouseOverScanAgreement(requiredScans);
            }

            return _itemScanAgreement;
        }

        /// <summary>
        /// Persists the cross-scan counts after every recorded scan, so a stopped/restarted
        /// bot (or app) continues the same accumulation instead of starting over.
        /// </summary>
        private void PersistItemScanAgreement(ItemMouseOverScanAgreement agreement)
        {
            // Another component (manual capture / NPC calibration) may have re-calibrated the
            // active value while this scan was running. Progress for the previous value is
            // meaningless then; do not write it back over the newer calibration state.
            if (BotConstants.GameMagicValues.LootMouseOverValue != _itemScanAgreementActiveValue)
                return;

            (uint ProcessId, ulong ModuleBase) identity = _itemScanAgreementIdentity;
            if (MouseCalibrationStore.SaveItemScanProgress(
                    identity.ProcessId, identity.ModuleBase, _itemScanAgreementActiveValue, agreement.Snapshot()))
            {
                return;
            }

            if (_itemScanProgressSaveFailedLogged)
                return;

            _itemScanProgressSaveFailedLogged = true;
            _log($"[Item Calibration] WARNING: could not save item MouseOver discovery progress to " +
                 $"{MouseCalibrationStore.FilePath} — the current run still continues, but a bot restart would lose it.");
        }

        /// <summary>
        /// The vote rule for the cross-scan item agreement (pure, unit-tested):
        ///   - a mandatory loot request (one kill) contributes at most ONE vote, and its first
        ///     attempt counts even when it ends Incomplete (the scan is still from a new kill),
        ///   - outside a mandatory request (requestId 0) only a fully completed normal scan
        ///     counts.
        /// </summary>
        internal static bool ShouldCountItemCalibrationVote(
            bool validComplete,
            long mandatoryRequestId,
            long lastVotedRequestId)
            => mandatoryRequestId > 0
                ? mandatoryRequestId != lastVotedRequestId
                : validComplete;

        /// <summary>
        /// The trigger rule for the automatic item discovery (pure, unit-tested):
        ///   1. no configured item value at all → discover immediately,
        ///   2. a previous attempt did not confirm a value → discover immediately again
        ///      (no back-off; the value must be determined, not postponed),
        ///   3. the NPC value was auto-calibrated in this game session and the item value is
        ///      not known yet → discover on the next scan (one attempt per NPC calibration),
        ///   4. otherwise only after <see cref="BotConstants.Loot.ItemCalibrationAfterFailedItems"/>
        ///      distinct item candidates whose probe sweep missed.
        /// </summary>
        internal static bool TryGetItemCalibrationReason(
            int activeItemValue,
            int failedItemCandidates,
            bool needsItemValueDiscovery,
            bool npcTriggerAttempted,
            bool itemValueDiscoveryPending,
            out string reason,
            out bool consumeNpcTrigger)
        {
            consumeNpcTrigger = false;

            if (activeItemValue == 0)
            {
                reason = "no item MouseOver value is configured";
                return true;
            }

            if (itemValueDiscoveryPending)
            {
                reason = "the previous discovery attempt did not confirm a value — retrying until one is confirmed";
                return true;
            }

            if (!npcTriggerAttempted && needsItemValueDiscovery)
            {
                consumeNpcTrigger = true;
                reason = "the NPC MouseOver value was auto-calibrated in this game session (both values change with the game launch)";
                return true;
            }

            if (failedItemCandidates >= BotConstants.Loot.ItemCalibrationAfterFailedItems)
            {
                reason = $"{failedItemCandidates} item candidates had no matching MouseOver value";
                return true;
            }

            reason = string.Empty;
            return false;
        }

        /// <summary>
        /// Ends a per-scan discovery attempt. One loot request (one kill) may cast at most ONE
        /// cross-scan vote: the first attempt that actually reads item candidates counts, even
        /// when that attempt ends Incomplete; retries of the same request never count again.
        /// The dominant value of the scan becomes one persisted observation, so the next loot
        /// request (or the next bot run) compares against it instead of starting over. The
        /// active value is only replaced once the required number of separate requests/scans
        /// published the same value.
        /// </summary>
        private void EndItemCalibration(bool validComplete, LootScanPassResult result, long mandatoryRequestId)
        {
            ItemMouseOverCalibration? calibration = _itemCalibration;
            string reason = _itemCalibrationReason;
            DateTime startedUtc = _itemCalibrationStartedUtc;
            _itemCalibration = null;
            _itemCalibrationReason = string.Empty;
            _itemCalibrationStartedUtc = DateTime.MinValue;

            if (calibration == null || calibration.IsComplete || _itemCalibrationTrialValue.HasValue)
                return;

            long elapsedMs = startedUtc == DateTime.MinValue
                ? 0
                : (long)(DateTime.UtcNow - startedUtc).TotalMilliseconds;

            if (calibration.Observations == 0)
            {
                if (!_itemValueDiscoveryPending)
                    return; // the scan already proved the active value (item collected)

                // The scan never reached a single probe (capture/camera failure). That is not a
                // failed discovery: keep the trigger armed instead of consuming the attempt.
                _itemCalibrationAttemptedForNpcTrigger = false;
                _itemValueDiscoveryPending = true;
                _log($"[Item Calibration] Discovery could not run (no item candidate was probed; status={result}; reason={reason}, elapsed={elapsedMs}ms) — the request stays armed.");
                return;
            }

            _failedItemCandidates = 0;

            if (!_itemValueDiscoveryPending)
                return; // an item was collected; the active value is proven, no vote needed

            // Only a completed loot pass, or the FIRST payload-bearing attempt of a
            // loot request (one kill), can contribute evidence. Once a
            // request contributed its observation, a retry of the SAME request (Incomplete /
            // Cancelled) can never count again.
            if (result is LootScanPassResult.Cancelled or LootScanPassResult.CaptureFailed ||
                !ShouldCountItemCalibrationVote(
                    validComplete, mandatoryRequestId, _lastItemCalibrationVotedRequestId))
            {
                _itemValueDiscoveryPending = true;
                _log($"[Item Calibration] Scan status={result} for request={mandatoryRequestId} is a retry/incomplete pass — " +
                     $"its value was NOT counted ({calibration.DescribeObservations()}; reason={reason}, elapsed={elapsedMs}ms). " +
                     "Discovery stays armed.");
                return;
            }

            if (calibration.TryGetDominantValue(out int scanValue))
            {
                ItemMouseOverScanAgreement agreement = GetOrCreateItemScanAgreement();
                bool confirmed = agreement.RecordScan(scanValue);

                // This kill/request already contributed its observation; a retry of the same
                // request cannot add another vote later.
                if (mandatoryRequestId > 0)
                    _lastItemCalibrationVotedRequestId = mandatoryRequestId;

                PersistItemScanAgreement(agreement);

                if (confirmed)
                {
                    SelectItemMouseOverTrial(
                        scanValue,
                        $"the same value was read in {agreement.RequiredScans} completed separate loot scans",
                        startedUtc);
                    return;
                }

                _itemValueDiscoveryPending = true;
                if (mandatoryRequestId == 0 && result == LootScanPassResult.NoItem)
                    _itemCalibrationNeedsConfirmationPass = true;

                _log($"[Item Calibration] Loot scan (request={mandatoryRequestId}, status={result}) recorded " +
                     $"{MouseOverValueDiscovery.Describe(scanValue)} " +
                     $"({agreement.ScanCountFor(scanValue)}/{agreement.RequiredScans} separate scans with this value; " +
                     $"saved for the next loot scan/bot run, reason={reason}, elapsed={elapsedMs}ms). " +
                     "The next fresh scan can confirm it with a stable mouseover reading.");
                return;
            }

            _itemValueDiscoveryPending = true;
            _log($"[Item Calibration] Loot scan (request={mandatoryRequestId}, status={result}) had no clear dominant value " +
                 $"({calibration.DescribeObservations()}; reason={reason}, elapsed={elapsedMs}ms) — keeping the active value. " +
                 "Discovery stays armed: the next loot request probes again.");
        }

        /// <summary>
        /// Clears pending discovery evidence after a pickup with the configured value.
        /// </summary>
        private void NoteItemScanResult(LootScanPassResult result)
        {
            if (result == LootScanPassResult.NoItem && _itemCalibrationTrialValue.HasValue && !_itemCalibrationTrialSelectedThisScan)
            {
                // A complete fresh frame no longer contains a match. Resume discovery with
                // new evidence, since the candidate drop could have despawned or moved.
                _itemCalibrationTrialValue = null;
                _itemScanAgreement?.Reset();
                MouseCalibrationStore.ClearItemScanProgress();
                _itemValueDiscoveryPending = true;
            }

            if (result == LootScanPassResult.Collected)
            {
                _failedItemCandidates = 0;
                _failedItemAnchors.Clear();
                // A collected item proves the active value works in this game session.
                _itemValueDiscoveryPending = false;

                // Any pending cross-scan candidate is obsolete now: the active value was
                // proven by a real pickup, so it must not be replaced by older observations.
                if (_itemScanAgreement is { TrackedValueCount: > 0 } agreement)
                {
                    agreement.Reset();
                    MouseCalibrationStore.ClearItemScanProgress();
                    _log("[Item Calibration] Item collected with the active value — saved item discovery progress cleared.");
                }

                return;
            }


        }

        /// <summary>
        /// Reads the raw mouseover value published for the item candidate under the cursor and
        /// feeds it to the active discovery. Never clicks. Values that are not an item (0 =
        /// nothing under the cursor, NPC/mob highlight flag) only consume the probe budget.
        /// </summary>
        private void ObserveItemCalibrationCandidate(Point itemAnchor, Point probeCursor, LootScanMode scanMode)
        {
            ItemMouseOverCalibration? calibration = _itemCalibration;
            if (calibration is not { IsActive: true } || _itemCalibrationTrialValue.HasValue)
                return;

            int anchorX = itemAnchor.X;
            int anchorY = itemAnchor.Y;

            if (!IsCursorAtLootProbe(probeCursor) ||
                !_memoryService.TryReadIsSellerPointed(out int hoveredValue) ||
                !IsCursorAtLootProbe(probeCursor))
            {
                calibration.RecordUnreadableProbe();
                return;
            }

            if (hoveredValue == 0)
            {
                calibration.RecordObservation(anchorX, anchorY, 0);
                return;
            }

            if (_rejectedItemMouseOverValues.Contains(hoveredValue))
                return;

            if (_memoryService.IsNpcMousePointed())
            {
                // NPC / mob highlight — cannot be the item value.
                calibration.RecordNpcProbe();
                return;
            }

            if (_scanToken.WaitHandle.WaitOne(BotConstants.Delays.ItemCalibrationMouseOverSettleMs) ||
                CheckProbeCaptureOwnership(scanMode) != LootProbeResult.Miss ||
                !IsLootMouseOverAt(probeCursor, hoveredValue))
            {
                calibration.RecordUnreadableProbe();
                return;
            }

            int itemsBefore = calibration.DistinctItemCountFor(hoveredValue);
            bool confirmed = calibration.RecordObservation(anchorX, anchorY, hoveredValue);

            if (confirmed)
            {
                SelectItemMouseOverTrial(
                    calibration.ConfirmedValue!.Value,
                    $"confirmed on {calibration.DistinctItemCountFor(hoveredValue)} different item candidates in one scan",
                    _itemCalibrationStartedUtc);
                return;
            }

            // This stable reading can corroborate an earlier pass from a fresh frame.
            ItemMouseOverScanAgreement agreement = GetOrCreateItemScanAgreement();
            if (hoveredValue != BotConstants.GameMagicValues.LootMouseOverValue &&
                agreement.CanConfirmWithScan(hoveredValue) && agreement.RecordScan(hoveredValue))
            {
                SelectItemMouseOverTrial(
                    hoveredValue, $"confirmed by a stable hover in a fresh loot scan ({agreement.RequiredScans}/{agreement.RequiredScans})",
                    _itemCalibrationStartedUtc);
                return;
            }

            int itemsAfter = calibration.DistinctItemCountFor(hoveredValue);
            if (itemsBefore == 0)
            {
                _log($"[Item Calibration] Candidate item value detected: {MouseOverValueDiscovery.Describe(hoveredValue)} " +
                     $"at bitmap-local ({anchorX},{anchorY}) — the scan will record it as one observation " +
                     $"(probe {calibration.Observations}/{MaxLootProbesPerRegion}).");
            }
            else if (itemsAfter > itemsBefore && itemsAfter == calibration.RequiredDistinctItems - 1)
            {
                // Log only when the distinct-candidate count actually grows; repeated probes of
                // the same blob must not flood the log with the same line.
                _log($"[Item Calibration] Value {MouseOverValueDiscovery.Describe(hoveredValue)} seen on " +
                     $"{itemsAfter}/{calibration.RequiredDistinctItems} different item candidates in this scan.");
            }
        }

        /// <summary>
        /// Stages a candidate for a pickup without touching the configured value.
        /// </summary>
        private void SelectItemMouseOverTrial(int value, string evidence, DateTime startedUtc)
        {
            _itemCalibrationTrialValue = value;
            _itemCalibrationTrialSelectedThisScan = true;
            long elapsedMs = startedUtc == DateTime.MinValue
                ? 0
                : (long)(DateTime.UtcNow - startedUtc).TotalMilliseconds;
            _log($"[Item Calibration] Testing {MouseOverValueDiscovery.Describe(value)} with a pickup ({evidence}, elapsed={elapsedMs}ms).");
        }

        private void ApplyCalibratedItemMouseOverValue(int confirmedValue)
        {
            _pickupVerifiedItemValue = MouseOverCalibrationSession.Current.ResolveItemValue(
                _memoryService.CalibrationLaunch, confirmedValue, _log);
            _failedItemCandidates = 0;
            _failedItemAnchors.Clear();
            _itemValueDiscoveryPending = false;

            // The agreement belongs to the active value; the confirmed value becomes active and
            // its pending observations are no longer needed.
            _itemScanAgreement = null;
            _itemScanAgreementActiveValue = _pickupVerifiedItemValue.Value;
        }

        /// <summary>
        /// Both combined and SOD/SOP-only scans share item MouseOver calibration. Wraps the pixel scan with
        /// the automatic item MouseOver value re-discovery: while the discovery is active the
        /// probes settle longer and every item candidate publishes its raw hovered value. The
        /// discovery request itself is decided before the scan; the result feeds the
        /// failed-item count during the scan.
        /// </summary>
        private LootScanPassOutcome PixelScan(
            long mandatoryRequestId, bool allowPickupRecovery, LootScanMode scanMode = LootScanMode.NormalCombined)
        {
            if (mandatoryRequestId == 0 || mandatoryRequestId != _currentScanRequestId)
            {
                _failedItemAnchors.Clear();
                _currentScanRequestId = mandatoryRequestId;
            }

            _itemCalibrationTrialSelectedThisScan = false;
            BeginItemCalibrationIfNeeded(mandatoryRequestId);

            LootScanPassOutcome outcome = default;
            bool hasOutcome = false;
            try
            {
                outcome = PixelScanCore(allowPickupRecovery, scanMode);
                hasOutcome = true;
                NoteItemScanResult(outcome.Result);
            }
            finally
            {
                EndItemCalibration(
                    hasOutcome && outcome.IsValidComplete,
                    hasOutcome ? outcome.Result : LootScanPassResult.Cancelled,
                    mandatoryRequestId);
            }

            // The item value was confirmed by this pass. Re-run the same loot scan with the
            // new value instead of reporting an empty pass and walking away from the items
            // that were just used as evidence — otherwise the very first proof that the
            // calibration works would only appear after the next kill.
            if ((_itemCalibrationTrialSelectedThisScan || _itemCalibrationNeedsConfirmationPass) &&
                outcome.Result is LootScanPassResult.NoItem or LootScanPassResult.Incomplete or LootScanPassResult.ProbeBudgetExhausted)
            {
                bool needsConfirmation = _itemCalibrationNeedsConfirmationPass;
                _itemCalibrationTrialSelectedThisScan = false;
                if (!needsConfirmation)
                    _log("[Item Calibration] Re-running the loot scan to verify the candidate with a pickup.");
                ClearLootProbeProgress();
                BeginItemCalibrationIfNeeded(mandatoryRequestId);

                hasOutcome = false;
                try
                {
                    outcome = PixelScanCore(allowPickupRecovery, scanMode);
                    hasOutcome = true;
                    NoteItemScanResult(outcome.Result);
                }
                finally
                {
                    EndItemCalibration(
                        hasOutcome && outcome.IsValidComplete,
                        hasOutcome ? outcome.Result : LootScanPassResult.Cancelled,
                        mandatoryRequestId);
                }

                if (outcome.Result == LootScanPassResult.Collected)
                {
                    _log("[Item Calibration] Confirmed value verified — the item was collected with it.");
                }
                else if (!needsConfirmation || _itemCalibrationTrialSelectedThisScan)
                {
                    _log($"[Item Calibration] WARNING: the verification pass did not collect an item (status={outcome.Result}). " +
                         "The configured value is kept until a pickup verifies a replacement.");
                }
            }

            _itemCalibrationTrialSelectedThisScan = false;
            return outcome;
        }

        private LootScanPassOutcome PixelScanCore(bool allowPickupRecovery, LootScanMode scanMode)
        {
            if (!EnsureLootScanCamera(scanMode, out string cameraDetail))
            {
                return new LootScanPassOutcome(
                    LootScanPassResult.CameraVerificationFailed,
                    LootScanPassResult.CameraVerificationFailed,
                    null,
                    CameraVerified: false,
                    cameraDetail);
            }

            // Rank the whole loot region in one frame. A separate small-region pass
            // could collect a normal item before a distant SOD/SOP, or a farther item
            // inside the small rectangle before a nearer one outside it.
            _log("[Loot] BigScan started");
            LootScanPassResult big = ScanRegion(
                bigX, bigY, "BigScan", scanMode, verifyLootCamera: true,
                allowPickupRecovery: allowPickupRecovery);
            _log($"[Loot] BigScan completed status={big}");

            bool cameraVerified = big != LootScanPassResult.CameraVerificationFailed;
            // The single combined pass covers both legacy regions. Preserve the barrier
            // contract: only a verified, fully exhausted scan can report either empty.
            return new LootScanPassOutcome(
                big, big, big, cameraVerified,
                $"Shared prioritized scan={big}");
        }

        // ── SOD/SOP hot-pink pixel classifier thresholds ──
        // The SOD/SOP drop is a shaded 3D ground marker, so its pink texture is
        // modulated by scene light exactly like the aquamarine normal-loot cube:
        // a live frame of a lit cube showed the painted #00FFAA top reduced to
        // (0,133,95) and its side faces to (0,84,56), i.e. roughly 50% luminance.
        // Applying the same factor to the painted SOD/SOP DeepPink (255,20,147)
        // gives ~(128,10,74) / ~(112,8,64). The original limits (R>=200, B>=120,
        // R+B>=380) demanded near full brightness and therefore matched nothing on
        // standard camera views except a few HUD specks.
        //
        // Family = bright pink branch (unchanged, keeps every previously verified
        // scroll shade) OR shaded branch (same hue dominance at ~half brightness:
        // red clearly strongest, blue substantial versus red so the hue stays pink
        // instead of red, green very low). Verified against a live 1024x768 frame:
        // the widened family yields ZERO candidate blobs on ordinary terrain/UI
        // (the minimap dots and red HUD stay out because their green channel is
        // 21+ while the shaded cube keeps G<=20).
        private const int PinkMinR = 200;
        private const int PinkMinB = 120;
        private const int PinkMaxG = 150;
        private const int PinkMinRedOverGreen = 80;
        private const int PinkMinBlueOverGreen = 40;
        private const int PinkMinRedPlusBlue = 380;
        private const int PinkDarkShadeMaxGreen = 25;
        private const int PinkDarkShadeMinRedPlusBlue = 330;

        // Shaded / dark-rendered SOD/SOP branch.
        private const int PinkShadedMinR = 105;
        private const int PinkShadedMinB = 50;
        private const int PinkShadedMaxG = 20;
        private const int PinkShadedMinRedOverGreen = 60;
        private const int PinkShadedMinBlueOverGreen = 25;
        private const int PinkShadedMinBlueToRedPercent = 40;
        private const int PinkShadedMinRedPlusBlue = 170;

        /// <summary>
        /// True when a pixel belongs to the SOD/SOP pink color family. The custom
        /// scroll ground marker renders as a shaded 3D cube, so no exact RGB match
        /// can work: a pixel qualifies when red is strong, blue is a substantial
        /// fraction of red, green is substantially weaker and the pixel has clear
        /// pink dominance (channel-difference + channel-sum minima). Both the bright
        /// painted shades and the ~50%-lit shaded faces of the same cube qualify.
        /// Plain integer arithmetic on the RGB channels — no exact equality, no
        /// hue/HSL/HSV conversion and no allocation, because the scan loop
        /// examines hundreds of thousands of pixels.
        /// </summary>
        internal static bool IsSodSopPinkPixel(Color pixelColor)
            => IsSodSopPinkPixel(pixelColor.R, pixelColor.G, pixelColor.B);

        /// <summary>
        /// Raw-channel overload of <see cref="IsSodSopPinkPixel(Color)"/> used by the
        /// bulk LockBits scan loop (no <see cref="Color"/> construction per pixel).
        /// </summary>
        internal static bool IsSodSopPinkPixel(int r, int g, int b)
        {
            int redPlusBlue = r + b;

            // Bright painted shades (verified scroll texture values).
            bool bright = r >= PinkMinR &&
                          b >= PinkMinB &&
                          g <= PinkMaxG &&
                          r - g >= PinkMinRedOverGreen &&
                          b - g >= PinkMinBlueOverGreen &&
                          (redPlusBlue >= PinkMinRedPlusBlue ||
                           (g <= PinkDarkShadeMaxGreen &&
                            redPlusBlue >= PinkDarkShadeMinRedPlusBlue));
            if (bright)
                return true;

            // Shaded faces of the same cube (~45-60% scene light). Same hue structure,
            // lower levels: this is what the SOD/SOP marker actually looks like on the
            // live dark maps at the loot-scan camera distance.
            return r >= PinkShadedMinR &&
                   b >= PinkShadedMinB &&
                   g <= PinkShadedMaxG &&
                   r - g >= PinkShadedMinRedOverGreen &&
                   b - g >= PinkShadedMinBlueOverGreen &&
                   b * 100 >= r * PinkShadedMinBlueToRedPercent &&
                   redPlusBlue >= PinkShadedMinRedPlusBlue;
        }

        /// <summary>
        /// True when a pixel participates in the pink-only loot connected-component mask.
        /// The narrow artificial mob-marker magenta predicate is excluded FIRST, so a
        /// single marker ring, several touching rings or a wide merged/overlapping ring
        /// structure can never become a pink-loot component. The existing hot-pink family
        /// and the narrow low-green dark-render variant both remain eligible.
        /// </summary>
        internal static bool IsPinkLootMaskPixel(Color pixelColor)
            => IsPinkLootMaskPixel(pixelColor.R, pixelColor.G, pixelColor.B);

        /// <summary>
        /// Raw-channel overload of <see cref="IsPinkLootMaskPixel(Color)"/> used by the
        /// bulk pixel scan.
        /// </summary>
        internal static bool IsPinkLootMaskPixel(int r, int g, int b)
            => IsSodSopPinkPixel(r, g, b) && !MobMarkerDetector.IsMagentaMarkerPixel(r, g, b);

        // The selected G9 ground bundle is painted solid aquamarine (#00FFAA).
        // This is the ONLY normal-loot texture color; the legacy loot masks are
        // intentionally gone. Scene lighting and distance fog modulate the texture,
        // so accept the saturated cyan-green family rather than one literal RGB
        // value: low red, strong green, and blue clearly above red but below green.
        // Pure green, pure cyan, pink and neutral white/gray all fail these tests.
        private const int AquamarineMinGreen = 120;
        private const int AquamarineMaxRed = 130;
        private const int AquamarineMinBlue = 80;
        private const int AquamarineMinGreenOverRed = 55;
        private const int AquamarineMinBlueOverRed = 35;
        private const int AquamarineMinGreenOverBlue = 20;

        internal static bool IsAquamarineLootPixel(Color pixelColor)
            => IsAquamarineLootPixel(pixelColor.R, pixelColor.G, pixelColor.B);

        internal static bool IsAquamarineLootPixel(int r, int g, int b)
        {
            return g >= AquamarineMinGreen &&
                   r <= AquamarineMaxRed &&
                   b >= AquamarineMinBlue &&
                   g - r >= AquamarineMinGreenOverRed &&
                   b - r >= AquamarineMinBlueOverRed &&
                   g - b >= AquamarineMinGreenOverBlue;
        }

        /// <summary>
        /// Analyzes a supplied frame with the exact Phase A reader, pink mask, connected
        /// component labeler and production candidate filters. It performs no game input.
        /// </summary>
        internal static PinkFrameAnalysisResult AnalyzePinkFrame(Bitmap bitmap)
        {
            ArgumentNullException.ThrowIfNull(bitmap);
            var targetPoints = new List<Point>();
            PixelCollectionStats stats = CollectTargetPointsFromBitmap(bitmap, pinkOnly: true, targetPoints);
            return AnalyzePinkMask(bitmap, targetPoints, stats);
        }

        private static PinkFrameAnalysisResult AnalyzePinkMask(
            Bitmap bitmap,
            List<Point> maskPoints,
            PixelCollectionStats stats)
        {
            List<LootComponent> components = LabelLootComponents(maskPoints);
            var candidates = new List<LootComponent>();
            var candidateDetails = new List<PinkComponentSummary>(MaxDiagnosticPinkComponentDetails);
            var rejectedDetails = new List<PinkComponentSummary>(MaxDiagnosticPinkComponentDetails);
            int markerRings = 0;
            int tinyComponents = 0;
            int rejected = 0;
            int probeCount = 0;

            foreach (LootComponent component in components)
            {
                bool candidate = IsPinkLootCandidate(component);
                if (candidate && IsMobMarkerRingComponent(component, bitmap))
                {
                    markerRings++;
                    candidate = false;
                }

                if (candidate)
                {
                    candidates.Add(component);
                    probeCount += component.Area; // Pink mode probes every component pixel.
                }
                else
                {
                    rejected++;
                    if (component.Width < BotConstants.Loot.PinkMinCandidateWidth ||
                        component.Height < BotConstants.Loot.PinkMinCandidateHeight)
                        tinyComponents++;
                }

                List<PinkComponentSummary> destination = candidate ? candidateDetails : rejectedDetails;
                if (destination.Count < MaxDiagnosticPinkComponentDetails)
                {
                    Rectangle bounds = Rectangle.FromLTRB(
                        component.XMin, component.YMin, component.XMax + 1, component.YMax + 1);
                    destination.Add(new PinkComponentSummary(
                        bounds,
                        component.Area,
                        component.Area / (float)Math.Max(component.Width * component.Height, 1),
                        candidate,
                        candidate
                            ? component.Points.Take(MaxDiagnosticPinkComponentDetails).ToArray()
                            : Array.Empty<Point>()));
                }
            }

            return new PinkFrameAnalysisResult
            {
                Width = bitmap.Width,
                Height = bitmap.Height,
                TotalPixelsExamined = stats.PixelsExamined,
                RawPinkPixels = stats.RawPinkPixels,
                MarkerPixelsRejected = stats.MarkerPixelsRejected,
                PinkPixels = stats.MaskPixels,
                Components = components.Count,
                LootCandidates = candidates.Count,
                SizeOrShapeRejectedComponents = rejected,
                MobMarkerRings = markerRings,
                TinyComponents = tinyComponents,
                FinalProbeCount = probeCount,
                CandidateDetails = candidateDetails
                    .Concat(rejectedDetails.Take(Math.Max(0, MaxDiagnosticPinkComponentDetails - candidateDetails.Count)))
                    .ToArray(),
                CandidateComponents = candidates,
                AllComponents = components
            };
        }

        /// <summary>
        /// Applies the production connected-component filters to independently gathered
        /// color masks and returns candidates pink-first, then nearest to the full
        /// game-client center within each kind (the player is at that center).
        /// Full scans and passive pre-scans share this classifier/filter path.
        /// </summary>
        internal static List<TypedLootCandidate> AnalyzeLootCandidateMasks(
            Bitmap bitmap,
            List<Point> aquamarinePoints,
            List<Point> pinkPoints,
            PixelCollectionStats pinkStats,
            LootScanMode scanMode,
            out PinkFrameAnalysisResult pinkAnalysis,
            out List<LootComponent> allComponents,
            out HashSet<LootComponent> textGlyphs,
            out int rejectedAquamarineComponents)
        {
            ArgumentNullException.ThrowIfNull(bitmap);
            ArgumentNullException.ThrowIfNull(aquamarinePoints);
            ArgumentNullException.ThrowIfNull(pinkPoints);

            pinkAnalysis = AnalyzePinkMask(bitmap, pinkPoints, pinkStats);
            List<LootComponent> aquamarineComponents = scanMode == LootScanMode.NormalCombined
                ? LabelLootComponents(aquamarinePoints)
                : new List<LootComponent>();
            var aquamarineCandidates = new List<LootComponent>();
            rejectedAquamarineComponents = 0;
            foreach (LootComponent component in aquamarineComponents)
            {
                if (IsNormalLootCandidate(component))
                    aquamarineCandidates.Add(component);
                else
                    rejectedAquamarineComponents++;
            }

            textGlyphs = scanMode == LootScanMode.NormalCombined
                ? FindTextGlyphs(aquamarineCandidates)
                : new HashSet<LootComponent>();
            if (textGlyphs.Count > 0)
                aquamarineCandidates.RemoveAll(textGlyphs.Contains);

            List<LootComponent> acceptedPink = pinkAnalysis.CandidateComponents.ToList();
            Comparison<LootComponent> nearestFirst = (a, b) => CompareLootDistanceToPlayer(
                a, b, bitmap.Width, bitmap.Height);
            aquamarineCandidates.Sort(nearestFirst);
            acceptedPink.Sort(nearestFirst);

            allComponents = aquamarineComponents.Concat(pinkAnalysis.AllComponents).ToList();
            return acceptedPink
                .Select(component => new TypedLootCandidate(component, LootCandidateKind.SodSopPink))
                .Concat(aquamarineCandidates.Select(component =>
                    new TypedLootCandidate(component, LootCandidateKind.NormalAquamarine)))
                .ToList();
        }

        /// <summary>Ranks item anchors by squared distance to the full client center, not the scan rectangle.</summary>
        internal static int CompareLootDistanceToPlayer(LootComponent a, LootComponent b, int clientWidth, int clientHeight)
        {
            double DistanceSquared(LootComponent component)
            {
                double dx = component.XMin + component.Width / 2 - clientWidth / 2.0;
                double dy = component.YMin + component.Height / 2 - clientHeight / 2.0;
                return dx * dx + dy * dy;
            }

            int distanceOrder = DistanceSquared(a).CompareTo(DistanceSquared(b));
            if (distanceOrder != 0) return distanceOrder;
            int xOrder = a.XMin.CompareTo(b.XMin);
            return xOrder != 0 ? xOrder : a.YMin.CompareTo(b.YMin);
        }

        /// <summary>
        /// Captures the frame used by one scan region. When <paramref name="verifyLootCamera"/>"
        /// is set, the camera is re-read under the ownership gate immediately before the
        /// capture so no movement/retarget writer can replace the verified view between
        /// the check and the frame grab.
        /// </summary>
        private bool CaptureScanFrame(
            bool verifyLootCamera,
            string regionName,
            out LootScanPassResult failureResult)
        {
            failureResult = LootScanPassResult.CaptureFailed;

            if (verifyLootCamera)
            {
                lock (_cameraCursorOwnershipGate)
                {
                    if (IsAutomaticLootSuppressed)
                    {
                        failureResult = LootScanPassResult.Cancelled;
                        return false;
                    }

                    if (!VerifyLootScanCamera(out short actualDistance, out short actualVerticalLock, out string detail))
                    {
                        _log($"[LootCamera] {regionName}: capture refused — camera not verified ({detail}).");
                        failureResult = LootScanPassResult.CameraVerificationFailed;
                        return false;
                    }

                    _log($"[LootCamera] {regionName}: capture authorized — distance={actualDistance}, " +
                         $"verticalLock={actualVerticalLock}.");

                    if (!CaptureScreen())
                    {
                        failureResult = LootScanPassResult.CaptureFailed;
                        return false;
                    }

                    return true;
                }
            }

            if (!CaptureScreen())
            {
                failureResult = LootScanPassResult.CaptureFailed;
                return false;
            }

            return true;
        }

        private LootScanPassResult ScanRegion(
            int[] xRange, int[] yRange, string regionName,
            LootScanMode scanMode = LootScanMode.NormalCombined,
            string scanReason = "normal-loot",
            bool verifyLootCamera = false,
            bool allowPickupRecovery = true)
        {
            bool pinkOnly = scanMode == LootScanMode.PinkOnly;
            const string pixelNoun = "aquamarine+pink";

            // ── Loot diagnostics ──
            // Clone the exact frame that is scanned and save it (annotated) to
            // LootSSFolder once the region pass finishes, so loot detection problems
            // can be diagnosed from what the bot actually saw. The clone MUST be taken
            // right after CaptureScreen(): _bitmap is reused by every capture
            // (including the post-collection refresh) and would otherwise be gone.
            Bitmap? diagnosticFrame = null;
            var diagnosticProbeHits = new List<Point>();
            // The detection mask and the cursor-probe positions are separate datasets:
            // the annotated frame must never present the handful of mouse positions as
            // if they were the complete detected loot-pixel mask.
            var diagnosticDetectedLootPixels = new List<Point>();
            var diagnosticCandidatePixels = new List<Point>();
            var diagnosticCandidateBounds = new List<Rectangle>();
            Point? diagnosticSuccessProbe = null;
            Rectangle diagnosticScanRegion = Rectangle.Empty;
            int diagnosticLootCount = 0;
            int diagnosticAquamarineCount = 0;
            int diagnosticCandidatePixelCount = 0;
            int diagnosticComponentCount = 0;
            int diagnosticCandidateCount = 0;
            int diagnosticAquamarineCandidateCount = 0;
            int diagnosticPinkCandidateCount = 0;
            int diagnosticPinkCount = 0;
            int diagnosticAquamarineProbes = 0;
            int diagnosticPinkProbes = 0;
            int diagnosticPreviouslyProbedSkipped = 0;
            string diagnosticOutcome = "scan-error";
            LootScanPassResult? scanResultForLog = null;
            LootClientGeometry? diagnosticGeometry = null;
            PixelFormat diagnosticPixelFormat = PixelFormat.Undefined;
            int diagnosticStride = 0;
            PixelCollectionStats pixelStats = default;
            PinkFrameAnalysisResult? pinkAnalysis = null;
            int actualCursorProbes = 0;
            DateTime scanStartedUtc = DateTime.UtcNow;

            LootScanPassResult FinishRegion(LootScanPassResult result, string outcome)
            {
                scanResultForLog = result;
                diagnosticOutcome = outcome;
                return result;
            }

            try
            {
                if (IsAutomaticLootSuppressed)
                    return FinishRegion(LootScanPassResult.Cancelled, AutomaticLootSuppressionReason);

                if (!IsLootScanModeAuthorized(scanMode, IsPinkScanAuthorized))
                {
                    return FinishRegion(LootScanPassResult.Cancelled, "pink-only-mode-disabled");
                }

                if (!CaptureScanFrame(verifyLootCamera, regionName, out LootScanPassResult captureFailure))
                {
                    diagnosticOutcome = captureFailure == LootScanPassResult.CameraVerificationFailed
                        ? "camera-verification-failed"
                        : "capture-failed";
                    if (pinkOnly && ScreenshotService.LootScanCaptureEnabled)
                        LogPinkCaptureFailureDiagnostics(scanStartedUtc, scanReason, _lastCaptureResult);
                    return FinishRegion(captureFailure, diagnosticOutcome);
                }
                if (IsAutomaticLootSuppressed)
                    return FinishRegion(LootScanPassResult.Cancelled, AutomaticLootSuppressionReason);
                if (_bitmap == null || _clientWidth <= 0 || _clientHeight <= 0 ||
                    _lastStableCaptureGeometry == null)
                {
                    diagnosticOutcome = "capture-failed";
                    if (pinkOnly && ScreenshotService.LootScanCaptureEnabled)
                        LogPinkCaptureFailureDiagnostics(scanStartedUtc, scanReason, _lastCaptureResult);
                    _log($"[Loot] {regionName}: capture failed; scan was not interpreted as empty.");
                    return FinishRegion(LootScanPassResult.CaptureFailed, diagnosticOutcome);
                }

                // Check the full client frame for another player's faction marker on
                // every loot pixel-scan pass, regardless of the loot scan rectangle.
                ScanForOtherPlayerPixels();
                if (_scanToken.IsCancellationRequested || IsAutomaticLootSuppressed)
                    return FinishRegion(LootScanPassResult.Cancelled, "cancelled-after-player-detection");

                diagnosticGeometry = _lastStableCaptureGeometry;
                diagnosticPixelFormat = _bitmap.PixelFormat;
                if (ScreenshotService.LootScanCaptureEnabled)
                    diagnosticFrame = pinkOnly
                        ? ScreenshotService.ClonePinkLootScanFrame(_bitmap)
                        : ScreenshotService.CloneLootScanFrame(_bitmap);

                // Convert hardcoded screen-absolute ranges → bitmap-local coordinates,
                // then clamp to actual bitmap dimensions as a safety net.
                int refX = _referenceClientOriginX;
                int refY = _referenceClientOriginY;

                int xStart = Math.Clamp(xRange[0] - refX, 0, _bitmap.Width - 1);
                int xEnd   = Math.Clamp(xRange[1] - refX, 0, _bitmap.Width);
                int yStart = Math.Clamp(yRange[0] - refY, 0, _bitmap.Height - 1);
                int yEnd   = Math.Clamp(yRange[1] - refY, 0, _bitmap.Height);

                // Pink is detected across the client. The configured rectangle
                // still bounds the normal item mask.
                Rectangle aquamarineBounds = new(xStart, yStart, xEnd - xStart, yEnd - yStart);
                bool fullClientPink = regionName.StartsWith("BigScan", StringComparison.Ordinal);
                if (fullClientPink)
                {
                    xStart = 0;
                    xEnd = _bitmap.Width;
                    yStart = 0;
                    yEnd = _bitmap.Height;
                }

                if (xStart >= xEnd || yStart >= yEnd)
                {
                    _log($"[Loot] {regionName}: clamped range is empty (out of client area); scan is invalid, not empty.");
                    return FinishRegion(LootScanPassResult.InvalidGeometry, "invalid-geometry");
                }

                // diagnosticFrame was cloned immediately after this successful capture,
                // before a later capture, annotation or cursor action can change the pixels.
                diagnosticScanRegion = new Rectangle(xStart, yStart, xEnd - xStart, yEnd - yStart);

                int scanPixels = (xEnd - xStart) * (yEnd - yStart);

                // Check once before starting the scan — if we're in city, abort
                // immediately. A mob being selected only aborts the scan outside
                // loot-priority mode; in priority mode the scan keeps running even
                // during the attack phase. During the scan the top-level Update()
                // will cancel on the next tick if the city is entered, so we don't
                // need to check on every pixel.
                if (ShouldAbortLoot())
                {
                    _log($"[Loot] {regionName}: city/combat detected before scan — aborting.");
                    ResetPlayerMarkerConfirmation();
                    return FinishRegion(LootScanPassResult.Cancelled, "city-abort");
                }

                var aquamarinePoints = new List<Point>();
                var pinkPoints = new List<Point>();
                pixelStats = CollectScanTargetPoints(
                    xStart, xEnd, yStart, yEnd,
                    pinkOnly: false, aquamarinePoints,
                    out diagnosticPixelFormat, out diagnosticStride,
                    pinkPoints, fullClientPink ? aquamarineBounds : null);
                var pinkStats = new PixelCollectionStats(pixelStats.PixelsExamined, pixelStats.RawPinkPixels,
                    pixelStats.MarkerPixelsRejected, pinkPoints.Count);
                List<TypedLootCandidate> typedCandidates = AnalyzeLootCandidateMasks(
                    _bitmap, aquamarinePoints, pinkPoints, pinkStats, scanMode,
                    out pinkAnalysis, out List<LootComponent> components,
                    out HashSet<LootComponent> textGlyphs, out int rejectedNormalComponents);
                List<LootComponent> candidates = typedCandidates
                    .Select(candidate => candidate.Component)
                    .ToList();
                int filteredComponents = rejectedNormalComponents + pinkAnalysis.SizeOrShapeRejectedComponents;
                int tinyPinkComponents = pinkAnalysis.TinyComponents;
                int mobMarkerComponents = pinkAnalysis.MobMarkerRings;

                diagnosticAquamarineCount = aquamarinePoints.Count;
                diagnosticPinkCount = pinkPoints.Count;
                diagnosticLootCount = diagnosticAquamarineCount + diagnosticPinkCount;
                diagnosticComponentCount = components.Count;
                diagnosticCandidateCount = typedCandidates.Count;
                diagnosticAquamarineCandidateCount = typedCandidates.Count(candidate =>
                    candidate.Kind == LootCandidateKind.NormalAquamarine);
                diagnosticPinkCandidateCount = typedCandidates.Count(candidate =>
                    candidate.Kind == LootCandidateKind.SodSopPink);

                if (ScreenshotService.LootScanCaptureEnabled)
                {
                    diagnosticDetectedLootPixels.AddRange(pinkPoints);
                    if (!pinkOnly)
                        diagnosticDetectedLootPixels.AddRange(aquamarinePoints);
                }

                // Retain the exact captured clone until the probe results are known so
                // both scan modes can save an annotated image of validated candidate pixels.

                _log($"[Loot] {regionName} mode={scanMode} " +
                     $"cameraDistance={(_memoryService.TryGetCameraDistance(out short loggedDistance) ? loggedDistance : (short)-1)} " +
                     $"aquamarinePixels={diagnosticAquamarineCount} pinkPixels={diagnosticPinkCount} " +
                     $"aquamarineCandidates={diagnosticAquamarineCandidateCount} pinkCandidates={diagnosticPinkCandidateCount}");

                bool captureCandidateMask = ScreenshotService.LootScanCaptureEnabled;
                foreach (LootComponent candidate in candidates)
                {
                    diagnosticCandidatePixelCount += candidate.Area;
                    if (!captureCandidateMask)
                        continue;
                    diagnosticCandidatePixels.AddRange(candidate.Points);
                    diagnosticCandidateBounds.Add(Rectangle.FromLTRB(
                        candidate.XMin, candidate.YMin, candidate.XMax + 1, candidate.YMax + 1));
                }

                // ── Phase C: probe only the surviving candidate blobs. Loot components
                //    use a deterministic two-stage plan: Stage A covers every occupied
                //    spatial cell with an actual aquamarine pixel; Stage B then exhausts the
                //    remaining aquamarine pixels of the same component. Normally finish each
                //    candidate before moving farther from the player. Calibration samples
                //    normal candidates in turns. Pink candidates always run first.
                //    Tiny pink blobs keep the old ±1 diagonal search.
                //
                //    The normal-loot scan stays bounded by MaxLootProbesPerRegion
                //    so UI clutter can never stall it; hitting that budget returns
                //    Incomplete (never NoItem) and the next pass continues with the
                //    already-examined coordinates skipped while the frame is unchanged.
                //    SOD/SOP probes do not count against the normal item budget. ──
                string probeProgressKey = BuildLootProbeProgressKey(regionName, diagnosticGeometry, candidates,
                    _diagnosticScanActive == 0 && !pinkOnly ? _currentScanRequestId : 0, loggedDistance);
                if (!string.Equals(probeProgressKey, _lootProbeProgressKey, StringComparison.Ordinal))
                {
                    // This pass no longer owns the previous frame's coordinates.
                    _probedLootProbeProgress.Clear();
                    _lootProbeProgressKey = probeProgressKey;
                }
                else if (_probedLootProbeProgress.Count > 0)
                {
                    // Retain only coordinates still present in the new normal-loot mask.
                    _probedLootProbeProgress.IntersectWith(typedCandidates
                        .Where(c => c.Kind == LootCandidateKind.NormalAquamarine)
                        .SelectMany(c => c.Component.Points));
                }

                LootProbePlanner probePlanner = LootProbePlanner.CreateForCombined(
                    typedCandidates, _probedLootProbeProgress,
                    spreadNormalProbes: _itemCalibration is { IsActive: true });
                diagnosticPreviouslyProbedSkipped = probePlanner.PreviouslyProbedSkipped;

                int probesUsed = 0;
                int normalProbesUsed = 0;
                while (probePlanner.TryNext(out int candidateIndex, out Point probe))
                {
                    if (ShouldAbortLoot() || _scanToken.IsCancellationRequested ||
                        !IsLootScanModeAuthorized(scanMode, IsPinkScanAuthorized))
                    {
                        ClearLootProbeProgress();
                        return FinishRegion(LootScanPassResult.Cancelled, "cancelled-before-probe");
                    }

                    TypedLootCandidate candidate = typedCandidates[candidateIndex];
                    LootComponent component = candidate.Component;
                    bool isPinkCandidate = candidate.Kind == LootCandidateKind.SodSopPink;
                    bool addDiagonals = isPinkCandidate && component.Area <= TinyProbeWithDiagonalsArea;
                    actualCursorProbes++;
                    if (isPinkCandidate)
                        diagnosticPinkProbes++;
                    else
                        diagnosticAquamarineProbes++;
                    probesUsed++;
                    if (!isPinkCandidate) normalProbesUsed++;
                    if (!isPinkCandidate)
                        _probedLootProbeProgress.Add(probe);

                    // The component's center is the "item identity" used by the automatic
                    // item MouseOver discovery: every probe pixel of one blob counts as ONE
                    // item candidate.
                    var itemAnchor = new Point(
                        component.XMin + (component.Width / 2),
                        component.YMin + (component.Height / 2));

                    LootProbeResult probeResult = TryCollectAt(
                        probe.X, probe.Y, candidate.Kind, scanMode, itemAnchor, allowPickupRecovery);
                    diagnosticProbeHits.Add(probe);
                    if (probeResult == LootProbeResult.Collected)
                    {
                        diagnosticSuccessProbe = probe;
                        diagnosticOutcome = "collected";
                        _log($"[Loot] Collecting candidate={candidate.Kind}");
                        _log($"[Loot] {regionName}: mouseover confirmed at bitmap-local ({probe.X},{probe.Y}) — " +
                             $"candidate {candidateIndex + 1}/{candidates.Count} {FormatLootComponent(component)}, " +
                             $"probe {probePlanner.AttemptsFor(candidateIndex)}/{probePlanner.InitialRemainingFor(candidateIndex)} of this candidate, " +
                             $"{probesUsed} probe(s) this pass{KillElapsed()}.");
                        ClearLootProbeProgress();
                        return FinishRegion(LootScanPassResult.Collected, "collected");
                    }
                    if (probeResult != LootProbeResult.Miss)
                    {
                        ClearLootProbeProgress();
                        return FinishRegion(ProbeOutcomeToScanResult(probeResult), ProbeOutcomeName(probeResult));
                    }

                    if (_canFinishInitialItemCalibrationEarly &&
                        _itemValueDiscoveryPending && !_itemCalibrationTrialValue.HasValue &&
                        _itemCalibration is { } calibration &&
                        calibration.TryGetDominantValue(out int observedValue) &&
                        observedValue != BotConstants.GameMagicValues.LootMouseOverValue)
                    {
                        LootProbeResult guard = CheckProbeCaptureOwnership(scanMode);
                        ClearLootProbeProgress();
                        if (guard != LootProbeResult.Miss)
                            return FinishRegion(ProbeOutcomeToScanResult(guard), ProbeOutcomeName(guard));
                        _itemCalibrationNeedsConfirmationPass = true;
                        _log($"[Item Calibration] Stable MouseOver reading after {probesUsed} probes; requesting a fresh scan for confirmation.");
                        return FinishRegion(LootScanPassResult.Incomplete, "item-calibration-confirmation-pending");
                    }

                    if (addDiagonals)
                    {
                        LootProbeResult ProbeDiagonal(int dx, int dy)
                        {
                            var diagonal = new Point(probe.X + dx, probe.Y + dy);
                            LootProbeResult result = TryCollectAtWithCount(
                                diagonal.X, diagonal.Y, candidate.Kind, scanMode,
                                ref actualCursorProbes, ref diagnosticAquamarineProbes, ref diagnosticPinkProbes,
                                itemAnchor, allowPickupRecovery);
                            if (result == LootProbeResult.Collected)
                                diagnosticSuccessProbe = diagonal;
                            return result;
                        }

                        probesUsed += 4;
                        LootScanPassResult FinishDiagonal(LootProbeResult result)
                        {
                            if (result == LootProbeResult.Collected)
                                _log($"[Loot] Collecting candidate={candidate.Kind}");
                            ClearLootProbeProgress();
                            return FinishRegion(ProbeOutcomeToScanResult(result), ProbeOutcomeName(result));
                        }

                        LootProbeResult diagonalResult = ProbeDiagonal(1, 1);
                        if (diagonalResult != LootProbeResult.Miss)
                            return FinishDiagonal(diagonalResult);
                        diagonalResult = ProbeDiagonal(-1, -1);
                        if (diagonalResult != LootProbeResult.Miss)
                            return FinishDiagonal(diagonalResult);
                        diagonalResult = ProbeDiagonal(1, -1);
                        if (diagonalResult != LootProbeResult.Miss)
                            return FinishDiagonal(diagonalResult);
                        diagonalResult = ProbeDiagonal(-1, 1);
                        if (diagonalResult != LootProbeResult.Miss)
                            return FinishDiagonal(diagonalResult);
                    }

                    // Count the texture once, after its last planned point misses.
                    if (_diagnosticScanActive == 0 && !_pickupVerifiedItemValue.HasValue && _itemCalibration == null &&
                        probePlanner.AttemptsFor(candidateIndex) == probePlanner.InitialRemainingFor(candidateIndex) &&
                        _failedItemCandidates < BotConstants.Loot.ItemCalibrationAfterFailedItems &&
                        _failedItemAnchors.Add(itemAnchor))
                    {
                        _failedItemCandidates++;
                        if (_failedItemCandidates == BotConstants.Loot.ItemCalibrationAfterFailedItems)
                            _log("[Item Calibration] Three item candidates missed. The next loot scan will start discovery.");
                    }

                    // Only the normal-loot scan keeps the probe budget.
                    if (!isPinkCandidate &&
                        normalProbesUsed >= MaxLootProbesPerRegion &&
                        probePlanner.RemainingProbeCount > 0)
                    {
                        _log($"[Loot] {regionName}: probe budget ({MaxLootProbesPerRegion}) exhausted — " +
                             $"{probesUsed} probes, {probePlanner.RemainingProbeCount} of {probePlanner.InitialRemainingProbes} candidate pixels still unexamined " +
                             $"across {probePlanner.CandidatesWithRemainingProbes} candidate(s) " +
                             $"({diagnosticPreviouslyProbedSkipped} already examined in a previous pass); " +
                             $"region incomplete, not treated as empty.");
                        diagnosticOutcome = "probe-budget-exhausted";
                        return FinishRegion(LootScanPassResult.ProbeBudgetExhausted, "probe-budget-exhausted");
                    }
                }

                LootProbeResult finalGuard = CheckProbeCaptureOwnership(scanMode);
                if (finalGuard != LootProbeResult.Miss)
                    return FinishRegion(ProbeOutcomeToScanResult(finalGuard), ProbeOutcomeName(finalGuard));

                LootScanPassResult sweepResult = ResolveProbeSweepResult(probePlanner.RemainingProbeCount);
                if (diagnosticLootCount > 0)
                {
                    string pinkNote = pinkOnly
                        ? $", {tinyPinkComponents} below {BotConstants.Loot.PinkMinCandidateWidth}x{BotConstants.Loot.PinkMinCandidateHeight} px skipped"
                        : "";
                    string lootDetail = pinkOnly
                        ? ""
                        : $", aquamarine={diagnosticAquamarineCount}px";
                    _log($"[Loot] {regionName}: scanned {scanPixels} px, {diagnosticLootCount} {pixelNoun} px in {components.Count} components{lootDetail} — " +
                         $"{filteredComponents} filtered (shape/size; mob-marker rings={mobMarkerComponents}){pinkNote}, {textGlyphs.Count} text glyphs skipped, " +
                         $"{candidates.Count} loot candidates ({diagnosticCandidatePixelCount} candidate px), " +
                         $"{probesUsed} probes, no item collected; result={sweepResult}{KillElapsed()}.");
                    if (!pinkOnly && candidates.Count > 0)
                    {
                        _log($"[Loot] {regionName}: candidates {DescribeTypedLootCandidates(typedCandidates)}; " +
                             $"probe attempts {DescribeProbeAttempts(probePlanner, candidates.Count)}; " +
                         $"previously examined={diagnosticPreviouslyProbedSkipped}px; remaining candidates={probePlanner.CandidatesWithRemainingProbes}.");
                    }
                }
                else
                {
                    _log($"[Loot] {regionName}: scanned {scanPixels} px, no {pixelNoun} pixels.");
                }
                string sweepOutcome = sweepResult == LootScanPassResult.NoItem ? "no-item" : "probe-sequence-incomplete";
                return FinishRegion(sweepResult, sweepOutcome);
            }
            catch (Exception ex)
            {
                _log($"PixelScan error: {ex.Message}");
                return FinishRegion(LootScanPassResult.CaptureFailed, "scan-error");
            }
            finally
            {
                if (scanResultForLog.HasValue)
                {
                    short cameraDistance = _memoryService.TryGetCameraDistance(out short actualDistance)
                        ? actualDistance
                        : (short)-1;
                    _log($"[Loot] {regionName} mode={scanMode} cameraDistance={cameraDistance} " +
                         $"aquamarinePixels={diagnosticAquamarineCount} pinkPixels={diagnosticPinkCount} " +
                         $"aquamarineCandidates={diagnosticAquamarineCandidateCount} pinkCandidates={diagnosticPinkCandidateCount} " +
                         $"aquamarineProbes={diagnosticAquamarineProbes} pinkProbes={diagnosticPinkProbes} " +
                         $"completed status={scanResultForLog.Value}.");
                }

                if (pinkOnly && ScreenshotService.LootScanCaptureEnabled &&
                    pinkAnalysis != null && diagnosticGeometry.HasValue)
                {
                    LogPinkFrameDiagnostics(
                        scanStartedUtc, scanReason, diagnosticGeometry.Value,
                        diagnosticPixelFormat, diagnosticStride, diagnosticScanRegion,
                        pinkAnalysis, actualCursorProbes, diagnosticOutcome);
                }

                // Keep probe progress ONLY for a bounded Incomplete pass. Every other
                // outcome either finished the candidate sweep, collected an item (the
                // screen changes) or lost a trustworthy frame.
                if (diagnosticOutcome != "probe-budget-exhausted")
                    ClearLootProbeProgress();

                // Write exactly one annotated image for this actual loot-scan pass.
                if (diagnosticFrame != null && !IsAutomaticLootSuppressed)
                {
                    ScreenshotService.SaveLootScanFrame(
                        diagnosticFrame, regionName, diagnosticOutcome, _log,
                        diagnosticLootCount, diagnosticScanRegion,
                        diagnosticProbeHits, pixelNoun,
                        detectedPixels: diagnosticDetectedLootPixels,
                        candidatePixels: diagnosticCandidatePixels,
                        candidateBounds: diagnosticCandidateBounds,
                        confirmedProbe: diagnosticSuccessProbe,
                        aquamarineCount: diagnosticAquamarineCount,
                        candidatePixelCount: diagnosticCandidatePixelCount);
                }
            }
        }

        internal void PollNearbyPlayerPresence()
        {
            long now = _tickCountMs();
            if (now < _nextNearbyPlayerCheckMs || _automaticLootDisabled ||
                _diagnosticScanActive != 0 || !IsOtherPlayerDetectionAllowed || _memoryService.GetIsInCity())
                return;

            _nextNearbyPlayerCheckMs = now + BotConstants.CombatSafety.PlayerScanIntervalMs;
            using Bitmap? frame = CaptureNearbyPlayerFrame(out Point referenceClientOrigin);
            if (frame != null)
                ObserveOtherPlayerFrame(frame, referenceClientOrigin);
        }

        internal virtual Bitmap? CaptureNearbyPlayerFrame(out Point referenceClientOrigin)
        {
            // A recheck during pickup must not replace the frame or geometry that
            // authorized the original cursor position.
            Bitmap? frame = null;
            StableLootCaptureResult result = LootCaptureGeometry.CaptureStableFrame(
                ReadClientGeometry,
                GetForegroundWindow,
                geometry =>
                {
                    var replacement = new Bitmap(geometry.ClientSize.Width, geometry.ClientSize.Height, PixelFormat.Format32bppArgb);
                    frame?.Dispose();
                    frame = replacement;
                    using Graphics graphics = Graphics.FromImage(frame);
                    graphics.CopyFromScreen(geometry.ClientScreenOrigin.X, geometry.ClientScreenOrigin.Y,
                        0, 0, geometry.ClientSize);
                });
            referenceClientOrigin = result.Succeeded ? result.Geometry.ReferenceClientOrigin : Point.Empty;
            if (result.Succeeded)
                return frame;

            frame?.Dispose();
            return null;
        }

        private void ScanForOtherPlayerPixels()
        {
            if (_bitmap != null)
                ObserveOtherPlayerFrame(_bitmap, new Point(_referenceClientOriginX, _referenceClientOriginY));
            else
                ResetPlayerMarkerConfirmation();
        }

        private void ObserveOtherPlayerFrame(Bitmap frame, Point referenceClientOrigin)
        {
            if (!IsOtherPlayerDetectionAllowed || _memoryService.GetIsInCity() ||
                (_diagnosticScanActive != 0 && !PlayerMarkerScanEnabled))
            {
                ResetPlayerMarkerConfirmation();
                return;
            }

            try
            {
                Rectangle characterExclusionArea = PlayerMarkerPixelDetector.GetLootCharacterExclusionArea(
                    frame.Width, frame.Height, referenceClientOrigin.X, referenceClientOrigin.Y);
                var markers = _playerMarkerPixelDetector.FindOtherPlayerMarkers(frame, characterExclusionArea);
                // Combat also recognizes class emblems. Use those detections for the
                // loot pause while keeping the existing stop confirmation criteria.
                if (_diagnosticScanActive == 0 && (markers.First != null ||
                    _playerMarkerPixelDetector.FindCombatOtherPlayerMarkers(frame).First != null))
                    RefreshNearbyPlayerLootPause();
                _nextNearbyPlayerCheckMs = _tickCountMs() + BotConstants.CombatSafety.PlayerScanIntervalMs;

                // Intermediate frames refresh the loot pause. The existing stop policy
                // still uses its own scheduled confirmation frames.
                if (!PlayerMarkerScanEnabled || _playerMarkerConfirmationPending)
                    return;

                if (markers.First is not { } first)
                {
                    _otherPlayerMarkerWasVisible = false;
                    _ignoredPlayerMarkerFaction = string.Empty;
                    return;
                }

                if (markers.FirstNotIgnored(IsIgnoredOtherPlayerMarker) is not { } candidate)
                {
                    // A faction the host asked to ignore never enters the confirmation
                    // pipeline: no stop, no repeated diagnostic screenshots. The ignore is
                    // logged once per faction while the marker stays on screen.
                    ResetPlayerMarkerConfirmation();
                    if (!string.Equals(_ignoredPlayerMarkerFaction, first.Faction, StringComparison.Ordinal))
                    {
                        _ignoredPlayerMarkerFaction = first.Faction;
                        _log($"[PlayerPixels] {DescribePlayerMarkerCandidate(first)} belongs to an ignored " +
                             "faction; no stop/return-to-city response.");
                    }

                    return;
                }

                _ignoredPlayerMarkerFaction = string.Empty;
                if (_otherPlayerMarkerWasVisible)
                    return;

                _otherPlayerMarkerWasVisible = true;
                _playerMarkerConfirmationPending = true;
                _playerMarkerChecksConfirmed = 1;
                _playerMarkerCandidateDetectedAt = DateTime.UtcNow;
                _log($"[PlayerPixels] Candidate marker detected: {DescribePlayerMarkerCandidate(candidate)}; " +
                     $"character-exclusion={FormatRectangle(characterExclusionArea)}; " +
                     $"HUD exclusions={FormatRectangles(PlayerMarkerPixelDetector.GetHudExclusionAreas(frame.Width, frame.Height))}. " +
                     $"Check 1/{OtherPlayerMarkerRequiredChecks}; will recheck in {BotConstants.Delays.OtherPlayerMarkerConfirmMs} ms.");
            }
            catch (Exception ex)
            {
                ResetPlayerMarkerConfirmation();
                _log($"[PlayerPixels] Marker scan failed: {ex.Message}");
            }
        }

        private bool ConfirmPlayerMarkerIfDue()
        {
            if (!PlayerMarkerScanEnabled || !_playerMarkerConfirmationPending)
                return false;

            if (!IsOtherPlayerDetectionAllowed)
            {
                // A pending result from a previous combat waypoint must not survive a switch
                // to OnlyMove; discard it before any capture or marker recognition.
                ResetPlayerMarkerConfirmation();
                return false;
            }

            int delayMs = _playerMarkerChecksConfirmed == 1
                ? BotConstants.Delays.OtherPlayerMarkerConfirmMs
                : BotConstants.Delays.OtherPlayerMarkerFinalConfirmMs;
            if ((DateTime.UtcNow - _playerMarkerCandidateDetectedAt).TotalMilliseconds < delayMs)
                return false;

            try
            {
                if (!CaptureScreen() || _bitmap == null || _clientWidth <= 0 || _clientHeight <= 0)
                {
                    ResetPlayerMarkerConfirmation();
                    _log("[PlayerPixels] Confirmation capture failed; ignoring the candidate.");
                    return false;
                }

                if (_memoryService.GetIsInCity())
                {
                    ResetPlayerMarkerConfirmation();
                    return false;
                }

                Rectangle characterExclusionArea = PlayerMarkerPixelDetector.GetLootCharacterExclusionArea(
                    _bitmap.Width, _bitmap.Height,
                    _referenceClientOriginX, _referenceClientOriginY);
                var markers = _playerMarkerPixelDetector.FindOtherPlayerMarkers(_bitmap, characterExclusionArea);
                if (markers.First is not { } first)
                {
                    _log($"[PlayerPixels] Candidate disappeared during check " +
                         $"{_playerMarkerChecksConfirmed + 1}/{OtherPlayerMarkerRequiredChecks}; continuing normally.");
                    ResetPlayerMarkerConfirmation();
                    return false;
                }

                RefreshNearbyPlayerLootPause();
                if (markers.FirstNotIgnored(IsIgnoredOtherPlayerMarker) is not { } confirmedCandidate)
                {
                    _log($"[PlayerPixels] {DescribePlayerMarkerCandidate(first)} belongs to an " +
                         "ignored faction; confirmation cancelled without a stop/return-to-city response.");
                    ResetPlayerMarkerConfirmation();
                    return false;
                }

                _otherPlayerMarkerWasVisible = true;
                _playerMarkerChecksConfirmed++;
                if (_playerMarkerChecksConfirmed < OtherPlayerMarkerRequiredChecks)
                {
                    _playerMarkerCandidateDetectedAt = DateTime.UtcNow;
                    _log($"[PlayerPixels] Other-player marker confirmed " +
                         $"({_playerMarkerChecksConfirmed}/{OtherPlayerMarkerRequiredChecks}): " +
                         $"{DescribePlayerMarkerCandidate(confirmedCandidate)}; " +
                         $"character-exclusion={FormatRectangle(characterExclusionArea)}. " +
                         $"Will perform the final check in {BotConstants.Delays.OtherPlayerMarkerFinalConfirmMs} ms.");
                    return false;
                }

                _playerMarkerConfirmationPending = false;
                _playerMarkerCandidateDetectedAt = DateTime.MinValue;
                if (!IsOtherPlayerDetectionAllowed)
                {
                    // The movement mode switched to OnlyMove while the confirmation pipeline
                    // was pending. This delayed result must not interrupt the navigation.
                    ResetPlayerMarkerConfirmation();
                    _log("[PlayerPixels] Confirmed marker discarded — detection is disabled for the " +
                         "active movement mode (OnlyMove).");
                    return false;
                }

                _log($"[PlayerPixels] Other-player marker confirmed on all " +
                     $"{OtherPlayerMarkerRequiredChecks} consecutive checks: " +
                     $"{DescribePlayerMarkerCandidate(confirmedCandidate)}; " +
                     $"character-exclusion={FormatRectangle(characterExclusionArea)}.");
                ScreenshotService.SavePlayerMarkerScreenshot(
                    _bitmap,
                    confirmedCandidate,
                    characterExclusionArea,
                    PlayerMarkerPixelDetector.GetHudExclusionAreas(_bitmap.Width, _bitmap.Height),
                    _log);
                if (ShouldStopOnOtherPlayerMarker?.Invoke() ?? true)
                {
                    OtherPlayerMarkerDetected?.Invoke();
                }
                else
                {
                    _log("[PlayerPixels] Stop/return-to-city behavior is disabled; screenshot saved and continuing normally.");
                }
                return true;
            }
            catch (Exception ex)
            {
                ResetPlayerMarkerConfirmation();
                _log($"[PlayerPixels] Confirmation scan failed: {ex.Message}");
                return false;
            }
        }

        private static string DescribePlayerMarkerCandidate(PlayerMarkerCandidate candidate)
        {
            return $"{candidate.Faction} bounds={FormatRectangle(candidate.Bounds)} " +
                   $"pixels={candidate.PixelCount} fill={candidate.FillRatio:P0} " +
                   $"aspect={candidate.AspectRatio:F2} " +
                   $"center=({candidate.Center.X:F1},{candidate.Center.Y:F1})";
        }

        private static string FormatRectangle(Rectangle rectangle)
            => $"({rectangle.X},{rectangle.Y},{rectangle.Width}x{rectangle.Height})";

        private static string BuildPinkFrameDiagnosticMetadata(
            DateTime timestampUtc,
            string scanReason,
            LootClientGeometry geometry,
            PixelFormat pixelFormat,
            int stride,
            Rectangle scannedRectangle,
            PinkFrameAnalysisResult analysis,
            int finalCursorProbes,
            string scanOutcome = "probes-pending")
        {
            string probes = finalCursorProbes < 0 ? "not-yet-run" : finalCursorProbes.ToString();
            return $"timestampUtc={timestampUtc:O}; reason={scanReason}; frameCaptureStatus=Success; " +
                   $"hwnd=0x{geometry.WindowHandle.ToInt64():X}; window={FormatRectangle(geometry.WindowRectangle)}; " +
                   $"clientOrigin=({geometry.ClientScreenOrigin.X},{geometry.ClientScreenOrigin.Y}); " +
                   $"client={geometry.ClientSize.Width}x{geometry.ClientSize.Height}; " +
                   $"bitmap={analysis.Width}x{analysis.Height}; pixelFormat={pixelFormat}; stride={stride}; " +
                   $"scannedRect={FormatRectangle(scannedRectangle)}; pixelsExamined={analysis.TotalPixelsExamined}; " +
                   $"rawPink={analysis.RawPinkPixels}; markerRejected={analysis.MarkerPixelsRejected}; " +
                   $"maskPixels={analysis.PinkPixels}; components={analysis.Components}; " +
                   $"candidates={analysis.LootCandidates}; rejectedBySizeOrShape={analysis.SizeOrShapeRejectedComponents}; " +
                   $"markerRingComponents={analysis.MobMarkerRings}; plannedProbes={analysis.FinalProbeCount}; " +
                   $"actualProbes={probes}; scanOutcome={scanOutcome}";
        }

        private void LogPinkCaptureFailureDiagnostics(
            DateTime timestampUtc,
            string scanReason,
            StableLootCaptureResult capture)
        {
            LootClientGeometry geometry = capture.Geometry;
            string captureStatus = capture.Succeeded
                ? "UnusableBitmapAfterCapture"
                : $"Failed:{capture.Status}";
            _log($"[LootPinkDiagnostic] timestampUtc={timestampUtc:O}; reason={scanReason}; " +
                 $"frameCaptureStatus={captureStatus}; hwnd=0x{geometry.WindowHandle.ToInt64():X}; " +
                 $"window={FormatRectangle(geometry.WindowRectangle)}; " +
                 $"clientOrigin=({geometry.ClientScreenOrigin.X},{geometry.ClientScreenOrigin.Y}); " +
                 $"client={geometry.ClientSize.Width}x{geometry.ClientSize.Height}; " +
                 $"pixelFormat={(_bitmap?.PixelFormat.ToString() ?? "Undefined")}; stride=0; scannedRect=none; " +
                 $"pixelsExamined=0; rawPink=0; markerRejected=0; maskPixels=0; components=0; " +
                 $"candidates=0; rejectedBySizeOrShape=0; plannedProbes=0; actualProbes=0; " +
                 $"scanOutcome=capture-failed; error={capture.Error}");
        }

        private void LogPinkFrameDiagnostics(
            DateTime timestampUtc,
            string scanReason,
            LootClientGeometry geometry,
            PixelFormat pixelFormat,
            int stride,
            Rectangle scannedRectangle,
            PinkFrameAnalysisResult analysis,
            int finalCursorProbes,
            string scanOutcome)
        {
            _log("[LootPinkDiagnostic] " + BuildPinkFrameDiagnosticMetadata(
                timestampUtc, scanReason, geometry, pixelFormat, stride,
                scannedRectangle, analysis, finalCursorProbes, scanOutcome));
            for (int i = 0; i < analysis.CandidateDetails.Count; i++)
            {
                PinkComponentSummary component = analysis.CandidateDetails[i];
                _log($"[LootPinkDiagnostic] component[{i}] bounds={FormatRectangle(component.Bounds)} " +
                     $"pixels={component.PixelCount} fill={component.FillRatio:F3} candidate={component.IsLootCandidate} " +
                     $"probePoints={component.ProbePoints.Count}");
            }
        }

        private static string FormatRectangles(Rectangle[] rectangles)
            => string.Join(";", Array.ConvertAll(rectangles, FormatRectangle));

        private void ResetPlayerMarkerConfirmation()
        {
            _otherPlayerMarkerWasVisible = false;
            _playerMarkerConfirmationPending = false;
            _playerMarkerChecksConfirmed = 0;
            _playerMarkerCandidateDetectedAt = DateTime.MinValue;
        }

        private void CancelAllLootWork(string reason, bool deferMandatoryRequest = false)
        {
            bool hadWork;
            lock (_cameraCursorOwnershipGate)
            {
                MandatoryLootRequest? mandatoryRequest = _activeMandatoryLootRequest;
                hadWork = _pinkScanRequested || _pinkScanOwnsCameraCursor ||
                          _lootState != LootMachineState.Idle || IsLootingActive ||
                          (mandatoryRequest != null && IsMandatoryRequestActiveLocked(mandatoryRequest));

                if (mandatoryRequest != null && IsMandatoryRequestActiveLocked(mandatoryRequest))
                {
                    if (deferMandatoryRequest)
                    {
                        mandatoryRequest.State = LootRequestState.Deferred;
                        mandatoryRequest.NeedsFreshCycle = true;
                        mandatoryRequest.Detail = reason ?? "loot temporarily cancelled";
                        mandatoryRequest.UpdatedAtUtc = DateTime.UtcNow;
                    }
                    else
                    {
                        mandatoryRequest.State = LootRequestState.Cancelled;
                        mandatoryRequest.Detail = reason ?? "loot cancelled";
                        mandatoryRequest.UpdatedAtUtc = DateTime.UtcNow;
                        if (_activeTravelCandidate?.RequestId == mandatoryRequest.Id)
                            _activeTravelCandidate = null;
                        if (_combatRecoveryMovementRequestId == mandatoryRequest.Id)
                            _combatRecoveryMovementRequestId = 0;
                        _activeMandatoryLootRequest = null;
                    }
                }

                _pinkScanRequested = false;
                _pinkScanRequestedAt = DateTime.MinValue;
                _pinkScanOwnsCameraCursor = false;
                _lootState = LootMachineState.Idle;
                _consecutiveEmptySpacePresses = 0;
                _consecutivePinkCaptureFailures = 0;
                _scanCompleteUntil = DateTime.MinValue;
                _lastKillAt = DateTime.MinValue;
                _wasMobSelectedPrev = false;
                _isCollecting = false;
                IsLootingActive = false;
                ReleaseLootScanCameraLocked($"all loot work cleared: {reason}");
            }
            // Log once per episode. A Deferred obligation keeps "hadWork" true every tick
            // (e.g. while the game window is not focused), which used to print this line on
            // every loot tick and flood the log.
            if (hadWork && ShouldLogLootWorkCleared(reason))
                _log($"[Loot] Pink/loot work cleared: {reason}.");
            else if (!hadWork)
                _lastLootWorkClearedReason = string.Empty;
        }

        private bool ShouldLogLootWorkCleared(string reason)
        {
            DateTime now = DateTime.UtcNow;
            string normalized = reason ?? string.Empty;
            if (string.Equals(_lastLootWorkClearedReason, normalized, StringComparison.Ordinal) &&
                (now - _lastLootWorkClearedAt).TotalMilliseconds < LootWorkClearedLogCooldownMs)
                return false;

            _lastLootWorkClearedReason = normalized;
            _lastLootWorkClearedAt = now;
            return true;
        }

        private void CancelPinkScanWork(string reason)
        {
            lock (_cameraCursorOwnershipGate)
            {
                _pinkScanRequested = false;
                _pinkScanRequestedAt = DateTime.MinValue;
                _pinkScanOwnsCameraCursor = false;
                ReleaseLootScanCameraLocked("post-kill pickup finished");
                if (_lootState == LootMachineState.PostKillSodSopLoot)
                    _lootState = LootMachineState.Idle;
                IsLootingActive = false;
                _consecutiveEmptySpacePresses = 0;
                _consecutivePinkCaptureFailures = 0;
                _lastKillAt = DateTime.MinValue;
            }
            _log($"[Loot] SOD/SOP work cancelled: {reason}.");
        }

        private void RestoreCameraDistance(short distance)
        {
            if (_memoryService.TrySetCameraDistance(distance))
                return;

            _memoryService.SetCameraDistance(distance);
            if (!_memoryService.TryGetCameraDistance(out short restored) || restored != distance)
                _log($"[LootCamera] Could not restore camera distance to {distance} after diagnostic scan.");
        }

        private void CompleteImmediatePinkScan(string outcome)
        {
            lock (_cameraCursorOwnershipGate)
            {
                _pinkScanOwnsCameraCursor = false;
                ReleaseLootScanCameraLocked("post-kill pickup finished");
                _lootState = LootMachineState.ScanComplete;
                _scanCompleteUntil = DateTime.UtcNow.AddMilliseconds(BotConstants.Delays.LootScanCompleteHoldMs);
                _consecutiveEmptySpacePresses = 0;
                _consecutivePinkCaptureFailures = 0;
                IsLootingActive = false;
            }
            _log(outcome);
        }

        /// <summary>
        /// Phase A of a region pass: collects the aquamarine normal-loot family or the
        /// hot-pink family for SOD/SOP. The bitmap is bulk-read row by row so positive
        /// and negative GDI+ strides map to the same logical top-down client coordinates
        /// as GetPixel.
        /// </summary>
        private PixelCollectionStats CollectScanTargetPoints(
            int xStart, int xEnd, int yStart, int yEnd,
            bool pinkOnly, List<Point> targetPoints,
            out PixelFormat sourcePixelFormat,
            out int sourceStride,
            List<Point>? pinkPoints = null,
            Rectangle? aquamarineBounds = null)
            => CollectBitmapTargetPoints(
                _bitmap, xStart, xEnd, yStart, yEnd,
                pinkOnly, targetPoints, ref _scanBuffer,
                out sourcePixelFormat, out sourceStride, pinkPoints, aquamarineBounds);

        internal static PixelCollectionStats CollectTargetPointsFromBitmap(
            Bitmap bitmap, bool pinkOnly, List<Point> targetPoints,
            List<Point>? pinkPoints = null, Rectangle? aquamarineBounds = null)
        {
            byte[] reusableBuffer = Array.Empty<byte>();
            return CollectBitmapTargetPoints(
                bitmap, 0, bitmap.Width, 0, bitmap.Height,
                pinkOnly, targetPoints, ref reusableBuffer, out _, out _,
                pinkPoints, aquamarineBounds);
        }

        private static PixelCollectionStats CollectBitmapTargetPoints(
            Bitmap bitmap,
            int xStart, int xEnd, int yStart, int yEnd,
            bool pinkOnly, List<Point> targetPoints,
            ref byte[] reusableBuffer,
            out PixelFormat sourcePixelFormat,
            out int sourceStride,
            List<Point>? pinkPoints = null,
            Rectangle? aquamarineBounds = null)
        {
            ArgumentNullException.ThrowIfNull(bitmap);
            ArgumentNullException.ThrowIfNull(targetPoints);
            sourcePixelFormat = bitmap.PixelFormat;
            sourceStride = 0;
            int initialCount = targetPoints.Count;
            int initialPinkCount = pinkPoints?.Count ?? 0;

            Bitmap? converted = null;
            Bitmap scanBitmap = bitmap;
            BitmapData? data = null;
            bool useReferenceReader = false;
            try
            {
                if (bitmap.PixelFormat != PixelFormat.Format32bppArgb)
                {
                    converted = new Bitmap(bitmap.Width, bitmap.Height, PixelFormat.Format32bppArgb);
                    using (Graphics graphics = Graphics.FromImage(converted))
                        graphics.DrawImageUnscaled(bitmap, 0, 0);
                    scanBitmap = converted;
                }

                data = scanBitmap.LockBits(
                    new Rectangle(0, 0, scanBitmap.Width, scanBitmap.Height),
                    ImageLockMode.ReadOnly,
                    PixelFormat.Format32bppArgb);
                sourceStride = data.Stride;
                int rowBytes = checked(scanBitmap.Width * 4);
                int normalizedBytes = checked(rowBytes * scanBitmap.Height);
                if (reusableBuffer.Length < normalizedBytes)
                    reusableBuffer = new byte[normalizedBytes];

                // Normalize logical bitmap rows to a positive, tightly packed stride.
                // Copying Scan0 as one positive-length block is incorrect for negative
                // stride and can reverse rows or read the wrong memory range.
                for (int y = 0; y < scanBitmap.Height; y++)
                {
                    IntPtr sourceRow = IntPtr.Add(data.Scan0, checked(y * data.Stride));
                    Marshal.Copy(sourceRow, reusableBuffer, y * rowBytes, rowBytes);
                }

                return CollectTargetPointsFromBuffer(
                    reusableBuffer, rowBytes, scanBitmap.Height,
                    xStart, xEnd, yStart, yEnd,
                    pinkOnly, targetPoints, pinkPoints, aquamarineBounds);
            }
            catch
            {
                targetPoints.RemoveRange(initialCount, targetPoints.Count - initialCount);
                if (pinkPoints != null)
                    pinkPoints.RemoveRange(initialPinkCount, pinkPoints.Count - initialPinkCount);
                useReferenceReader = true;
            }
            finally
            {
                if (data != null)
                {
                    try { scanBitmap.UnlockBits(data); }
                    catch { useReferenceReader = true; }
                }
                converted?.Dispose();
            }

            if (useReferenceReader)
            {
                sourceStride = 0;
                return CollectTargetPointsFromBitmapReference(
                    bitmap, xStart, xEnd, yStart, yEnd,
                    pinkOnly, targetPoints, pinkPoints, aquamarineBounds);
            }

            return default;
        }

        /// <summary>
        /// Direct GetPixel reference reader and production fallback. It uses the same
        /// production classifier as the bulk BGRA reader.
        /// </summary>
        internal static PixelCollectionStats CollectTargetPointsFromBitmapReference(
            Bitmap bitmap,
            int xStart, int xEnd, int yStart, int yEnd,
            bool pinkOnly, List<Point> targetPoints, List<Point>? pinkPoints = null,
            Rectangle? aquamarineBounds = null)
        {
            ArgumentNullException.ThrowIfNull(bitmap);
            ArgumentNullException.ThrowIfNull(targetPoints);
            int initialCount = targetPoints.Count;
            int examined = 0;
            int rawPink = 0;
            int markerRejected = 0;
            for (int x = xStart; x < xEnd; x++)
            {
                for (int y = yStart; y < yEnd; y++)
                {
                    examined++;
                    Color color = bitmap.GetPixel(x, y);
                    bool isTarget;
                    if (pinkOnly)
                    {
                        bool raw = IsSodSopPinkPixel(color);
                        if (raw) rawPink++;
                        isTarget = IsPinkLootMaskPixel(color);
                        if (raw && !isTarget) markerRejected++;
                    }
                    else
                    {
                        isTarget = IsAquamarineLootPixel(color) &&
                            (!aquamarineBounds.HasValue || aquamarineBounds.Value.Contains(x, y));
                        if (pinkPoints != null)
                        {
                            bool raw = IsSodSopPinkPixel(color);
                            if (raw) rawPink++;
                            bool pinkTarget = IsPinkLootMaskPixel(color);
                            if (raw && !pinkTarget) markerRejected++;
                            if (pinkTarget) pinkPoints.Add(new Point(x, y));
                        }
                    }

                    if (isTarget)
                        targetPoints.Add(new Point(x, y));
                }
            }

            return new PixelCollectionStats(examined, rawPink, markerRejected, targetPoints.Count - initialCount);
        }

        /// <summary>
        /// Testable core of Phase A: parses a raw 32bpp BGRA frame buffer and collects
        /// every target pixel. A negative stride means the supplied packed rows are
        /// bottom-up; production normalizes BitmapData rows before calling this helper.
        /// </summary>
        internal static PixelCollectionStats CollectTargetPointsFromBuffer(
            byte[] buffer, int stride, int bitmapHeight,
            int xStart, int xEnd, int yStart, int yEnd,
            bool pinkOnly, List<Point> targetPoints, List<Point>? pinkPoints = null,
            Rectangle? aquamarineBounds = null)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            ArgumentNullException.ThrowIfNull(targetPoints);
            long absStrideLong = Math.Abs((long)stride);
            if (stride == 0 || bitmapHeight <= 0 || xStart < 0 || xEnd < xStart ||
                yStart < 0 || yEnd < yStart || yEnd > bitmapHeight ||
                (long)xEnd * 4 > absStrideLong ||
                absStrideLong * bitmapHeight > buffer.Length)
                throw new ArgumentOutOfRangeException(nameof(stride), "Invalid BGRA buffer geometry.");

            int absStride = checked((int)absStrideLong);
            bool bottomUp = stride < 0;
            int initialCount = targetPoints.Count;
            int examined = 0;
            int rawPink = 0;
            int markerRejected = 0;
            for (int x = xStart; x < xEnd; x++)
            {
                for (int y = yStart; y < yEnd; y++)
                {
                    int row = bottomUp ? bitmapHeight - 1 - y : y;
                    long offsetLong = (long)row * absStride + (long)x * 4;
                    if (offsetLong < 0 || offsetLong + 3 >= buffer.Length)
                        throw new ArgumentOutOfRangeException(nameof(buffer), "A requested pixel falls outside the BGRA buffer.");
                    int offset = (int)offsetLong;
                    int b = buffer[offset];
                    int g = buffer[offset + 1];
                    int r = buffer[offset + 2];
                    examined++;

                    bool isTarget;
                    if (pinkOnly)
                    {
                        bool raw = IsSodSopPinkPixel(r, g, b);
                        if (raw) rawPink++;
                        isTarget = IsPinkLootMaskPixel(r, g, b);
                        if (raw && !isTarget) markerRejected++;
                    }
                    else
                    {
                        isTarget = IsAquamarineLootPixel(r, g, b) &&
                            (!aquamarineBounds.HasValue || aquamarineBounds.Value.Contains(x, y));
                        if (pinkPoints != null)
                        {
                            bool raw = IsSodSopPinkPixel(r, g, b);
                            if (raw) rawPink++;
                            bool pinkTarget = IsPinkLootMaskPixel(r, g, b);
                            if (raw && !pinkTarget) markerRejected++;
                            if (pinkTarget) pinkPoints.Add(new Point(x, y));
                        }
                    }

                    if (isTarget)
                        targetPoints.Add(new Point(x, y));
                }
            }

            return new PixelCollectionStats(examined, rawPink, markerRejected, targetPoints.Count - initialCount);
        }

        // ════════════════════════════════════════════════════════════════
        //  NORMAL-LOOT SHAPE FILTER (aquamarine ground-drop detection)
        //  The selected G9 drop is a large, concentrated aquamarine square.
        //  The mouseover check remains authoritative for pickup.
        // ════════════════════════════════════════════════════════════════

        private const int NormalLootMinCandidateWidth = 10;
        private const int NormalLootMinCandidateHeight = 10;
        private const int NormalLootMinCandidatePixels = 30;
        private const float NormalLootMinFillRatio = 0.20f;

        /// <summary>Tiny pink blobs (1–4 px) keep the old ±1 diagonal hover search around each pixel.</summary>
        private const int TinyProbeWithDiagonalsArea = 4;

        /// <summary>Hard cap on mouseover probes per region pass — replaces the old raw-pixel-count abort.</summary>
        private const int MaxLootProbesPerRegion = 400;

        /// <summary>
        /// Stage A spatial-coverage of a loot component: the component's larger dimension
        /// is split into at most this many cells along each axis, so coverage grows with
        /// the component (up to 64 cells) instead of being a fixed sample count. Larger
        /// components use coarser cells; tiny components use at least two-pixel cells.
        /// </summary>
        private const int LootProbeCellsPerAxis = 8;
        private const int LootProbeCellMinPx = 2;

        /// <summary>Text-cluster detection: a horizontal run of at least this many glyph-like blobs is a mob name.</summary>
        private const int TextClusterMinGlyphs = 5;
        private const int TextClusterMaxGlyphArea = 40;
        private const int TextClusterMaxGlyphWidth = 14;
        private const int TextClusterMaxGlyphHeight = 16;
        private const int TextClusterMaxGapPx = 4;
        private const int TextClusterMaxBaselineDriftPx = 5;

        /// <summary>A connected group of loot-color pixels found during a region scan.</summary>
        internal sealed class LootComponent
        {
            public readonly List<Point> Points = new List<Point>();
            public int XMin = int.MaxValue, YMin = int.MaxValue;
            public int XMax = int.MinValue, YMax = int.MinValue;

            public int Area => Points.Count;
            public int Width => XMax - XMin + 1;
            public int Height => YMax - YMin + 1;

            public void Add(int x, int y)
            {
                Points.Add(new Point(x, y));
                if (x < XMin) XMin = x;
                if (x > XMax) XMax = x;
                if (y < YMin) YMin = y;
                if (y > YMax) YMax = y;
            }
        }

        /// <summary>Groups loot pixels into 8-connected components.</summary>
        private static List<LootComponent> LabelLootComponents(List<Point> points)
        {
            var present = new HashSet<(int X, int Y)>(points.Count);
            foreach (Point p in points)
                present.Add((p.X, p.Y));

            var visited = new HashSet<(int X, int Y)>(points.Count);
            var components = new List<LootComponent>();

            foreach (Point start in points)
            {
                var startKey = (start.X, start.Y);
                if (!visited.Add(startKey))
                    continue;

                var component = new LootComponent();
                var queue = new Queue<(int X, int Y)>();
                queue.Enqueue(startKey);

                while (queue.Count > 0)
                {
                    var (x, y) = queue.Dequeue();
                    component.Add(x, y);

                    for (int dy = -1; dy <= 1; dy++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dy == 0)
                                continue;

                            var neighbor = (x + dx, y + dy);
                            if (present.Contains(neighbor) && visited.Add(neighbor))
                                queue.Enqueue(neighbor);
                        }
                    }
                }

                components.Add(component);
            }

            return components;
        }

        /// <summary>
        /// True when an aquamarine component is a large, concentrated potential ground
        /// drop. There is no upper-size cap, so distance/zoom does not make a real drop
        /// disappear. This only selects probe locations: TryCollectAt still requires
        /// the normal lootable mouseover before the unchanged collection action.
        /// </summary>
        internal static bool IsNormalLootCandidate(LootComponent component)
        {
            if (component.Width < NormalLootMinCandidateWidth ||
                component.Height < NormalLootMinCandidateHeight ||
                component.Area < NormalLootMinCandidatePixels)
                return false;

            float fillRatio = component.Area /
                (float)Math.Max(component.Width * component.Height, 1);
            return fillRatio >= NormalLootMinFillRatio;
        }

        /// <summary>
        /// True when a pink component could be a SOD/SOP ground drop. The pixel test
        /// classifies the whole hot-pink color family, so unrelated pink-ish terrain
        /// or effect pixels can also pass it; those still never get collected because
        /// every probe is confirmed against the game memory in TryCollectAt. There is
        /// NO upper size limit: the 0.6x0.6 world square can render far larger than a
        /// few pixels depending on camera distance, and an area/dimension cap would
        /// filter the real drop out. Only the minimum loot-square size is enforced
        /// (<c>BotConstants.Loot.PinkMinCandidate*</c>, 10x10 px) — smaller specks
        /// are skipped (treated as not-loot) so the probe budget is not burned on
        /// noise.
        /// </summary>
        internal static bool IsPinkLootCandidate(LootComponent component)
        {
            return component.Width >= BotConstants.Loot.PinkMinCandidateWidth &&
                   component.Height >= BotConstants.Loot.PinkMinCandidateHeight;
        }

        /// <summary>
        /// Identifies only sparse, approximately circular or perspective-squashed magenta
        /// ring components with the configured artificial mob-marker scale. Solid SOD/SOP
        /// squares keep their existing candidate behavior. This guards the pink scan's retry
        /// state from remaining armed on living mobs whose magenta marker cannot pass the
        /// exact item mouseover check.
        /// </summary>
        internal static bool IsMobMarkerRingComponent(LootComponent component, Bitmap bitmap)
        {
            float expectedRadius = Math.Max(6f,
                BotConstants.MobGrouping.ExpectedMarkerRadiusPx * bitmap.Height /
                BotConstants.MobGrouping.ReferenceClientHeightPx);
            int minDimension = Math.Min(component.Width, component.Height);
            int maxDimension = Math.Max(component.Width, component.Height);
            if (minDimension < BotConstants.Loot.PinkMinCandidateWidth ||
                maxDimension > expectedRadius * 8f)
                return false;

            float aspectRatio = maxDimension / (float)Math.Max(minDimension, 1);
            if (aspectRatio > 3.5f)
                return false;

            float fillRatio = component.Area / (float)Math.Max(component.Width * component.Height, 1);
            return fillRatio <= 0.38f;
        }

        /// <summary>
        /// Finds glyph-like components arranged in horizontal runs (mob-name text) and
        /// returns them so they are excluded from probing. Loot sparkles are few and
        /// never arranged in long tight rows, so they survive this filter.
        /// </summary>
        private static HashSet<LootComponent> FindTextGlyphs(List<LootComponent> candidates)
        {
            var glyphs = new List<LootComponent>();
            foreach (LootComponent c in candidates)
            {
                if (c.Area <= TextClusterMaxGlyphArea &&
                    c.Width <= TextClusterMaxGlyphWidth &&
                    c.Height <= TextClusterMaxGlyphHeight)
                    glyphs.Add(c);
            }
            glyphs.Sort((a, b) => a.XMin != b.XMin ? a.XMin.CompareTo(b.XMin) : a.YMin.CompareTo(b.YMin));

            var textGlyphs = new HashSet<LootComponent>();
            var run = new List<LootComponent>();

            void FlushRun()
            {
                if (run.Count >= TextClusterMinGlyphs)
                {
                    foreach (LootComponent glyph in run)
                        textGlyphs.Add(glyph);
                }
                run.Clear();
            }

            foreach (LootComponent glyph in glyphs)
            {
                if (run.Count > 0)
                {
                    LootComponent prev = run[run.Count - 1];
                    int gap = glyph.XMin - prev.XMax - 1;
                    double prevCenterY = (prev.YMin + prev.YMax) / 2.0;
                    double centerY = (glyph.YMin + glyph.YMax) / 2.0;

                    if (gap > TextClusterMaxGapPx || Math.Abs(centerY - prevCenterY) > TextClusterMaxBaselineDriftPx)
                        FlushRun();
                }
                run.Add(glyph);
            }
            FlushRun();

            return textGlyphs;
        }

        /// <summary>
        /// Deterministic two-stage mouseover plan for one accepted normal-loot component.
        /// Stage A (<see cref="Coverage"/>) probes one actual aquamarine pixel per occupied
        /// spatial cell, ranked by cell density and then by distance from the component
        /// centroid, so concentrated/interior regions are tested first and the whole
        /// component shape is covered before neighbours are repeated. Stage B
        /// (<see cref="Exhaustive"/>) contains every remaining aquamarine pixel of the same
        /// component, ordered centre-out, so an unsuccessful coverage sweep can still
        /// exhaust the candidate. Every point belongs to the component's detected loot
        /// mask — normal-loot probing never moves the cursor onto non-loot pixels.
        /// </summary>
        internal sealed class LootProbePlan
        {
            public LootProbePlan(
                IReadOnlyList<Point> coverage,
                IReadOnlyList<Point> exhaustive,
                int cellSizePx,
                int occupiedCells)
            {
                Coverage = coverage;
                Exhaustive = exhaustive;
                CellSizePx = cellSizePx;
                OccupiedCells = occupiedCells;

                var all = new List<Point>(coverage.Count + exhaustive.Count);
                all.AddRange(coverage);
                all.AddRange(exhaustive);
                Points = all;
            }

            /// <summary>Stage A: spatially distributed representatives (one per occupied cell).</summary>
            public IReadOnlyList<Point> Coverage { get; }

            /// <summary>Stage B: every remaining component pixel, ordered centre-out.</summary>
            public IReadOnlyList<Point> Exhaustive { get; }

            /// <summary>Coverage followed by exhaustive fallback, with no duplicate coordinates.</summary>
            public IReadOnlyList<Point> Points { get; }

            public int CellSizePx { get; }
            public int OccupiedCells { get; }
        }

        private static int CompareRowMajor(Point a, Point b)
            => a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.X.CompareTo(b.X);

        /// <summary>
        /// Builds the deterministic two-stage probe plan for one loot component. The
        /// plan is based only on the component's own detected pixels, so it is pure and
        /// testable without a live game window.
        /// </summary>
        internal static LootProbePlan BuildLootProbePlan(LootComponent component)
        {
            ArgumentNullException.ThrowIfNull(component);

            var pixels = new List<Point>(component.Points);
            pixels.Sort(CompareRowMajor);
            if (pixels.Count == 0)
            {
                return new LootProbePlan(
                    Array.Empty<Point>(), Array.Empty<Point>(),
                    LootProbeCellMinPx, 0);
            }

            int cellSize = Math.Max(
                LootProbeCellMinPx,
                (int)Math.Ceiling(Math.Max(component.Width, component.Height) / (double)LootProbeCellsPerAxis));

            var occupiedCells = new Dictionary<(int CellX, int CellY), List<Point>>();
            foreach (Point pixel in pixels)
            {
                var cellKey = (
                    (pixel.X - component.XMin) / cellSize,
                    (pixel.Y - component.YMin) / cellSize);
                if (!occupiedCells.TryGetValue(cellKey, out List<Point>? cellPixels))
                {
                    cellPixels = new List<Point>();
                    occupiedCells.Add(cellKey, cellPixels);
                }
                cellPixels.Add(pixel);
            }

            double centroidX = 0;
            double centroidY = 0;
            foreach (Point pixel in pixels)
            {
                centroidX += pixel.X;
                centroidY += pixel.Y;
            }
            centroidX /= pixels.Count;
            centroidY /= pixels.Count;

            // Prefer dense/interior cells first; ties fall back to distance from the
            // component centre and finally to a deterministic row-major cell order.
            var rankedCells = new List<KeyValuePair<(int CellX, int CellY), List<Point>>>(occupiedCells);
            rankedCells.Sort((left, right) =>
            {
                int density = right.Value.Count.CompareTo(left.Value.Count);
                if (density != 0)
                    return density;

                double leftDx = component.XMin + left.Key.CellX * cellSize + cellSize / 2.0 - centroidX;
                double leftDy = component.YMin + left.Key.CellY * cellSize + cellSize / 2.0 - centroidY;
                double rightDx = component.XMin + right.Key.CellX * cellSize + cellSize / 2.0 - centroidX;
                double rightDy = component.YMin + right.Key.CellY * cellSize + cellSize / 2.0 - centroidY;
                int distance = (leftDx * leftDx + leftDy * leftDy)
                    .CompareTo(rightDx * rightDx + rightDy * rightDy);
                if (distance != 0)
                    return distance;

                int cellY = left.Key.CellY.CompareTo(right.Key.CellY);
                return cellY != 0 ? cellY : left.Key.CellX.CompareTo(right.Key.CellX);
            });

            var coverage = new List<Point>(rankedCells.Count);
            var coverageSet = new HashSet<Point>();
            foreach (var cell in rankedCells)
            {
                Point representative = SelectCellRepresentative(cell.Value);
                if (coverageSet.Add(representative))
                    coverage.Add(representative);
            }

            // Every aquamarine pixel that was not used by Stage A remains eligible. Centre-out
            // ordering keeps the fallback visually similar to the coverage pass instead of
            // re-scanning one row from left to right.
            var exhaustive = new List<Point>(pixels.Count - coverage.Count);
            foreach (Point pixel in pixels)
            {
                if (coverageSet.Contains(pixel))
                    continue;
                exhaustive.Add(pixel);
            }
            exhaustive.Sort((left, right) =>
            {
                long leftDx = left.X - (long)centroidX;
                long leftDy = left.Y - (long)centroidY;
                long rightDx = right.X - (long)centroidX;
                long rightDy = right.Y - (long)centroidY;
                int distance = (leftDx * leftDx + leftDy * leftDy)
                    .CompareTo(rightDx * rightDx + rightDy * rightDy);
                return distance != 0 ? distance : CompareRowMajor(left, right);
            });

            return new LootProbePlan(coverage, exhaustive, cellSize, occupiedCells.Count);
        }

        /// <summary>Picks an actual detected-aquamarine pixel closest to the cell's own loot centroid.</summary>
        private static Point SelectCellRepresentative(List<Point> cellPixels)
        {
            if (cellPixels.Count == 1)
                return cellPixels[0];

            double centroidX = 0;
            double centroidY = 0;
            foreach (Point pixel in cellPixels)
            {
                centroidX += pixel.X;
                centroidY += pixel.Y;
            }
            centroidX /= cellPixels.Count;
            centroidY /= cellPixels.Count;

            Point best = cellPixels[0];
            double bestDistance = double.MaxValue;
            foreach (Point pixel in cellPixels)
            {
                double dx = pixel.X - centroidX;
                double dy = pixel.Y - centroidY;
                double distance = dx * dx + dy * dy;
                if (distance < bestDistance ||
                    (distance == bestDistance && CompareRowMajor(pixel, best) < 0))
                {
                    best = pixel;
                    bestDistance = distance;
                }
            }
            return best;
        }

        /// <summary>
        /// Bounded, deterministic probe sweep over the accepted candidates. Normal
        /// loot exhausts each candidate in the supplied nearest-first order. Pink SOD/SOP
        /// precedes all normal candidates and probes every pixel.
        /// Already-examined loot coordinates from a previous incomplete pass are skipped
        /// so a bounded budget continues instead of restarting the same prefix forever.
        /// </summary>
        internal sealed class LootProbePlanner
        {
            private readonly List<List<Point>> _points;
            private readonly List<int> _next;
            private readonly Queue<int>? _normalProbeOrder;
            private readonly int _firstNormalCandidate;
            private int _cursor;

            private LootProbePlanner(
                List<List<Point>> points,
                int previouslyProbedSkipped,
                int firstNormalCandidate = 0,
                bool spreadNormalProbes = false)
            {
                _points = points;
                _next = new List<int>(points.Count);
                for (int i = 0; i < points.Count; i++)
                    _next.Add(0);
                PreviouslyProbedSkipped = previouslyProbedSkipped;

                int initialRemaining = 0;
                var initialPerCandidate = new int[points.Count];
                for (int i = 0; i < points.Count; i++)
                {
                    initialPerCandidate[i] = points[i].Count;
                    initialRemaining += points[i].Count;
                }
                InitialRemainingProbes = initialRemaining;
                InitialRemainingPerCandidate = initialPerCandidate;

                _firstNormalCandidate = firstNormalCandidate;
                if (spreadNormalProbes)
                {
                    _normalProbeOrder = new Queue<int>();
                    for (int i = firstNormalCandidate; i < points.Count; i++)
                    {
                        if (points[i].Count > 0)
                            _normalProbeOrder.Enqueue(i);
                    }
                }
            }

            public static LootProbePlanner CreateForNormal(
                IReadOnlyList<LootComponent> candidates,
                IReadOnlySet<Point>? alreadyProbed)
            {
                ArgumentNullException.ThrowIfNull(candidates);
                var points = new List<List<Point>>(candidates.Count);
                int skipped = 0;
                foreach (LootComponent candidate in candidates)
                {
                    LootProbePlan plan = BuildLootProbePlan(candidate);
                    var remaining = new List<Point>(plan.Points.Count);
                    foreach (Point point in plan.Points)
                    {
                        if (alreadyProbed != null && alreadyProbed.Contains(point))
                        {
                            skipped++;
                            continue;
                        }
                        remaining.Add(point);
                    }
                    points.Add(remaining);
                }
                return new LootProbePlanner(points, skipped);
            }

            public static LootProbePlanner CreateForCombined(
                IReadOnlyList<TypedLootCandidate> candidates,
                IReadOnlySet<Point>? alreadyProbed,
                bool spreadNormalProbes = false)
            {
                ArgumentNullException.ThrowIfNull(candidates);
                var points = new List<List<Point>>(candidates.Count);
                int skipped = 0;
                int firstNormalCandidate = candidates.Count;
                foreach (TypedLootCandidate typedCandidate in candidates)
                {
                    LootComponent candidate = typedCandidate.Component;
                    if (typedCandidate.Kind == LootCandidateKind.SodSopPink)
                    {
                        if (firstNormalCandidate != candidates.Count)
                            throw new ArgumentException("Combined candidates must place pink items before normal items.", nameof(candidates));
                        // Pink candidates are exhaustive and never inherit the normal
                        // continuation set or 400-probe budget.
                        points.Add(new List<Point>(candidate.Points));
                        continue;
                    }

                    if (firstNormalCandidate == candidates.Count)
                        firstNormalCandidate = points.Count;
                    LootProbePlan plan = BuildLootProbePlan(candidate);
                    var remaining = new List<Point>(plan.Points.Count);
                    foreach (Point point in plan.Points)
                    {
                        if (alreadyProbed != null && alreadyProbed.Contains(point)) { skipped++; continue; }
                        remaining.Add(point);
                    }
                    points.Add(remaining);
                }
                return new LootProbePlanner(points, skipped, firstNormalCandidate, spreadNormalProbes);
            }

            public static LootProbePlanner CreateForPink(IReadOnlyList<LootComponent> candidates)
            {
                ArgumentNullException.ThrowIfNull(candidates);
                var points = new List<List<Point>>(candidates.Count);
                foreach (LootComponent candidate in candidates)
                    points.Add(new List<Point>(candidate.Points));
                return new LootProbePlanner(points, previouslyProbedSkipped: 0);
            }

            public int PreviouslyProbedSkipped { get; }
            public int InitialRemainingProbes { get; }
            private int[] InitialRemainingPerCandidate { get; }

            public int RemainingProbeCount
            {
                get
                {
                    int remaining = 0;
                    for (int i = 0; i < _points.Count; i++)
                        remaining += _points[i].Count - _next[i];
                    return remaining;
                }
            }

            public int CandidatesWithRemainingProbes
            {
                get
                {
                    int count = 0;
                    for (int i = 0; i < _points.Count; i++)
                    {
                        if (_next[i] < _points[i].Count)
                            count++;
                    }
                    return count;
                }
            }

            public int AttemptsFor(int candidateIndex)
                => candidateIndex >= 0 && candidateIndex < _next.Count ? _next[candidateIndex] : 0;

            public int InitialRemainingFor(int candidateIndex)
                => candidateIndex >= 0 && candidateIndex < InitialRemainingPerCandidate.Length
                    ? InitialRemainingPerCandidate[candidateIndex]
                    : 0;

            public bool TryNext(out int candidateIndex, out Point point)
            {
                // Calibration needs independent samples before a large component can consume
                // the probe budget. Pink candidates still run first in their usual order.
                int sequentialEnd = _normalProbeOrder == null ? _points.Count : _firstNormalCandidate;
                while (_cursor < sequentialEnd)
                {
                    List<Point> candidatePoints = _points[_cursor];
                    if (_next[_cursor] < candidatePoints.Count)
                    {
                        point = candidatePoints[_next[_cursor]++];
                        candidateIndex = _cursor;
                        return true;
                    }
                    _cursor++;
                }

                if (_normalProbeOrder != null && _normalProbeOrder.TryDequeue(out candidateIndex))
                {
                    List<Point> candidatePoints = _points[candidateIndex];
                    point = candidatePoints[_next[candidateIndex]++];
                    if (_next[candidateIndex] < candidatePoints.Count)
                        _normalProbeOrder.Enqueue(candidateIndex);
                    return true;
                }

                candidateIndex = -1;
                point = default;
                return false;
            }
        }

        /// <summary>
        /// A sweep that stops while candidate pixels remain unexamined is Incomplete —
        /// never an empty pass. Used by the scan loop after the bounded probe sequence.
        /// </summary>
        internal static LootScanPassResult ResolveProbeSweepResult(int remainingCandidateProbes)
            => remainingCandidateProbes > 0
                ? LootScanPassResult.Incomplete
                : LootScanPassResult.NoItem;

        /// <summary>
        /// A stationary mandatory request can span frames with animated drop textures.
        /// Standalone scans lack that ownership guarantee and require identical candidates.
        /// </summary>
        internal static string BuildLootProbeProgressKey(
            string regionName,
            LootClientGeometry? geometry,
            IReadOnlyList<LootComponent> candidates,
            long requestId = 0, short cameraDistance = 0)
        {
            string geometryKey = geometry.HasValue
                ? $"{geometry.Value.WindowHandle.ToInt64():X}:" +
                  $"{geometry.Value.ClientScreenOrigin.X},{geometry.Value.ClientScreenOrigin.Y}:" +
                  $"{geometry.Value.ClientSize.Width}x{geometry.Value.ClientSize.Height}"
                : "no-geometry";
            if (requestId > 0)
                return $"{regionName}|{geometryKey}|request={requestId}|camera={cameraDistance}";
            string candidateKey = string.Join(";", candidates.Select(c =>
                $"{c.XMin},{c.YMin},{c.XMax},{c.YMax},{c.Area}"));
            return $"{regionName}|{geometryKey}|{candidateKey}";
        }

        private void ClearLootProbeProgress()
        {
            _probedLootProbeProgress.Clear();
            _lootProbeProgressKey = string.Empty;
        }

        private static string FormatLootComponent(LootComponent component)
            => $"bounds=({component.XMin},{component.YMin})-({component.XMax},{component.YMax}) " +
               $"{component.Area}px fill={component.Area / (float)Math.Max(component.Width * component.Height, 1):F2}";

        /// <summary>Compact candidate bounds/pixel summary; bounded so normal logs stay short.</summary>
        private static string DescribeTypedLootCandidates(IReadOnlyList<TypedLootCandidate> candidates)
        {
            const int maxDetails = 8;
            string details = string.Join("; ", candidates
                .Take(maxDetails)
                .Select((candidate, index) =>
                    $"#{index + 1} {candidate.Kind} {FormatLootComponent(candidate.Component)}"));
            int hidden = candidates.Count - maxDetails;
            return hidden > 0 ? $"{details}; +{hidden} more" : details;
        }

        /// <summary>Per-candidate probe attempts, bounded to the first few candidates.</summary>
        private static string DescribeProbeAttempts(LootProbePlanner planner, int candidateCount)
        {
            const int maxDetails = 8;
            int shown = Math.Min(candidateCount, maxDetails);
            var parts = new List<string>(shown + 1);
            for (int i = 0; i < shown; i++)
                parts.Add($"#{i + 1}={planner.AttemptsFor(i)}/{planner.InitialRemainingFor(i)}");
            if (candidateCount > shown)
                parts.Add($"+{candidateCount - shown} more");
            return string.Join(", ", parts);
        }

        internal virtual LootProbeResult CheckProbeCaptureOwnership(LootScanMode scanMode)
        {
            if (IsAutomaticLootSuppressed || _scanToken.IsCancellationRequested || ShouldAbortLoot() ||
                !IsCollectionScanActive(scanMode))
                return LootProbeResult.Cancelled;

            lock (_captureGate)
            {
                LootClientGeometry? current = RefreshClientOrigin();
                if (!current.HasValue || !current.Value.IsValid)
                {
                    _log("[LootCapture] Probe aborted: current client geometry became invalid.");
                    return LootProbeResult.CaptureInvalid;
                }
                if (!IsGameWindowForeground(current.Value.WindowHandle))
                {
                    _log("[LootCapture] Probe cancelled because Ares lost foreground focus.");
                    return LootProbeResult.Cancelled;
                }

                if (!_lastStableCaptureGeometry.HasValue ||
                    current.Value != _lastStableCaptureGeometry.Value)
                {
                    _log("[LootCapture] Probe aborted: client geometry changed since the analyzed frame.");
                    return LootProbeResult.CaptureInvalid;
                }
                return LootProbeResult.Miss;
            }
        }

        private bool CaptureScreen()
        {
            lock (_captureGate)
            {
                StableLootCaptureResult result = LootCaptureGeometry.CaptureStableFrame(
                    RefreshClientOrigin,
                    GetForegroundWindow,
                    geometry =>
                    {
                        if (!_hasClientOrigin || _bitmap == null || _graphics == null ||
                            _bitmap.Width != geometry.ClientSize.Width ||
                            _bitmap.Height != geometry.ClientSize.Height)
                        {
                            throw new InvalidOperationException("Capture bitmap does not match the resolved client geometry.");
                        }

                        _graphics.CopyFromScreen(
                            geometry.ClientScreenOrigin.X,
                            geometry.ClientScreenOrigin.Y,
                            0,
                            0,
                            geometry.ClientSize);
                    });

                _lastCaptureResult = result;
                if (!result.Succeeded)
                {
                    _lastStableCaptureGeometry = null;
                    string failureKey = $"{result.Status}:{result.Error}";
                    DateTime now = DateTime.UtcNow;
                    if (failureKey != _lastLoggedCaptureFailure ||
                        (now - _lastCaptureFailureLogAt).TotalSeconds >= 1)
                    {
                        _lastLoggedCaptureFailure = failureKey;
                        _lastCaptureFailureLogAt = now;
                        LootClientGeometry g = result.Geometry;
                        _log($"[LootCapture] CAPTURE FAILED status={result.Status} attempts={result.Attempts} " +
                             $"hwnd=0x{g.WindowHandle.ToInt64():X} window={FormatRectangle(g.WindowRectangle)} " +
                             $"clientOrigin=({g.ClientScreenOrigin.X},{g.ClientScreenOrigin.Y}) " +
                             $"client={g.ClientSize.Width}x{g.ClientSize.Height} error={result.Error}");
                    }
                    return false;
                }

                _lastLoggedCaptureFailure = string.Empty;
                _lastCaptureFailureLogAt = DateTime.MinValue;
                _lastStableCaptureGeometry = result.Geometry;
                if (result.Attempts > 1)
                {
                    _log($"[LootCapture] Geometry changed during capture; stable retry succeeded after {result.Attempts} attempts. " +
                         $"hwnd=0x{result.Geometry.WindowHandle.ToInt64():X} " +
                         $"window={FormatRectangle(result.Geometry.WindowRectangle)} " +
                         $"clientOrigin=({result.Geometry.ClientScreenOrigin.X},{result.Geometry.ClientScreenOrigin.Y}) " +
                         $"client={result.Geometry.ClientSize.Width}x{result.Geometry.ClientSize.Height}");
                }
                return true;
            }
        }

        private LootProbeResult TryCollectAt(
            int x, int y, LootCandidateKind candidateKind, LootScanMode scanMode,
            Point? itemAnchor, bool allowPickupRecovery)
        {
            LootProbeResult guard = CheckProbeCaptureOwnership(scanMode);
            if (guard != LootProbeResult.Miss)
                return guard;

            Point probeCursor = WaitMouseInPosition(x, y, candidateKind);
            guard = CheckProbeCaptureOwnership(scanMode);
            if (guard != LootProbeResult.Miss)
                return guard;

            // Discovery records stable reads from this probe. Agreement across candidates
            // or scans can stage a value for pickup at the same cursor position.
            if (itemAnchor.HasValue)
                ObserveItemCalibrationCandidate(itemAnchor.Value, probeCursor, scanMode);

            // Confirm lootability with the calibrated mouseover, not the separate
            // highlighted-type field, which need not describe the ground item under
            // this cursor. The read always follows THIS cursor move.
            if (WaitForLootMouseOver(candidateKind, probeCursor) is int expectedValue)
            {
                if (candidateKind == LootCandidateKind.SodSopPink)
                    _log("[Loot] Pink candidate mouseover matches calibration — collecting.");

                guard = CheckProbeCaptureOwnership(scanMode);
                if (guard != LootProbeResult.Miss)
                    return guard;
                if (scanMode == LootScanMode.PinkOnly && candidateKind == LootCandidateKind.SodSopPink)
                    MakeRoomForScrollIfFull(scanMode);
                return CollectionClick(scanMode, probeCursor, allowPickupRecovery, expectedValue);
            }
            return LootProbeResult.Miss;
        }

        private LootProbeResult TryCollectAtWithCount(
            int x, int y, LootCandidateKind candidateKind, LootScanMode scanMode,
            ref int cursorProbes, ref int aquamarineProbes, ref int pinkProbes,
            Point? itemAnchor, bool allowPickupRecovery)
        {
            cursorProbes++;
            if (candidateKind == LootCandidateKind.SodSopPink)
                pinkProbes++;
            else
                aquamarineProbes++;
            return TryCollectAt(x, y, candidateKind, scanMode, itemAnchor, allowPickupRecovery);
        }

        private static string ProbeOutcomeName(LootProbeResult result) => result switch
        {
            LootProbeResult.Collected => "collected",
            LootProbeResult.PickupUnconfirmed => "pickup-unconfirmed",
            LootProbeResult.CaptureInvalid => "capture-geometry-changed-during-probes",
            _ => "probe-cancelled-or-focus-lost"
        };

        internal static LootScanPassResult ProbeOutcomeToScanResult(LootProbeResult result) => result switch
        {
            LootProbeResult.Collected => LootScanPassResult.Collected,
            LootProbeResult.PickupUnconfirmed => LootScanPassResult.PickupUnconfirmed,
            LootProbeResult.CaptureInvalid => LootScanPassResult.CaptureFailed,
            _ => LootScanPassResult.Cancelled
        };

        private static LootScanPassResult HandleProbeResult(
            LootProbeResult result, ref string diagnosticOutcome)
        {
            diagnosticOutcome = ProbeOutcomeName(result);
            return ProbeOutcomeToScanResult(result);
        }

        /// <summary>
        /// Which potion stack the bot drinks to free weight for a pickup.
        /// </summary>
        internal enum WeightReliefPotion { None, Hp, Mana }

        internal static bool NeedsWeightReliefForScroll(int currentWeight, int maxWeight)
            => maxWeight > 0 && maxWeight - currentWeight < BotConstants.Loot.ScrollWeightPounds;

        /// <summary>
        /// Picks the potion stack to drink for weight relief: the type the player has
        /// MORE of (ties go to HP). The last potion of each type is never drunk — it is
        /// the inventory-slot reserve (<see cref="BotConstants.Repot.PotionSlotReserve"/>).
        /// Returns <see cref="WeightReliefPotion.None"/> when both stacks are at the reserve.
        /// </summary>
        internal static WeightReliefPotion ChooseWeightReliefPotion(int hpPotions, int manaPotions)
        {
            int reserve = BotConstants.Repot.PotionSlotReserve;
            bool hpAvailable = hpPotions > reserve;
            bool manaAvailable = manaPotions > reserve;

            if (!hpAvailable && !manaAvailable)
                return WeightReliefPotion.None;
            if (hpAvailable && (!manaAvailable || hpPotions >= manaPotions))
                return WeightReliefPotion.Hp;
            return WeightReliefPotion.Mana;
        }

        private void MakeRoomForScrollIfFull(LootScanMode scanMode)
        {
            var (currentWeight, maxWeight) = _memoryService.GetWeight();
            if (!NeedsWeightReliefForScroll(currentWeight, maxWeight))
                return;

            WeightReliefPotion choice = ChooseWeightReliefPotion(
                _memoryService.GetHpPotionCount(), _memoryService.GetManaPotionCount());
            if (choice == WeightReliefPotion.None || GetCollectionAbortReason(scanMode) != null)
                return;

            if (choice == WeightReliefPotion.Hp)
                GameInput.PressKey(GameInput.VK_1, GameInput.SCAN_1);
            else
                GameInput.PressKey(GameInput.VK_2, GameInput.SCAN_2);

            _log($"[Loot] Scroll pickup at weight {currentWeight}/{maxWeight}. Potion tried: {choice}.");
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            do
            {
                Thread.Sleep(BotConstants.Delays.WeightReliefPollMs);
                if (GetCollectionAbortReason(scanMode) != null)
                    return;
                (currentWeight, maxWeight) = _memoryService.GetWeight();
            }
            while ((maxWeight <= 0 || NeedsWeightReliefForScroll(currentWeight, maxWeight)) &&
                elapsed.ElapsedMilliseconds < BotConstants.Delays.WeightReliefTimeoutMs);
        }

        private static long _nextLootCollectionAttemptId;

        internal sealed class LootCollectionDiagnostics
        {
            public long AttemptId { get; init; }
            public int BeforeTriggerX { get; init; }
            public bool BeforePositionValid { get; init; }
            public float BeforePositionX { get; init; }
            public float BeforePositionY { get; init; }
            public int ChecksumBeforeWait { get; set; }
            public int ChecksumAfterWait { get; set; }
            public bool InventoryBeforeValid { get; set; }
            public GameMemoryService.InventorySnapshot InventoryBefore { get; set; }
            public bool InventoryAfterValid { get; set; }
            public GameMemoryService.InventorySnapshot InventoryAfter { get; set; }
            public bool InventoryChanged { get; set; }
            public bool? ItemCollected { get; set; }
            public bool AfterPositionCaptured { get; set; }
            public bool AfterPositionValid { get; set; }
            public float AfterPositionX { get; set; }
            public float AfterPositionY { get; set; }
            public bool? PositionChanged { get; set; }
            public bool XMovementObserved { get; set; }
            public int StableChecks { get; set; }
            public int StableChecksRequired { get; set; }
            public int EmptyRounds { get; set; }
            public int MaxEmptyRounds { get; set; }
            public string ExitReason { get; set; } = "Unknown";
        }

        private LootProbeResult CollectionClick(LootScanMode scanMode, Point probeCursor, bool allowPickupRecovery, int expectedValue)
        {
            if (IsAutomaticLootSuppressed)
                return LootProbeResult.Cancelled;

            long attemptId = Interlocked.Increment(ref _nextLootCollectionAttemptId);
            int positionBeforeClick = GetPositionX();
            var beforePosition = TryGetDiagnosticPlayerPosition("CollectionStart");
            var diagnostics = new LootCollectionDiagnostics
            {
                AttemptId = attemptId,
                BeforeTriggerX = positionBeforeClick,
                BeforePositionValid = beforePosition.Success,
                BeforePositionX = beforePosition.X,
                BeforePositionY = beforePosition.Y,
                StableChecksRequired = 3,
                MaxEmptyRounds = 10
            };
            _isCollecting = true;
            // Only the mouse click can verify a calibration pickup.
            bool allowSpacebar = _itemCalibration == null && _itemCalibrationTrialValue != expectedValue;
            try
            {
                diagnostics.InventoryBeforeValid = TryCaptureInventorySnapshot("BeforeClick", out var inventoryBefore);
                diagnostics.InventoryBefore = inventoryBefore;
                diagnostics.ChecksumBeforeWait = inventoryBefore.ItemTypes?.Sum() ?? 0;
                diagnostics.ChecksumAfterWait = diagnostics.ChecksumBeforeWait;

                lock (_cameraCursorOwnershipGate)
                {
                    LootProbeResult inputGuard = CheckProbeCaptureOwnership(scanMode);
                    if (inputGuard != LootProbeResult.Miss)
                        return inputGuard;
                    if (!IsCursorAtLootProbe(probeCursor))
                        return LootProbeResult.Miss;

                    // Finish any right-button camera interaction before sampling the pickup hover.
                    SendLootMouseEvent(MouseOperations.MouseEventFlags.RightUp);
                    if (!IsLootMouseOverAt(probeCursor, expectedValue))
                        return LootProbeResult.Miss;
                }

                if (_scanToken.WaitHandle.WaitOne(BotConstants.Delays.LootPickupMouseOverHoldMs))
                    return LootProbeResult.Cancelled;

                PollNearbyPlayerPresence();
                lock (_cameraCursorOwnershipGate)
                {
                    LootProbeResult inputGuard = CheckProbeCaptureOwnership(scanMode);
                    if (inputGuard != LootProbeResult.Miss)
                        return inputGuard;
                    if (!IsLootMouseOverAt(probeCursor, expectedValue))
                    {
                        _log($"[Loot] Pickup click skipped at ({probeCursor.X},{probeCursor.Y}): cursor or mouseover changed during the hold.");
                        return LootProbeResult.Miss;
                    }

                    SendLootMouseEvent(MouseOperations.MouseEventFlags.LeftDown);
                }
                try
                {
                    _log($"[LootUnstuck] COLLECTION START attempt={attemptId} source=LootSystem.CollectionClick " +
                         $"BeforeX={positionBeforeClick} BeforeXSource={LootPositionXSource} " +
                         $"BeforePosition={FormatDiagnosticPosition(beforePosition.Success, beforePosition.X, beforePosition.Y)} " +
                         $"BeforePositionSource={PlayerPositionSource}");
                    _log($"[Loot] Attempting pickup at ({probeCursor.X},{probeCursor.Y}) with stable MouseOver {MouseOverValueDiscovery.Describe(expectedValue)}.");
                    Thread.Sleep(BotConstants.Delays.CollectClickHoldMs);
                }
                finally
                {
                    SendLootMouseEvent(MouseOperations.MouseEventFlags.LeftUp);
                }

                // Allow a moving character to reach the item while bounding both stalls and walks.
                var lastPosition = beforePosition;
                bool movementObserved = false;
                long startedWaiting = System.Diagnostics.Stopwatch.GetTimestamp();
                const int maxCollectionWaitMs = 5000;
                string? abortReason;
                while (true)
                {
                    PollNearbyPlayerPresence();
                    abortReason = GetCollectionAbortReason(scanMode);
                    if (abortReason != null)
                        break;

                    if (System.Diagnostics.Stopwatch.GetElapsedTime(startedWaiting).TotalMilliseconds >= maxCollectionWaitMs)
                    {
                        diagnostics.ExitReason = "CollectionWaitLimitReached";
                        break;
                    }

                    if (allowSpacebar && LootRuntimeSettings.SpacebarLootEnabled)
                        GameInput.PressKey(GameInput.VK_SPACE, GameInput.SCAN_SPACE);
                    Thread.Sleep(30);
                    abortReason = GetCollectionAbortReason(scanMode);
                    if (abortReason != null)
                        break;
                    if (allowSpacebar && LootRuntimeSettings.SpacebarLootEnabled)
                        GameInput.PressKey(GameInput.VK_SPACE, GameInput.SCAN_SPACE);
                    Thread.Sleep(100);

                    abortReason = GetCollectionAbortReason(scanMode);
                    if (abortReason != null)
                        break;

                    bool inventoryRead = TryCaptureInventorySnapshot("CollectionWait", out var inventoryRound, logFailure: false);
                    ObserveCollectionInventory(diagnostics, inventoryRead, inventoryRound);
                    if (diagnostics.ItemCollected == true)
                        break;

                    var currentPosition = _memoryService.GetPlayerPosition();
                    bool? moved = DeterminePositionChanged(
                        lastPosition.Success, lastPosition.X, lastPosition.Y,
                        currentPosition.success, currentPosition.x, currentPosition.y);
                    if (moved == true)
                    {
                        movementObserved = true;
                        diagnostics.XMovementObserved |= currentPosition.x != lastPosition.X;
                        diagnostics.EmptyRounds = 0;
                        diagnostics.StableChecks = 0;
                    }
                    else
                    {
                        diagnostics.EmptyRounds++;
                        if (movementObserved && moved == false)
                            diagnostics.StableChecks++;
                        else
                            diagnostics.StableChecks = 0;
                    }
                    if (currentPosition.success)
                        lastPosition = currentPosition;

                    if (diagnostics.StableChecks >= diagnostics.StableChecksRequired)
                    {
                        diagnostics.ExitReason = "PositionStable";
                        break;
                    }
                    if (diagnostics.EmptyRounds >= diagnostics.MaxEmptyRounds)
                    {
                        diagnostics.ExitReason = "MaxEmptyRoundsReached";
                        break;
                    }
                }

                if (diagnostics.ItemCollected != true && abortReason == null)
                {
                    Thread.Sleep(BotConstants.Delays.CollectAnimationMs);
                    abortReason = GetCollectionAbortReason(scanMode);
                    if (abortReason == null)
                    {
                        bool inventoryRead = TryCaptureInventorySnapshot("AfterCollection", out var inventoryAfter);
                        ObserveCollectionInventory(diagnostics, inventoryRead, inventoryAfter);
                    }
                }

                var afterPosition = TryGetDiagnosticPlayerPosition("UnstuckDecision");
                diagnostics.AfterPositionCaptured = true;
                diagnostics.AfterPositionValid = afterPosition.Success;
                diagnostics.AfterPositionX = afterPosition.X;
                diagnostics.AfterPositionY = afterPosition.Y;
                diagnostics.PositionChanged = DeterminePositionChanged(
                    beforePosition.Success, beforePosition.X, beforePosition.Y,
                    afterPosition.Success, afterPosition.X, afterPosition.Y);

                abortReason ??= GetCollectionAbortReason(scanMode);
                LootProbeResult result = ResolveCollectionProbeResult(diagnostics.ItemCollected, abortReason);
                if (result == LootProbeResult.Collected)
                    diagnostics.ExitReason = "ItemCollected";
                else if (abortReason != null)
                    diagnostics.ExitReason = abortReason;
                else if (result == LootProbeResult.PickupUnconfirmed)
                {
                    var (currentWeight, maxWeight) = _memoryService.GetWeight();
                    _log($"[Loot] Pickup unconfirmed at weight {currentWeight}/{maxWeight} (attempt={attemptId}).");
                }
                LogLootCollectionSummary(diagnostics);

                if (allowPickupRecovery && result == LootProbeResult.PickupUnconfirmed &&
                    CheckProbeCaptureOwnership(scanMode) == LootProbeResult.Miss)
                {
                    UnbugWhenCollecting(positionBeforeClick, diagnostics,
                        canClick: () => CheckProbeCaptureOwnership(scanMode) == LootProbeResult.Miss);
                    abortReason = GetCollectionAbortReason(scanMode);
                    result = ResolveCollectionProbeResult(diagnostics.ItemCollected, abortReason);
                }

                // The next pass captures a fresh frame through CaptureScanFrame.
                if (_diagnosticScanActive == 0)
                    UpdateItemMouseOverAfterPickup(expectedValue, result, diagnostics);
                return result;
            }
            finally
            {
                _isCollecting = false;
            }
        }

        private void UpdateItemMouseOverAfterPickup(int value, LootProbeResult result, LootCollectionDiagnostics diagnostics)
        {
            if (_pickupVerifiedItemValue.HasValue)
                return;

            if (result == LootProbeResult.Collected)
            {
                _unconfirmedPickupCount = 0;
                _itemCalibrationTrialValue = null;
                ApplyCalibratedItemMouseOverValue(value);
                return;
            }

            if (result != LootProbeResult.PickupUnconfirmed || diagnostics.ItemCollected != false)
                return;

            var (weight, maxWeight) = _memoryService.GetWeight();
            if (maxWeight <= 0 || weight >= maxWeight || !diagnostics.InventoryAfterValid ||
                !diagnostics.InventoryAfter.ItemTypes.Contains(0))
                return;

            if (_unconfirmedPickupValue != value)
                _unconfirmedPickupCount = 0;
            _unconfirmedPickupValue = value;
            if (++_unconfirmedPickupCount != BotConstants.Loot.ItemCalibrationAfterFailedPickups)
                return;

            _itemCalibrationTrialValue = null;
            _itemCalibration = null;
            _itemScanAgreement?.Reset();
            MouseCalibrationStore.ClearItemScanProgress();
            _itemValueDiscoveryPending = true;

            _rejectedItemMouseOverValues.Add(value);
            _log($"[Item Calibration] Rejected {MouseOverValueDiscovery.Describe(value)} after {_unconfirmedPickupCount} unconfirmed pickups with inventory space. Probing for another value.");
        }

        internal static void ObserveCollectionInventory(
            LootCollectionDiagnostics diagnostics, bool valid, GameMemoryService.InventorySnapshot inventory)
        {
            diagnostics.InventoryAfterValid = valid;
            diagnostics.InventoryAfter = inventory;
            diagnostics.ChecksumAfterWait = inventory.ItemTypes?.Sum() ?? 0;
            bool? collected = DetermineItemCollected(
                diagnostics.InventoryBeforeValid, diagnostics.InventoryBefore, valid, inventory);
            diagnostics.InventoryChanged |= diagnostics.InventoryBeforeValid && valid &&
                !InventorySnapshotsEqual(diagnostics.InventoryBefore, inventory);
            if (diagnostics.ItemCollected != true)
                diagnostics.ItemCollected = collected == false && diagnostics.InventoryChanged ? null : collected;
        }

        private bool IsCollectionScanActive(LootScanMode scanMode) =>
            IsLootScanModeAuthorized(scanMode, IsPinkScanAuthorized) &&
            (Volatile.Read(ref _diagnosticScanActive) != 0 ||
             _lootState == (scanMode == LootScanMode.PinkOnly ? LootMachineState.PostKillSodSopLoot : LootMachineState.Scan));

        private string? GetCollectionAbortReason(LootScanMode scanMode) =>
            IsCollectionScanActive(scanMode) ? GetLootInputAbortReason() : "LootAborted";

        private string? GetLootInputAbortReason()
        {
            bool cancelled = _scanToken.IsCancellationRequested;
            bool aborted = !cancelled && (IsAutomaticLootSuppressed || ShouldAbortLoot());
            return DetectCollectionAbortReason(cancelled, aborted, !cancelled && !aborted && !IsGameWindowFocused());
        }

        internal static LootProbeResult ResolveCollectionProbeResult(bool? itemCollected, string? abortReason)
        {
            if (itemCollected == true)
                return LootProbeResult.Collected;
            return abortReason != null ? LootProbeResult.Cancelled : LootProbeResult.PickupUnconfirmed;
        }

        internal static string? DetectCollectionAbortReason(
            bool scanCancelled, bool lootAborted, bool gameWindowFocusLost)
        {
            if (scanCancelled) return "ScanCancelled";
            if (lootAborted) return "LootAborted";
            if (gameWindowFocusLost) return "GameWindowFocusLost";
            return null;
        }

        internal void LogLootCollectionSummary(LootCollectionDiagnostics collectionDiagnostics)
        {
            string beforePosition = FormatDiagnosticPosition(
                collectionDiagnostics.BeforePositionValid,
                collectionDiagnostics.BeforePositionX,
                collectionDiagnostics.BeforePositionY);
            string afterPosition = FormatDiagnosticPosition(
                collectionDiagnostics.AfterPositionValid,
                collectionDiagnostics.AfterPositionX,
                collectionDiagnostics.AfterPositionY);
            string positionChanged = collectionDiagnostics.PositionChanged switch
            {
                true => "True",
                false => "False",
                null => "Unknown"
            };
            string itemCollected = FormatNullableBoolean(collectionDiagnostics.ItemCollected);

            _log($"[LootUnstuck] COLLECTION SUMMARY attempt={collectionDiagnostics.AttemptId} " +
                 $"BeforeX={collectionDiagnostics.BeforeTriggerX} " +
                 $"BeforePosition={beforePosition} " +
                 $"AfterPosition={afterPosition} " +
                 $"PositionChanged={positionChanged} " +
                 $"XMovementObserved={collectionDiagnostics.XMovementObserved} " +
                 $"StableChecks={collectionDiagnostics.StableChecks}/{collectionDiagnostics.StableChecksRequired} " +
                 $"UnsuccessfulInventoryRounds={collectionDiagnostics.EmptyRounds}/{collectionDiagnostics.MaxEmptyRounds} " +
                 $"InventoryBefore={FormatInventorySnapshot(collectionDiagnostics.InventoryBeforeValid, collectionDiagnostics.InventoryBefore)} " +
                 $"InventoryAfter={FormatInventorySnapshot(collectionDiagnostics.InventoryAfterValid, collectionDiagnostics.InventoryAfter)} " +
                 $"ChecksumBefore={collectionDiagnostics.ChecksumBeforeWait} " +
                 $"ChecksumAfter={collectionDiagnostics.ChecksumAfterWait} " +
                 $"ChecksumBeforeTiming=before-click-before-collection-attempt " +
                 $"ChecksumMeaning=legacy-item-type-sum-not-pickup-proof " +
                 $"InventoryChanged={collectionDiagnostics.InventoryChanged} " +
                 $"InventoryChangedMeaning=observed-change-not-pickup-proof " +
                 $"ItemCollected={itemCollected} " +
                 $"CollectionExitReason={collectionDiagnostics.ExitReason}");
        }

        internal void UnbugWhenCollecting(
            int beforeClickPosX,
            LootCollectionDiagnostics collectionDiagnostics,
            Action<int, int, int>? clickOperation = null,
            Func<bool>? canClick = null)
        {
            var currentPosition = collectionDiagnostics.AfterPositionCaptured
                ? (collectionDiagnostics.AfterPositionX, collectionDiagnostics.AfterPositionY, collectionDiagnostics.AfterPositionValid)
                : TryGetDiagnosticPlayerPosition("UnstuckDecision");
            bool? positionChanged = DeterminePositionChanged(
                collectionDiagnostics.BeforePositionValid,
                collectionDiagnostics.BeforePositionX,
                collectionDiagnostics.BeforePositionY,
                currentPosition.Item3,
                currentPosition.Item1,
                currentPosition.Item2);
            collectionDiagnostics.PositionChanged = positionChanged;

            int? currentX = currentPosition.Item3 ? (int)currentPosition.Item1 : null;
            string currentXText = currentX?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "<unavailable>";
            string deltaXText = currentX.HasValue
                ? (currentX.Value - beforeClickPosX).ToString(System.Globalization.CultureInfo.InvariantCulture)
                : "Unavailable";
            bool hasDisplacement = collectionDiagnostics.BeforePositionValid && currentPosition.Item3;
            double displacement2D = hasDisplacement
                ? Math.Sqrt(
                    Math.Pow(currentPosition.Item1 - collectionDiagnostics.BeforePositionX, 2) +
                    Math.Pow(currentPosition.Item2 - collectionDiagnostics.BeforePositionY, 2))
                : double.NaN;
            string beforePositionText = FormatDiagnosticPosition(
                collectionDiagnostics.BeforePositionValid,
                collectionDiagnostics.BeforePositionX,
                collectionDiagnostics.BeforePositionY);
            string currentPositionText = FormatDiagnosticPosition(
                currentPosition.Item3, currentPosition.Item1, currentPosition.Item2);
            string displacementText = hasDisplacement
                ? displacement2D.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)
                : "Unavailable";
            bool playerPositionUnchanged = positionChanged == false;
            bool confirmedNoItemCollected = collectionDiagnostics.ItemCollected == false;
            bool condition = playerPositionUnchanged && confirmedNoItemCollected;
            string reason = collectionDiagnostics.ItemCollected == true
                ? "ItemSuccessfullyCollected"
                : positionChanged == true
                    ? "PlayerPositionChanged"
                    : condition
                        ? "PositionUnchangedAndNoItemCollected"
                        : "InsufficientCollectionEvidence";

            _log($"[LootUnstuck] {(condition ? "TRIGGERED" : "SKIPPED")} attempt={collectionDiagnostics.AttemptId} Reason={reason}");
            _log($"[LootUnstuck] BeforeX={beforeClickPosX} BeforeXSource={LootPositionXSource}");
            _log($"[LootUnstuck] CurrentX={currentXText} CurrentXSource={PlayerPositionSource}");
            _log($"[LootUnstuck] DeltaX={deltaXText}");
            _log($"[LootUnstuck] BeforePosition={beforePositionText} BeforePositionSource={PlayerPositionSource}");
            _log($"[LootUnstuck] CurrentPosition={currentPositionText} CurrentPositionSource={PlayerPositionSource}");
            _log($"[LootUnstuck] Displacement2D={displacementText}");
            _log($"[LootUnstuck] PositionChanged={FormatNullableBoolean(positionChanged)}");
            _log($"[LootUnstuck] InventoryBefore={FormatInventorySnapshot(collectionDiagnostics.InventoryBeforeValid, collectionDiagnostics.InventoryBefore)}");
            _log($"[LootUnstuck] InventoryAfter={FormatInventorySnapshot(collectionDiagnostics.InventoryAfterValid, collectionDiagnostics.InventoryAfter)}");
            _log($"[LootUnstuck] InventoryChanged={collectionDiagnostics.InventoryChanged}");
            _log($"[LootUnstuck] ItemCollected={FormatNullableBoolean(collectionDiagnostics.ItemCollected)}");
            _log($"[LootUnstuck] CollectionExitReason={collectionDiagnostics.ExitReason}");
            _log($"[LootUnstuck] Condition=(playerPositionUnchanged && confirmedNoItemCollected) => {(condition ? "True" : "False")}");

            if (!condition)
            {
                _log("[LootUnstuck] GroundClickExecuted=False");
                return;
            }

            // Hardcoded UnbugClickX/Y are screen-absolute → convert to bitmap-local.
            int refX = _referenceClientOriginX;
            int refY = _referenceClientOriginY;
            int bx = Math.Clamp(BotConstants.Loot.UnbugClickX - refX, 0, Math.Max(_clientWidth - 1, 0));
            int by = Math.Clamp(BotConstants.Loot.UnbugClickY - refY, 0, Math.Max(_clientHeight - 1, 0));
            var (screenX, screenY) = BitmapLocalToScreen(bx, by);
            const int clickDelayMs = 100;

            _log("[LootUnstuck] Action=GroundClick");
            _log($"[LootUnstuck] ClickConfiguredX={BotConstants.Loot.UnbugClickX} ClickConfiguredY={BotConstants.Loot.UnbugClickY}");
            _log($"[LootUnstuck] ClickReferenceClientOrigin=({refX},{refY})");
            _log($"[LootUnstuck] ClickBitmapLocalAfterClamp=({bx},{by})");
            _log($"[LootUnstuck] ClickScreen=({screenX},{screenY})");
            _log($"[LootUnstuck] ClickDelayMs={clickDelayMs}");
            _log("[LootUnstuck] ClickSource=LootSystem.UnbugWhenCollecting");
            try
            {
                if (canClick != null)
                {
                    if (!canClick())
                        return;
                    MouseOperations.SetCursorPositionAbsolute(screenX, screenY);
                    Thread.Sleep(clickDelayMs);
                    if (!canClick() ||
                        !MouseOperations.TryGetCursorPosition(out int cursorX, out int cursorY) ||
                        cursorX != screenX || cursorY != screenY)
                    {
                        _log("[LootUnstuck] Ground click skipped because input ownership or cursor position changed.");
                        return;
                    }
                }

                _log($"[LootUnstuck] CLICK START source=UnbugWhenCollecting screen=({screenX},{screenY})");
                if (clickOperation != null)
                    clickOperation(screenX, screenY, clickDelayMs);
                else if (canClick == null)
                    MouseOperations.MoveAndLeftClickAbsolute(screenX, screenY, clickDelayMs);
                else
                    MouseOperations.LeftClick();
                _log("[LootUnstuck] CLICK RETURNED source=UnbugWhenCollecting");
            }
            catch (Exception ex)
            {
                _log($"[LootUnstuck] CLICK FAILED source=UnbugWhenCollecting error={ex.GetType().Name}: {ex.Message}");
                throw;
            }
        }

        private bool TryCaptureInventorySnapshot(
            string stage,
            out GameMemoryService.InventorySnapshot snapshot,
            bool logFailure = true)
        {
            try
            {
                if (_memoryService.TryGetInventorySnapshot(out snapshot))
                    return true;

                if (logFailure)
                    _log($"[LootUnstuck] INVENTORY READ FAILED stage={stage}");
                return false;
            }
            catch (Exception ex)
            {
                snapshot = default;
                if (logFailure)
                    _log($"[LootUnstuck] INVENTORY READ FAILED stage={stage} error={ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        internal static bool? DetermineItemCollected(
            bool beforeValid,
            GameMemoryService.InventorySnapshot before,
            bool afterValid,
            GameMemoryService.InventorySnapshot after)
        {
            if (!beforeValid || !afterValid)
                return null;
            if (InventorySnapshotsEqual(before, after))
                return false;
            return InventoryHasIncrease(before, after) ? true : null;
        }

        internal static bool InventoryHasIncrease(
            GameMemoryService.InventorySnapshot before,
            GameMemoryService.InventorySnapshot after)
        {
            if (before.ItemTypes == null || before.ItemCounts == null ||
                after.ItemTypes == null || after.ItemCounts == null ||
                before.ItemTypes.Length != after.ItemTypes.Length ||
                before.ItemTypes.Length != before.ItemCounts.Length ||
                after.ItemTypes.Length != after.ItemCounts.Length)
                return false;

            var beforeTotals = GetInventoryItemTotals(before);
            var afterTotals = GetInventoryItemTotals(after);
            foreach (var (itemType, count) in afterTotals)
            {
                if (!beforeTotals.TryGetValue(itemType, out int beforeCount) || count > beforeCount)
                    return true;
            }
            return false;
        }

        private static Dictionary<int, int> GetInventoryItemTotals(GameMemoryService.InventorySnapshot snapshot)
        {
            var totals = new Dictionary<int, int>();
            for (int i = 0; i < snapshot.ItemTypes.Length; i++)
            {
                int itemType = snapshot.ItemTypes[i];
                if (itemType == 0)
                    continue;

                int itemCount = i < snapshot.ItemCounts.Length && snapshot.ItemCounts[i] > 0
                    ? snapshot.ItemCounts[i]
                    : 1;
                totals[itemType] = totals.TryGetValue(itemType, out int total)
                    ? total + itemCount
                    : itemCount;
            }
            return totals;
        }

        private static bool InventorySnapshotsEqual(
            GameMemoryService.InventorySnapshot left,
            GameMemoryService.InventorySnapshot right)
        {
            return left.ItemTypes != null && left.ItemCounts != null &&
                   right.ItemTypes != null && right.ItemCounts != null &&
                   left.ItemTypes.SequenceEqual(right.ItemTypes) &&
                   left.ItemCounts.SequenceEqual(right.ItemCounts);
        }

        private static int ComputeInventorySnapshotChecksum(GameMemoryService.InventorySnapshot snapshot)
        {
            unchecked
            {
                int checksum = 17;
                for (int i = 0; i < snapshot.ItemTypes.Length; i++)
                {
                    checksum = checksum * 31 + snapshot.ItemTypes[i];
                    checksum = checksum * 31 + snapshot.ItemCounts[i];
                }
                return checksum;
            }
        }

        private static string FormatInventorySnapshot(
            bool success,
            GameMemoryService.InventorySnapshot snapshot)
        {
            if (!success || snapshot.ItemTypes == null || snapshot.ItemCounts == null)
                return "<unavailable>";

            int occupiedSlots = snapshot.ItemTypes.Count(itemType => itemType != 0);
            return $"Valid:slots={snapshot.ItemTypes.Length},occupied={occupiedSlots},checksum={ComputeInventorySnapshotChecksum(snapshot)}";
        }

        private static bool? DeterminePositionChanged(
            bool beforeValid,
            float beforeX,
            float beforeY,
            bool afterValid,
            float afterX,
            float afterY)
        {
            if (!beforeValid || !afterValid)
                return null;

            const float positionTolerance = 0.001f;
            return Math.Abs(afterX - beforeX) > positionTolerance ||
                   Math.Abs(afterY - beforeY) > positionTolerance;
        }

        private static string FormatNullableBoolean(bool? value)
            => value switch
            {
                true => "True",
                false => "False",
                null => "Unknown"
            };

        private (float X, float Y, bool Success) TryGetDiagnosticPlayerPosition(string stage)
        {
            try
            {
                var (x, y, success) = _memoryService.GetPlayerPosition();
                if (!success)
                    _log($"[LootUnstuck] POSITION READ FAILED stage={stage} source={PlayerPositionSource}");
                return (x, y, success);
            }
            catch (Exception ex)
            {
                _log($"[LootUnstuck] POSITION READ FAILED stage={stage} source={PlayerPositionSource} error={ex.GetType().Name}: {ex.Message}");
                return (0f, 0f, false);
            }
        }

        private const string LootPositionXSource =
            "GetLootPositionX(playerBase+XOffset, short; 0 also returned when read fails)";

        private const string PlayerPositionSource =
            "GetPlayerPosition(playerBase+X/YOffset, short; separate diagnostic read)";

        private static string FormatDiagnosticPosition(bool success, float x, float y)
        {
            if (!success)
                return "<unavailable>";

            return $"({x.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}," +
                   $"{y.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)})";
        }

        // DISABLED — spam spacebar in CollectionClick instead.
        // private void PixelScanUnderChar()
        // {
        //     int refX = _referenceClientOriginX;
        //     int refY = _referenceClientOriginY;
        //
        //     // Convert hardcoded screen-absolute → bitmap-local, then clamp.
        //     int xStart = Math.Clamp(BotConstants.Loot.UnderCharScanStartX - refX, 0, Math.Max(_clientWidth - 1, 0));
        //     int xEnd   = Math.Clamp(BotConstants.Loot.UnderCharScanEndX   - refX, 0, Math.Max(_clientWidth, 0));
        //     int yStart = Math.Clamp(BotConstants.Loot.UnderCharScanStartY - refY, 0, Math.Max(_clientHeight - 1, 0));
        //     int yEnd   = Math.Clamp(BotConstants.Loot.UnderCharScanEndY   - refY, 0, Math.Max(_clientHeight, 0));
        //
        //     for (int x = xStart; x < xEnd; x += BotConstants.Loot.UnderCharScanStepX)
        //     {
        //         for (int y = yStart; y < yEnd; y += BotConstants.Loot.UnderCharScanStepY)
        //         {
        //             WaitMouseInPosition(x, y);
        //             if (_memoryService.IsLootMouseOver())
        //             {
        //                 CollectionClick();
        //                 return;
        //             }
        //         }
        //     }
        // }

        private bool IsItemCalibrationProbe =>
            _itemCalibration is { IsActive: true } || _itemCalibrationTrialValue.HasValue;

        private Point WaitMouseInPosition(
            int bitmapLocalX, int bitmapLocalY, LootCandidateKind candidateKind)
        {
            // Clamp to actual client area as safety net.
            int clampedX = Math.Clamp(bitmapLocalX, 0, Math.Max(_clientWidth - 1, 0));
            int clampedY = Math.Clamp(bitmapLocalY, 0, Math.Max(_clientHeight - 1, 0));
            var (screenX, screenY) = BitmapLocalToScreen(clampedX, clampedY);
            MouseOperations.SetCursorPositionAbsolute(screenX, screenY);

            // The client updates its mouseover memory asynchronously. The previous
            // normal-loot value (1 ms) was too short — eight moves completed in ~22 ms
            // without ever observing the updated state.
            int settleMs = MouseOverSettleMsForCandidate(candidateKind);
            if (IsItemCalibrationProbe)
                settleMs = Math.Max(settleMs, BotConstants.Delays.ItemCalibrationMouseOverSettleMs);
            _scanToken.WaitHandle.WaitOne(settleMs);
            return new Point(screenX, screenY);
        }

        /// <summary>
        /// Reads the calibrated "loot under cursor" indicator after the cursor has
        /// settled. Normal loot re-reads a negative result a bounded number of
        /// times so a late asynchronous mouseover update is not recorded as a miss.
        /// A read from a previous cursor position is never reused: each probe waits for
        /// its own settle first and then reads the live memory value again.
        /// </summary>
        private int? WaitForLootMouseOver(LootCandidateKind candidateKind, Point probeCursor)
        {
            int currentValue = BotConstants.GameMagicValues.LootMouseOverValue;
            int? trialValue = _itemCalibrationTrialValue;
            bool useCurrentValue = !_rejectedItemMouseOverValues.Contains(currentValue);

            int? ReadMatch()
            {
                if (useCurrentValue && IsLootMouseOverAt(probeCursor, currentValue))
                    return currentValue;
                if (trialValue is int candidate && IsLootMouseOverAt(probeCursor, candidate))
                    return candidate;
                return null;
            }

            if (ReadMatch() is int matchedValue)
                return matchedValue;
            if (!UsesExtraMouseOverPolls(candidateKind))
                return null;

            int pollMs = IsItemCalibrationProbe
                ? BotConstants.Delays.ItemCalibrationMouseOverExtraPollMs
                : BotConstants.Delays.NormalLootMouseOverExtraPollMs;
            for (int poll = 0; poll < BotConstants.Delays.NormalLootMouseOverExtraPolls; poll++)
            {
                if (_scanToken.WaitHandle.WaitOne(pollMs))
                    return null;
                if (ReadMatch() is int retryValue)
                    return retryValue;
            }
            return null;
        }

        private bool IsLootMouseOverAt(Point probeCursor, int expectedValue)
            => IsCursorAtLootProbe(probeCursor) &&
               _memoryService.IsLootMouseOver(expectedValue) &&
               IsCursorAtLootProbe(probeCursor);

        protected virtual bool IsCursorAtLootProbe(Point probeCursor)
            => MouseOperations.TryGetCursorPosition(out int x, out int y) &&
               x == probeCursor.X && y == probeCursor.Y;

        protected virtual void SendLootMouseEvent(MouseOperations.MouseEventFlags flags)
            => MouseOperations.MouseEvent(flags);

        private int GetPositionX()
        {
             return _memoryService.GetLootPositionX();
        }
    }
}
