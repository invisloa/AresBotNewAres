using DriverScanTester.Models;
using DriverScanTester.PointerScan;
using DriverScanTester.Services;

using DriverScanTester.Utils;
using DriverScanTester.Views;
using Microsoft.Win32.SafeHandles;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Threading;
using Application = System.Windows.Application;
using System.Threading.Tasks;

namespace DriverScanTester.ViewModels
{
    public sealed class MainViewModel : BaseViewModel
    {
        // ---------- UI state ----------
        private bool _isByte = true;
        private bool _isShort;
        private bool _isCLong;  // NEW: C long (4 bytes on Windows)
        private bool _isLong;   // 64-bit
        private string _pidText = "";
        private string _valueScanText = "";
        private string _rangeCenterText = string.Empty;
        private string _rangeRadiusText = string.Empty;
        private string _pointerTargetText = string.Empty;
        private string _logText = "";
        private readonly Queue<string> _logLines = new();
        private const int MaxLogLines = 500;
        private readonly object _logLock = new();
        private string _botTargetXText = "766";
        private string _botTargetYText = "190";
        private string _subScan1Text = "";
        private string _subScan2Text = "";
        private MovementPrecision _selectedPrecision = MovementPrecision.Medium;
        private BotMode _selectedBotMode = BotMode.OnlyMove;
        private bool _stopOnOtherPlayerDetected = true;
        private LoginCharacter _selectedLoginCharacter = LoginCharacter.Knight;

        /// <summary>Character the automatic launcher login should use.</summary>
        public LoginCharacter SelectedLoginCharacter
        {
            get => _selectedLoginCharacter;
            set
            {
                if (!SetProperty(ref _selectedLoginCharacter, value))
                    return;

                OnPropertyChanged(nameof(IsKnightLoginSelected));
                OnPropertyChanged(nameof(IsArcherLoginSelected));
                OnPropertyChanged(nameof(IsMageLoginSelected));
                OnPropertyChanged(nameof(IsMageAlliLoginSelected));
                OnPropertyChanged(nameof(IsEmpSpearLoginSelected));
            }
        }

        public bool IsKnightLoginSelected
        {
            get => _selectedLoginCharacter == LoginCharacter.Knight;
            set
            {
                if (value)
                    SelectedLoginCharacter = LoginCharacter.Knight;
            }
        }

        public bool IsArcherLoginSelected
        {
            get => _selectedLoginCharacter == LoginCharacter.Archer;
            set
            {
                if (value)
                    SelectedLoginCharacter = LoginCharacter.Archer;
            }
        }

        public bool IsMageLoginSelected
        {
            get => _selectedLoginCharacter == LoginCharacter.Mage;
            set
            {
                if (value)
                    SelectedLoginCharacter = LoginCharacter.Mage;
            }
        }

        public bool IsMageAlliLoginSelected
        {
            get => _selectedLoginCharacter == LoginCharacter.MageAlli;
            set
            {
                if (value)
                    SelectedLoginCharacter = LoginCharacter.MageAlli;
            }
        }

        public bool IsEmpSpearLoginSelected
        {
            get => _selectedLoginCharacter == LoginCharacter.EmpSpear;
            set
            {
                if (value)
                    SelectedLoginCharacter = LoginCharacter.EmpSpear;
            }
        }

        public MovementPrecision SelectedPrecision
        {
            get => _selectedPrecision;
            set => SetProperty(ref _selectedPrecision, value);
        }

        public BotMode SelectedBotMode
        {
            get => _selectedBotMode;
            set => SetProperty(ref _selectedBotMode, value);
        }

        /// <summary>When enabled, a confirmed other-player marker stops the bot and returns it to the city.</summary>
        public bool StopOnOtherPlayerDetected
        {
            get => _stopOnOtherPlayerDetected;
            set => SetProperty(ref _stopOnOtherPlayerDetected, value);
        }

        public bool IsByte
        {
            get => _isByte;
            set
            {
                if (SetProperty(ref _isByte, value) && value)
                {
                    IsShort = false;
                    IsCLong = false;
                    IsLong = false;
                }
            }
        }

        public bool IsShort
        {
            get => _isShort;
            set
            {
                if (SetProperty(ref _isShort, value) && value)
                {
                    IsByte = false;
                    IsCLong = false;
                    IsLong = false;
                }
            }
        }

        public bool IsCLong   // NEW: 32-bit C long
        {
            get => _isCLong;
            set
            {
                if (SetProperty(ref _isCLong, value) && value)
                {
                    IsByte = false;
                    IsShort = false;
                    IsLong = false;
                }
            }
        }

        public bool IsLong    // 64-bit
        {
            get => _isLong;
            set
            {
                if (SetProperty(ref _isLong, value) && value)
                {
                    IsByte = false;
                    IsShort = false;
                    IsCLong = false;
                }
            }
        }

        public string PidText
        {
            get => _pidText;
            set => SetProperty(ref _pidText, value);
        }

        public string ValueScanText
        {
            get => _valueScanText;
            set => SetProperty(ref _valueScanText, value);
        }

        public string RangeCenterText
        {
            get => _rangeCenterText;
            set => SetProperty(ref _rangeCenterText, value);
        }

        public string RangeRadiusText
        {
            get => _rangeRadiusText;
            set => SetProperty(ref _rangeRadiusText, value);
        }

        public string PointerTargetText
        {
            get => _pointerTargetText;
            set => SetProperty(ref _pointerTargetText, value);
        }

        public string LogText
        {
            get => _logText;
            private set => SetProperty(ref _logText, value);
        }

        public string BotTargetXText
        {
            get => _botTargetXText;
            set => SetProperty(ref _botTargetXText, value);
        }

        public string BotTargetYText
        {
            get => _botTargetYText;
            set => SetProperty(ref _botTargetYText, value);
        }

        public string SubScan1Text
        {
            get => _subScan1Text;
            set => SetProperty(ref _subScan1Text, value);
        }

        public string SubScan2Text
        {
            get => _subScan2Text;
            set => SetProperty(ref _subScan2Text, value);
        }

        // ---------- Commands ----------
        public ICommand AttachCommand { get; }
        public ICommand SameAsOriginalCommand { get; }
        public ICommand FirstScanCommand { get; }
        public ICommand FirstScanNotEqualCommand { get; }

        public ICommand IncreasedCommand { get; }
        public ICommand DecreasedCommand { get; }
        public ICommand NotChangedCommand { get; }
        public ICommand ChangedCommand { get; }
        public ICommand NotEqualCommand { get; }
        public ICommand ShowLockWindowCommand { get; }
        public ICommand ShowSearchAddressCommand { get; }
        public ICommand ShowHexWindowCommand { get; }
        public ICommand SubScanEqualsCommand { get; }
        public ICommand SubScanNotEqualsCommand { get; }
        public ICommand SubScan1Command { get; }
        public ICommand SubScan2Command { get; }
        public ICommand ShowMatchesCommand { get; }
        public ICommand PointerScanCommand { get; }
        public ICommand RunBotCommand { get; }
        public ICommand OpenPathEditorCommand { get; }
        public ICommand OpenBotWindowCommand { get; }
        public ICommand OpenPixelDetectionTestingCommand { get; }
        public ICommand ClearLogCommand { get; }
        public ICommand CaptureNpcMouseOverCommand { get; }
        public ICommand CaptureItemMouseOverCommand { get; }

        public delegate bool DriverWriteDelegate(uint pid, ulong remoteAddr, byte[] src, out uint wrote);
        // ---------- Driver plumbing ----------
        private PointerScanner? _pointerScanner;
        private IMemoryReader? _pointerReader;

        private const int PAGE_SIZE = 0x1000;
        private const string DEVICE_PATH = @"\\.\SexyDriver";
        private static readonly TimeSpan DriverServiceStartTimeout = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan DriverServiceStopTimeout = TimeSpan.FromSeconds(5);

        // 1 MiB bitmap => up to 8 Mi elements per call (elem = byte/short/clong/long64).
        private const int MAX_BITMAP_BYTES = 1 << 20; // must mirror driver

        private SafeFileHandle _hDevice;
        private nint _hProcess = nint.Zero;
        private uint _attachedPid;
        private ChatMonitorService? _chatMonitor;

        public TimeSpan ChatPollingInterval { get; set; } =
            TimeSpan.FromMilliseconds(BotConstants.Chat.DefaultPollingIntervalMs);

        public bool TryDequeueMovementDesync(out MovementDesyncInfo result)
        {
            var monitor = Volatile.Read(ref _chatMonitor);
            if (monitor != null)
                return monitor.TryDequeueMovementDesync(out result);

            result = null!;
            return false;
        }
        private AresProcessIdentity? _attachedGameClient;
        private bool _isAttached;
        public bool IsAttached => _isAttached;
        private volatile short _attachedHpThreshold = BotConstants.HealMana.HpThreshold;

        /// <summary>
        /// Raised after every attach/detach transition with the new state. Lets windows
        /// opened while detached (Bot panel, Path/editor) refresh their command states and
        /// "not attached" banners without polling.
        /// </summary>
        public event Action<bool>? AttachmentChanged;

        /// <summary>
        /// Late-bound game access handed to windows that must keep working while the game
        /// is not attached (Bot Control Panel, Path/Profile editor). Every member reads the
        /// CURRENT attachment state, so a window opened offline starts working the moment
        /// the user attaches — no reopen and no stale PID.
        /// </summary>
        public BotGameAccess GameAccess { get; }

        /// <summary>
        /// Independent movement-synchronization experiment runner. It is owned here (not
        /// by the Bot window) so global Stop All and every normal-bot start path can
        /// enforce exclusive input ownership and shutdown cleanup.
        /// </summary>
        public MovementSynchronizationDiagnosticService MovementDiagnostic { get; }

        public string HpPotionUseThresholdText => IsAttached ? _attachedHpThreshold.ToString() : "--";
        public string ManaPotionUseThresholdText => IsAttached ? HealManaThreshold2.ToString() : "--";
        private int _cachedPointerSize; // 0 => unknown (lazy init)

        private readonly struct ScanWindow
        {
            public bool Enabled { get; }
            public ulong Start { get; }
            public ulong EndExclusive { get; }

            public ScanWindow(ulong start, ulong endExclusive)
            {
                Enabled = true;
                Start = start;
                EndExclusive = endExclusive;
            }
        }

        // ---------- Baseline + progressive candidates ----------
        // ORIGINAL baseline (never mutated after creation). pageBase -> 4096 bytes
        private readonly Dictionary<ulong, byte[]> _userSnapshot = new();

        // Progressive candidates: pageBase -> bitmap sized to (PAGE_SIZE / elemSize)/8
        private readonly Dictionary<ulong, byte[]> _candidates = new();

        // Managed fallback baseline (used when the driver lacks 32-bit support)
        private readonly Dictionary<ulong, byte[]> _managedBaseline = new();
        private bool _driverSupportsCLong = true;
        private bool _loggedClongFallback;

        private enum RelOp { Increased, Decreased }

        // ---------- Element-size helpers ----------
        private int ElemSize => IsLong ? 8 : (IsCLong ? 4 : (IsShort ? 2 : 1));
        private uint ElemFlag => IsLong
            ? Flags.SCAN_ELEM_LONG64
            : (IsCLong ? Flags.SCAN_ELEM_CLONG
                       : (IsShort ? Flags.SCAN_ELEM_SHORT : Flags.SCAN_ELEM_BYTE));
        private int PageElemCount => PAGE_SIZE / ElemSize;
        private int PageBitmapBytes => (PageElemCount + 7) / 8;
        private ulong MaxScanChunkBytesForCurrentElem => (ulong)MAX_BITMAP_BYTES * 8UL * (ulong)ElemSize; // fits bitmap output per call
        private string CurrentElementLabel => IsByte ? "byte" : (IsShort ? "short" : (IsCLong ? "int32" : "long64"));
        private bool UseManagedBaseline => IsCLong && !_driverSupportsCLong;

        public MainViewModel() : this(recoveryFactory: null)
        {
        }

        internal MainViewModel(Func<GameCrashRecoveryService>? recoveryFactory, Action? showDriverUnavailableError = null)
        {
            GameAccess = new BotGameAccess(
                isAttached: () => _isAttached,
                getPid: () => _attachedPid,
                getPointerSize: GetPointerSize,
                getModuleBase: ResolveAresModuleBase,
                readMemory: (pid, address, buffer, _) => DriverRead(pid, address, buffer, out _));

            MovementDiagnostic = new MovementSynchronizationDiagnosticService(
                log: AppendBotLog,
                isAttached: () => _isAttached,
                getPid: () => _attachedPid,
                createMemoryService: CreateMovementDiagnosticMemoryService,
                focusGame: FocusGameWindow,
                getConflictReason: GetMovementDiagnosticConflictReason);

            _gameClientStartupService = new GameClientStartupService(AppendBotLog);
            _recoveryFactory = recoveryFactory;
            _showDriverUnavailableError = showDriverUnavailableError ?? ShowDriverUnavailableError;

            _classTimer.Tick += (_, _) => UpdateCharacterSelection();
            AttachCommand = new RelayCommand(_ => Attach(), _ => true);

            // IMPORTANT: this command now does a compare vs ORIGINAL, then returns to "last-scan" mode.
            SameAsOriginalCommand = new RelayCommand(_ => CompareWithOriginal(), _ => _isAttached);

            FirstScanCommand = new RelayCommand(_ => FirstScan(), _ => _isAttached);
            FirstScanNotEqualCommand = new RelayCommand(_ => LogUnsupported("First ≠ (use filters after first scan)"), _ => _isAttached);

            IncreasedCommand = new RelayCommand(_ => FilterRelative(RelOp.Increased), _ => _isAttached);
            DecreasedCommand = new RelayCommand(_ => FilterRelative(RelOp.Decreased), _ => _isAttached);

            NotChangedCommand = new RelayCommand(_ => CachedCompare(eq: true), _ => _isAttached);
            ChangedCommand = new RelayCommand(_ => CachedCompare(eq: false), _ => _isAttached);
            NotEqualCommand = new RelayCommand(_ => CachedCompare(eq: false), _ => _isAttached);

            SubScanEqualsCommand = new RelayCommand(_ => SubScanEqualsConstant(), _ => _isAttached);
            SubScanNotEqualsCommand = new RelayCommand(_ => SubScanNotEqualsConstant(), _ => _isAttached);
            SubScan1Command = new RelayCommand(_ => SubScan1(), _ => _isAttached);
            SubScan2Command = new RelayCommand(_ => SubScan2(), _ => _isAttached);
            ShowMatchesCommand = new RelayCommand(_ => ShowMatches(), _ => _isAttached && _candidates.Count > 0);
            ShowLockWindowCommand = new RelayCommand(_ => ShowLockWindow(), _ => _isAttached);
            ShowSearchAddressCommand = new RelayCommand(_ => ShowSearchAddressWindow(), _ => _isAttached);
            ShowHexWindowCommand = new RelayCommand(_ => ShowHexWindow(), _ => _isAttached);
            PointerScanCommand = new RelayCommand(_ => OpenPointerScanFromMain(), _ => _isAttached && _pointerScanner != null);
            RunBotCommand = new RelayCommand(_ => ToggleMovementBot(), _ => _isAttached);
            // The bot panel and the path/profile editor are offline tools: paths and
            // profiles are plain JSON files, so they can be viewed and edited without a
            // game session. Game-dependent buttons inside them stay disabled until Attach.
            OpenPathEditorCommand = new RelayCommand(_ => OpenPathEditor(), _ => true);
            OpenBotWindowCommand = new RelayCommand(_ => OpenBotWindow(), _ => true);
            OpenPixelDetectionTestingCommand = new RelayCommand(_ => OpenPixelDetectionTestingWindow(), _ => _isAttached);
            ClearLogCommand = new RelayCommand(_ => ClearLog(), _ => true);
            CaptureNpcMouseOverCommand = new RelayCommand(_ => CaptureNpcMouseOver(), _ => _isAttached);
            CaptureItemMouseOverCommand = new RelayCommand(_ => CaptureItemMouseOver(), _ => _isAttached);

            // Restore the last mouseover calibration ('Mouseover NPC' / 'Mouseover Item')
            // from disk so the bot works without re-calibrating after an app restart.
            LoadSavedMouseCalibration();

            PauseController.PauseChanged += paused =>
            {
                System.Windows.Application.Current?.Dispatcher?.Invoke(() =>
                {
                    OnPropertyChanged(nameof(IsBotPaused));
                    OnPropertyChanged(nameof(IsWorkflowRunning));
                    OnPropertyChanged(nameof(WorkflowPhaseText));
                });
            };

            // Session statistics shown in the Bot Control Panel. The sampler keeps
            // running while the panel is closed; paused time is not counted as work.
            BotStatisticsService.Instance.Configure(
                () => _isMovementBotRunning || _isLootBotRunning || _isHealManaBotRunning || IsWorkflowRunning,
                () => PauseController.IsPaused);
        }

        /// <summary>
        /// Loads the mouseover calibration saved by <see cref="CaptureNpcMouseOver"/> /
        /// <see cref="CaptureItemMouseOver"/> (SellerPointedValue / LootMouseOverValue)
        /// and applies it to the running services. Re-calibration is only needed when
        /// the saved value stops matching (e.g. the seller scan can no longer find the NPC).
        /// </summary>
        private void LoadSavedMouseCalibration()
        {
            if (!MouseCalibrationStore.Load(out int sellerValue, out int lootValue))
                return;

            if (sellerValue != 0)
                ItemSellerService.SellerPointedValue = sellerValue;
            if (lootValue != 0)
                BotConstants.GameMagicValues.LootMouseOverValue = lootValue;

            AppendLog($"[Calibration] Loaded saved mouseover calibration from {MouseCalibrationStore.FilePath}: SellerPointedValue={ItemSellerService.SellerPointedValue} (0x{(uint)ItemSellerService.SellerPointedValue:X8}), LootMouseOverValue={BotConstants.GameMagicValues.LootMouseOverValue} (0x{(uint)BotConstants.GameMagicValues.LootMouseOverValue:X8}). Re-calibrate only if the seller scan stops matching.");
        }

        public void OpenPathEditorInternal() => OpenPathEditor();

        private sealed class HealManaThresholdInitializationResult
        {
            public List<string> LogLines { get; } = new();
        }

        /// <summary>
        /// Reads the player's maximum stats after attaching. Retries briefly for
        /// login/map transitions, then independently initializes each value that was
        /// successfully read while retaining the other current threshold.
        /// </summary>
        private async Task<HealManaThresholdInitializationResult> InitializeHealManaThresholdsFromPlayer(
            CancellationToken token)
        {
            const int maxAttempts = 4;
            const int retryDelayMs = 300;
            var result = new HealManaThresholdInitializationResult();
            int? maxHp = null;
            int? maxMana = null;

            if (!_isAttached)
            {
                result.LogLines.Add("[HealMana] Automatic max-stat initialization unavailable: game is not attached; no memory reads attempted.");
            }
            else
            {
                for (int attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    token.ThrowIfCancellationRequested();
                    ulong moduleBase = 0;
                    try
                    {
                        moduleBase = FindModuleInScanner("Ares.exe", false);
                        if (moduleBase == 0 && _pointerScanner != null)
                        {
                            _pointerScanner.RefreshModules();
                            moduleBase = FindModuleInScanner("Ares.exe", true);
                        }
                    }
                    catch (Exception ex)
                    {
                        result.LogLines.Add($"[HealMana] Max-stat attempt {attempt}/{maxAttempts}: Ares.exe module lookup failed: {ex.Message}.");
                    }

                    if (moduleBase == 0)
                    {
                        ulong unresolvedPlayerPtrAddress = BotConstants.MemoryOffsets.PlayerPtr;
                        result.LogLines.Add(
                            $"[HealMana] Max-stat attempt {attempt}/{maxAttempts}: Ares.exe module base=0x0 (unresolved); " +
                            $"PlayerPtr address=0x{unresolvedPlayerPtrAddress:X} (not read); playerBase=unresolved; " +
                            $"MaxHp final address=unresolved (playerBase + 0x{BotConstants.MemoryOffsets.MaxHp:X}, not read); " +
                            $"MaxMana final address=unresolved (playerBase + 0x{BotConstants.MemoryOffsets.MaxMp:X}, not read).");
                    }
                    else
                    {
                        try
                        {
                            var memoryService = new GameMemoryService(
                                _attachedPid,
                                DriverRead,
                                DriverWrite,
                                moduleBase,
                                GetPointerSize(),
                                AppendLog);
                            MaxHpManaReadResult read = await Task.Run(memoryService.GetMaxHpMana);
                            result.LogLines.Add(FormatMaxHpManaReadDiagnostic(attempt, maxAttempts, read));

                            // Keep the first valid value for each stat and retry only to
                            // fill a missing value; thresholds are applied after retries finish.
                            if (maxHp == null && read.MaxHpReadSucceeded && read.MaxHp > 0)
                                maxHp = read.MaxHp;
                            if (maxMana == null && read.MaxManaReadSucceeded && read.MaxMana > 0)
                                maxMana = read.MaxMana;
                        }
                        catch (Exception ex)
                        {
                            ulong playerPtrAddress = moduleBase + BotConstants.MemoryOffsets.PlayerPtr;
                            result.LogLines.Add(
                                $"[HealMana] Max-stat attempt {attempt}/{maxAttempts}: Ares.exe module base=0x{moduleBase:X}; " +
                                $"PlayerPtr address=0x{playerPtrAddress:X}; playerBase unresolved; " +
                                $"MaxHp final address unresolved (playerBase + 0x{BotConstants.MemoryOffsets.MaxHp:X}); " +
                                $"MaxMana final address unresolved (playerBase + 0x{BotConstants.MemoryOffsets.MaxMp:X}); read threw: {ex.Message}.");
                        }
                    }

                    if (maxHp.HasValue && maxMana.HasValue)
                        break;
                    if (attempt < maxAttempts)
                        await Task.Delay(retryDelayMs, token);
                }
            }

            token.ThrowIfCancellationRequested();
            if (maxHp.HasValue)
            {
                short hpThreshold = CalculateHpPotionThreshold(maxHp.Value);
                _attachedHpThreshold = hpThreshold;
                OnPropertyChanged(nameof(HpPotionUseThresholdText));
                result.LogLines.Add($"[HealMana] Max HP read: {maxHp.Value} -> threshold {hpThreshold}.");
            }
            else
            {
                result.LogLines.Add($"[HealMana] HP automatic initialization FAILED — using fallback threshold {_attachedHpThreshold}.");
            }

            if (maxMana.HasValue)
            {
                short manaThreshold = (short)Math.Clamp(
                    (int)Math.Round(maxMana.Value * BotConstants.HealMana.MpThresholdFraction),
                    0,
                    short.MaxValue);
                HealManaThreshold2 = manaThreshold;
                result.LogLines.Add($"[HealMana] Max Mana read: {maxMana.Value} -> threshold {manaThreshold}.");
            }
            else
            {
                result.LogLines.Add($"[HealMana] Mana automatic initialization FAILED — retaining fallback/current value {HealManaThreshold2}.");
            }

            return result;
        }

        private static short CalculateHpPotionThreshold(int maxHp)
            => (short)Math.Clamp((int)Math.Round(maxHp * BotConstants.HealMana.HpThresholdFraction),
                0, short.MaxValue);

        // Max HP may be unavailable at attach while the character is still loading.
        // Read once when healing starts, after the character has loaded.
        private Func<short> CreateHpPotionThresholdProvider(GameMemoryService memoryService)
        {
            bool initialized = false;
            uint attachedPid = _attachedPid;
            return () =>
            {
                if (initialized || !_isAttached || _attachedPid != attachedPid)
                    return _attachedHpThreshold;

                initialized = true;
                MaxHpManaReadResult stats = memoryService.GetMaxHpMana();
                if (!stats.MaxHpReadSucceeded || stats.MaxHp <= 0)
                    return _attachedHpThreshold;

                short threshold = CalculateHpPotionThreshold(stats.MaxHp);
                if (threshold != _attachedHpThreshold)
                {
                    _attachedHpThreshold = threshold;
                    Application.Current?.Dispatcher?.InvokeAsync(() =>
                        OnPropertyChanged(nameof(HpPotionUseThresholdText)));
                    AppendBotLog($"[HealMana] Max HP read: {stats.MaxHp} -> threshold {threshold}.");
                }

                return _attachedHpThreshold;
            };
        }

        private static string FormatMaxHpManaReadDiagnostic(int attempt, int maxAttempts, MaxHpManaReadResult read)
        {
            string pointerStatus = read.PlayerPointerReadSucceeded ? "read succeeded" : "read FAILED";
            string playerBase = read.PlayerPointerReadSucceeded ? $"0x{read.PlayerBase:X}" : "unresolved";
            string maxHpAddress = read.PlayerBaseResolved
                ? $"0x{read.MaxHpAddress:X}"
                : $"unresolved (playerBase + 0x{BotConstants.MemoryOffsets.MaxHp:X})";
            string maxManaAddress = read.PlayerBaseResolved
                ? $"0x{read.MaxManaAddress:X}"
                : $"unresolved (playerBase + 0x{BotConstants.MemoryOffsets.MaxMp:X})";
            string maxHpStatus = read.MaxHpReadSucceeded
                ? $"read succeeded, Int16={read.MaxHp}, raw=0x{unchecked((ushort)read.MaxHp):X4}"
                : "read FAILED";
            string maxManaStatus = read.MaxManaReadSucceeded
                ? $"read succeeded, Int16={read.MaxMana}, raw=0x{unchecked((ushort)read.MaxMana):X4}"
                : "read FAILED";

            return $"[HealMana] Max-stat attempt {attempt}/{maxAttempts}: Ares.exe module base=0x{read.ModuleBase:X}; " +
                   $"PlayerPtr address=0x{read.PlayerPointerAddress:X} ({pointerStatus}); resolved playerBase={playerBase}; " +
                   $"MaxHp final address={maxHpAddress}, {maxHpStatus}; " +
                   $"MaxMana final address={maxManaAddress}, {maxManaStatus}.";
        }

        private void OpenBotWindow()
        {
            if (_botWindow != null)
            {
                if (_botWindow.WindowState == WindowState.Minimized)
                    _botWindow.WindowState = WindowState.Normal;
                if (!_botWindow.IsVisible)
                    _botWindow.Show();
                _botWindow.Activate();
                _botWindow.Focus();
                return;
            }

            BotViewModel? botVm = null;
            Views.BotWindow? win = null;
            try
            {
                botVm = new BotViewModel(this);
                win = new Views.BotWindow
                {
                    DataContext = botVm,
                    Owner = Application.Current?.MainWindow
                };

                _botWindow = win;
                // The Bot window no longer owns the log: BotLogService keeps the history
                // and the file log alive while the panel is closed (and while detached).
                win.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_botWindow, win))
                        _botWindow = null;
                    botVm.Dispose();
                    if (!_gameAutomationShuttingDown)
                        StopAllActions("bot panel closed");
                };
                win.Show();
            }
            catch (Exception ex)
            {
                if (win != null && ReferenceEquals(_botWindow, win))
                    _botWindow = null;
                botVm?.Dispose();
                AppendLog("OpenBotWindow error: " + ex.Message);
            }
        }

        /// <summary>
        /// Opens the Camera Calibration window. Creates a temporary
        /// <see cref="GameMemoryService"/> so the live camera-angle read works
        /// even if the bot itself has not been started yet.
        /// </summary>
        private void OpenPathEditor()
        {
            try
            {
                var existingEditor = Application.Current?.Windows.OfType<PathEditorWindow>().FirstOrDefault();
                if (existingEditor != null)
                {
                    if (existingEditor.WindowState == WindowState.Minimized)
                        existingEditor.WindowState = WindowState.Normal;
                    existingEditor.Activate();
                    return;
                }

                // Paths/profiles are plain JSON files: the editor opens without a game
                // session. Its live reads (capture position, camera test) are late-bound
                // through GameAccess and simply report "attach first" while detached.
                var vm = new PathEditorViewModel(GameAccess, AppendBotLog);
                vm.OnRunPath += (path, loop) =>
                {
                    if (!_isAttached)
                    {
                        AppendBotLog("[Path Editor] Attach to the game before running a path.");
                        return;
                    }

                    // Start bot with this path
                    StartBotWithPath(path, loop, vm.SegmentName);
                };
                vm.OnStopBot += () => StopAllBotsInternal();

                var win = new Views.PathEditorWindow
                {
                    DataContext = vm,
                    Owner = Application.Current?.MainWindow
                };
                win.Show();
            }
            catch (Exception ex)
            {
                AppendLog("OpenPathEditor error: " + ex.Message);
            }
        }

        private void StartBotWithPath(List<DriverScanTester.Services.Waypoint> path, bool loop, string routeLabel)
        {
            if (!_isAttached)
            {
                AppendBotLog("[Path Editor] Attach to the game before running a path.");
                return;
            }

            if (BlockNormalActionForMovementDiagnostic("Run This Path"))
                return;

            // 1. Stop existing standalone runtimes and close their camera session
            // before a replacement session is created. The previous movement/loot (and
            // heal) tasks must have completed their captured cleanup; otherwise this
            // launch is rejected and the user can retry once they finish. A workflow may
            // not be replaced at all. The replacement session is created under the
            // shared startup gate so standalone-loot startup cannot interleave.
            ulong baseAddr;
            GameMemoryService memoryService;
            lock (_cameraRuntimeStartupGate)
            {
                if (!TryPrepareReplacementCameraSession("Run This Path"))
                    return;

                // 2. Resolve base
                baseAddr = FindModuleInScanner("Ares.exe", false);
                if (baseAddr == 0)
                {
                    _pointerScanner?.RefreshModules();
                    baseAddr = FindModuleInScanner("Ares.exe", true);
                }

                memoryService = new GameMemoryService(_attachedPid, DriverRead, DriverWrite, baseAddr, GetPointerSize(), AppendBotLog);
                if (WKeyCameraController.HasActiveSession(_attachedPid, baseAddr))
                {
                    AppendBotLog("[Path Editor] Run This Path rejected: another camera session is still active. Retry after its cleanup finishes.");
                    return;
                }
                try
                {
                    _wKeyCameraController = new WKeyCameraController(memoryService, AppendBotLog);
                }
                catch (InvalidOperationException ex)
                {
                    AppendBotLog($"[Path Editor] Run This Path rejected: {ex.Message}");
                    return;
                }
            }

            // A previous run may have been stopped while paused — always start unpaused.
            PauseController.Resume();

            // This entry point is invoked from the Path Editor window ("Run This Path"),
            // so the EDITOR — not the game — is the foreground window right now. All
            // movement/potion keys are sent with keybd_event, which delivers input to the
            // foreground window only: without this call W/A/D/1/2/3 land in the editor and
            // the character "ghost-walks" (camera turns via memory writes, position never
            // changes, potions are never consumed).
            FocusGameWindow();

            // 3. Init MovementSystem with path
            if (!float.TryParse(BotTargetXText, out float tx)) tx = 0;
            if (!float.TryParse(BotTargetYText, out float ty)) ty = 0;

            var initialMode = path.Count > 0 ? path[0].Mode : Services.BotMode.OnlyMove;
            var pathLoader = new SavedPathLoader(AppendBotLog);
            var profile = _workflowCoordinator?.ActiveProfile ?? new BotProfile();
            var itemSeller = new ItemSellerService(memoryService, AppendBotLog, _wKeyCameraController);
            var waypointRecoveryExecutor = new WaypointRecoveryExecutor(
                memoryService,
                pathLoader,
                itemSeller,
                profile,
                AppendBotLog,
                FocusGameWindow,
                wKeyCameraController: _wKeyCameraController,
                pauseController: PauseController);
            Interlocked.Exchange(ref _gameFailureStopHandled, 0);
            Interlocked.Exchange(ref _standalonePlayerDeathHandled, 0);
            _movementSystem = new MovementSystem(
                memoryService,
                AppendBotLog,
                tx,
                ty,
                SelectedPrecision,
                path,
                initialMode,
                loop,
                waypointRecoveryExecutor: waypointRecoveryExecutor,
                wKeyCameraController: _wKeyCameraController)
            {
                PauseController = PauseController,
                MobGroupingPausePredicate = () => PauseController.IsPaused,
                OnGameUnresponsiveDetected = reason => HandleGameConnectionFailure(reason, movementDerived: true),
                RouteLabel = routeLabel,
                DequeueMovementDesync = TryDequeueMovementDesync,
                // "Run This Path" is a standalone run: the path's own waypoints carry the
                // path-level disable policy. No loaded profile setting is projected onto it.
                DisableAllLootOverride = false
            };
            
            _movementBotCts = new CancellationTokenSource();
            _isMovementBotRunning = true;
            var token = _movementBotCts.Token;
            MovementSystem movementForTask = _movementSystem!;
            WKeyCameraController cameraControllerForTask = _wKeyCameraController!;

            _movementBotTask = Task.Run(() => MovementBotLoop(token, movementForTask, cameraControllerForTask), token);
            AppendBotLog($"Bot started with Custom Route ({path.Count} points). Loop: {loop}");

            // 4. Start Heal/Mana with the max-HP threshold.
            _healManaSystem = new HealManaSystem(memoryService, AppendBotLog, CreateHpPotionThresholdProvider(memoryService))
            {
                PlayerDeathDetected = HandleStandalonePlayerDeath
            };
            _healManaBotCts = new CancellationTokenSource();
            _isHealManaBotRunning = true;
            var hmToken = _healManaBotCts.Token;
            _healManaBotTask = Task.Run(() => HealManaBotLoop(hmToken), hmToken);
            AppendBotLog("Heal/Mana Bot started.");

            // 5. Start Loot — skipped entirely for OnlyMove-only paths (mandatory move: no loot/attack).
            // Heal stays always on (step 4, separate task). Mixed paths still start loot,
            // but LootBotLoop + MovementSystem suspend it while an OnlyMove waypoint is active.
            // MoveAndAttack paths start it too: it runs the SOD/SOP pink-only scan
            // (big region, pink pixels, after each kill) instead of the normal loot cycle.
            bool needsLoot = path.Exists(p => p.Mode == Services.BotMode.MoveAndAttackAndLoot ||
                                              p.Mode == Services.BotMode.MoveAndAttack);
            bool disableAllLootByPath = path.Count > 0 && path.TrueForAll(p => p.DisableAllLoot);
            if (!needsLoot)
            {
                AppendBotLog("Loot Bot not started (OnlyMove-only path — mandatory move, no loot/attack).");
            }
            else if (!_isLootBotRunning)
            {
                _lootSystem = new LootSystem(memoryService, AppendBotLog, GetSharedCameraControllerForLoot())
                {
                    AutomaticLootDisabled = disableAllLootByPath,
                    ShouldIgnoreOtherPlayerMarker = ShouldIgnoreDetectedPlayerMarker,
                    // OnlyMove is mandatory navigation: no other-player scan is allowed.
                    IsPlayerDetectionEnabled = () =>
                        _movementSystem?.IsOtherPlayerDetectionEnabled ?? true
                };
                _lootSystem.ShouldStopOnOtherPlayerMarker = () => StopOnOtherPlayerDetected;
                Interlocked.Exchange(ref _standalonePlayerMarkerStopHandled, 0);
                Interlocked.Exchange(ref _standalonePlayerDeathHandled, 0);
                _lootSystem.OtherPlayerMarkerDetected =
                    () => HandleStandalonePlayerMarkerDetected(memoryService, profile);
                if (_isMovementBotRunning && _movementSystem != null)
                    _movementSystem.LootSystemRef = _lootSystem;

                if (disableAllLootByPath)
                {
                    // Keep the disabled component attached for the existing player-marker
                    // safety callbacks, but start no scanning task at all.
                    AppendBotLog("Loot Bot not started (path disables all automatic loot — including SOD/SOP). Player safety detection stays active.");
                }
                else
                {
                    _lootBotCts = new CancellationTokenSource();
                    _isLootBotRunning = true;
                    var lootToken = _lootBotCts.Token;
                    LootSystem lootForTask = _lootSystem;
                    _lootBotTask = Task.Run(() => LootBotLoop(lootToken, lootForTask), lootToken);
                    AppendBotLog("Loot Bot started.");
                }
            }

            StartGameConnectionMonitor(memoryService);
        }

        /// <summary>
        /// Live other-player ignore policy for the standalone loot systems: the active
        /// waypoint's path-level flags (Ignore Alliance / Ignore Empire saved in the path
        /// file) combined with the global runtime options of the bot window. Falls back to
        /// the global policy when no movement system is running.
        /// </summary>
        private bool ShouldIgnoreDetectedPlayerMarker(PlayerMarkerCandidate candidate)
            => _movementSystem?.ShouldIgnoreOtherPlayerMarker(candidate)
               ?? OtherPlayerIgnoreSettings.ShouldIgnore(candidate);

        private void HandleStandalonePlayerMarkerDetected(GameMemoryService memoryService, BotProfile profile)
        {
            // A delayed detection from a previous combat waypoint must not stop the bot once
            // the active waypoint switched to OnlyMove.
            if (_movementSystem?.IsOtherPlayerDetectionEnabled == false)
            {
                AppendBotLog("[PlayerPixels] Delayed other-player result ignored — the active movement mode is OnlyMove (player detection disabled).");
                return;
            }

            if (Interlocked.Exchange(ref _standalonePlayerMarkerStopHandled, 1) != 0)
                return;

            AppendBotLog("[PlayerPixels] Standalone path detected another player — stopping movement/loot/heal and teleporting to the city. It will stay there until manually restarted.");
            _movementBotCts?.Cancel();
            _lootBotCts?.Cancel();
            _healManaBotCts?.Cancel();
            _movementSystem?.StopMoving();
            _movementSystem?.ReleaseCombatKeys();

            Application.Current?.Dispatcher?.Invoke(() =>
            {
                _isMovementBotRunning = false;
                _isLootBotRunning = false;
                _isHealManaBotRunning = false;
                OnPropertyChanged(nameof(IsMovementBotRunningInternal));
                OnPropertyChanged(nameof(IsLootBotRunningInternal));
                OnPropertyChanged(nameof(IsHealManaBotRunningInternal));
            });

            _ = Task.Run(() => TeleportStandaloneBotToCityAsync(memoryService, profile));
        }

        private async Task TeleportStandaloneBotToCityAsync(GameMemoryService memoryService, BotProfile profile)
        {
            try
            {
                // Let the cancelled movement loop finish its current tick before sending
                // the teleport key, so no movement input races the city transition.
                await Task.Delay(BotConstants.Delays.PathRunnerTickMs * 2);

                if (!memoryService.GetIsInCity())
                {
                    FocusGameWindow();
                    byte vk = (byte)profile.TeleportKey;
                    byte scan = (byte)profile.TeleportScanCode;
                    AppendBotLog($"[PlayerPixels] Pressing town teleport (vk={vk}).");
                    GameInput.keybd_event(vk, scan, 0, 0);
                    await Task.Delay(BotConstants.Delays.TeleportKeyDownMs);
                    GameInput.keybd_event(vk, scan, (uint)GameInput.KEYEVENTF_KEYUP, 0);
                    ScreenshotService.CaptureFullScreen(
                        ScreenshotService.TownPortalsFolder, AppendBotLog, "[PlayerPixels]");

                    bool arrived = false;
                    for (int i = 0; i < BotConstants.Delays.TeleportWaitIterations; i++)
                    {
                        await Task.Delay(BotConstants.Delays.TeleportWaitIterationMs);
                        if (!memoryService.GetIsInCity())
                            continue;
                        arrived = true;
                        break;
                    }

                    if (!arrived)
                        AppendBotLog("[PlayerPixels] City teleport was not confirmed; standalone bots remain stopped.");
                    else
                        await Task.Delay(BotConstants.Delays.PostTeleportUiLoadMs);
                }

                if (memoryService.GetIsInCity())
                    AppendBotLog("[PlayerPixels] In the city. Path-test mode will not repot or resume automatically.");
            }
            catch (Exception ex)
            {
                AppendBotLog($"[PlayerPixels] Standalone city teleport failed: {ex.Message}");
            }
        }

        private void OpenPixelDetectionTestingWindow()
        {
            if (BlockNormalActionForMovementDiagnostic("Open Pixel Detection Testing"))
                return;

            try
            {
                var viewModel = new PixelDetectionTestingViewModel(
                    FocusGameWindow,
                    AppendBotLog,
                    PrepareDetectionTestCamera);
                var window = new Views.PixelDetectionTestingWindow
                {
                    DataContext = viewModel,
                    Owner = Application.Current?.MainWindow
                };
                _pixelDetectionTestingWindow = window;
                window.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_pixelDetectionTestingWindow, window))
                        _pixelDetectionTestingWindow = null;
                };
                window.Show();
            }
            catch (Exception ex)
            {
                AppendBotLog("Open pixel detection testing window error: " + ex.Message);
            }
        }

        private string PrepareDetectionTestCamera(PixelDetectionTestKind testKind)
        {
            if (!_isAttached || _attachedPid == 0)
                throw new InvalidOperationException("Attach to the game before preparing the detection-test camera.");

            ulong moduleBase = FindModuleInScanner("Ares.exe", false);
            if (moduleBase == 0 && _pointerScanner != null)
            {
                _pointerScanner.RefreshModules();
                moduleBase = FindModuleInScanner("Ares.exe", true);
            }
            if (moduleBase == 0)
                throw new InvalidOperationException("Could not resolve the Ares.exe module base for camera setup.");

            short verticalLock = BotConstants.Camera.StationaryVerticalLock;

            var memoryService = new GameMemoryService(
                _attachedPid,
                DriverRead,
                DriverWrite,
                moduleBase,
                GetPointerSize(),
                AppendBotLog);
            short cameraDistance = testKind == PixelDetectionTestKind.OtherPlayerMarkers
                ? BotConstants.Camera.OtherPlayerMarkerScanDistance
                : LootScanCameraSettings.Shared.GetDistance(memoryService.GetCurrentMap(), AppendBotLog);
            bool distanceSet = memoryService.TrySetCameraDistance(cameraDistance);
            bool verticalLockSet = _wKeyCameraController is { IsAcceptingOperations: true }
                ? _wKeyCameraController.TrySetStationaryWhenIdle("manual pixel-detection camera setup")
                : memoryService.TrySetCameraVerticalLock(verticalLock);
            if (!distanceSet || !verticalLockSet)
                throw new InvalidOperationException(
                    $"Camera setup did not verify (distance={distanceSet}, vertical lock={verticalLockSet}).");

            string testName = testKind == PixelDetectionTestKind.OtherPlayerMarkers
                ? "other-player marker"
                : "SOD/SOP loot";
            return $"Camera prepared for {testName} detection: distance={cameraDistance}, vertical angle lock={verticalLock}.";
        }

        public void ShowSearchAddressWindow()
        {
            try
            {
                if (!_isAttached)
                {
                    AppendLog("Attach first.");
                    return;
                }

                var vm = new SearchAddressViewModel(this);
                var win = new Views.SearchAddressWindow
                {
                    DataContext = vm,
                    Owner = Application.Current?.MainWindow
                };
                win.Show();
            }
            catch (Exception ex)
            {
                AppendLog("ShowSearchAddressWindow error: " + ex.Message);
            }
        }

        public void ShowHexWindow()
        {
            try
            {
                if (!_isAttached)
                {
                    AppendLog("Attach first.");
                    return;
                }

                // Create the VM, pass driver read + logger
                var hexVm = new DriverScanTester.ViewModels.HexViewModel(DriverRead, AppendLog)
                {
                    IsAttached = _isAttached,
                    AttachedPid = _attachedPid
                };

                // Seed at 0 by default (user can paste an address); or, if you have a "selected address", use it here.
                hexVm.InitializeAt(0UL, autoRefreshStart: true);

                var win = new DriverScanTester.Views.HexWindow
                {
                    DataContext = hexVm,
                    Title = "Hex Viewer"
                };
                win.Show();
            }
            catch (System.Exception ex)
            {
                AppendLog("ShowHexWindow exception: " + ex.Message);
            }
        }

        private bool DriverWrite(uint pid, ulong remoteAddr, byte[] src, out uint wrote)
        {
            wrote = 0;
            if (!_isAttached || _hDevice == null || _hDevice.IsInvalid || pid == 0)
                return false;

            nint data = Marshal.AllocHGlobal(src.Length);
            try
            {
                Marshal.Copy(src, 0, data, src.Length);

                var req = new Request64
                {
                    ProcessId = pid,
                    Target = remoteAddr,
                    Buffer = (ulong)data.ToInt64(),
                    Size = (uint)src.Length,
                    ReturnSize = 0
                };

                int sz = Marshal.SizeOf<Request64>();
                nint inBuf = Marshal.AllocHGlobal(sz);
                nint outBuf = Marshal.AllocHGlobal(sz);
                try
                {
                    Marshal.StructureToPtr(req, inBuf, false);

                    if (!IoctlRaw(CTL.WRITE, inBuf, sz, outBuf, sz, out uint _, out int err))
                    {
                        AppendLog($"WRITE ioctl failed: {err}");
                        return false;
                    }

                    var rsp = Marshal.PtrToStructure<Request64>(outBuf);
                    wrote = (uint)rsp.ReturnSize;
                    return true;
                }
                finally
                {
                    Marshal.FreeHGlobal(inBuf);
                    Marshal.FreeHGlobal(outBuf);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(data);
            }
        }

        public void ShowLockWindow()
        {
            try
            {
                if (!_isAttached)
                {
                    AppendLog("Attach first.");
                    return;
                }

                var lockVm = new LockingValuesViewModel(DriverRead, DriverWrite, AppendLog, GetPointerSize, (name) =>
                {
                    // Strategy 1: Use the robust PointerScanner (Driver-backed)
                    if (_pointerScanner != null)
                    {
                        ulong found = FindModuleInScanner(name, false);
                        if (found != 0) return found;

                        // Not found? Force a refresh of the module list (maybe it loaded late)
                        _pointerScanner.RefreshModules();
                        found = FindModuleInScanner(name, true);
                        if (found != 0) return found;
                    }
                    
                    // Strategy 2: Fallback to standard API (unlikely to work if Scanner failed, but safe fallback)
                    var map = DriverScanTester.Memory.ModuleMap.Create(_attachedPid);
                    if (map.TryFindModuleByName(name, out var mod) && mod != null)
                        return mod.BaseAddress;

                    AppendLog($"Warning: Could not find module base for '{name}'. Check spelling or attachment.");
                    return 0;
                })
                {
                    IsAttached = _isAttached,
                    AttachedPid = _attachedPid
                };

                // Pre-load default entries if the list is empty
                if (lockVm.Entries.Count == 0)
                {
                    lockVm.Entries.Add(new LockAddressEntryViewModel(
                        () => lockVm.IsAttached,
                        () => lockVm.AttachedPid,
                        DriverRead,
                        DriverWrite,
                        GetPointerSize,
                        (name) =>
                        {
                            if (_pointerScanner != null)
                            {
                                ulong found = FindModuleInScanner(name, false);
                                if (found != 0) return found;
                                _pointerScanner.RefreshModules();
                                return FindModuleInScanner(name, true);
                            }
                            var map = DriverScanTester.Memory.ModuleMap.Create(_attachedPid);
                            if (map.TryFindModuleByName(name, out var mod) && mod != null)
                                return mod.BaseAddress;
                            return 0;
                        },
                        AppendLog)
                    {
                        NameText = "Camera Vertical Angle",
                        AddressText = "[Ares.exe + 0x492470] + 0x1BE",
                        ValueType = LockValueType.Short,
                        ValueText = BotConstants.Camera.StationaryVerticalLock.ToString()
                    });
                }

                var page = new DriverScanTester.Views.LockWindow { DataContext = lockVm };
                var nav = new System.Windows.Navigation.NavigationWindow
                {
                    Title = "Lock Values",
                    Content = page,
                    Width = 800,
                    Height = 500,
                    ShowsNavigationUI = false
                };

                nav.Closed += (_, _) => lockVm.IsAttached = false;
                nav.Show();
            }
            catch (Exception ex)
            {
                AppendLog("ShowLockWindow exception: " + ex.Message);
            }
        }

        private ulong FindModuleInScanner(string name, bool isRetry)
        {
            if (_pointerScanner == null) return 0;
            var modules = _pointerScanner.Modules;

            // 1. Exact match
            foreach (var m in modules)
            {
                if (string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase))
                    return m.BaseAddress;
            }

            // 2. Smart match (ignore extension)
            string nameNoExt = name;
            bool hasExt = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || 
                          name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
            
            if (hasExt)
                nameNoExt = System.IO.Path.GetFileNameWithoutExtension(name);

            foreach (var m in modules)
            {
                // If input was "Game.exe" and module is "Game", match.
                if (hasExt && string.Equals(m.Name, nameNoExt, StringComparison.OrdinalIgnoreCase))
                    return m.BaseAddress;

                // If input was "Game" and module is "Game.exe", match.
                if (!hasExt && string.Equals(m.Name, name + ".exe", StringComparison.OrdinalIgnoreCase))
                    return m.BaseAddress;
            }
            
            return 0;
        }

        private void ShowMatches()
        {
            try
            {
                if (!_isAttached || _candidates.Count == 0)
                {
                    AppendLog("No candidates to show.");
                    return;
                }

                var addresses = MatchesUiHelper.ExpandCandidateBitmaps(_candidates, ElemSize);
                if (addresses.Count == 0) { AppendLog("No set bits in candidates; nothing to show."); return; }

                Func<nuint, (bool ok, string value)> reader = p =>
                {
                    if (IsByte)
                    {
                        var buf = new byte[1];
                        bool ok = DriverRead(_attachedPid, p.ToUInt64(), buf, out uint got) && got == 1;
                        return (ok, ok ? buf[0].ToString() : string.Empty);
                    }
                    else if (IsShort)
                    {
                        var buf = new byte[2];
                        bool ok = DriverRead(_attachedPid, p.ToUInt64(), buf, out uint got) && got == 2;
                        short s = ok ? BitConverter.ToInt16(buf, 0) : (short)0;
                        return (ok, ok ? s.ToString() : string.Empty);
                    }
                    else if (IsCLong) // NEW: 32-bit
                    {
                        var buf = new byte[4];
                        bool ok = DriverRead(_attachedPid, p.ToUInt64(), buf, out uint got) && got == 4;
                        int v = ok ? BitConverter.ToInt32(buf, 0) : 0;
                        return (ok, ok ? v.ToString() : string.Empty);
                    }
                    else // IsLong (64-bit)
                    {
                        var buf = new byte[8];
                        bool ok = DriverRead(_attachedPid, p.ToUInt64(), buf, out uint got) && got == 8;
                        long v = ok ? BitConverter.ToInt64(buf, 0) : 0L;
                        return (ok, ok ? v.ToString() : string.Empty);
                    }
                };

                // existing helper likely expects "isByte" for display width/layout; pass IsByte to preserve UI
                MatchesUiHelper.ShowMatchesWindow(addresses, reader, IsByte, LaunchPointerScan);

            }
            catch (Exception ex)
            {
                AppendLog("ShowMatches exception: " + ex.Message);
            }
        }

        private void LaunchPointerScan(UIntPtr address)
        {
            if (address == UIntPtr.Zero)
            {
                return;
            }

            ShowPointerScanDialog(address.ToUInt64());
        }

        private void OpenPointerScanFromMain()
        {
            if (!_isAttached)
            {
                AppendLog("Attach first.");
                return;
            }

            if (_pointerScanner == null)
            {
                AppendLog("Pointer scan not available. Attach first.");
                return;
            }

            if (!TryParseAddress(PointerTargetText, out ulong target))
            {
                AppendLog("Enter a pointer target address (e.g. 0x1234).");
                return;
            }

            if (!TryResolveScanWindow(out var window))
            {
                return;
            }

            ShowPointerScanDialog(target, window);
        }

        private void ShowPointerScanDialog(ulong address, ScanWindow window = default)
        {
            if (!_isAttached || _pointerScanner == null)
            {
                AppendLog("Pointer scan not available. Attach first.");
                return;
            }

            var (suggestStart, suggestEnd) = PointerScanner.SuggestTightRangeAround(address);
            if (window.Enabled)
            {
                suggestStart = window.Start;
                suggestEnd = window.EndExclusive;
            }

            var vm = new PointerScanViewModel(_pointerScanner)
            {
                TargetAddressText = $"0x{address:X}",
                RangeStartText = $"0x{suggestStart:X}",
                RangeEndText = $"0x{suggestEnd:X}"
            };

            var dlg = new PointerScanWindow(vm)
            {
                Owner = Application.Current?.MainWindow
            };
            dlg.Show();

        }

        // ========================= Actions =========================

        internal async Task AttachRunningGameAsync()
        {
            if (_gameAutomationShuttingDown || IsAttached || IsGameRecoveryActive ||
                IsTaskActive(_diagnosticAttachTask) || !string.IsNullOrWhiteSpace(PidText))
                return;

            try
            {
                if (!AresProcessDetector.Instance.TryCapture(out var clients, out string reason))
                {
                    AppendLog(reason);
                    return;
                }

                var local = clients.Where(c => c.SessionId == AresProcessDetector.CurrentSessionId).ToList();
                if (local.Count == 0)
                    return;
                if (local.Count > 1)
                {
                    AppendLog("Multiple Ares clients found. Enter the desired PID and click Attach.");
                    return;
                }

                var client = local[0];
                var attach = AttachToProcessCoreAsync((uint)client.Id, client, allowDriverRestart: false);
                _diagnosticAttachTask = attach;
                if (await attach == GameAttachmentOutcome.Attached)
                    PidText = client.Id.ToString();
                else
                    AppendLog("Automatic attachment failed. Check the driver and use Attach to retry.");
            }
            catch (Exception ex)
            {
                AppendLog("Automatic attachment failed: " + ex.Message);
            }
        }

        internal static LoginCharacter LoginForClass(PlayerClass detected, LoginCharacter selected) =>
            detected switch
            {
                PlayerClass.Knight => LoginCharacter.Knight,
                PlayerClass.Archer => LoginCharacter.Archer,
                PlayerClass.Mage when selected == LoginCharacter.MageAlli => selected,
                PlayerClass.Mage => LoginCharacter.Mage,
                PlayerClass.Spear => LoginCharacter.EmpSpear,
                _ => selected
            };

        private readonly System.Windows.Threading.DispatcherTimer _classTimer =
            new() { Interval = TimeSpan.FromSeconds(2) };
        private GameMemoryService? _classMemory;
        private PlayerClass _lastClass = PlayerClass.Unknown;

        private void UpdateCharacterSelection()
        {
            if (_gameAutomationShuttingDown || _attachedGameClient is not { } client)
                return;

            try
            {
                if (!AresProcessDetector.Instance.TryGetClient(client.Id, out var current, out _))
                    return;
                if (client != current)
                {
                    _classTimer.Stop();
                    return;
                }

                _classMemory ??= TryCreateRecoveryMemoryService(out _);
                // Zero is a valid Knight ID even while the character is still loading.
                if (_classMemory?.ReadRepotVitals() is not { MaxHp: > 0 })
                    return;
                var detected = _classMemory.GetPlayerClass();
                if (detected == PlayerClass.Unknown || detected == _lastClass)
                    return;

                _lastClass = detected;
                SelectedLoginCharacter = LoginForClass(detected, SelectedLoginCharacter);
                AppendLog($"Detected {detected}. Selected login character {SelectedLoginCharacter}.");
            }
            catch (Exception ex)
            {
                _classMemory = null;
                AppendLog("Character detection failed: " + ex.Message);
            }
        }

        private async void Attach()
        {
            if (IsGameRecoveryActive || IsTaskActive(_diagnosticAttachTask))
                return;

            try
            {
                // Keep the original button behaviour: a failed PID parse still detaches
                // the previous session so stale handles cannot be reused.
                DetachCurrentGameProcess();

                if (!TryParsePid(out uint pid))
                    return;

                Task attach = AttachToProcessCoreAsync(pid);
                _diagnosticAttachTask = attach;
                await attach;
            }
            catch (Exception ex)
            {
                AppendLog("Attach exception: " + ex.Message);
            }
        }

        /// <summary>
        /// Core attach used by the Attach button and by the automatic crash recovery.
        /// Always detaches the previous client first (from the UI thread) so the driver
        /// handles and the pointer scanner can never point at the crashed process.
        /// </summary>
        private async Task<GameAttachmentOutcome> AttachToProcessCoreAsync(
            uint pid, AresProcessIdentity? expected = null, CancellationToken token = default, bool allowDriverRestart = true)
        {
            token.ThrowIfCancellationRequested();
            DetachCurrentGameProcess();

            _userSnapshot.Clear();
            _candidates.Clear();
            _managedBaseline.Clear();
            _driverSupportsCLong = true;
            _loggedClongFallback = false;

            SafeFileHandle? device = OpenDriverDeviceWithAutoStart(out string? driverError, allowDriverRestart);

            if (device == null)
            {
                LogAttachFailure(driverError ?? "SexyDriver is unavailable.");
                return GameAttachmentOutcome.DriverUnavailable;
            }

            _hDevice = device;

            _hProcess = PsApi.OpenProcess(PsApi.PROCESS_QUERY_INFORMATION | PsApi.PROCESS_VM_READ, false, pid);
            if (_hProcess == nint.Zero)
            {
                _hProcess = PsApi.OpenProcess(PsApi.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            }

            if (_hProcess == nint.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                LogAttachFailure($"OpenProcess failed: {err}");
                _hDevice?.Dispose();
                _hDevice = null;
                return GameAttachmentOutcome.RetryableFailure;
            }

            bool attached = false;
            try
            {
                bool verified = AresProcessDetector.Instance.TryGetClient(
                    (int)pid, out AresProcessIdentity? client, out string reason);
                if (expected != null && (!verified || client != expected))
                {
                    LogAttachFailure(verified
                        ? "The process exited or changed identity during attachment."
                        : reason);
                    return GameAttachmentOutcome.RetryableFailure;
                }

                _attachedPid = pid;
                GameInput.Target.Attach(pid, PauseController);
                _attachedGameClient = client;
                _isAttached = true;
                OnPropertyChanged(nameof(IsAttached));
                OnPropertyChanged(nameof(HpPotionUseThresholdText));
                OnPropertyChanged(nameof(ManaPotionUseThresholdText));
                AttachmentChanged?.Invoke(true);
                AppendLog($"Attached to device. PID={_attachedPid}");
                InitializePointerScanner();
                StartChatMonitor(pid);
                InvalidateCommands();

                HealManaThresholdInitializationResult initialization =
                    await InitializeHealManaThresholdsFromPlayer(token);
                foreach (string line in initialization.LogLines)
                    AppendLog(line);
                if (client != null && !_gameAutomationShuttingDown)
                {
                    UpdateCharacterSelection();
                    _classTimer.Start();
                }
                attached = true;
                return GameAttachmentOutcome.Attached;
            }
            finally
            {
                if (!attached)
                    DetachCurrentGameProcess();
            }

            void LogAttachFailure(string reason)
            {
                if (expected == null)
                    AppendLog(reason);
                else
                    AppendBotLog($"[Attach] PID={pid}. {reason}");
            }
        }

        private static SafeFileHandle OpenDriverDevice() => CreateFile(DEVICE_PATH,
            Native.GENERIC_READ | Native.GENERIC_WRITE,
            Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE,
            nint.Zero,
            Native.OPEN_EXISTING,
            Native.FILE_ATTRIBUTE_NORMAL,
            nint.Zero);

        private string? GetDriverOpenError()
        {
            SafeFileHandle? device = OpenDriverDeviceWithAutoStart(out string? error);
            device?.Dispose();
            return error;
        }

        /// <summary>
        /// Opens the driver device. When the SexyDriver service is stopped, start it and
        /// retry; when it is running but the device cannot be opened, restart it. The old
        /// game client is closed only when a stuck driver cannot unload without it.
        /// </summary>
        private SafeFileHandle? OpenDriverDeviceWithAutoStart(out string? error, bool allowDriverRestart = true)
        {
            SafeFileHandle device = OpenDriverDevice();
            if (!device.IsInvalid)
            {
                error = null;
                return device;
            }

            int openError = Marshal.GetLastWin32Error();
            device.Dispose();
            AppendLog($"[Driver] {DescribeDriverOpenError(openError)} Starting {SexyDriverServiceControl.ServiceName} automatically.");

            if (!SexyDriverServiceControl.TryStart(DriverServiceStartTimeout, out string? startError))
            {
                AppendLog($"[Driver] Automatic driver start failed. {startError}");

                device = OpenDriverDevice();
                if (!device.IsInvalid)
                {
                    error = null;
                    return device;
                }

                openError = Marshal.GetLastWin32Error();
                device.Dispose();
                error = DescribeDriverOpenError(openError);
                return null;
            }

            device = OpenDriverDevice();
            if (!device.IsInvalid)
            {
                AppendLog("[Driver] SexyDriver is running; device opened.");
                error = null;
                return device;
            }

            openError = Marshal.GetLastWin32Error();
            device.Dispose();
            AppendLog($"[Driver] SexyDriver is running but the device is still unavailable " +
                      $"({DescribeDriverOpenError(openError)}).");

            if (!allowDriverRestart || !RestartDriverForAttach())
            {
                error = DescribeDriverOpenError(openError);
                return null;
            }

            device = OpenDriverDevice();
            if (!device.IsInvalid)
            {
                AppendLog("[Driver] SexyDriver restarted; device opened.");
                error = null;
                return device;
            }

            openError = Marshal.GetLastWin32Error();
            device.Dispose();
            error = DescribeDriverOpenError(openError);
            return null;
        }

        private bool RestartDriverForAttach()
        {
            SexyDriverServiceControl.DriverStopOutcome stop =
                SexyDriverServiceControl.TryStop(DriverServiceStopTimeout, out string? stopError);

            if (stop == SexyDriverServiceControl.DriverStopOutcome.StopTimedOut)
            {
                AppendLog($"[Driver] SexyDriver did not stop. Closing the running game client " +
                          $"to release the device. {stopError}");
                StopGameClientsForDriverRestart();
                stop = SexyDriverServiceControl.TryStop(DriverServiceStopTimeout, out stopError);
            }

            if (stop != SexyDriverServiceControl.DriverStopOutcome.Stopped)
            {
                AppendLog($"[Driver] Could not stop SexyDriver. {stopError}");
                return false;
            }

            if (!SexyDriverServiceControl.TryStart(DriverServiceStartTimeout, out string? restartError))
            {
                AppendLog($"[Driver] Could not restart SexyDriver. {restartError}");
                return false;
            }

            return true;
        }

        private void StopGameClientsForDriverRestart()
        {
            if (!AresProcessDetector.Instance.TryCapture(out var clients, out string reason))
            {
                AppendLog($"[Driver] Could not enumerate running Ares clients. {reason}");
                return;
            }

            bool stoppedAny = false;
            foreach (AresProcessIdentity client in clients
                         .Where(candidate => candidate.SessionId == AresProcessDetector.CurrentSessionId))
            {
                if (AresProcessDetector.TryTerminate(client, out string killError))
                {
                    stoppedAny = true;
                    AppendLog($"[Driver] Closed Ares PID={client.Id} so SexyDriver could unload.");
                }
                else
                {
                    AppendLog($"[Driver] Could not close Ares PID={client.Id}. {killError}");
                }
            }

            if (!stoppedAny)
                AppendLog("[Driver] No running Ares client had to be closed.");
        }

        private static string DescribeDriverOpenError(int error) =>
            $"Could not open the SexyDriver device (CreateFile failed: {error}). {new Win32Exception(error).Message}";

        /// <summary>
        /// Closes the driver/process handles of the current game session and clears the
        /// attachment state. Safe to call when already detached.
        /// </summary>
        private void DetachCurrentGameProcess()
        {
            GameInput.Target.Detach();
            Interlocked.Exchange(ref _chatMonitor, null)?.Dispose();
            DisposePointerScanner();
            _hDevice?.Dispose();
            _hDevice = null;
            if (_hProcess != nint.Zero) { PsApi.CloseHandle(_hProcess); _hProcess = nint.Zero; }
            _isAttached = false;
            _attachedPid = 0;
            _classTimer.Stop();
            _classMemory = null;
            _lastClass = PlayerClass.Unknown;
            _attachedGameClient = null;
            _attachedHpThreshold = BotConstants.HealMana.HpThreshold;
            OnPropertyChanged(nameof(IsAttached));
            OnPropertyChanged(nameof(HpPotionUseThresholdText));
            OnPropertyChanged(nameof(ManaPotionUseThresholdText));
            AttachmentChanged?.Invoke(false);
            InvalidateCommands();
        }

        private void StartChatMonitor(uint pid)
        {
            GameMemoryService? memory = null;
            var monitor = new ChatMonitorService((out ChatSnapshot snapshot) =>
            {
                snapshot = null!;
                if (memory == null)
                {
                    ulong moduleBase = ResolveAresModuleBase();
                    if (moduleBase == 0)
                        return false;

                    memory = new GameMemoryService(pid, DriverRead, DriverWrite,
                        moduleBase, BotConstants.Chat.PointerSize, AppendBotLog);
                }

                return memory.TryReadChatSnapshot(out snapshot);
            }, AppendBotLog);

            Volatile.Write(ref _chatMonitor, monitor);
            var interval = ChatPollingInterval;
            if (interval.TotalMilliseconds < 1 || interval.TotalMilliseconds > int.MaxValue)
                interval = TimeSpan.FromMilliseconds(BotConstants.Chat.DefaultPollingIntervalMs);
            monitor.Start(interval);
        }

        private void InitializePointerScanner()
        {
            DisposePointerScanner();

            if (_hProcess == nint.Zero || !_isAttached)
            {
                return;
            }

            try
            {
                int pointerSize;
                if (IsCLong)
                {
                    pointerSize = 4;
                }
                else if (IsLong)
                {
                    pointerSize = 8;
                }
                else
                {
                    pointerSize = PointerScanner.DetectPointerSize(_hProcess, _attachedPid);
                }

                _pointerReader = new DelegateMemoryReader(pointerSize, (address, buffer) =>
                {
                    bool ok = DriverRead(_attachedPid, address, buffer, out uint got);
                    return (ok && got > 0, (int)got);
                });
                _pointerScanner = new PointerScanner(_hProcess, _attachedPid, _pointerReader, AppendLog);
                AppendLog($"Pointer scanner ready ({pointerSize * 8}-bit) using Driver.");
                InvalidateCommands();
            }
            catch (Exception ex)
            {
                AppendLog("Pointer scanner unavailable: " + ex.Message);
                DisposePointerScanner();
            }
        }

        private void DisposePointerScanner()
        {
            _pointerScanner = null;
            if (_pointerReader != null)
            {
                _pointerReader.Dispose();
                _pointerReader = null;
            }
            InvalidateCommands();
        }

        // ---------- FIRST SCAN ----------
        private void FirstScan()
        {
            if (!_isAttached) { AppendLog("Attach first."); return; }

            if (!TryResolveScanWindow(out var window))
            {
                return;
            }

            _candidates.Clear(); // start fresh
            _managedBaseline.Clear();

            if (IsByte)
            {
                if (TryParseByte(ValueScanText, out byte b))
                    FirstScan_ValueEquals_Any(b, 0, 0, 0, haveShort: false, haveCLong: false, haveLong: false, window);
                else
                    FirstScan_UnknownSnapshotAll(window);
            }
            else if (IsShort)
            {
                if (TryParseShort(ValueScanText, out short s))
                    FirstScan_ValueEquals_Any(0, s, 0, 0, haveShort: true, haveCLong: false, haveLong: false, window);
                else
                    FirstScan_UnknownSnapshotAll(window);
            }
            else if (IsCLong) // NEW: 32-bit
            {
                if (TryParseInt32(ValueScanText, out int i))
                    FirstScan_ValueEquals_Any(0, 0, i, 0, haveShort: false, haveCLong: true, haveLong: false, window);
                else
                    FirstScan_UnknownSnapshotAll(window);
            }
            else // IsLong (64-bit)
            {
                if (TryParseLong(ValueScanText, out long l))
                    FirstScan_ValueEquals_Any(0, 0, 0, l, haveShort: false, haveCLong: false, haveLong: true, window);
                else
                    FirstScan_UnknownSnapshotAll(window);
            }

            // After the first scan, set the "last-scan" baseline so all following filters compare vs last.
            RefreshBaselineFromCandidates();
        }

        private void FirstScan_ValueEquals_Any(byte targetByte, short targetShort, int targetCLong, long targetLong, bool haveShort, bool haveCLong, bool haveLong, ScanWindow window)
        {
            if (IsCLong && !_driverSupportsCLong)
            {
                ManualFirstScanEqualsInt32(targetCLong, window);
                return;
            }

            string what =
                IsByte ? $"byte == {targetByte}" :
                IsShort ? $"short == {unchecked((ushort)targetShort)}" :
                IsCLong ? $"clong (32-bit) == {targetCLong}" :
                $"long (64-bit) == {targetLong}";
            AppendLog($"First Scan ({what}) over all filtered readable memory…");

            long totalMatches = 0;
            int elemSize = ElemSize;
            uint elemFlag = ElemFlag;

            ulong maxChunkBytes = (ulong)MAX_BITMAP_BYTES * 8UL * (ulong)elemSize;
            ulong maxPagesPerChunk = Math.Max(1UL, maxChunkBytes / PAGE_SIZE);

            foreach (var (baseAddr, size) in EnumerateReadableRegions(window))
            {
                ulong regionStart = baseAddr;
                ulong regionEnd = baseAddr + size;

                ulong cur = regionStart;
                while (cur < regionEnd)
                {
                    ulong bytesRemaining = regionEnd - cur;
                    ulong pagesRemaining = bytesRemaining / PAGE_SIZE;

                    ulong pagesThisChunk = Math.Min(pagesRemaining, maxPagesPerChunk);
                    if (pagesThisChunk == 0) pagesThisChunk = 1;

                    uint chunkBytes = (uint)(pagesThisChunk * PAGE_SIZE);

                    var args = new ScanArgs
                    {
                        ProcessId = _attachedPid,
                        Address = cur,
                        Length = chunkBytes,
                        Flags = elemFlag | Flags.SCAN_PRED_EQ,
                        TargetByte = targetByte,
                        TargetShort = targetShort,
                        TargetLong = targetLong,
                        TargetCLong = targetCLong
                    };

                    int elemCount = (int)(chunkBytes / elemSize);
                    int bitmapLen = (elemCount + 7) / 8;
                    byte[] bitmap = new byte[bitmapLen];

                    unsafe
                    {
                        if (!IoctlInOut(CTL.SCAN, args, sizeof(ScanArgs), bitmap, bitmapLen, out uint _, out int err))
                        {
                            if (IsCLong && err == ERROR_INVALID_PARAMETER)
                                goto FallbackToManaged;

                            AppendLog($"SCAN failed @ 0x{cur:X}: {err}");
                            return;
                        }
                    }

                    ApplyRunBitmapToPagesIntersectOrSeed(
                        runBase: cur,
                        runBitmap: bitmap,
                        runLenBytes: chunkBytes,
                        elemSize: elemSize,
                        seedIfMissing: true,
                        intersect: false,
                        window,
                        out long addedHits);

                    totalMatches += addedHits;
                    cur += chunkBytes;
                }
            }

            AppendLog($"First Scan complete. Matches: {totalMatches}");
            PruneEmptyCandidatePages();
            return;

        FallbackToManaged:
            ActivateClongFallback();
            _candidates.Clear();
            if (haveCLong)
            {
                ManualFirstScanEqualsInt32(targetCLong, window);
            }
            else
            {
                AppendLog("SCAN failed with ERROR_INVALID_PARAMETER.");
            }
        }

        private void FirstScan_UnknownSnapshotAll(ScanWindow window)
        {
            AppendLog("First Scan (Unknown value): snapshotting all readable pages as ORIGINAL baseline…");

            if (!UseManagedBaseline)
            {
                // Reset driver cache with current element mode (for possible immediate original compare if needed)
                var init = new PrevInit { ProcessId = _attachedPid, Flags = ElemFlag };
                unsafe
                {
                    if (!IoctlInOnly(CTL.PREV_RESET, init, sizeof(PrevInit), out int errRst))
                    {
                        if (IsCLong && errRst == ERROR_INVALID_PARAMETER)
                        {
                            ActivateClongFallback();
                        }
                        else
                        {
                            AppendLog($"prev_reset failed: {errRst}");
                            return;
                        }
                    }
                }
            }
            else
            {
                _managedBaseline.Clear();
            }

            long totalBytesSnapshotted = 0;
            long totalPages = 0;

            byte[] page = new byte[PAGE_SIZE];

            foreach (var (baseAddr, size) in EnumerateReadableRegions(window))
            {
                ulong regionEnd = baseAddr + size;
                ulong pageBase = baseAddr & ~0xFFFUL;

                while (pageBase < regionEnd)
                {
                    if (!DriverRead(_attachedPid, pageBase, page, out uint got) || got < PAGE_SIZE)
                    {
                        pageBase += PAGE_SIZE;
                        continue;
                    }

                    _userSnapshot[pageBase] = (byte[])page.Clone();

                    // Seed candidates to "all ones" for these pages, sized by element
                    var bm = NewAllOnesPageBitmap(PageElemCount);
                    MaskBitmapToWindow(bm, ElemSize, PageElemCount, pageBase, window);
                    _candidates[pageBase] = bm;

                    totalPages++;
                    totalBytesSnapshotted += got;

                    pageBase += PAGE_SIZE;
                }
            }

            AppendLog($"Snapshot complete. Pages: {totalPages}, Bytes: {totalBytesSnapshotted:N0}. All filtered readable addresses are candidates.");
            PruneEmptyCandidatePages();
        }

        private void ManualFirstScanEqualsInt32(int targetCLong, ScanWindow window)
        {
            long totalMatches = 0;
            const int elemSize = 4;
            int pageElemCount = PAGE_SIZE / elemSize;
            byte[] page = new byte[PAGE_SIZE];

            foreach (var (baseAddr, size) in EnumerateReadableRegions(window))
            {
                ulong regionEnd = baseAddr + size;
                ulong pageBase = baseAddr & ~0xFFFUL;

                while (pageBase < regionEnd)
                {
                    if (!DriverRead(_attachedPid, pageBase, page, out uint got) || got < PAGE_SIZE)
                    {
                        pageBase += PAGE_SIZE;
                        continue;
                    }

                    byte[] bitmap = new byte[PageBitmapBytes];

                    for (int elem = 0; elem < pageElemCount; elem++)
                    {
                        int offset = elem * elemSize;
                        int value = BinaryPrimitives.ReadInt32LittleEndian(page.AsSpan(offset));
                        if (value == targetCLong)
                        {
                            SetBitmapBit(bitmap, elem);
                        }
                    }

                    MaskBitmapToWindow(bitmap, elemSize, pageElemCount, pageBase, window);
                    int hits = CountBits(bitmap, pageElemCount);
                    if (hits > 0)
                    {
                        _candidates[pageBase] = bitmap;
                        totalMatches += hits;
                    }

                    pageBase += PAGE_SIZE;
                }
            }

            AppendLog($"First Scan complete. Matches: {totalMatches}");
            PruneEmptyCandidatePages();
        }

        private long ManagedCachedCompareAndIntersect(uint predicateFlag, ScanWindow window)
        {
            var pages = new List<ulong>(_candidates.Keys);
            if (pages.Count == 0) return 0;

            const int elemSize = 4;
            int pageElemCount = PAGE_SIZE / elemSize;
            byte[] current = new byte[PAGE_SIZE];

            foreach (var pageBase in pages)
            {
                if (!_candidates.TryGetValue(pageBase, out var bm) || bm == null)
                    continue;

                if (!DriverRead(_attachedPid, pageBase, current, out uint got) || got != PAGE_SIZE ||
                    !_managedBaseline.TryGetValue(pageBase, out var baseline) || baseline.Length != PAGE_SIZE)
                {
                    Array.Clear(bm, 0, bm.Length);
                    continue;
                }

                for (int elem = 0; elem < pageElemCount; elem++)
                {
                    int byteIndex = elem >> 3;
                    int bitMask = 1 << (elem & 7);
                    if ((bm[byteIndex] & bitMask) == 0)
                        continue;

                    int currentValue = BinaryPrimitives.ReadInt32LittleEndian(current.AsSpan(elem * elemSize));
                    int previousValue = BinaryPrimitives.ReadInt32LittleEndian(baseline.AsSpan(elem * elemSize));

                    bool keep = predicateFlag switch
                    {
                        Flags.SCAN_PRED_EQ => currentValue == previousValue,
                        Flags.SCAN_PRED_NE => currentValue != previousValue,
                        Flags.SCAN_PRED_GT => currentValue > previousValue,
                        Flags.SCAN_PRED_LT => currentValue < previousValue,
                        _ => false
                    };

                    if (!keep)
                    {
                        bm[byteIndex] &= (byte)~bitMask;
                    }
                }

                MaskBitmapToWindow(bm, elemSize, pageElemCount, pageBase, window);
            }

            return CountAllCandidateBits();
        }

        private long ManagedScanEqualsAndIntersect(int targetCLong, bool invertForNE, ScanWindow window)
        {
            var pages = new List<ulong>(_candidates.Keys);
            if (pages.Count == 0) return 0;

            const int elemSize = 4;
            int pageElemCount = PAGE_SIZE / elemSize;
            byte[] current = new byte[PAGE_SIZE];

            foreach (var pageBase in pages)
            {
                if (!_candidates.TryGetValue(pageBase, out var bm) || bm == null)
                    continue;

                if (!DriverRead(_attachedPid, pageBase, current, out uint got) || got != PAGE_SIZE)
                {
                    Array.Clear(bm, 0, bm.Length);
                    continue;
                }

                for (int elem = 0; elem < pageElemCount; elem++)
                {
                    int byteIndex = elem >> 3;
                    int bitMask = 1 << (elem & 7);
                    if ((bm[byteIndex] & bitMask) == 0)
                        continue;

                    int currentValue = BinaryPrimitives.ReadInt32LittleEndian(current.AsSpan(elem * elemSize));
                    bool match = currentValue == targetCLong;
                    if (invertForNE) match = !match;

                    if (!match)
                    {
                        bm[byteIndex] &= (byte)~bitMask;
                    }
                }

                MaskBitmapToWindow(bm, elemSize, pageElemCount, pageBase, window);
            }

            return CountAllCandidateBits();
        }

        // ---------- Progressive refinement (always vs LAST SCAN) ----------
        private void CachedCompare(bool eq)
        {
            if (!_isAttached) { AppendLog("Attach first."); return; }
            if (_candidates.Count == 0)
            {
                AppendLog("No candidates yet. Run First Scan.");
                return;
            }

            string title = eq ? "Not Changed (== last)" : "Changed (!= last)";
            AppendLog($"{title}: refining current candidates…");

            // DO NOT refresh baseline here. We want to compare NOW vs PREVIOUS.

            uint predFlag = eq ? Flags.SCAN_PRED_EQ : Flags.SCAN_PRED_NE;
            long totalMatches = BatchedCachedCompareAndIntersect(predFlag);

            AppendLog($"{title}: Matches: {totalMatches}");
            PruneEmptyCandidatePages();

            // Advance the baseline AFTER the compare to make next step "vs this scan"
            RefreshBaselineFromCandidates();
        }

        private void FilterRelative(RelOp op)
        {
            if (!_isAttached) { AppendLog("Attach first."); return; }
            if (_candidates.Count == 0)
            {
                AppendLog("No candidates yet. Run First Scan first.");
                return;
            }

            string title = op == RelOp.Increased ? "Increased (> last)" : "Decreased (< last)";
            AppendLog($"{title}: refining current candidates…");

            // DO NOT refresh baseline here.

            uint predFlag = op == RelOp.Increased ? Flags.SCAN_PRED_GT : Flags.SCAN_PRED_LT;
            long totalMatches = BatchedCachedCompareAndIntersect(predFlag);

            AppendLog($"{title}: Matches: {totalMatches}");
            PruneEmptyCandidatePages();

            // Move baseline forward AFTER filtering
            RefreshBaselineFromCandidates();
        }

        // ---------- Sub-scan equals / not-equals constant (batched, still vs LAST) ----------
        private void SubScanEqualsConstant()
        {
            if (!_isAttached) { AppendLog("Attach first."); return; }
            if (_candidates.Count == 0) { AppendLog("No candidates yet. Run First Scan first."); return; }

            // DO NOT refresh baseline here.

            if (IsByte)
            {
                if (!TryParseByte(ValueScanText, out byte b)) { AppendLog("Enter a byte value (e.g. 123 or 0x7B)."); return; }
                AppendLog($"Sub Scan (byte == {b}) vs last: refining current candidates…");
                long totalMatches = BatchedScanEqualsAndIntersect_Any(b, 0, 0, 0, haveShort: false, haveCLong: false, haveLong: false, invertForNE: false);
                AppendLog($"Sub Scan (== {b}) complete. Matches: {totalMatches}");
            }
            else if (IsShort)
            {
                if (!TryParseShort(ValueScanText, out short s)) { AppendLog("Enter a short value (e.g. 12345 or 0x3039)."); return; }
                AppendLog($"Sub Scan (short == {unchecked((ushort)s)}) vs last: refining current candidates…");
                long totalMatches = BatchedScanEqualsAndIntersect_Any(0, s, 0, 0, haveShort: true, haveCLong: false, haveLong: false, invertForNE: false);
                AppendLog($"Sub Scan (== {unchecked((ushort)s)}) complete. Matches: {totalMatches}");
            }
            else if (IsCLong)
            {
                if (!TryParseInt32(ValueScanText, out int i)) { AppendLog("Enter a 32-bit value (e.g. 123456 or 0x1E240)."); return; }
                AppendLog($"Sub Scan (clong == {i}) vs last: refining current candidates…");
                long totalMatches = BatchedScanEqualsAndIntersect_Any(0, 0, i, 0, haveShort: false, haveCLong: true, haveLong: false, invertForNE: false);
                AppendLog($"Sub Scan (== {i}) complete. Matches: {totalMatches}");
            }
            else // IsLong (64-bit)
            {
                if (!TryParseLong(ValueScanText, out long l)) { AppendLog("Enter a 64-bit value (e.g. 123456789 or 0x75BCD15)."); return; }
                AppendLog($"Sub Scan (long64 == {l}) vs last: refining current candidates…");
                long totalMatches = BatchedScanEqualsAndIntersect_Any(0, 0, 0, l, haveShort: false, haveCLong: false, haveLong: true, invertForNE: false);
                AppendLog($"Sub Scan (== {l}) complete. Matches: {totalMatches}");
            }
            PruneEmptyCandidatePages();

            // Baseline forward
            RefreshBaselineFromCandidates();
        }

        private void SubScanNotEqualsConstant()
        {
            if (!_isAttached) { AppendLog("Attach first."); return; }
            if (_candidates.Count == 0) { AppendLog("No candidates yet. Run First Scan first."); return; }

            // DO NOT refresh baseline here.

            if (IsByte)
            {
                if (!TryParseByte(ValueScanText, out byte b)) { AppendLog("Enter a byte value (e.g. 123 or 0x7B)."); return; }
                AppendLog($"Sub Scan (byte != {b}) vs last: refining current candidates…");
                long totalMatches = BatchedScanEqualsAndIntersect_Any(b, 0, 0, 0, haveShort: false, haveCLong: false, haveLong: false, invertForNE: true);
                AppendLog($"Sub Scan (!= {b}) complete. Matches: {totalMatches}");
            }
            else if (IsShort)
            {
                if (!TryParseShort(ValueScanText, out short s)) { AppendLog("Enter a short value (e.g. 12345 or 0x3039)."); return; }
                AppendLog($"Sub Scan (short != {unchecked((ushort)s)}) vs last: refining current candidates…");
                long totalMatches = BatchedScanEqualsAndIntersect_Any(0, s, 0, 0, haveShort: true, haveCLong: false, haveLong: false, invertForNE: true);
                AppendLog($"Sub Scan (!= {unchecked((ushort)s)}) complete. Matches: {totalMatches}");
            }
            else if (IsCLong)
            {
                if (!TryParseInt32(ValueScanText, out int i)) { AppendLog("Enter a 32-bit value (e.g. 123456 or 0x1E240)."); return; }
                AppendLog($"Sub Scan (clong != {i}) vs last: refining current candidates…");
                long totalMatches = BatchedScanEqualsAndIntersect_Any(0, 0, i, 0, haveShort: false, haveCLong: true, haveLong: false, invertForNE: true);
                AppendLog($"Sub Scan (!= {i}) complete. Matches: {totalMatches}");
            }
            else // IsLong (64-bit)
            {
                if (!TryParseLong(ValueScanText, out long l)) { AppendLog("Enter a 64-bit value (e.g. 123456789 or 0x75BCD15)."); return; }
                AppendLog($"Sub Scan (long64 != {l}) vs last: refining current candidates…");
                long totalMatches = BatchedScanEqualsAndIntersect_Any(0, 0, 0, l, haveShort: false, haveCLong: false, haveLong: true, invertForNE: true);
                AppendLog($"Sub Scan (!= {l}) complete. Matches: {totalMatches}");
            }
            PruneEmptyCandidatePages();

            // Baseline forward
            RefreshBaselineFromCandidates();
        }

        private void SubScan1()
        {
            if (!_isAttached) { AppendLog("Attach first."); return; }
            if (_candidates.Count == 0) { AppendLog("No candidates yet. Run First Scan first."); return; }

            if (IsByte)
            {
                if (!TryParseByte(SubScan1Text, out byte b)) { AppendLog("Enter a byte value for Sub1 (e.g. 123 or 0x7B)."); return; }
                AppendLog($"Sub Scan1 (byte == {b}) vs last: refining current candidates…");
                long totalMatches = BatchedScanEqualsAndIntersect_Any(b, 0, 0, 0, haveShort: false, haveCLong: false, haveLong: false, invertForNE: false);
                AppendLog($"Sub Scan1 (== {b}) complete. Matches: {totalMatches}");
            }
            else if (IsShort)
            {
                if (!TryParseShort(SubScan1Text, out short s)) { AppendLog("Enter a short value for Sub1 (e.g. 12345 or 0x3039)."); return; }
                AppendLog($"Sub Scan1 (short == {unchecked((ushort)s)}) vs last: refining current candidates…");
                long totalMatches = BatchedScanEqualsAndIntersect_Any(0, s, 0, 0, haveShort: true, haveCLong: false, haveLong: false, invertForNE: false);
                AppendLog($"Sub Scan1 (== {unchecked((ushort)s)}) complete. Matches: {totalMatches}");
            }
            else if (IsCLong)
            {
                if (!TryParseInt32(SubScan1Text, out int i)) { AppendLog("Enter a 32-bit value for Sub1 (e.g. 123456 or 0x1E240)."); return; }
                AppendLog($"Sub Scan1 (clong == {i}) vs last: refining current candidates…");
                long totalMatches = BatchedScanEqualsAndIntersect_Any(0, 0, i, 0, haveShort: false, haveCLong: true, haveLong: false, invertForNE: false);
                AppendLog($"Sub Scan1 (== {i}) complete. Matches: {totalMatches}");
            }
            else
            {
                if (!TryParseLong(SubScan1Text, out long l)) { AppendLog("Enter a 64-bit value for Sub1 (e.g. 123456789 or 0x75BCD15)."); return; }
                AppendLog($"Sub Scan1 (long64 == {l}) vs last: refining current candidates…");
                long totalMatches = BatchedScanEqualsAndIntersect_Any(0, 0, 0, l, haveShort: false, haveCLong: false, haveLong: true, invertForNE: false);
                AppendLog($"Sub Scan1 (== {l}) complete. Matches: {totalMatches}");
            }
            PruneEmptyCandidatePages();
            RefreshBaselineFromCandidates();
        }

        private void SubScan2()
        {
            if (!_isAttached) { AppendLog("Attach first."); return; }
            if (_candidates.Count == 0) { AppendLog("No candidates yet. Run First Scan first."); return; }

            if (IsByte)
            {
                if (!TryParseByte(SubScan2Text, out byte b)) { AppendLog("Enter a byte value for Sub2 (e.g. 123 or 0x7B)."); return; }
                AppendLog($"Sub Scan2 (byte == {b}) vs last: refining current candidates…");
                long totalMatches = BatchedScanEqualsAndIntersect_Any(b, 0, 0, 0, haveShort: false, haveCLong: false, haveLong: false, invertForNE: false);
                AppendLog($"Sub Scan2 (== {b}) complete. Matches: {totalMatches}");
            }
            else if (IsShort)
            {
                if (!TryParseShort(SubScan2Text, out short s)) { AppendLog("Enter a short value for Sub2 (e.g. 12345 or 0x3039)."); return; }
                AppendLog($"Sub Scan2 (short == {unchecked((ushort)s)}) vs last: refining current candidates…");
                long totalMatches = BatchedScanEqualsAndIntersect_Any(0, s, 0, 0, haveShort: true, haveCLong: false, haveLong: false, invertForNE: false);
                AppendLog($"Sub Scan2 (== {unchecked((ushort)s)}) complete. Matches: {totalMatches}");
            }
            else if (IsCLong)
            {
                if (!TryParseInt32(SubScan2Text, out int i)) { AppendLog("Enter a 32-bit value for Sub2 (e.g. 123456 or 0x1E240)."); return; }
                AppendLog($"Sub Scan2 (clong == {i}) vs last: refining current candidates…");
                long totalMatches = BatchedScanEqualsAndIntersect_Any(0, 0, i, 0, haveShort: false, haveCLong: true, haveLong: false, invertForNE: false);
                AppendLog($"Sub Scan2 (== {i}) complete. Matches: {totalMatches}");
            }
            else
            {
                if (!TryParseLong(SubScan2Text, out long l)) { AppendLog("Enter a 64-bit value for Sub2 (e.g. 123456789 or 0x75BCD15)."); return; }
                AppendLog($"Sub Scan2 (long64 == {l}) vs last: refining current candidates…");
                long totalMatches = BatchedScanEqualsAndIntersect_Any(0, 0, 0, l, haveShort: false, haveCLong: false, haveLong: true, invertForNE: false);
                AppendLog($"Sub Scan2 (== {l}) complete. Matches: {totalMatches}");
            }
            PruneEmptyCandidatePages();
            RefreshBaselineFromCandidates();
        }

        // ---------- SPECIAL: Compare WITH ORIGINAL once ----------
        private void CompareWithOriginal()
        {
            if (!_isAttached) { AppendLog("Attach first."); return; }
            if (_candidates.Count == 0) { AppendLog("No candidates yet. Run First Scan first."); return; }
            if (_userSnapshot.Count == 0)
            {
                AppendLog("No ORIGINAL snapshot available. Run First Scan (Unknown value) first or snapshot a page.");
                return;
            }

            AppendLog("Same as Original (== original): refining current candidates…");

            // Load ORIGINAL into driver's cached baseline
            if (!RestoreBaselineFromOriginal())
            {
                AppendLog("Failed to restore ORIGINAL baseline to driver.");
                return;
            }

            long totalMatches = BatchedCachedCompareAndIntersect(Flags.SCAN_PRED_EQ);
            AppendLog($"Same as Original: Matches: {totalMatches}");
            PruneEmptyCandidatePages();

            // IMPORTANT: switch back to "last scan" mode by refreshing baseline to NOW
            RefreshBaselineFromCandidates();
        }

        // ========================= Helpers =========================

        private void ActivateClongFallback()
        {
            _driverSupportsCLong = false;
            _managedBaseline.Clear();

            if (!_loggedClongFallback)
            {
                AppendLog("Driver rejected 32-bit scan requests. Falling back to managed scanning.");
                _loggedClongFallback = true;
            }
        }

        private IEnumerable<(ulong Base, ulong Size)> EnumerateReadableRegions(ScanWindow window)
        {
            if (_hProcess == nint.Zero) yield break;

            ulong addr = window.Enabled ? window.Start : 0UL;
            ulong limit = window.Enabled ? window.EndExclusive : ulong.MaxValue;
            int mbiSize = Marshal.SizeOf<PsApi.MEMORY_BASIC_INFORMATION64>();

            while (addr < limit)
            {
                if (PsApi.VirtualQueryEx(_hProcess, (nuint)addr, out var mbi, (nuint)mbiSize) == 0)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (addr == (window.Enabled ? window.Start : 0UL))
                    {
                        AppendLog($"VirtualQueryEx failed at start address 0x{addr:X}: {err}");
                    }
                    break;
                }

                ulong regionStart = mbi.BaseAddress;
                ulong regionEnd = regionStart + mbi.RegionSize;

                if (window.Enabled)
                {
                    if (regionEnd <= window.Start)
                    {
                        addr = regionEnd;
                        continue;
                    }

                    if (regionStart >= window.EndExclusive)
                    {
                        break;
                    }

                    ulong trimmedStart = Math.Max(regionStart, window.Start);
                    ulong trimmedEnd = Math.Min(regionEnd, window.EndExclusive);
                    if (trimmedEnd <= trimmedStart)
                    {
                        addr = regionEnd;
                        continue;
                    }

                    regionStart = Math.Max(regionStart, AlignDown(trimmedStart, PAGE_SIZE));
                    regionEnd = Math.Min(regionEnd, AlignUp(trimmedEnd, PAGE_SIZE));

                    if (regionEnd <= regionStart)
                    {
                        addr = regionEnd;
                        continue;
                    }
                }

                if (IsLikelyPlayerDataRegion(mbi))
                    yield return (regionStart, regionEnd - regionStart);

                ulong next = mbi.BaseAddress + mbi.RegionSize;
                if (next <= addr) break;
                addr = window.Enabled ? Math.Max(next, window.Start) : next;
            }
        }

        private bool TryResolveScanWindow(out ScanWindow window)
        {
            window = default;

            string centerText = RangeCenterText?.Trim() ?? string.Empty;
            string radiusText = RangeRadiusText?.Trim() ?? string.Empty;

            bool hasCenter = !string.IsNullOrEmpty(centerText);
            bool hasRadius = !string.IsNullOrEmpty(radiusText);

            if (!hasCenter && !hasRadius)
            {
                return true;
            }

            if (!hasCenter || !hasRadius)
            {
                AppendLog("Specify both Center addr and ± Range to limit scans.");
                return false;
            }

            if (!TryParseAddress(centerText, out ulong center))
            {
                AppendLog("Enter a valid center address (decimal or 0xHEX).");
                return false;
            }

            if (!TryParseUnsigned(radiusText, out ulong radius))
            {
                AppendLog("Enter a valid ± range (decimal or 0xHEX).");
                return false;
            }

            ulong start = center >= radius ? center - radius : 0UL;
            ulong endInclusive;
            if (center > ulong.MaxValue - radius)
            {
                endInclusive = ulong.MaxValue;
            }
            else
            {
                endInclusive = center + radius;
            }

            ulong endExclusive = endInclusive == ulong.MaxValue ? ulong.MaxValue : endInclusive + 1UL;

            if (endExclusive <= start)
            {
                AppendLog("Range window is empty. Adjust center/range values.");
                return false;
            }

            window = new ScanWindow(start, endExclusive);
            return true;
        }

        private static bool IsWritable(PsApi.MemProtect p) =>
            (p & PsApi.MemProtect.PAGE_GUARD) == 0 &&
            (p == PsApi.MemProtect.PAGE_READWRITE ||
             p == PsApi.MemProtect.PAGE_WRITECOPY ||
             p == PsApi.MemProtect.PAGE_EXECUTE_READWRITE ||
             p == PsApi.MemProtect.PAGE_EXECUTE_WRITECOPY);

        private static bool IsExecutable(PsApi.MemProtect p) =>
            p == PsApi.MemProtect.PAGE_EXECUTE ||
            p == PsApi.MemProtect.PAGE_EXECUTE_READ ||
            p == PsApi.MemProtect.PAGE_EXECUTE_READWRITE ||
            p == PsApi.MemProtect.PAGE_EXECUTE_WRITECOMBINE ||
            p == PsApi.MemProtect.PAGE_EXECUTE_WRITECOPY;

        private static bool IsLikelyPlayerDataRegion(in PsApi.MEMORY_BASIC_INFORMATION64 mbi)
        {
            bool committed = mbi.State == PsApi.MemState.MEM_COMMIT;
            bool privateMem = mbi.Type == 0 || mbi.Type == 0x20000 /* MEM_PRIVATE */;
            bool writable = IsWritable(mbi.Protect);
            bool executable = IsExecutable(mbi.Protect);
            bool writeCombine = (mbi.Protect & PsApi.MemProtect.PAGE_WRITECOMBINE) != 0;
            return committed && privateMem && writable && !executable && !writeCombine && mbi.RegionSize != 0;
        }

        private void AppendLog(string line) => AppendLog(line, persistToFile: true);

        private void AppendLog(string line, bool persistToFile)
        {
            if (string.IsNullOrEmpty(line)) return;
            var stamp = DateTime.Now.ToString("HH:mm:ss.fff");
            var stamped = $"[{stamp}] {line}";
            lock (_logLock)
            {
                _logLines.Enqueue(stamped);
                while (_logLines.Count > MaxLogLines) _logLines.Dequeue();
                LogText = string.Join("\r\n", _logLines) + "\r\n";
            }
            // Unlimited file log (UI keeps only the last 500 lines). Bot lines already
            // reached BotLogService/file logging through AppendBotLog, so skip here.
            if (persistToFile)
                BotFileLogger.AppendLine(stamped);
        }

        private void ClearLog()
        {
            lock (_logLock)
            {
                _logLines.Clear();
                LogText = "";
            }
        }

        /// <summary>Single Bot Control Panel instance (null while closed).</summary>
        private Views.BotWindow? _botWindow;
        private Views.PixelDetectionTestingWindow? _pixelDetectionTestingWindow;

        /// <summary>
        /// Routes a bot log line to the process-wide <see cref="BotLogService"/> (UI history +
        /// unlimited file log). The Bot Control Panel subscribes to that service, so the bot
        /// log is recorded even while the panel is closed and while the game is not attached.
        /// Lines still go to the main window log so they stay visible there.
        /// </summary>
        public void AppendBotLog(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            BotLogService.Instance.Append(line);
            AppendLog(line, persistToFile: false);
        }

        /// <summary>
        /// Resolves the Ares.exe module base, refreshing the module list once when the
        /// cached list does not contain it. Returns 0 while detached/unresolved.
        /// </summary>
        public ulong ResolveAresModuleBase()
        {
            ulong b = FindModuleInScanner("Ares.exe", false);
            if (b == 0 && _pointerScanner != null)
            {
                _pointerScanner.RefreshModules();
                b = FindModuleInScanner("Ares.exe", true);
            }
            return b;
        }

        private void LogUnsupported(string what) =>
            AppendLog($"{what} not supported by this driver build.");

        private static void InvalidateCommands() => CommandManager.InvalidateRequerySuggested();

        private bool TryParsePid(out uint pid)
        {
            pid = 0;
            try
            {
                var t = (PidText ?? "").Trim();
                if (!string.IsNullOrEmpty(t) && uint.TryParse(t, out pid))
                    return true;

                // Try common variations of the target process name
                var searchNames = new[] { "ares", "Ares", "Ares.exe" };
                Process[]? procs = null;

                foreach (var name in searchNames)
                {
                    procs = Process.GetProcessesByName(name.EndsWith(".exe") ? name[..^4] : name);
                    if (procs != null && procs.Length > 0) break;
                }

                if (procs == null || procs.Length == 0)
                {
                    AppendLog("Process 'ares' not found and no PID entered.");
                    return false;
                }
                pid = (uint)procs[0].Id;
                PidText = pid.ToString();
                return true;
            }
            catch (Exception ex)
            {
                AppendLog("Error finding PID: " + ex.Message);
                return false;
            }
        }

        private bool TryParseAddress(string text, out ulong value) => TryParseUnsigned(text, out value);

        private bool TryParseUnsigned(string text, out ulong value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            string trimmed = text.Trim();
            if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                return ulong.TryParse(trimmed[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
            }

            return ulong.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        private static bool TryParseByte(string s, out byte b)
        {
            b = 0;
            if (string.IsNullOrWhiteSpace(s)) return false;
            s = s.Trim();
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return byte.TryParse(s[2..], System.Globalization.NumberStyles.HexNumber, null, out b);
            if (int.TryParse(s, out int iv) && iv >= 0 && iv <= 255) { b = (byte)iv; return true; }
            return false;
        }

        private static bool TryParseShort(string s, out short sh)
        {
            sh = 0;
            if (string.IsNullOrWhiteSpace(s)) return false;
            s = s.Trim();
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                if (ushort.TryParse(s[2..], System.Globalization.NumberStyles.HexNumber, null, out ushort u))
                {
                    sh = unchecked((short)u);
                    return true;
                }
                return false;
            }
            return short.TryParse(s, out sh);
        }

        private static bool TryParseInt32(string s, out int i) // NEW: for C long (32-bit)
        {
            i = 0;
            if (string.IsNullOrWhiteSpace(s)) return false;
            s = s.Trim();
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                if (uint.TryParse(s[2..], System.Globalization.NumberStyles.HexNumber, null, out uint u))
                {
                    i = unchecked((int)u);
                    return true;
                }
                return false;
            }
            return int.TryParse(s, out i);
        }

        private static bool TryParseLong(string s, out long l)
        {
            l = 0;
            if (string.IsNullOrWhiteSpace(s)) return false;
            s = s.Trim();
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                if (ulong.TryParse(s[2..], System.Globalization.NumberStyles.HexNumber, null, out var u))
                {
                    l = unchecked((long)u);
                    return true;
                }
                return false;
            }
            return long.TryParse(s, out l);
        }

        // ---------- Candidate bitmap helpers (1 bit per ELEMENT) ----------
        private byte[] GetOrCreateCandidateBitmap(ulong pageBase)
        {
            if (!_candidates.TryGetValue(pageBase, out var bm))
            {
                bm = new byte[PageBitmapBytes]; // zeroed
                _candidates[pageBase] = bm;
            }
            return bm;
        }

        private static void SetBitmapBit(byte[] bitmap, int elementIndex)
        {
            int byteIndex = elementIndex >> 3;
            int bitIndex = elementIndex & 7;
            bitmap[byteIndex] |= (byte)(1 << bitIndex);
        }

        private static byte[] NewAllOnesPageBitmap(int pageElemCount)
        {
            int bytes = (pageElemCount + 7) / 8;
            var bm = new byte[bytes];
            for (int i = 0; i < bytes; i++) bm[i] = 0xFF;

            int extraBits = bytes * 8 - pageElemCount;
            if (extraBits > 0)
            {
                int usedBits = 8 - extraBits;
                bm[bytes - 1] &= (byte)((1 << usedBits) - 1);
            }
            return bm;
        }

        private static bool IsBitmapZero(byte[] bm)
        {
            for (int i = 0; i < bm.Length; i++)
                if (bm[i] != 0) return false;
            return true;
        }

        private void PruneEmptyCandidatePages()
        {
            var toRemove = new List<ulong>();
            foreach (var kv in _candidates)
                if (IsBitmapZero(kv.Value)) toRemove.Add(kv.Key);
            foreach (var k in toRemove) _candidates.Remove(k);
        }

        private static int CountBits(byte[] bm, int elemCount)
        {
            int bytes = (elemCount + 7) / 8;
            int c = 0;
            for (int i = 0; i < bytes; i++)
            {
                byte v = bm[i];
                v = (byte)(v - (v >> 1 & 0x55));
                v = (byte)((v & 0x33) + (v >> 2 & 0x33));
                c += (v + (v >> 4) & 0x0F) * 0x01;
            }
            return c;
        }

        private static void InvertBitmapInPlace(byte[] bm, int elemCount)
        {
            int bytes = (elemCount + 7) / 8;
            for (int i = 0; i < bytes; i++) bm[i] = (byte)~bm[i];
            int extraBits = bytes * 8 - elemCount;
            if (extraBits > 0)
            {
                int usedBits = 8 - extraBits;
                bm[bytes - 1] &= (byte)((1 << usedBits) - 1);
            }
        }

        // ========================= Batched scan helpers =========================

        private List<(ulong Base, uint Length)> BuildRunsFromCandidates()
        {
            var pages = new List<ulong>(_candidates.Keys);
            pages.Sort();

            var runs = new List<(ulong Base, uint Length)>();
            if (pages.Count == 0) return runs;

            ulong runStart = pages[0];
            ulong runEnd = runStart + PAGE_SIZE;

            for (int i = 1; i < pages.Count; i++)
            {
                ulong p = pages[i];
                bool contiguous = p == runEnd;

                // make sure each run won't exceed the bitmap capacity for the current element size
                bool wouldExceed = (runEnd - runStart + PAGE_SIZE) > MaxScanChunkBytesForCurrentElem;

                if (!contiguous || wouldExceed)
                {
                    runs.Add((runStart, (uint)(runEnd - runStart)));
                    runStart = p;
                    runEnd = p + PAGE_SIZE;
                }
                else
                {
                    runEnd += PAGE_SIZE;
                }
            }
            runs.Add((runStart, (uint)(runEnd - runStart)));
            return runs;
        }

        private long BatchedCachedCompareAndIntersect(uint predicateFlag)
        {
            if (!TryResolveScanWindow(out var window))
                return 0;

            if (UseManagedBaseline)
            {
                return ManagedCachedCompareAndIntersect(predicateFlag, window);
            }

            var runs = BuildRunsFromCandidates();
            if (runs.Count == 0) return 0;

            int elemSize = ElemSize;
            uint elemFlag = ElemFlag;

            var args = new ScanArgs
            {
                ProcessId = _attachedPid,
                Flags = elemFlag | predicateFlag,
                TargetByte = 0,
                TargetShort = 0,
                TargetLong = 0,
                TargetCLong = 0
            };

            ulong maxChunkBytes = (ulong)MAX_BITMAP_BYTES * 8UL * (ulong)elemSize;
            ulong maxPagesPerChunk = Math.Max(1UL, maxChunkBytes / PAGE_SIZE);

            foreach (var (runBase, runLenBytes) in runs)
            {
                ulong cur = runBase;
                ulong end = runBase + runLenBytes;

                while (cur < end)
                {
                    ulong bytesRemaining = end - cur;
                    ulong pagesRemaining = bytesRemaining / PAGE_SIZE;

                    ulong pagesThisChunk = Math.Min(pagesRemaining, maxPagesPerChunk);
                    if (pagesThisChunk == 0) pagesThisChunk = 1;

                    uint chunkBytes = (uint)(pagesThisChunk * PAGE_SIZE);

                    args.Address = cur;
                    args.Length = chunkBytes;

                    int elemCount = (int)(chunkBytes / elemSize);
                    int bitmapLen = (elemCount + 7) / 8;
                    byte[] runBitmap = new byte[bitmapLen];

                    unsafe
                    {
                        if (!IoctlInOut(CTL.SCAN_CMP_CACHED, args, sizeof(ScanArgs), runBitmap, bitmapLen, out uint _, out int err))
                        {
                            AppendLog($"SCAN_CMP_CACHED failed @ 0x{cur:X}: {err}");
                        }
                        else
                        {
                            ApplyRunBitmapToPagesIntersectOrSeed(cur, runBitmap, chunkBytes, elemSize, seedIfMissing: false, intersect: true, window, out _);
                        }
                    }

                    cur += chunkBytes;
                }
            }

            return CountAllCandidateBits();
        }

        private long BatchedScanEqualsAndIntersect_Any(byte targetByte, short targetShort, int targetCLong, long targetLong, bool haveShort, bool haveCLong, bool haveLong, bool invertForNE)
        {
            if (!TryResolveScanWindow(out var window))
                return 0;

            if (UseManagedBaseline && haveCLong)
            {
                return ManagedScanEqualsAndIntersect(targetCLong, invertForNE, window);
            }

            var runs = BuildRunsFromCandidates();
            if (runs.Count == 0) return 0;

            int elemSize = ElemSize;
            uint elemFlag = ElemFlag;

            var args = new ScanArgs
            {
                ProcessId = _attachedPid,
                Flags = elemFlag | Flags.SCAN_PRED_EQ,
                TargetByte = targetByte,
                TargetShort = targetShort,
                TargetLong = targetLong,
                TargetCLong = targetCLong
            };

            ulong maxChunkBytes = (ulong)MAX_BITMAP_BYTES * 8UL * (ulong)elemSize;
            ulong maxPagesPerChunk = Math.Max(1UL, maxChunkBytes / PAGE_SIZE);

            foreach (var (runBase, runLenBytes) in runs)
            {
                ulong cur = runBase;
                ulong end = runBase + runLenBytes;

                while (cur < end)
                {
                    ulong bytesRemaining = end - cur;
                    ulong pagesRemaining = bytesRemaining / PAGE_SIZE;

                    ulong pagesThisChunk = Math.Min(pagesRemaining, maxPagesPerChunk);
                    if (pagesThisChunk == 0) pagesThisChunk = 1;

                    uint chunkBytes = (uint)(pagesThisChunk * PAGE_SIZE);

                    args.Address = cur;
                    args.Length = chunkBytes;

                    int elemCount = (int)(chunkBytes / elemSize);
                    int bitmapLen = (elemCount + 7) / 8;
                    byte[] runBitmap = new byte[bitmapLen];

                    unsafe
                    {
                        if (!IoctlInOut(CTL.SCAN, args, sizeof(ScanArgs), runBitmap, bitmapLen, out uint _, out int err))
                        {
                            AppendLog($"SCAN (EQ) failed @ 0x{cur:X}: {err}");
                        }
                        else
                        {
                            if (invertForNE)
                                InvertBitmapInPlace(runBitmap, elemCount);

                            ApplyRunBitmapToPagesIntersectOrSeed(cur, runBitmap, chunkBytes, elemSize, seedIfMissing: false, intersect: true, window, out _);
                        }
                    }

                    cur += chunkBytes;
                }
            }

            return CountAllCandidateBits();
        }

        private long ApplyRunBitmapToPagesIntersectOrSeed(
            ulong runBase,
            byte[] runBitmap,
            ulong runLenBytes,
            int elemSize,
            bool seedIfMissing,
            bool intersect,
            ScanWindow window,
            out long addedWhenSeeding)
        {
            addedWhenSeeding = 0;
            long totalHits = 0;

            int pageElemCount = PAGE_SIZE / elemSize;
            int pageBitmapBytes = (pageElemCount + 7) / 8;

            // How many pages are covered by this run
            ulong pagesInRun = (runLenBytes + PAGE_SIZE - 1) / PAGE_SIZE;

            for (ulong pi = 0; pi < pagesInRun; pi++)
            {
                ulong pageBase = runBase + pi * PAGE_SIZE;

                // Compute element offset from run start to this page start
                long elemsBefore = (long)((pageBase - runBase) / (ulong)elemSize);
                int bitOffset = (int)(elemsBefore & 7);   // 0..7 bit shift inside first byte
                int byteOffset = (int)(elemsBefore >> 3);  // whole bytes to skip

                if (!_candidates.TryGetValue(pageBase, out var bm))
                {
                    if (!seedIfMissing) continue;
                    bm = new byte[pageBitmapBytes]; // zeroed
                    _candidates[pageBase] = bm;
                }

                int hitsBefore = CountBits(bm, pageElemCount);

                // Build an aligned slice of 'runBitmap' for this page (bit-accurate)
                for (int i = 0; i < pageBitmapBytes; i++)
                {
                    byte b0 = (byte)(byteOffset + i < runBitmap.Length ? runBitmap[byteOffset + i] : 0);
                    byte b1 = (byte)(byteOffset + i + 1 < runBitmap.Length ? runBitmap[byteOffset + i + 1] : 0);

                    byte aligned = bitOffset == 0
                        ? b0
                        : (byte)(b0 >> bitOffset | b1 << 8 - bitOffset);

                    if (intersect)
                        bm[i] &= aligned;
                    else
                        bm[i] |= aligned;
                }

                // Mask off unused bits at the end of the page
                int extraBits = pageBitmapBytes * 8 - pageElemCount;
                if (extraBits > 0)
                {
                    int usedBits = 8 - extraBits;
                    bm[pageBitmapBytes - 1] &= (byte)((1 << usedBits) - 1);
                }

                MaskBitmapToWindow(bm, elemSize, pageElemCount, pageBase, window);

                int hitsAfter = CountBits(bm, pageElemCount);
                totalHits += hitsAfter;
                if (!intersect) addedWhenSeeding += hitsAfter - hitsBefore;
            }

            return totalHits;
        }

        private long CountAllCandidateBits()
        {
            long total = 0;
            int elemPerPage = PageElemCount;
            foreach (var kv in _candidates)
            {
                total += CountBits(kv.Value, elemPerPage);
            }
            return total;
        }

        private void MaskBitmapToWindow(byte[] bitmap, int elemSize, int pageElemCount, ulong pageBase, ScanWindow window)
        {
            if (!window.Enabled)
            {
                return;
            }

            int pageBitmapBytes = bitmap.Length;
            ulong pageStart = pageBase;
            ulong pageEnd = pageBase + PAGE_SIZE;

            ulong allowStart = Math.Max(pageStart, window.Start);
            ulong allowEnd = Math.Min(pageEnd, window.EndExclusive);

            if (allowEnd <= allowStart)
            {
                Array.Clear(bitmap, 0, pageBitmapBytes);
                return;
            }

            ulong startOffset = allowStart <= pageStart ? 0UL : allowStart - pageStart;
            ulong endOffset = allowEnd <= pageStart ? 0UL : allowEnd - pageStart;

            int firstElem = (int)Math.Min((ulong)pageElemCount, DivideCeiling(startOffset, (ulong)elemSize));
            int lastElemExclusive = (int)Math.Min((ulong)pageElemCount, DivideCeiling(endOffset, (ulong)elemSize));

            if (lastElemExclusive <= firstElem)
            {
                Array.Clear(bitmap, 0, pageBitmapBytes);
                return;
            }

            ClearBitmapElements(bitmap, 0, firstElem);
            ClearBitmapElements(bitmap, lastElemExclusive, pageElemCount);
        }

        private static void ClearBitmapElements(byte[] bitmap, int startElem, int endElem)
        {
            for (int elem = startElem; elem < endElem; elem++)
            {
                int byteIndex = elem >> 3;
                int bit = elem & 7;
                bitmap[byteIndex] &= (byte)~(1 << bit);
            }
        }

        private static ulong DivideCeiling(ulong value, ulong divisor)
        {
            if (divisor == 0)
            {
                return 0;
            }

            if (value == 0)
            {
                return 0;
            }

            ulong adjusted = value + divisor - 1UL;
            if (adjusted < value)
            {
                return ulong.MaxValue;
            }

            return adjusted / divisor;
        }

        private static ulong AlignDown(ulong value, ulong alignment)
        {
            if (alignment == 0)
            {
                return value;
            }

            return value & ~(alignment - 1UL);
        }

        private static ulong AlignUp(ulong value, ulong alignment)
        {
            if (alignment == 0)
            {
                return value;
            }

            ulong mask = alignment - 1UL;
            if ((value & mask) == 0)
            {
                return value;
            }

            ulong result = (value | mask) + 1UL;
            return result < value ? ulong.MaxValue : result;
        }

        private int GetPointerSize()
        {
            if (_cachedPointerSize != 0)
                return _cachedPointerSize;

            int defaultSize = IntPtr.Size;

            try
            {
                if (_hProcess == nint.Zero)
                {
                    _cachedPointerSize = defaultSize;
                    return _cachedPointerSize;
                }

                if (PsApi.IsWow64Process(_hProcess, out bool isWow64))
                {
                    _cachedPointerSize = isWow64 ? 4 : defaultSize;
                }
                else
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err != 0)
                        AppendLog($"IsWow64Process failed: {err}");
                    _cachedPointerSize = defaultSize;
                }
            }
            catch (EntryPointNotFoundException)
            {
                _cachedPointerSize = defaultSize;
            }
            catch (Exception ex)
            {
                AppendLog("Pointer size detection error: " + ex.Message);
                _cachedPointerSize = defaultSize;
            }

            return _cachedPointerSize;
        }

        // ========================= Baseline management =========================

        private void ManagedRefreshBaselineFromCandidates()
        {
            _managedBaseline.Clear();
            if (_candidates.Count == 0) return;

            byte[] page = new byte[PAGE_SIZE];
            var pages = new List<ulong>(_candidates.Keys);

            foreach (var pageBase in pages)
            {
                if (!DriverRead(_attachedPid, pageBase, page, out uint got) || got != PAGE_SIZE)
                    continue;

                byte[] snapshot = new byte[PAGE_SIZE];
                Buffer.BlockCopy(page, 0, snapshot, 0, PAGE_SIZE);
                _managedBaseline[pageBase] = snapshot;
            }
        }

        private bool RestoreManagedBaselineFromOriginal()
        {
            _managedBaseline.Clear();
            if (_userSnapshot.Count == 0) return false;

            foreach (var kv in _userSnapshot)
            {
                byte[] snapshot = kv.Value;
                if (snapshot == null || snapshot.Length != PAGE_SIZE)
                    continue;

                _managedBaseline[kv.Key] = (byte[])snapshot.Clone();
            }

            return _managedBaseline.Count > 0;
        }

        // Rebuild the driver's cached baseline from CURRENT memory for all candidate pages.
        // Call this ONLY after a refinement step (or once after First Scan) so future filters compare vs the previous step.
        private void RefreshBaselineFromCandidates()
        {
            if (!_isAttached || _candidates.Count == 0) return;

            if (UseManagedBaseline)
            {
                ManagedRefreshBaselineFromCandidates();
                return;
            }

            _managedBaseline.Clear();

            var init = new PrevInit { ProcessId = _attachedPid, Flags = ElemFlag };
            unsafe
            {
                if (!IoctlInOnly(CTL.PREV_RESET, init, sizeof(PrevInit), out int errRst))
                {
                    AppendLog($"prev_reset (refresh) failed: {errRst}");
                    return;
                }
            }

            byte[] page = new byte[PAGE_SIZE];

            // Snapshot only candidate pages to keep things fast
            foreach (var pageBase in _candidates.Keys)
            {
                if (!DriverRead(_attachedPid, pageBase, page, out uint got) || got != PAGE_SIZE)
                    continue;

                var hdr = new PrevPageHdr { PageBase = pageBase, DataLen = PAGE_SIZE };
                unsafe
                {
                    int total = sizeof(PrevPageHdr) + PAGE_SIZE;
                    nint buf = Marshal.AllocHGlobal(total);
                    try
                    {
                        Marshal.StructureToPtr(hdr, buf, false);
                        Marshal.Copy(page, 0, buf + sizeof(PrevPageHdr), PAGE_SIZE);
                        if (!IoctlRaw(CTL.PREV_PUSH, buf, total, nint.Zero, 0, out uint _, out int errPush))
                            AppendLog($"prev_push (refresh) failed @ 0x{pageBase:X}: {errPush}");
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
            }
        }

        // Load ORIGINAL snapshot into the driver's cached baseline
        private bool RestoreBaselineFromOriginal()
        {
            if (UseManagedBaseline)
            {
                return RestoreManagedBaselineFromOriginal();
            }

            if (_userSnapshot.Count == 0) return false;

            _managedBaseline.Clear();

            var init = new PrevInit { ProcessId = _attachedPid, Flags = ElemFlag };
            unsafe
            {
                if (!IoctlInOnly(CTL.PREV_RESET, init, sizeof(PrevInit), out int errRst))
                {
                    AppendLog($"prev_reset (original) failed: {errRst}");
                    return false;
                }
            }

            foreach (var kv in _userSnapshot)
            {
                ulong pageBase = kv.Key;
                byte[] snapshot = kv.Value;
                if (snapshot == null || snapshot.Length != PAGE_SIZE) continue;

                var hdr = new PrevPageHdr { PageBase = pageBase, DataLen = PAGE_SIZE };
                unsafe
                {
                    int total = sizeof(PrevPageHdr) + PAGE_SIZE;
                    nint buf = Marshal.AllocHGlobal(total);
                    try
                    {
                        Marshal.StructureToPtr(hdr, buf, false);
                        Marshal.Copy(snapshot, 0, buf + sizeof(PrevPageHdr), PAGE_SIZE);
                        if (!IoctlRaw(CTL.PREV_PUSH, buf, total, nint.Zero, 0, out uint _, out int errPush))
                        {
                            AppendLog($"prev_push (original) failed @ 0x{pageBase:X}: {errPush}");
                            // keep going; best-effort
                        }
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
            }

            return true;
        }

        // ========================= Driver I/O =========================

        private const int ERROR_PARTIAL_COPY = 299;
        private const int ERROR_INVALID_PARAMETER = 87;

        private bool DriverRead(uint pid, ulong remoteAddr, byte[] dst, out uint got)
        {
            got = 0;
            // Offline guard: windows opened while detached (Path/Profile editor, pixel
            // tests) must fail cleanly instead of sending IOCTLs on a null device handle.
            if (!_isAttached || _hDevice == null || _hDevice.IsInvalid || pid == 0)
                return false;

            nint data = Marshal.AllocHGlobal(dst.Length);
            try
            {
                var req = new Request64
                {
                    ProcessId = pid,
                    Target = remoteAddr,
                    Buffer = (ulong)data.ToInt64(),
                    Size = (uint)dst.Length,
                    ReturnSize = 0
                };

                int sz = Marshal.SizeOf<Request64>();
                nint inBuf = Marshal.AllocHGlobal(sz);
                nint outBuf = Marshal.AllocHGlobal(sz);
                try
                {
                    Marshal.StructureToPtr(req, inBuf, false);

                    bool ok = IoctlRaw(CTL.READ, inBuf, sz, outBuf, sz, out uint _, out int err);
                    var rsp = Marshal.PtrToStructure<Request64>(outBuf);
                    got = (uint)rsp.ReturnSize;

                    if (!ok)
                    {
                        if (err != ERROR_PARTIAL_COPY || got == 0)
                        {
                            return false;
                        }
                    }

                    if (got > dst.Length)
                    {
                        got = (uint)dst.Length;
                    }

                    if (got > 0)
                    {
                        Marshal.Copy(data, dst, 0, (int)got);
                        return true;
                    }

                    return false;
                }
                finally
                {
                    Marshal.FreeHGlobal(inBuf);
                    Marshal.FreeHGlobal(outBuf);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(data);
            }
        }

        private bool IoctlInOnly(uint code, object structValue, int inSize, out int lastError)
        {
            lastError = 0;
            nint inBuf = Marshal.AllocHGlobal(inSize);
            try
            {
                Marshal.StructureToPtr(structValue, inBuf, false);
                bool ok = Native.DeviceIoControl(_hDevice, code, inBuf, (uint)inSize,
                                                 nint.Zero, 0, out uint _, nint.Zero);
                if (!ok) lastError = Marshal.GetLastWin32Error();
                return ok;
            }
            finally
            {
                Marshal.FreeHGlobal(inBuf);
            }
        }

        private bool IoctlInOut(uint code, object inStruct, int inSize, byte[] outBytes, int outSize, out uint bytesReturned, out int lastError)
        {
            lastError = 0;
            bytesReturned = 0;
            nint inBuf = Marshal.AllocHGlobal(inSize);
            nint outBuf = Marshal.AllocHGlobal(outSize);
            try
            {
                Marshal.StructureToPtr(inStruct, inBuf, false);
                bool ok = Native.DeviceIoControl(_hDevice, code, inBuf, (uint)inSize,
                                                 outBuf, (uint)outSize, out bytesReturned, nint.Zero);
                if (!ok)
                {
                    lastError = Marshal.GetLastWin32Error();
                    return false;
                }
                if (outSize > 0)
                    Marshal.Copy(outBuf, outBytes, 0, (int)bytesReturned);
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(inBuf);
                Marshal.FreeHGlobal(outBuf);
            }
        }

        private bool IoctlRaw(uint code, nint inBuf, int inSize, nint outBuf, int outSize, out uint bytesReturned, out int lastError)
        {
            lastError = 0;
            bytesReturned = 0;
            bool ok = Native.DeviceIoControl(_hDevice, code, inBuf, (uint)inSize, outBuf, (uint)outSize, out bytesReturned, nint.Zero);
            if (!ok) lastError = Marshal.GetLastWin32Error();
            return ok;
        }

        private static class CTL
        {
            private const uint FILE_DEVICE_UNKNOWN = 0x00000022;
            private const uint METHOD_BUFFERED = 0;
            private const uint METHOD_OUT_DIRECT = 2;
            private const uint FILE_ANY_ACCESS = 0;

            private static uint CTL_CODE(uint devType, uint function, uint method, uint access)
                => devType << 16 | access << 14 | function << 2 | method;

            public static readonly uint READ = CTL_CODE(FILE_DEVICE_UNKNOWN, 0x697, METHOD_BUFFERED, FILE_ANY_ACCESS);
            public static readonly uint WRITE = CTL_CODE(FILE_DEVICE_UNKNOWN, 0x698, METHOD_BUFFERED, FILE_ANY_ACCESS);
            public static readonly uint SCAN = CTL_CODE(FILE_DEVICE_UNKNOWN, 0x69A, METHOD_OUT_DIRECT, FILE_ANY_ACCESS);
            public static readonly uint PREV_RESET = CTL_CODE(FILE_DEVICE_UNKNOWN, 0x69C, METHOD_BUFFERED, FILE_ANY_ACCESS);
            public static readonly uint PREV_PUSH = CTL_CODE(FILE_DEVICE_UNKNOWN, 0x69D, METHOD_BUFFERED, FILE_ANY_ACCESS);
            public static readonly uint SCAN_CMP_CACHED = CTL_CODE(FILE_DEVICE_UNKNOWN, 0x69E, METHOD_OUT_DIRECT, FILE_ANY_ACCESS);
        }

        private static class Flags
        {
            public const uint SCAN_ELEM_BYTE = 0x01;
            public const uint SCAN_ELEM_SHORT = 0x02;
            public const uint SCAN_ELEM_LONG64 = 0x04; // 8-byte
            public const uint SCAN_ELEM_CLONG = 0x08; // NEW: C long (4-byte on Windows)

            public const uint SCAN_PRED_EQ = 0x10;
            public const uint SCAN_PRED_NE = 0x20;
            public const uint SCAN_PRED_GT = 0x40;
            public const uint SCAN_PRED_LT = 0x80;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct Request64
        {
            public ulong ProcessId; // x64 HANDLE size
            public ulong Target;
            public ulong Buffer;
            public uint Size;
            public ulong ReturnSize;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct ScanArgs
        {
            public ulong ProcessId; // x64 HANDLE size
            public ulong Address;
            public uint Length;
            public uint Flags;
            public byte TargetByte;
            public short TargetShort;
            public long TargetLong;  // 8-byte target
            public int TargetCLong; // NEW: 4-byte C long target (Windows)
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct PrevInit
        {
            public ulong ProcessId; // x64 HANDLE size
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct PrevPageHdr
        {
            public ulong PageBase;
            public uint DataLen;
        }

        // ========================= BOT LOGIC =========================



        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(nint hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(nint hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern nint GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);


        private const int SW_RESTORE = 9;

        private bool _isMovementBotRunning;
        public bool IsMovementBotRunningInternal => _isMovementBotRunning;
        private bool _isHealManaBotRunning;
        public bool IsHealManaBotRunningInternal => _isHealManaBotRunning;
        private bool _isLootBotRunning;
        public bool IsLootBotRunningInternal => _isLootBotRunning;
        // One-shot flag so the UIPI/elevation warning is logged only once per session.
        private bool _elevationWarningLogged;
        private CancellationTokenSource? _movementBotCts;
        private CancellationTokenSource? _healManaBotCts;
        private int _standalonePlayerMarkerStopHandled;
        private CancellationTokenSource? _lootBotCts;
        private Task? _movementBotTask;
        private Task? _healManaBotTask;
        private Task? _lootBotTask;
        private MovementSystem? _movementSystem;
        private WKeyCameraController? _wKeyCameraController;
        private HealManaSystem? _healManaSystem;
        private LootSystem? _lootSystem;

        // Serializes camera-session creation with the standalone-loot startup decision
        // so neither entry point can pass its exclusivity check while the other is
        // starting. Only short startup/registration work is done under this lock;
        // running bot loops, scans and awaits never hold it.
        private readonly object _cameraRuntimeStartupGate = new();

        // Automatic crash/disconnect recovery. The latches ensure only one recovery runs
        // and that a manual Stop All or a second failure cannot start a competing one.
        private readonly InternetConnectionProbe _internetConnectionProbe = new();
        private readonly GameClientStartupService _gameClientStartupService;
        private readonly Func<GameCrashRecoveryService>? _recoveryFactory;
        private readonly Action _showDriverUnavailableError;
        private readonly object _gameRecoveryGate = new();
        private readonly GameRecoveryRetryPolicy _gameRecoveryRetries = new();
        private CancellationTokenSource? _gameRecoveryCts;
        private int _gameRecoveryActive;
        private bool _gameAutomationShuttingDown;
        private Task? _diagnosticAttachTask;

        internal bool IsGameRecoveryActive => Volatile.Read(ref _gameRecoveryActive) != 0;

        // Deterministic test seam: invoked while the startup gate is held, after the
        // standalone-loot runtime has been registered and before the gate is released.
        // Null in production.
        internal Action? CameraRuntimeStartupGateHeldForTests { get; set; }

        // --- Route Workflow Coordinator ---
        private BotWorkflowCoordinator? _workflowCoordinator;
        private Task? _workflowTask;
        private BotProfileLoader? _profileLoader;

        // --- Run-duration auto-stop timer ---
        // Optional deadline ("run for N minutes") armed from the Bot window. When it
        // expires, every bot action is stopped (workflow + movement/heal/loot).
        // Null means no timer is armed (run indefinitely).
        private CancellationTokenSource? _autoStopCts;
        private DateTime? _autoStopAt;
        private int _gameFailureStopHandled;
        /// <summary>One-shot latch for the standalone (non-workflow) death response.</summary>
        private int _standalonePlayerDeathHandled;
        private readonly object _gameConnectionMonitorLock = new();
        private CancellationTokenSource? _gameConnectionMonitorCts;
        private GameMemoryService? _gameConnectionMonitorMemoryService;
        private Task? _gameConnectionMonitorTask;

        // --- Pause / Resume ---
        // Pause never cancels anything: every bot loop suspends in place at its next
        // pause checkpoint, so Resume continues exactly where the bot was paused
        // (same workflow step, same waypoint, same retry counters). One shared
        // controller is passed to the workflow coordinator + path runner; the simple
        // movement/heal/loot loops use it directly.
        public BotPauseController PauseController { get; } = new();

        /// <summary>True while the bot is paused (all bot loops suspended in place).</summary>
        public bool IsBotPaused => PauseController.IsPaused;

        /// <summary>
        /// Freezes every running bot loop in place. Safe to call when nothing runs
        /// (no-op with a log). Resume with <see cref="ResumeAllBots"/>.
        /// </summary>
        public void PauseAllBots()
        {
            bool anythingRunning = _isMovementBotRunning || _isHealManaBotRunning || _isLootBotRunning
                || (_workflowCoordinator?.IsRunning == true);
            if (!anythingRunning)
            {
                AppendBotLog("Pause requested but no bot is running.");
                return;
            }
            if (PauseController.IsPaused) return;
            PauseController.Pause();
            // Release held inputs immediately so the character halts instead of
            // running / attacking while the loops suspend at their next checkpoint.
            try { _movementSystem?.CancelMobGrouping("bot paused"); } catch { }
            try { _movementSystem?.StopMoving(); } catch { }
            try { _movementSystem?.ReleaseCombatKeys(); } catch { }
            try { _workflowCoordinator?.RequestPauseInputRelease(); } catch { }
            AppendBotLog("[Pause] Bot paused — resume with Unpause to continue where it stopped.");
        }

        /// <summary>Resumes every paused bot loop where it was paused.</summary>
        public void ResumeAllBots()
        {
            if (!PauseController.IsPaused)
            {
                AppendBotLog("Resume requested but the bot is not paused.");
                return;
            }
            FocusGameWindow();
            PauseController.Resume();
            AppendBotLog("[Pause] Bot resumed — continuing where it was paused.");
        }

        public void TogglePause()
        {
            if (PauseController.IsPaused) ResumeAllBots();
            else PauseAllBots();
        }

        /// <summary>Releases held movement/combat inputs (pause path + stop path).</summary>
        private void ReleaseAllBotInputs()
        {
            try { _movementSystem?.CancelMobGrouping("bot stop/input cleanup"); } catch { }
            try { _movementSystem?.StopMoving(); } catch { }
            try { _movementSystem?.ReleaseCombatKeys(); } catch { }
            try { _workflowCoordinator?.RequestPauseInputRelease(); } catch { }
        }

        private static bool IsTaskActive(Task? task) => task != null && !task.IsCompleted;

        /// <summary>
        /// Rejects a new camera-owning runtime while another bot workflow, standalone
        /// bot, movement diagnostic or still-running cleanup task is active. This is
        /// the shared exclusivity guard used before any new W-camera controller is
        /// constructed, so a new session can never invalidate a running workflow.
        /// </summary>
        private bool TryEnsureNoActiveCameraRuntime(string action, string logPrefix = "")
        {
            string? busyReason = CameraSessionExclusivity.FindConflict(
                workflowRunning: IsWorkflowRunning,
                movementRunning: _isMovementBotRunning,
                lootRunning: _isLootBotRunning,
                movementDiagnosticBlocking: MovementDiagnostic.BlocksOtherRuntimes,
                workflowTaskActive: IsTaskActive(_workflowTask),
                movementTaskActive: IsTaskActive(_movementBotTask),
                lootTaskActive: IsTaskActive(_lootBotTask));

            if (busyReason == null)
                return true;

            AppendBotLog($"{logPrefix}{action} rejected: {busyReason}. Stop/wait for it to finish before starting a new camera-owning operation.");
            return false;
        }

        /// <summary>
        /// Prepares a replacement Path run from the existing standalone runtime without
        /// waiting on the WPF UI thread. The old movement/heal/loot tasks are asked to
        /// cancel with the established methods; if any task is still completing its
        /// captured cleanup, the replacement is rejected so a new run can never overlap
        /// the old one. Active flags are owned by the tasks and are never reset here.
        /// </summary>
        private bool TryPrepareReplacementCameraSession(string action)
        {
            if (IsWorkflowRunning || IsTaskActive(_workflowTask))
            {
                AppendBotLog($"[Path Editor] {action} rejected: the profile workflow is still running or cleaning up.");
                return false;
            }

            // Request normal cancellation/cleanup of the existing standalone runtime.
            _movementBotCts?.Cancel();
            _healManaBotCts?.Cancel();
            _lootBotCts?.Cancel();

            try { _lootSystem?.Stop(); } catch (Exception ex) { AppendBotLog($"[Path Editor] Previous loot cleanup error: {ex.Message}"); }
            try { _movementSystem?.ReleaseCameraOwnership(); } catch (Exception ex) { AppendBotLog($"[Path Editor] Previous movement cleanup error: {ex.Message}"); }
            _wKeyCameraController?.EndSession();

            // Cancellation is only a request. A task that still runs may write state,
            // release W, stop its services or touch the camera during initialization of
            // the replacement, so the replacement must wait for actual completion.
            bool movementTaskActive = IsTaskActive(_movementBotTask);
            bool lootTaskActive = IsTaskActive(_lootBotTask);
            bool healTaskActive = IsTaskActive(_healManaBotTask);
            if (movementTaskActive || lootTaskActive || healTaskActive)
            {
                AppendBotLog($"[Path Editor] {action} rejected: the previous run is still stopping " +
                    $"(movement task active={movementTaskActive}, loot task active={lootTaskActive}, heal task active={healTaskActive}). " +
                    "Retry once its cleanup has finished.");
                return false;
            }

            if (_wKeyCameraController is { IsEnded: false })
            {
                AppendBotLog($"[Path Editor] {action} rejected: the previous camera session is still releasing protected input/camera ownership. Retry once it has finished.");
                return false;
            }

            return true;
        }

        /// <summary>
        /// Loot started together with a running movement bot must reuse that workflow's
        /// controller. A standalone/ended controller is never reused for standalone loot.
        /// </summary>
        private WKeyCameraController? GetSharedCameraControllerForLoot()
        {
            if (_isMovementBotRunning &&
                _wKeyCameraController is { IsAcceptingOperations: true })
                return _wKeyCameraController;

            return null;
        }

        public bool IsWorkflowRunning => _workflowCoordinator?.IsRunning ?? false;

        public string MobGroupingStatus => _isMovementBotRunning && _movementSystem != null
            ? _movementSystem.MobGroupingStatus
            : _workflowCoordinator?.IsRunning == true
                ? _workflowCoordinator.MobGroupingStatus
                : "Waiting for combat";

        /// <summary>
        /// User-friendly text for the current workflow stage (no raw phase enum names).
        /// </summary>
        public string WorkflowPhaseText
        {
            get
            {
                var phase = _workflowCoordinator?.CurrentPhase ?? BotPhase.Idle;
                string baseText = phase switch
                {
                    BotPhase.Idle => "Idle",
                    BotPhase.DetectCityStart => "Checking city position",
                    BotPhase.PathStep => "Following path",
                    BotPhase.Repot => "Repotting",
                    BotPhase.OperationStep => "Running custom operation",
                    BotPhase.ExpLoop => "EXP hunting",
                    BotPhase.NeedRepot => "Returning to city",
                    BotPhase.Stopping => "Stopping",
                    BotPhase.Failed => "Failed",
                    _ => phase.ToString()
                };

                var stepText = _workflowCoordinator?.CurrentStepText;
                if (!string.IsNullOrEmpty(stepText))
                    baseText += $" — {stepText}";

                if (PauseController.IsPaused && (_workflowCoordinator?.IsRunning == true))
                    baseText = "Paused — " + baseText;

                return baseText;
            }
        }

        public BotProfile? ActiveProfile => _workflowCoordinator?.ActiveProfile;

        /// <summary>
        /// How many full repot-&gt;exp cycles the workflow has completed in this run.
        /// Shown in the Bot Control Panel next to the current stage.
        /// </summary>
        public int WorkflowCycleCount => _workflowCoordinator?.CompletedCycles ?? 0;

        /// <summary>
        /// Total active work time of every bot run in this session (pauses excluded).
        /// Shown in the read-only Statistics section of the Bot Control Panel.
        /// </summary>
        public string StatisticsWorkTimeText => BotStatisticsService.Instance.WorkTimeText;

        /// <summary>Total completed workflow cycles in this session.</summary>
        public int StatisticsCompletedCycles => BotStatisticsService.Instance.CompletedCycles;

        /// <summary>Total items sold by the bot in this session.</summary>
        public int StatisticsItemsSold => BotStatisticsService.Instance.ItemsSold;

        /// <summary>
        /// Money ("segel", <c>[Ares.exe + 0x493C58] + 0xEBC</c>) gained/lost since money
        /// tracking started in this session (profile restarts and crash recoveries keep the
        /// running total). The zero point is read when the first profile starts and the value
        /// is refreshed during the workflow, after sales and at shutdown.
        /// </summary>
        public string StatisticsMoneyChangeText => BotStatisticsService.Instance.MoneyChangeText;

        /// <summary>
        /// Starts the route workflow (Stage 1 Repot, Stage 2 Go to EXP chain,
        /// Stage 3 EXP Path) for the given profile. Requires a non-null valid profile;
        /// there is no no-profile fallback mode.
        /// </summary>
        public void StartWorkflow(BotProfile profile) =>
            StartWorkflowCore(profile, fromCrashRecovery: false);

        private (BotWorkflowCoordinator Coordinator, Task Workflow)? StartWorkflowCore(
            BotProfile profile, bool fromCrashRecovery,
            CancellationToken startupToken = default, Action? onStarted = null, int? potionRecoveryStep = null)
        {
            // A manual workflow start is authoritative: it must abort an automatic
            // recovery that is still waiting for internet / logging in. The recovery's
            // own final step passes fromCrashRecovery=true so it does not cancel itself.
            if (!fromCrashRecovery)
            {
                bool automaticOperationActive = IsGameRecoveryActive;
                CancelGameRecovery("manual workflow start");
                if (automaticOperationActive)
                {
                    AppendBotLog("[Startup] Automatic game operation is stopping. Wait for attachment cleanup before starting manually.");
                    return null;
                }
            }

            startupToken.ThrowIfCancellationRequested();

            if (!_isAttached) { AppendLog("Attach first."); return null; }
            if (_workflowCoordinator?.IsRunning == true) { AppendLog("Workflow already running."); return null; }
            if (BlockNormalActionForMovementDiagnostic("Start Workflow"))
                return null;
            // Fast-fail before touching window focus; the startup gate re-checks this
            // atomically before the camera session is registered.
            if (!TryEnsureNoActiveCameraRuntime("Start Workflow"))
                return null;

            FocusGameWindow();

            // Detect window offset (auto or from profile)
            int offsetX = profile.WindowOffsetX;
            int offsetY = profile.WindowOffsetY;
            DetectAndSetWindowOffset(offsetX, offsetY);

            // The runtime check, session check and controller registration form one
            // atomic startup decision against standalone-loot startup.
            ulong baseAddr;
            GameMemoryService memoryService;
            lock (_cameraRuntimeStartupGate)
            {
                if (!TryEnsureNoActiveCameraRuntime("Start Workflow"))
                    return null;

                baseAddr = FindModuleInScanner("Ares.exe", false);
                if (baseAddr == 0)
                {
                    _pointerScanner?.RefreshModules();
                    baseAddr = FindModuleInScanner("Ares.exe", true);
                }
                if (baseAddr == 0)
                {
                    AppendLog("Failed to resolve module base for GameMemoryService.");
                    return null;
                }

                memoryService = new GameMemoryService(_attachedPid, DriverRead, DriverWrite, baseAddr, GetPointerSize(), AppendBotLog);
                if (WKeyCameraController.HasActiveSession(_attachedPid, baseAddr))
                {
                    AppendBotLog("[Coordinator] Start Workflow rejected: another camera session is still active. Retry after its cleanup finishes.");
                    return null;
                }
                try
                {
                    _wKeyCameraController = new WKeyCameraController(memoryService, AppendBotLog);
                }
                catch (InvalidOperationException ex)
                {
                    AppendBotLog($"[Coordinator] Start Workflow rejected: {ex.Message}");
                    return null;
                }
            }
            // Money ("segel") zero point: the first profile of the session fixes the
            // reference. Every later profile start (including the automatic restart after
            // a crash recovery) only re-anchors that reference, so the money already shown
            // in the Statistics section is never thrown away.
            bool moneyBaselineRead = memoryService.TryReadMoneySegel(out int moneyAtProfileStart);
            bool hadBaseline = BotStatisticsService.Instance.HasMoneyBaseline;
            BotStatisticsService.Instance.BeginProfileMoney(memoryService, moneyBaselineRead ? moneyAtProfileStart : null);
            if (hadBaseline)
            {
                AppendBotLog(moneyBaselineRead
                    ? $"Money zero point re-anchored at profile start: {moneyAtProfileStart}; total since tracking started {BotStatisticsService.FormatMoneyChange(BotStatisticsService.Instance.MoneyChangeSinceProfileStart)}."
                    : "Money unavailable at restart. Keeping the total until the first successful read establishes the new balance.");
            }
            else
            {
                AppendBotLog(moneyBaselineRead
                    ? $"Money baseline captured at profile start: {moneyAtProfileStart}."
                    : "Money baseline unavailable at profile start. Waiting for the first successful read.");
            }

            var repotSystem = new RepotSystem(memoryService, AppendBotLog, _wKeyCameraController);
            var repotDetector = new RepotDetectorService(AppendBotLog);
            var pathLoader = new SavedPathLoader(AppendBotLog);
            startupToken.ThrowIfCancellationRequested();
            if (!fromCrashRecovery)
                _gameRecoveryRetries.Reset();
            Interlocked.Exchange(ref _gameFailureStopHandled, 0);
            Interlocked.Exchange(ref _standalonePlayerDeathHandled, 0);
            var pathRunner = new PathRunnerService(
                memoryService,
                AppendBotLog,
                wKeyCameraController: _wKeyCameraController)
            {
                OnGameUnresponsiveDetected = reason => HandleGameConnectionFailure(reason, movementDerived: true),
                DequeueMovementDesync = TryDequeueMovementDesync
            };
            var itemSeller = new ItemSellerService(memoryService, AppendBotLog, _wKeyCameraController);
            var positionSync = new PositionSyncService(
                memoryService, AppendBotLog, FocusGameWindow,
                wKeyCameraController: _wKeyCameraController);
            var waypointRecoveryExecutor = new WaypointRecoveryExecutor(
                memoryService,
                pathLoader,
                itemSeller,
                profile,
                AppendBotLog,
                FocusGameWindow,
                positionSync,
                _wKeyCameraController,
                PauseController);
            pathRunner.WaypointRecoveryExecutor = waypointRecoveryExecutor;

            var operationContext = new OperationContext(
                memoryService,
                pathRunner,
                itemSeller,
                profile,
                AppendBotLog,
                FocusGameWindow,
                positionSync,
                _wKeyCameraController);
            var operationRunner = new OperationRunnerService(operationContext, AppendBotLog);

            AresProcessIdentity? workflowClient = _attachedGameClient;
            _workflowCoordinator = new BotWorkflowCoordinator(
                memoryService, repotSystem, repotDetector, pathLoader, pathRunner, operationRunner,
                profile, AppendBotLog, FocusGameWindow, positionSync, CreateHpPotionThresholdProvider(memoryService))
            {
                PauseController = PauseController,
                RefreshPositionAfterLogin = fromCrashRecovery,
                PotionRecoveryStep = potionRecoveryStep,
                RecoverRuntimeFailures = workflowClient != null,
                DropItemsToStorageHouseAsync = token => itemSeller.DropItemsToStorageHouseAsync(PauseController, token),
                // A confirmed death is a recoverable workflow event owned by the coordinator:
                // it waits five minutes, teleports to town and restarts the whole profile.
                // It must never be routed into the global connection-failure stop.
                OnPlayerDeathDetected = () => AppendBotLog("[DeathRecovery] Death confirmed — the workflow waits, teleports to town and restarts the profile automatically."),
                ShouldStopOnOtherPlayerDetected = () => StopOnOtherPlayerDetected
            };
            pathRunner.PauseController = PauseController;
            operationRunner.PauseController = PauseController;
            // A previous run may have been stopped while paused — always start unpaused.
            PauseController.Resume();
            AppendBotLog($"Starting workflow with profile '{profile.Name}'.");

            _workflowCoordinator.OnPhaseChanged = phaseName =>
            {
                System.Windows.Application.Current?.Dispatcher?.Invoke(() =>
                {
                    OnPropertyChanged(nameof(IsWorkflowRunning));
                    OnPropertyChanged(nameof(WorkflowPhaseText));
                    OnPropertyChanged(nameof(HealManaThreshold2));
                    OnPropertyChanged(nameof(ManaPotionUseThresholdText));
                });
            };
            _workflowCoordinator.OnCurrentStepChanged = stepText =>
            {
                System.Windows.Application.Current?.Dispatcher?.Invoke(() =>
                {
                    OnPropertyChanged(nameof(WorkflowPhaseText));
                });
            };
            _workflowCoordinator.OnCycleCompleted = count =>
            {
                _gameRecoveryRetries.Reset();
                // Session statistics also count cycles from previous runs.
                BotStatisticsService.Instance.IncrementCompletedCycles();
                System.Windows.Application.Current?.Dispatcher?.Invoke(() =>
                {
                    OnPropertyChanged(nameof(WorkflowCycleCount));
                    OnPropertyChanged(nameof(StatisticsCompletedCycles));
                });
            };
            BotWorkflowCoordinator coordinator = _workflowCoordinator;
            coordinator.OnStopped = () =>
            {
                // Include changes since the last poll without sampling a replacement client.
                try
                {
                    if (ReferenceEquals(coordinator, _workflowCoordinator) && !IsGameRecoveryActive &&
                        coordinator.CurrentPhase != BotPhase.Failed && !memoryService.IsPortalTraversalActive &&
                        memoryService.TryGetAttackSpeed(out _))
                        BotStatisticsService.Instance.SampleMoney(memoryService);
                }
                catch (Exception ex)
                {
                    AppendBotLog($"Final balance unavailable: {ex.Message}");
                }
                finally
                {
                    BotStatisticsService.Instance.EndProfileMoney(memoryService);
                }
                System.Windows.Application.Current?.Dispatcher?.Invoke(() =>
                {
                    OnPropertyChanged(nameof(IsWorkflowRunning));
                    OnPropertyChanged(nameof(WorkflowPhaseText));
                });
                StopGameConnectionMonitorIfIdle();
            };

            Task workflow = Task.Run(() => coordinator.StartAsync(startupToken, onStarted), startupToken);
            _workflowTask = workflow;
            StartGameConnectionMonitor(memoryService);
            if (!fromCrashRecovery && workflowClient != null)
                _ = ObserveWorkflowFailureAsync(coordinator, workflow, workflowClient);

            OnPropertyChanged(nameof(IsWorkflowRunning));
            OnPropertyChanged(nameof(WorkflowPhaseText));
            OnPropertyChanged(nameof(WorkflowCycleCount));
            return (coordinator, workflow);
        }

        public void StopWorkflow()
        {
            CancelGameRecovery("manual workflow stop", suppressWatchdog: true);
            CancelAutoStopTimer();
            PauseController.Resume();
            if (_workflowCoordinator == null)
            {
                AppendLog("No workflow to stop.");
                return;
            }
            ReleaseAllBotInputs();
            _workflowCoordinator.Stop();
            StopGameConnectionMonitorIfIdle();
            MouseOperations.ResetWindowOffset();
            AppendLog("Workflow stop requested. Window offset reset.");
            OnPropertyChanged(nameof(IsWorkflowRunning));
            OnPropertyChanged(nameof(WorkflowPhaseText));
            OnPropertyChanged(nameof(WorkflowCycleCount));
        }

        /// <summary>
        /// Remaining time until the run-duration timer expires. Null when no timer
        /// is armed or it already expired.
        /// </summary>
        public TimeSpan? GetAutoStopRemaining()
        {
            var at = _autoStopAt;
            if (at == null) return null;
            var remaining = at.Value - DateTime.Now;
            if (remaining <= TimeSpan.Zero) return null;
            return remaining;
        }

        /// <summary>
        /// Arms the run-duration timer: after <paramref name="minutes"/> every bot
        /// action is stopped (workflow + movement/heal/loot). Non-positive values
        /// clear the timer (run indefinitely). Replaces any previously armed timer.
        /// </summary>
        public void StartAutoStopTimer(double minutes, string source)
        {
            CancelAutoStopTimer();
            if (minutes <= 0 || double.IsNaN(minutes) || double.IsInfinity(minutes)) return;
            // Cap so the 1s-poll loop below never overflows and typos (e.g. 99999)
            // cannot trap the bot for weeks: 24h max.
            if (minutes > 1440) minutes = 1440;

            var deadline = DateTime.Now.AddMinutes(minutes);
            var cts = new CancellationTokenSource();
            _autoStopAt = deadline;
            _autoStopCts = cts;
            AppendBotLog($"[AutoStop] {source} will stop automatically in {minutes:G} min (at {deadline:HH:mm:ss}).");

            _ = Task.Run(async () =>
            {
                try
                {
                    while (!cts.Token.IsCancellationRequested)
                    {
                        // Freeze the countdown while paused: push the deadline forward
                        // by the waited slice so "run for N min" means N min of running.
                        if (PauseController.IsPaused)
                        {
                            await Task.Delay(1000, cts.Token);
                            deadline = deadline.AddSeconds(1);
                            _autoStopAt = deadline;
                            continue;
                        }
                        var left = deadline - DateTime.Now;
                        if (left <= TimeSpan.Zero) break;
                        var wait = left.TotalMilliseconds > 1000 ? 1000 : (int)left.TotalMilliseconds;
                        if (wait <= 0) break;
                        await Task.Delay(wait, cts.Token);
                    }
                    if (cts.Token.IsCancellationRequested) return;
                }
                catch (TaskCanceledException) { return; }
                catch (OperationCanceledException) { return; }

                // Only fire if this timer is still the armed one (not replaced/cancelled).
                if (!ReferenceEquals(_autoStopCts, cts)) return;
                _autoStopAt = null;
                _autoStopCts = null;
                StopAllActions($"run-duration limit reached ({minutes:G} min)");
            });
        }

        /// <summary>
        /// Cancels a pending run-duration timer, if any. The bot keeps running.
        /// </summary>
        public void CancelAutoStopTimer()
        {
            var cts = _autoStopCts;
            _autoStopCts = null;
            _autoStopAt = null;
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
                cts.Dispose();
            }
        }

        private void StartGameConnectionMonitor(GameMemoryService memoryService)
        {
            if (memoryService == null)
                throw new ArgumentNullException(nameof(memoryService));

            lock (_gameConnectionMonitorLock)
            {
                // Keep the newest service. A second bot can start while this monitor is
                // already running; it still points at the same PID/module, so refreshing
                // the reference is enough and avoids a second monitor task.
                _gameConnectionMonitorMemoryService = memoryService;

                if (_gameConnectionMonitorCts is { IsCancellationRequested: false })
                    return;

                var monitorCts = new CancellationTokenSource();
                _gameConnectionMonitorCts = monitorCts;
                _gameConnectionMonitorTask = Task.Run(() => MonitorAsync(monitorCts));
            }

            async Task MonitorAsync(CancellationTokenSource monitorCts)
            {
                var attackReadWatchdog = new GameMemoryReadWatchdog();
                bool attackReadFailureLogged = false;
                string attackDescription =
                    $"A_attack1 ([Ares.exe + 0x{BotConstants.MemoryOffsets.PlayerPtr:X}] + 0x{BotConstants.MemoryOffsets.AttackSpeed1:X})";

                try
                {
                    GameDisconnectDialogDetector? detector = new GameDisconnectDialogDetector();
                    if (!detector.IsAvailable)
                    {
                        AppendBotLog("[ConnectionWatchdog] Disconnect-dialog template unavailable; attack-pointer and movement watchdogs remain active.");
                        detector = null;
                    }
                    else
                    {
                        AppendBotLog("[ConnectionWatchdog] Watching the game window for the server-disconnected dialog.");
                    }

                    AppendBotLog($"[ConnectionWatchdog] Watching {attackDescription} for the crash (\"?\") state; timeout {BotConstants.Connection.AttackReadFailureTimeoutMs / 1000.0:F0} seconds.");
                    string? lastMonitorError = null;
                    while (!monitorCts.IsCancellationRequested)
                    {
                        // The startup/recovery owner is still validating the new workflow.
                        // Keep this watchdog alive so it can observe the handed-off client.
                        try
                        {
                            if (!IsGameRecoveryActive && CheckConnection(detector))
                                return;

                            lastMonitorError = null;
                        }
                        catch (Exception ex) when (!monitorCts.IsCancellationRequested)
                        {
                            if (lastMonitorError != ex.Message)
                                AppendBotLog($"[ConnectionWatchdog] Monitor check failed. Retrying. {ex.Message}");
                            lastMonitorError = ex.Message;
                        }

                        await Task.Delay(500, monitorCts.Token);
                    }
                }
                catch (OperationCanceledException) when (monitorCts.IsCancellationRequested) { }
                finally
                {
                    lock (_gameConnectionMonitorLock)
                    {
                        if (ReferenceEquals(_gameConnectionMonitorCts, monitorCts))
                        {
                            _gameConnectionMonitorCts = null;
                            _gameConnectionMonitorMemoryService = null;
                        }
                    }
                    monitorCts.Dispose();
                }

                bool CheckConnection(GameDisconnectDialogDetector? detector)
                {
                    GameMemoryService? memoryService;
                    lock (_gameConnectionMonitorLock)
                        memoryService = _gameConnectionMonitorMemoryService;

                    bool botRuntimeActive = _isMovementBotRunning || _isHealManaBotRunning ||
                        _isLootBotRunning || _workflowCoordinator?.IsRunning == true;

                    // The player pointer can be unreadable while a portal loads. Keep
                    // checking the disconnect dialog during that bounded operation.
                    if (memoryService != null && botRuntimeActive && !memoryService.IsPortalTraversalActive)
                    {
                        bool attackReadable = memoryService.TryGetAttackSpeed(out _);
                        if (attackReadable && !monitorCts.IsCancellationRequested &&
                            _workflowCoordinator?.IsRunning == true && !IsBotPaused)
                            BotStatisticsService.Instance.PollProfileMoney();

                        if (!attackReadable && !attackReadFailureLogged)
                        {
                            AppendBotLog($"[ConnectionWatchdog] {attackDescription} is unreadable (\"?\"); starting the {BotConstants.Connection.AttackReadFailureTimeoutMs / 1000.0:F0}-second crash timeout.");
                            attackReadFailureLogged = true;
                        }
                        else if (attackReadable && attackReadFailureLogged)
                        {
                            AppendBotLog($"[ConnectionWatchdog] {attackDescription} is readable again; crash timeout cleared.");
                            attackReadFailureLogged = false;
                        }

                        if (attackReadWatchdog.Observe(attackReadable, DateTime.UtcNow))
                        {
                            if (!monitorCts.IsCancellationRequested && !memoryService.IsPortalTraversalActive && HandleGameConnectionFailure(
                                $"{attackDescription} stayed unreadable (\"?\") for {BotConstants.Connection.AttackReadFailureTimeoutMs / 1000.0:F0} seconds; the game client has likely crashed."))
                                return true;

                            attackReadWatchdog.Reset();
                        }
                    }
                    else
                    {
                        attackReadWatchdog.Reset();
                        attackReadFailureLogged = false;
                    }

                    if (detector == null)
                        return false;

                    using var frame = ScreenshotService.CaptureGameClientFrame();
                    return detector.IsDisconnected(frame) && !monitorCts.IsCancellationRequested &&
                        HandleGameConnectionFailure("Detected the game message: 'The connection to server has been disconnected.'");
                }
            }
        }

        private void StopGameConnectionMonitor()
        {
            CancellationTokenSource? monitorCts;
            lock (_gameConnectionMonitorLock)
            {
                monitorCts = _gameConnectionMonitorCts;
                _gameConnectionMonitorCts = null;
                _gameConnectionMonitorMemoryService = null;
            }

            try { monitorCts?.Cancel(); } catch { }
        }

        private void StopGameConnectionMonitorIfIdle()
        {
            if (_isMovementBotRunning || _isHealManaBotRunning || _isLootBotRunning ||
                _workflowCoordinator?.IsRunning == true)
                return;

            StopGameConnectionMonitor();
        }

        /// <summary>
        /// Latches a suspected game crash/disconnect, stops every bot task and starts the
        /// automatic recovery (kill the old client if needed → wait for internet →
        /// relaunch/login → teleport to city → restart the active profile).
        ///
        /// A CONFIRMED character death is NOT a connection failure and never reaches this method:
        /// the workflow coordinator owns death recovery (wait → town teleport → profile restart).
        /// A movement-derived "unresponsive" signal observed while the coordinator is in death
        /// recovery is ignored, so the watchdog cannot race the death handler and stop the
        /// coordinator after the recovery state was requested.
        /// </summary>
        private bool HandleGameConnectionFailure(string reason, bool movementDerived = false)
        {
            if (movementDerived && _workflowCoordinator?.IsDeathRecoveryActive == true)
            {
                AppendBotLog($"[ConnectionWatchdog] Ignoring movement-derived signal during death recovery: {reason}");
                return false;
            }

            // Capture the active profile before stopping the workflow.
            BotProfile? activeProfile = _workflowCoordinator is { IsRunning: true } coordinator
                ? coordinator.ActiveProfile
                : null;

            return StartGameCrashRecovery(activeProfile, reason);
        }

        /// <summary>
        /// Starts the automatic crash/disconnect recovery in the background. Only one
        /// recovery may run at a time; the connection-failure latch already guarantees one
        /// trigger per failure episode. Stop All cancels the active recovery.
        /// </summary>
        private bool StartGameCrashRecovery(BotProfile? activeProfile, string reason, int? potionRecoveryStep = null)
        {
            CancellationTokenSource? recoveryCts = TryBeginGameOperation(fromWatchdog: true);
            if (recoveryCts == null)
                return false;

            uint failedPid = _attachedPid;
            AresProcessIdentity? failedClient = _attachedGameClient;
            if (failedClient == null && failedPid > 0 && _hProcess != nint.Zero)
                AresProcessDetector.Instance.TryGetClient((int)failedPid, out failedClient, out _);
            LoginCharacter loginCharacter = SelectedLoginCharacter;
            _ = Task.Run(() => RunGameCrashRecoveryAsync(
                activeProfile, loginCharacter, recoveryCts, reason, failedPid, failedClient, potionRecoveryStep));
            return true;
        }

        internal async Task<bool> StartAutomaticGameAsync(
            BotProfile? profile, LoginCharacter loginCharacter, CancellationToken token,
            Func<BotProfile?>? resolveProfile = null)
        {
            if (HasActiveBotOperations() || IsTaskActive(_diagnosticAttachTask))
            {
                AppendBotLog("[Startup] Automatic game startup requires bot operations and diagnostic attachment to be idle.");
                return false;
            }

            CancellationTokenSource? recoveryCts = TryBeginGameOperation(fromWatchdog: false, token);
            if (recoveryCts == null)
                return false;

            return await Task.Run(() => RunGameCrashRecoveryAsync(
                profile, loginCharacter, recoveryCts, resolveProfile: resolveProfile));
        }

        private CancellationTokenSource? TryBeginGameOperation(bool fromWatchdog, CancellationToken token = default)
        {
            CancellationTokenSource recoveryCts;
            lock (_gameRecoveryGate)
            {
                if (_gameAutomationShuttingDown || IsGameRecoveryActive || token.IsCancellationRequested ||
                    (fromWatchdog && Volatile.Read(ref _gameFailureStopHandled) != 0))
                    return null;

                if (fromWatchdog)
                    Interlocked.Exchange(ref _gameFailureStopHandled, 1);
                else
                    _gameRecoveryRetries.Reset();
                recoveryCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                _gameRecoveryCts = recoveryCts;
                Volatile.Write(ref _gameRecoveryActive, 1);
            }

            NotifyGameOperationChanged();
            return recoveryCts;
        }

        private void NotifyGameOperationChanged()
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher?.HasShutdownStarted == true)
                return;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                dispatcher.InvokeAsync(NotifyGameOperationChanged);
                return;
            }

            OnPropertyChanged(nameof(IsGameRecoveryActive));
            InvalidateCommands();
        }

        /// <summary>Cancels a recovery that is waiting for internet or logging back in.</summary>
        private void CancelGameRecovery(string reason, bool suppressWatchdog = false)
        {
            CancellationTokenSource? recoveryCts;
            lock (_gameRecoveryGate)
            {
                if (suppressWatchdog)
                    Interlocked.Exchange(ref _gameFailureStopHandled, 1);
                recoveryCts = _gameRecoveryCts;
            }
            if (recoveryCts == null)
                return;

            try { recoveryCts.Cancel(); } catch (ObjectDisposedException) { }
            AppendBotLog($"[GameRecovery] Automatic game recovery cancelled ({reason}).");
        }

        private async Task<bool> RunGameCrashRecoveryAsync(
            BotProfile? requestedProfile,
            LoginCharacter loginCharacter,
            CancellationTokenSource recoveryCts,
            string? crashReason = null,
            uint failedPid = 0,
            AresProcessIdentity? failedClient = null,
            int? potionRecoveryStep = null,
            Func<BotProfile?>? resolveProfile = null)
        {
            CancellationToken token = recoveryCts.Token;
            BotWorkflowCoordinator? recoveredCoordinator = null;
            Task? recoveredWorkflow = null;
            AresProcessIdentity? recoveredClient = null;
            try
            {
                token.ThrowIfCancellationRequested();
                if (crashReason != null)
                {
                    AppendBotLog($"[ConnectionWatchdog] {crashReason} Stopping bot operations and starting automatic game recovery.");
                    try
                    {
                        await RunOnUiThreadAsync(() => StopBotOperations(crashReason));
                        token.ThrowIfCancellationRequested();
                        ScreenshotService.CaptureFullScreen(
                            ScreenshotService.ConnectionStatesFolder, AppendBotLog, "[ConnectionWatchdog]");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        AppendBotLog($"[ConnectionWatchdog] Initial stop or capture failed. {ex.Message}");
                    }
                }

                BotProfile? profile = crashReason == null
                    ? requestedProfile
                    : ResolveCrashRecoveryProfile(requestedProfile);

                var recovery = _recoveryFactory?.Invoke() ?? new GameCrashRecoveryService(
                    AppendBotLog,
                    GetDriverOpenError,
                    _internetConnectionProbe.IsInternetAvailableAsync,
                    _gameClientStartupService.StartAsync,
                    AttachToGameForRecoveryAsync,
                    WaitForGameMapLoadedForRecoveryAsync,
                    TeleportToCityForRecoveryAsync,
                    (selected, ct) => StartMainProfileForRecoveryAsync(selected, ct, potionRecoveryStep),
                    ReleaseAttachmentForRecoveryAsync);

                GameCrashRecoveryOutcome outcome = crashReason == null
                    ? await recovery.StartAutomaticallyAsync(profile, loginCharacter, token, resolveProfile)
                    : await recovery.RecoverAsync(failedPid, failedClient, profile, loginCharacter, token, _gameRecoveryRetries);
                if (token.IsCancellationRequested)
                    return false;

                if (outcome == GameCrashRecoveryOutcome.DriverUnavailable)
                {
                    await RunOnUiThreadAsync(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        _showDriverUnavailableError();
                    });
                }
                if (outcome != GameCrashRecoveryOutcome.Completed)
                    return false;

                recoveredCoordinator = _workflowCoordinator;
                recoveredWorkflow = _workflowTask;
                recoveredClient = _attachedGameClient;
                return true;
            }
            catch (OperationCanceledException)
            {
                AppendBotLog("[GameRecovery] Automatic recovery cancelled.");
                return false;
            }
            catch (Exception ex)
            {
                AppendBotLog($"[GameRecovery] Automatic operation could not continue. {ex.Message}");
                return false;
            }
            finally
            {
                lock (_gameRecoveryGate)
                {
                    _gameRecoveryCts = null;
                    Volatile.Write(ref _gameRecoveryActive, 0);
                }
                recoveryCts.Dispose();
                NotifyGameOperationChanged();
                if (recoveredCoordinator != null && recoveredWorkflow != null && recoveredClient != null)
                    _ = ObserveWorkflowFailureAsync(recoveredCoordinator, recoveredWorkflow, recoveredClient);
            }
        }

        private static void ShowDriverUnavailableError()
        {
            if (Application.Current is not { } application || application.Dispatcher.HasShutdownStarted)
                return;

            const string title = "SexyDriver unavailable";
            const string message = "The tester could not start or open the SexyDriver device automatically.\n\n" +
                "Automatic game startup or recovery has stopped. See the bot log for details.";

            Window? owner = application.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive)
                ?? application.MainWindow;
            if (owner?.IsVisible == true)
                System.Windows.MessageBox.Show(owner, message, title, MessageBoxButton.OK, MessageBoxImage.Error);
            else
                System.Windows.MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private async Task ObserveWorkflowFailureAsync(
            BotWorkflowCoordinator coordinator, Task workflow, AresProcessIdentity client)
        {
            string reason = $"Workflow '{coordinator.ActiveProfile.Name}' failed.";
            try
            {
                await workflow;
                if (coordinator.CurrentPhase == BotPhase.RestartingForRepot)
                    reason = $"Potion stock insufficient for '{coordinator.ActiveProfile.Name}'. Restarting from Repot.";
                else if (coordinator.CurrentPhase != BotPhase.Failed)
                    return;
            }
            catch (OperationCanceledException) when (workflow.IsCanceled)
            {
                return;
            }
            catch (Exception ex)
            {
                reason += $" {ex.Message}";
            }

            if (coordinator.StartupEntryFailure.HasValue || coordinator.RepotStartUnconfirmed ||
                coordinator.OperationRestartLimitReached || coordinator.PotionRecoveryExhausted)
                return;


            try
            {
                await RunOnUiThreadAsync(() =>
                {
                    if (ReferenceEquals(_workflowCoordinator, coordinator) &&
                        ReferenceEquals(_workflowTask, workflow) &&
                        _attachedGameClient == client &&
                        coordinator.CurrentPhase != BotPhase.Stopping)
                        StartGameCrashRecovery(coordinator.ActiveProfile, reason, coordinator.PotionRecoveryStep);
                });
            }
            catch (Exception ex)
            {
                AppendBotLog($"[GameRecovery] Could not hand off the failed workflow. {ex.Message}");
            }
        }

        private BotProfile? ResolveCrashRecoveryProfile(BotProfile? activeProfile)
        {
            if (activeProfile != null)
            {
                AppendBotLog($"[GameRecovery] Restarting the previously active profile '{activeProfile.Name}'.");
                return activeProfile;
            }

            string fallbackName = BotConstants.Connection.RecoveryMainProfileName;
            BotProfile? fallbackProfile = LoadProfile(fallbackName);
            if (fallbackProfile != null)
            {
                AppendBotLog($"[GameRecovery] No workflow profile was active. Using the default recovery profile '{fallbackProfile.Name}'.");
            }
            else
            {
                AppendBotLog($"[GameRecovery] No workflow profile was active and the default recovery profile '{fallbackName}' could not be loaded.");
            }

            return fallbackProfile;
        }

        /// <summary>Runs an action on the WPF UI thread (the VM mutates UI-bound state).</summary>
        private static Task RunOnUiThreadAsync(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess())
            {
                action();
                return Task.CompletedTask;
            }

            return dispatcher.InvokeAsync(action).Task;
        }

        private static Task<T> RunOnUiThreadAsync<T>(Func<Task<T>> action)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess())
                return action();

            return dispatcher.InvokeAsync(action).Task.Unwrap();
        }

        /// <summary>Attaches the recovery to the freshly launched Ares process.</summary>
        private Task<GameAttachmentOutcome> AttachToGameForRecoveryAsync(AresProcessIdentity client, CancellationToken token)
        {
            return RunOnUiThreadAsync(async () =>
            {
                token.ThrowIfCancellationRequested();
                PidText = client.Id.ToString();
                return await AttachToProcessCoreAsync((uint)client.Id, client, token);
            });
        }

        /// <summary>
        /// Waits until the player pointer, map and position can be read coherently several
        /// times in a row. This is the "map has loaded" gate used before the town teleport
        /// and again before the main profile starts.
        /// </summary>
        private Task<bool> WaitForGameMapLoadedForRecoveryAsync(
            int timeoutMs,
            CancellationToken token)
            => WaitForGameWorldReadyAsync("[GameRecovery]", timeoutMs, token);

        /// <summary>
        /// Waits until the player pointer, map and position can be read coherently several
        /// times in a row. The log prefix identifies the caller (crash recovery or the
        /// automatic start after the "Start Client" sequence).
        /// </summary>
        private async Task<bool> WaitForGameWorldReadyAsync(
            string logPrefix,
            int timeoutMs,
            CancellationToken token)
        {
            if (!_isAttached || _attachedPid == 0)
            {
                AppendBotLog($"{logPrefix} Map-load check skipped: the bot is not attached.");
                return false;
            }

            var timer = Stopwatch.StartNew();
            int stableReads = 0;
            AresProcessIdentity? client = _attachedGameClient;
            if (client == null)
                return false;

            GameMemoryService? memory = null;
            string? lastFailure = null;
            PlayerStateSnapshot? lastSnapshot = null;
            bool attackReadable = false;
            while (timer.ElapsedMilliseconds < timeoutMs)
            {
                token.ThrowIfCancellationRequested();

                bool verified = AresProcessDetector.Instance.TryGetClient(client.Id, out var current, out string reason);
                if (verified && current != client)
                {
                    AppendBotLog($"{logPrefix} Ares PID={client.Id} exited while waiting for the world.");
                    return false;
                }

                if (verified)
                    memory ??= TryCreateRecoveryMemoryService(out reason);
                if (!verified || memory == null)
                {
                    if (lastFailure != reason)
                        AppendBotLog($"{logPrefix} Waiting for world reads. {reason}");
                    lastFailure = reason;
                    stableReads = 0;
                    await Task.Delay(BotConstants.Connection.RecoveryReadinessPollMs, token);
                    continue;
                }

                PlayerStateSnapshot snapshot = memory.GetPlayerStateSnapshot();
                attackReadable = memory.TryGetAttackSpeed(out _);
                if (!lastSnapshot.HasValue)
                    AppendBotLog($"{logPrefix} First world read: {snapshot.Describe()} AttackReadable={attackReadable}.");
                lastSnapshot = snapshot;
                if (IsGameWorldReady(snapshot, attackReadable))
                {
                    stableReads++;
                    if (stableReads >= BotConstants.Connection.RecoveryMapStableReads)
                    {
                        if (HasDisconnectedGameWindow(client))
                        {
                            AppendBotLog($"{logPrefix} Ares PID={client.Id} is showing the server-disconnected message.");
                            return false;
                        }

                        AppendBotLog(
                            $"{logPrefix} Game world is loaded: Map={snapshot.Map} " +
                            $"Position=({snapshot.X},{snapshot.Y}) after {timer.ElapsedMilliseconds / 1000.0:F1} s " +
                            $"({stableReads} stable reads).");
                        return true;
                    }
                }
                else
                {
                    stableReads = 0;
                }

                await Task.Delay(BotConstants.Connection.RecoveryReadinessPollMs, token);
            }

            string detail = lastSnapshot is { } observed
                ? $"Last read: {observed.Describe()} AttackReadable={attackReadable}."
                : lastFailure ?? "No player snapshot was available.";
            AppendBotLog(
                $"{logPrefix} The game world did not become readable within {timeoutMs / 1000.0:F0} seconds. {detail}");
            return false;
        }

        // A loaded map can still have stale coordinates before the workflow refresh.
        internal static bool IsGameWorldReady(PlayerStateSnapshot snapshot, bool attackReadable) =>
            snapshot.HasCoherentState && snapshot.Map > 0 && attackReadable;

        private static bool HasDisconnectedGameWindow(AresProcessIdentity client)
        {
            var detector = new GameDisconnectDialogDetector();
            if (!detector.IsAvailable)
                return false;

            using var frame = AresLauncherWindowService.CaptureForegroundGameWindow(client);
            return detector.IsDisconnected(frame);
        }

        private bool HasActiveBotOperations() =>
            IsWorkflowRunning || _isMovementBotRunning || _isHealManaBotRunning || _isLootBotRunning ||
            IsTaskActive(_workflowTask) || IsTaskActive(_movementBotTask) ||
            IsTaskActive(_healManaBotTask) || IsTaskActive(_lootBotTask);

        /// <summary>Stops bot operations and releases the previous client's resources before relaunch.</summary>
        private async Task<bool> ReleaseAttachmentForRecoveryAsync(CancellationToken token)
        {
            await RunOnUiThreadAsync(() =>
            {
                if (HasActiveBotOperations() || MovementDiagnostic.BlocksOtherRuntimes)
                    StopBotOperations("game recovery cleanup");
                else
                    StopGameConnectionMonitor();
            });

            var timer = Stopwatch.StartNew();
            while (HasActiveBotOperations() || IsTaskActive(_gameConnectionMonitorTask) ||
                   IsTaskActive(_diagnosticAttachTask))
            {
                if (token.IsCancellationRequested ||
                    timer.ElapsedMilliseconds >= BotConstants.Connection.RecoveryWorkflowStopTimeoutMs)
                    return false;

                await Task.Delay(BotConstants.Connection.RecoveryProcessPollIntervalMs, token);
            }

            return await RunOnUiThreadAsync(() =>
            {
                if (HasActiveBotOperations() || IsTaskActive(_gameConnectionMonitorTask) ||
                    IsTaskActive(_diagnosticAttachTask) || MovementDiagnostic.BlocksOtherRuntimes)
                    return Task.FromResult(false);

                _wKeyCameraController?.EndSession();
                _wKeyCameraController = null;
                _workflowCoordinator = null;
                _workflowTask = null;
                _movementSystem = null;
                _healManaSystem = null;
                _lootSystem = null;
                if (_hDevice != null || _hProcess != nint.Zero || _isAttached)
                {
                    AppendBotLog("[GameRecovery] Releasing previous attachment resources.");
                    DetachCurrentGameProcess();
                }

                return Task.FromResult(true);
            });
        }

        /// <summary>
        /// Presses the profile's town-teleport key and waits for the in-city flag. The
        /// subsequent map-stable check gives the client time to finish the loading screen
        /// before the main profile is started.
        /// </summary>
        private async Task<bool> TeleportToCityForRecoveryAsync(
            BotProfile profile,
            CancellationToken token)
        {
            if (!_isAttached || _attachedGameClient is not { } client)
            {
                AppendBotLog("[GameRecovery] Town teleport skipped: the bot is not attached.");
                return false;
            }

            GameMemoryService? memory = TryCreateRecoveryMemoryService(out string failureReason);
            if (memory == null)
            {
                AppendBotLog($"[GameRecovery] Town teleport could not be verified: {failureReason}");
                return false;
            }

            if (memory.TryGetIsInCity(out bool alreadyInCity) && alreadyInCity)
            {
                AppendBotLog("[GameRecovery] The player is already in the city.");
                return true;
            }

            var (focused, focusReason) = await FocusGameForRecoveryAsync(client, token);
            if (focused is not { } target)
            {
                AppendBotLog($"[GameRecovery] Town teleport skipped because the game could not be focused. {focusReason}");
                return false;
            }

            AppendBotLog(
                $"[GameRecovery] Pressing the town-teleport key (vk={(byte)profile.TeleportKey}).");
            token.ThrowIfCancellationRequested();
            if (_attachedGameClient != client || !AresLauncherWindowService.IsInputWindowForeground(target))
            {
                AppendBotLog("[GameRecovery] Town teleport skipped because the selected client lost focus or disconnected.");
                return false;
            }

            GameInput.PressKey((byte)profile.TeleportKey, (byte)profile.TeleportScanCode);
            ScreenshotService.CaptureFullScreen(
                ScreenshotService.TownPortalsFolder,
                AppendBotLog,
                "[GameRecovery]");

            var timer = Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < BotConstants.Connection.RecoveryTeleportTimeoutMs)
            {
                token.ThrowIfCancellationRequested();
                if (memory.TryGetIsInCity(out bool isInCity) && isInCity)
                {
                    AppendBotLog(
                        $"[GameRecovery] Arrived in the city after {timer.ElapsedMilliseconds / 1000.0:F1} s; " +
                        $"waiting {BotConstants.Delays.PostTeleportUiLoadMs / 1000.0:F0} seconds for the town UI to load.");
                    await Task.Delay(BotConstants.Delays.PostTeleportUiLoadMs, token);
                    return true;
                }

                await Task.Delay(500, token);
            }

            AppendBotLog(
                $"[GameRecovery] The in-city flag was not observed within " +
                $"{BotConstants.Connection.RecoveryTeleportTimeoutMs / 1000.0:F0} seconds after the teleport key.");
            return false;
        }

        private static Task<(AresLauncherWindowInfo? Window, string Reason)> FocusGameForRecoveryAsync(
            AresProcessIdentity client, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!AresLauncherWindowService.TryFindVisibleGameWindow(client, out bool found, out var window, out string reason))
                return Task.FromResult<(AresLauncherWindowInfo?, string)>((null, reason));
            if (!found)
                return Task.FromResult<(AresLauncherWindowInfo?, string)>((null, "The Ares window is unavailable."));

            return new AresLauncherWindowService().FocusGameWindowForInputAsync(window, client, token);
        }

        /// <summary>Starts the resolved main profile once the world/town is ready.</summary>
        private async Task<ProfileStartupOutcome> StartMainProfileForRecoveryAsync(
            BotProfile profile,
            CancellationToken token,
            int? potionRecoveryStep)
        {
            if (!_isAttached || _attachedGameClient is not { } client)
            {
                AppendBotLog("[GameRecovery] Workflow startup could not begin. The client attachment was lost.");
                return ProfileStartupOutcome.RetryableFailure;
            }

            var (focused, reason) = await FocusGameForRecoveryAsync(client, token);
            if (focused is not { } target)
            {
                AppendBotLog($"[GameRecovery] Workflow startup could not focus Ares. {reason}");
                return ProfileStartupOutcome.RetryableFailure;
            }

            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var noWorkflow = Task.FromResult<(BotWorkflowCoordinator Coordinator, Task Workflow)?>(null);
            var startup = await RunOnUiThreadAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                if (!_isAttached || _attachedGameClient != client)
                {
                    AppendBotLog("[GameRecovery] Workflow startup could not begin. The client attachment was lost.");
                    return noWorkflow;
                }
                if (HasActiveBotOperations())
                {
                    AppendBotLog("[GameRecovery] Workflow startup could not begin. Previous bot operations are still active.");
                    return noWorkflow;
                }
                if (!AresLauncherWindowService.IsInputWindowForeground(target))
                {
                    AppendBotLog("[GameRecovery] Ares lost focus before the workflow could start.");
                    return noWorkflow;
                }

                return Task.FromResult(StartWorkflowCore(profile, fromCrashRecovery: true, token, () => started.TrySetResult(), potionRecoveryStep));
            });
            if (startup is not { } run)
                return ProfileStartupOutcome.RetryableFailure;

            var (coordinator, workflow) = run;
            await Task.WhenAny(started.Task, workflow).WaitAsync(token);
            if (workflow.IsCompleted)
            {
                if (coordinator.PotionRecoveryExhausted)
                    return ProfileStartupOutcome.Rejected;
                if (coordinator.RepotStartUnconfirmed)
                {
                    AppendBotLog("[GameRecovery] The workflow stopped at repot position validation. Check the configured repot starts before restarting the workflow.");
                    return ProfileStartupOutcome.Rejected;
                }
                if (coordinator.StartupEntryFailure == BotWorkflowCoordinator.StartupEntryOutcome.LocationUnconfirmed)
                {
                    AppendBotLog("[GameRecovery] The player location could not be validated during workflow startup. Retrying with a restarted client.");
                    return ProfileStartupOutcome.RetryableFailure;
                }
                if (coordinator.StartupEntryFailure.HasValue)
                    return ProfileStartupOutcome.Rejected;
                await workflow;
            }
            return started.Task.IsCompletedSuccessfully && !workflow.IsCompleted
                ? ProfileStartupOutcome.Started
                : ProfileStartupOutcome.RetryableFailure;
        }

        /// <summary>Creates a read-only memory service for the recovery readiness checks.</summary>
        private GameMemoryService? TryCreateRecoveryMemoryService(out string failureReason)
        {
            failureReason = string.Empty;
            ulong baseAddr = ResolveAresModuleBase();
            if (baseAddr == 0)
            {
                failureReason = "the Ares.exe module base could not be resolved.";
                return null;
            }

            try
            {
                return new GameMemoryService(
                    _attachedPid,
                    DriverRead,
                    DriverWrite,
                    baseAddr,
                    GetPointerSize(),
                    AppendBotLog);
            }
            catch (Exception ex)
            {
                failureReason = ex.Message;
                return null;
            }
        }

        /// <summary>
        /// Standalone-bot (Bot Window) death response. Unlike the profile workflow there is no
        /// active profile to restart, so the standalone tasks are stopped and the inputs are
        /// released WITHOUT treating HP==0 as a fatal connection failure (the game stays
        /// untouched and the user can start again). Automatic five-minute recovery belongs to the
        /// workflow coordinator, which is the single owner of death recovery.
        /// </summary>
        private void HandleStandalonePlayerDeath()
        {
            if (Interlocked.Exchange(ref _standalonePlayerDeathHandled, 1) != 0)
                return;

            AppendBotLog("[DeathRecovery] Standalone bot: death confirmed — releasing inputs and stopping the standalone actions. " +
                         "No global connection-failure stop is performed; the profile workflow provides automatic recovery.");

            // Reuse the existing stop-all cleanup (releases 3/W/A/D, stops loot, ends the camera
            // session). This is deliberately NOT HandleGameConnectionFailure: HP==0 is not a
            // connection failure and must not latch the global failure stop.
            try
            {
                StopAllBotsInternal();
            }
            catch (Exception ex)
            {
                AppendBotLog($"[DeathRecovery] Standalone stop cleanup error: {ex.Message}");
            }
        }

        /// <summary>
        /// Stops every bot action: the route workflow plus the movement/heal/loot
        /// bots, and clears the run-duration timer. Used for manual "stop all" and
        /// for the automatic stop when the run-duration timer expires.
        /// </summary>
        public void StopAllActions(string reason)
        {
            // A manual Stop All must also abort an automatic recovery that is currently
            // waiting for internet or logging the client back in.
            CancelGameRecovery(reason, suppressWatchdog: true);
            StopBotOperations(reason);
        }

        // Manual Tools runs have their own service instances outside the workflow.
        private readonly object _toolsGate = new();
        private CancellationTokenSource _toolsStop = new();

        internal CancellationTokenSource CreateToolsCancellation()
        {
            lock (_toolsGate)
                return CancellationTokenSource.CreateLinkedTokenSource(_toolsStop.Token);
        }

        internal void CancelToolsRuns()
        {
            CancellationTokenSource previous;
            lock (_toolsGate)
            {
                previous = _toolsStop;
                _toolsStop = new();
            }
            // Cancellation callbacks can re-enter the view model.
            using (previous)
                previous.Cancel();
        }

        private void StopBotOperations(string reason)
        {
            try { CancelToolsRuns(); }
            catch (AggregateException ex) { AppendBotLog($"[Tools] Stop error: {ex.Message}"); }
            try
            {
                MovementDiagnostic.StopForGlobalStop(reason);
            }
            catch (Exception ex)
            {
                AppendBotLog($"[MovementDiag] Stop All diagnostic cleanup error: {ex.Message}");
            }

            CancelAutoStopTimer();
            StopGameConnectionMonitor();
            try
            {
                if (_workflowCoordinator != null)
                {
                    _workflowCoordinator.Stop();
                    MouseOperations.ResetWindowOffset();
                }
            }
            catch (Exception ex)
            {
                AppendBotLog($"[AutoStop] Workflow stop error: {ex.Message}");
            }
            try
            {
                StopAllBotsInternal();
            }
            catch (Exception ex)
            {
                AppendBotLog($"[AutoStop] Bots stop error: {ex.Message}");
            }
            PauseController.Resume();
            AppendBotLog($"[BotStop] Stopping every bot action ({reason}).");
            // May run on the timer's background thread — marshal to the UI thread
            // like the coordinator callbacks do.
            System.Windows.Application.Current?.Dispatcher?.Invoke(() =>
            {
                OnPropertyChanged(nameof(IsWorkflowRunning));
                OnPropertyChanged(nameof(WorkflowPhaseText));
            });
        }

        internal const string StorageDepositTestName = "DropItemsToStorageHouse";

        /// <summary>
        /// Runs a named bot operation or a Tools diagnostic once,
        /// outside of the workflow, to test it from the Bot control panel.
        /// Builds the same service stack as <see cref="StartWorkflow"/> and uses the
        /// workflow's active profile when available (falls back to a default profile).
        /// Returns true when the operation reported success.
        /// </summary>
        private const int SpeedPotionTestFocusTimeoutSeconds = 5;
        private const int SpeedPotionTestFocusSettleMs = 300;
        private const int SpeedPotionTestKeyHoldMs = 100;
        private static readonly TimeSpan SpeedPotionTestSpacing = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan SpeedPotionTestObservation = TimeSpan.FromSeconds(3);
        private uint _lastSpeedPotionTestPid;
        private DateTime _lastSpeedPotionTestConsumptionAt;

        internal async Task<string> TestSpeedPotionAsync(byte key, Action<string> updateStatus)
        {
            const string prefix = "[SpeedPot Test]";
            string Report(string message)
            {
                AppendBotLog($"{prefix} {message}");
                return message;
            }

            if (!_isAttached)
                return Report("Attach to the game first.");
            if (!TryEnsureNoActiveCameraRuntime("Speed potion test", prefix + " "))
                return "Stop the active bot or diagnostic first.";

            var memory = TryCreateRecoveryMemoryService(out string failureReason);
            if (memory is null)
                return Report($"Game connection unavailable. {failureReason}");

            uint gamePid = _attachedPid;
            if (!memory.TryGetPlayerAddress(out ulong playerAddress))
                return Report("Player address unavailable.");

            TimeSpan spacing = _lastSpeedPotionTestConsumptionAt + SpeedPotionTestSpacing - DateTime.UtcNow;
            if (_lastSpeedPotionTestPid == gamePid && spacing > TimeSpan.Zero)
            {
                string message = $"Waiting {Math.Ceiling(spacing.TotalSeconds)} s after the previous test consumed a potion.";
                updateStatus(message);
                AppendBotLog($"{prefix} {message}");
                await Task.Delay(spacing);
            }

            if (!_isAttached || _attachedPid != gamePid ||
                !TryEnsureNoActiveCameraRuntime("Speed potion test", prefix + " "))
                return Report("Game attachment or bot activity changed. No key was sent.");

            updateStatus($"Waiting for game focus (up to {SpeedPotionTestFocusTimeoutSeconds} seconds)…");
            FocusGameWindow();
            bool GameHasFocus() =>
                GetWindowThreadProcessId(GetForegroundWindow(), out uint foregroundPid) != 0 &&
                foregroundPid == gamePid;

            var focusTimer = Stopwatch.StartNew();
            while (!GameHasFocus())
            {
                if (!_isAttached || _attachedPid != gamePid)
                    return Report("Game attachment changed. No key was sent.");
                if (focusTimer.Elapsed >= TimeSpan.FromSeconds(SpeedPotionTestFocusTimeoutSeconds))
                    return Report($"Game did not receive focus within {SpeedPotionTestFocusTimeoutSeconds} seconds. No key was sent.");
                await Task.Delay(50);
            }
            await Task.Delay(SpeedPotionTestFocusSettleMs);

            if (!_isAttached || _attachedPid != gamePid ||
                !memory.TryGetPlayerAddress(out ulong focusedPlayer) || focusedPlayer != playerAddress)
                return Report("Game attachment or player changed. No key was sent.");
            if (!TryEnsureNoActiveCameraRuntime("Speed potion test", prefix + " "))
                return "Stop the active bot or diagnostic first.";

            int map = memory.GetMapNumber();
            var before = memory.ReadSpeedPotionSnapshot();
            if (before is null)
                return Report("Buff slots unreadable.");
            if (!before.HasFreeSlot)
                return Report("Buff slots are full.");
            if (memory.ReadSpeedPotionCounts() is not { } stock)
                return Report("Potion counts unreadable.");
            if (!GameMemoryService.CanUseSpeedPotion(key, stock.Red, stock.White))
                return Report($"Stock does not meet the potion reserve rules (red={stock.Red}, white={stock.White}).");

            byte scan = key == GameInput.RedPotionKey ? GameInput.RedPotionScan : GameInput.WhitePotionScan;
            var neighborhoodBefore = memory.ReadBuffSlotNeighborhood();
            if (!GameHasFocus())
                return Report("Game lost focus before the key press. No key was sent.");
            if (!memory.TryExecuteSpeedPotionInput(
                () => GameInput.PressKey(key, scan, SpeedPotionTestKeyHoldMs), () => DateTime.UtcNow))
                return Report("Potion input is busy. No key was sent.");
            AppendBotLog($"{prefix} Held key {GameInput.FormatVirtualKey(key)} for {SpeedPotionTestKeyHoldMs} ms on map {map} " +
                         $"after {focusTimer.ElapsedMilliseconds} ms of focus preparation.");
            updateStatus("Checking potion counts and buff slots…");

            var observation = Stopwatch.StartNew();
            await Task.Delay(BotConstants.SpeedPotion.BuffConfirmationDelayMs);

            (short Red, short White)? after;
            while (true)
            {
                if (!_isAttached || _attachedPid != gamePid ||
                    !memory.TryGetPlayerAddress(out ulong currentPlayer) || currentPlayer != playerAddress ||
                    memory.GetMapNumber() != map)
                    return Report("Player or map changed during the test.");

                after = memory.ReadSpeedPotionCounts();
                if (after is { } counts && (counts.Red < stock.Red || counts.White < stock.White))
                {
                    _lastSpeedPotionTestPid = gamePid;
                    _lastSpeedPotionTestConsumptionAt = DateTime.UtcNow;
                    break;
                }

                if (observation.Elapsed >= SpeedPotionTestObservation)
                    break;
                await Task.Delay(100);
            }

            memory.RecordSpeedPotionAttempt(key, $"Tools map={map}", before, stock, after, DateTime.UtcNow);
            memory.LogBuffSlotNeighborhoodChanges(key, neighborhoodBefore);
            if (after is not { } result)
                return Report("Potion counts unreadable after the key press.");
            bool redKey = key == GameInput.RedPotionKey;
            int beforeCount = redKey ? stock.Red : stock.White;
            int afterCount = redKey ? result.Red : result.White;
            string potion = redKey ? "Red Pot" : "White Pot";
            if (redKey ? result.White < stock.White : result.Red < stock.Red)
                return Report($"Key {GameInput.FormatVirtualKey(key)} consumed the other potion. Check the game binding.");
            return Report(afterCount < beforeCount
                ? $"{potion} consumed ({beforeCount} → {afterCount}). See the Log tab for buff slots."
                : $"{potion} count did not drop ({beforeCount} → {afterCount}) within {SpeedPotionTestObservation.TotalSeconds:F0} s.");
        }

        public async Task<bool> TestOperationAsync(string operationName)
        {
            using var cts = CreateToolsCancellation();
            if (!_isAttached) { AppendLog("[Operation Test] Attach first."); return false; }
            if (BlockNormalActionForMovementDiagnostic("Operation Test", "[Operation Test] "))
                return false;
            if (string.IsNullOrWhiteSpace(operationName))
            {
                AppendLog("[Operation Test] No operation selected.");
                return false;
            }
            BotOperations.OperationDelegate? diagnostic = operationName == StorageDepositTestName
                ? (ctx, token) => Task.Run(
                    () => ctx.ItemSeller.DropItemsToStorageHouseAsync(new BotPauseController(), token), token)
                : null;
            if (diagnostic == null && !BotOperations.IsKnown(operationName))
            {
                AppendLog($"[Operation Test] Unknown operation '{operationName}'. Check the BotOperations.Operations registry.");
                return false;
            }

            // The operation test creates its own W-camera session. It must never
            // invalidate a running workflow, standalone bot or movement diagnostic.
            // The guard runs before any controller is constructed.
            if (!TryEnsureNoActiveCameraRuntime("Operation Test", "[Operation Test] "))
                return false;

            FocusGameWindow();
            DetectAndSetWindowOffset();

            ulong baseAddr = FindModuleInScanner("Ares.exe", false);
            if (baseAddr == 0)
            {
                _pointerScanner?.RefreshModules();
                baseAddr = FindModuleInScanner("Ares.exe", true);
            }
            if (baseAddr == 0)
            {
                AppendBotLog("[Operation Test] Failed to resolve module base.");
                return false;
            }

            var memoryService = new GameMemoryService(_attachedPid, DriverRead, DriverWrite, baseAddr, GetPointerSize(), AppendBotLog);

            // Re-check and register the camera session under the shared startup gate so
            // a concurrent standalone-loot start cannot pass its own check between this
            // guard and the new controller becoming the active session.
            WKeyCameraController wKeyCameraController;
            lock (_cameraRuntimeStartupGate)
            {
                if (!TryEnsureNoActiveCameraRuntime("Operation Test", "[Operation Test] "))
                    return false;

                if (WKeyCameraController.HasActiveSession(_attachedPid, baseAddr))
                {
                    AppendBotLog("[Operation Test] Rejected: a previous camera session is still performing input/camera cleanup. Retry when it has finished.");
                    return false;
                }

                try
                {
                    wKeyCameraController = new WKeyCameraController(memoryService, AppendBotLog);
                }
                catch (InvalidOperationException ex)
                {
                    AppendBotLog($"[Operation Test] Rejected before creating a camera controller: {ex.Message}");
                    return false;
                }
            }
            var pathRunner = new PathRunnerService(
                memoryService, AppendBotLog,
                wKeyCameraController: wKeyCameraController);
            var profile = _workflowCoordinator?.ActiveProfile ?? new BotProfile();
            var positionSync = new PositionSyncService(
                memoryService, AppendBotLog, FocusGameWindow,
                wKeyCameraController: wKeyCameraController);
            var operationContext = new OperationContext(
                memoryService,
                pathRunner,
                new ItemSellerService(memoryService, AppendBotLog, wKeyCameraController),
                profile,
                AppendBotLog,
                FocusGameWindow,
                positionSync,
                wKeyCameraController);
            var operationRunner = new OperationRunnerService(operationContext, AppendBotLog);

            bool ok;
            try
            {
                // Storage uses the scanner's own slow/fine calibration budgets.
                ok = diagnostic == null
                    ? await operationRunner.RunOnceAsync(operationName, cts.Token)
                    : await diagnostic(operationContext, cts.Token);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                AppendBotLog($"[Operation Test] '{operationName}' cancelled.");
                return false;
            }
            finally
            {
                pathRunner.Stop();
                wKeyCameraController.EndSession();
            }
            AppendBotLog(ok
                ? $"[Operation Test] '{operationName}' succeeded."
                : $"[Operation Test] '{operationName}' failed.");
            return ok;
        }

        /// <summary>
        /// Runs one manual diagnostic loot scan (SOD/SOP pink pixels or normal
        /// aquamarine-pixel loot) for the Tools tab. Uses a fresh <see cref="LootSystem"/>,
        /// zooms the loot camera, captures the game client and exercises the same
        /// mouseover-probe/pickup path as the running loot bot. The loot state machine
        /// and waypoint modes are not touched.
        /// </summary>
        public async Task<LootSystem.LootDiagnosticResult> RunLootDiagnosticScanAsync(
            LootSystem.LootDiagnosticMode mode)
        {
            using var cts = CreateToolsCancellation();
            string label = mode == LootSystem.LootDiagnosticMode.SodSopPink ? "SOD/SOP" : "normal";
            if (MovementDiagnostic.BlocksOtherRuntimes)
            {
                string detail = "Stop the active movement diagnostic (test or post-test observation) first.";
                AppendBotLog($"[LootTest] {label}: {detail}");
                return new(mode, LootSystem.LootDiagnosticOutcome.Busy, 0, 0, detail);
            }
            if (!_isAttached)
            {
                AppendBotLog($"[LootTest] {label}: attach to the game first.");
                return new(mode, LootSystem.LootDiagnosticOutcome.NotAttached, 0, 0,
                    "Attach to the game first.");
            }

            if (_isMovementBotRunning || _isLootBotRunning || IsWorkflowRunning ||
                IsTaskActive(_movementBotTask) || IsTaskActive(_lootBotTask) || IsTaskActive(_workflowTask))
            {
                string detail = "Stop the movement bot, loot bot and workflow first — the diagnostic needs exclusive camera/mouse control.";
                AppendBotLog($"[LootTest] {label}: {detail}");
                return new(mode, LootSystem.LootDiagnosticOutcome.Busy, 0, 0, detail);
            }

            FocusGameWindow();
            // Give Windows a moment to actually move the foreground to the game window;
            // the loot capture refuses to read a background window.
            await Task.Delay(500);

            // Re-check after the delay: a bot/workflow could have been started while
            // the diagnostic was waiting for the game window to become foreground.
            if (_isMovementBotRunning || _isLootBotRunning || IsWorkflowRunning ||
                IsTaskActive(_movementBotTask) || IsTaskActive(_lootBotTask) || IsTaskActive(_workflowTask))
            {
                string detail = "A bot/workflow was started during the focus delay — diagnostic cancelled. Stop it and retry.";
                AppendBotLog($"[LootTest] {label}: {detail}");
                return new(mode, LootSystem.LootDiagnosticOutcome.Busy, 0, 0, detail);
            }

            ulong baseAddr = FindModuleInScanner("Ares.exe", false);
            if (baseAddr == 0)
            {
                _pointerScanner?.RefreshModules();
                baseAddr = FindModuleInScanner("Ares.exe", true);
            }
            if (baseAddr == 0)
            {
                AppendBotLog($"[LootTest] {label}: failed to resolve the module base.");
                return new(mode, LootSystem.LootDiagnosticOutcome.NotAttached, 0, 0,
                    "Failed to resolve the Ares.exe module base.");
            }

            var memoryService = new GameMemoryService(
                _attachedPid, DriverRead, DriverWrite, baseAddr, GetPointerSize(), AppendBotLog);
            using var lootSystem = new LootSystem(memoryService, AppendBotLog);
            cts.CancelAfter(TimeSpan.FromMinutes(2));

            // The loot scan moves the cursor once per probe. MouseOperations.Log writes a
            // main-log + file line for every move, which would flood the log and slow the
            // diagnostic down; the scanner logs its own candidate/probe summary instead.
            Action<string>? previousMouseLog = MouseOperations.Log;
            MouseOperations.Log = null;
            try
            {
                return await Task.Run(() => lootSystem.RunDiagnosticScanAsync(mode, cts.Token));
            }
            finally
            {
                MouseOperations.Log = previousMouseLog;
            }
        }

        public List<string> ListProfiles()
        {
            _profileLoader ??= new BotProfileLoader(AppendBotLog);
            return _profileLoader.ListProfiles();
        }

        internal (PlayerClass Class, int MapId) ReadDefaultProfileContext()
        {
            var memory = TryCreateRecoveryMemoryService(out _);
            if (memory == null || memory.ReadRepotVitals() is not { MaxHp: > 0 })
                return (PlayerClass.Unknown, 0);

            var snapshot = memory.GetPlayerStateSnapshot();
            return snapshot.HasCoherentState
                ? (memory.GetPlayerClass(), snapshot.Map)
                : (PlayerClass.Unknown, 0);
        }

        public BotProfile? LoadProfile(string name)
        {
            _profileLoader ??= new BotProfileLoader(AppendBotLog);
            return _profileLoader.LoadProfile(name);
        }

        public List<string> ValidateProfile(BotProfile profile)
        {
            _profileLoader ??= new BotProfileLoader(AppendBotLog);
            return _profileLoader.ValidateProfile(profile);
        }

        public short HealManaThreshold2
        {
            get => HealManaSystem.Threshold2;
            set
            {
                if (HealManaSystem.Threshold2 == value) return;
                HealManaSystem.Threshold2 = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ManaPotionUseThresholdText));
            }
        }
        
                private void FocusGameWindow()
                {
                    try
                    {
                        var proc = Process.GetProcessById((int)_attachedPid);
                        if (proc != null)
                        {
                            nint hwnd = proc.MainWindowHandle;
                            if (hwnd != nint.Zero)
                            {
                                ShowWindow(hwnd, SW_RESTORE);
                                SetForegroundWindow(hwnd);

                                // Diagnostic: keybd_event input (W/A/D, potion keys, TAB,
                                // skills) only reaches the FOREGROUND window. Memory-based
                                // camera writes work regardless — so a game that did not
                                // actually come to the front turns its camera but never
                                // walks ("ghost-walk", position stays constant).
                                nint foreground = GetForegroundWindow();
                                _ = GetWindowThreadProcessId(foreground, out uint foregroundPid);
                                if (foreground != hwnd && foregroundPid != _attachedPid)
                                {
                                    AppendLog(
                                        $"[Focus] Warning: game window is not in the foreground " +
                                        $"(foreground=0x{foreground:X} pid={foregroundPid}, game=0x{hwnd:X} pid={_attachedPid}). " +
                                        $"Keyboard input will NOT reach the game.");
                                }

                                // Elevation mismatch: when the game runs elevated (admin) and
                                // the bot does not, Windows UIPI silently blocks every
                                // keybd_event (W/A/D/1/2/3). Focus is correct and the camera
                                // still moves via memory writes, but the character never
                                // walks and potions are never drunk. This is the #1 cause of
                                // "ghost-walk" reports — log it loudly and exactly once.
                                if (!_elevationWarningLogged &&
                                    !ElevationCheck.IsCurrentProcessElevated() &&
                                    ElevationCheck.IsProcessElevated((int)_attachedPid))
                                {
                                    _elevationWarningLogged = true;
                                    AppendLog(
                                        "[Elevation] WARNING: the game runs as administrator but DriverScanTester does NOT. " +
                                        "Windows UIPI will silently block keybd_event (W/A/D/1/2/3) sent to the game — " +
                                        "the camera (memory writes via the driver) still works, so the character turns but never moves. " +
                                        "Fix: close DriverScanTester and run it as administrator (right-click -> Run as administrator), " +
                                        "or launch it from an elevated Visual Studio.");
                                }
                            }
                        }

                        // Detect game window position for mouse coordinate adjustment
                        DetectAndSetWindowOffset();
                    }
                    catch (Exception ex)
                    {
                        AppendLog($"Warning: Could not focus window. {ex.Message}");
                    }
                }

        // Reference window position that hardcoded coordinates were designed for.
        // Derived from user calibration: with window at (542,92), first sell item
        // hardcoded (1260,565) maps to actual (1355,580).
        // Expected X = 542 - (1355-1260) = 447, Expected Y = 92 - (580-565) = 77.
        private const int ExpectedWindowX = 447;
        private const int ExpectedWindowY = 77;

        /// <summary>
        /// Sets the mouse coordinate offset. Auto-detects the game window position via
        /// GetWindowRect and calculates the offset from the expected reference window
        /// position (447, 77) that the hardcoded coordinates were designed for.
        /// If manual offsets are provided (profile), those override auto-detection.
        /// Also wires up MouseOperations logging to the bot log.
        /// </summary>
        private void DetectAndSetWindowOffset(int manualOffsetX = 0, int manualOffsetY = 0)
        {
            // Wire up mouse logging
            MouseOperations.Log = msg => AppendLog(msg);

            if (manualOffsetX != 0 || manualOffsetY != 0)
            {
                MouseOperations.SetWindowOffset(manualOffsetX, manualOffsetY);
                AppendLog($"Using window offset from profile: ({manualOffsetX}, {manualOffsetY})");
                return;
            }

            try
            {
                var windowService = new GameWindowService(_attachedPid);
                windowService.Initialize();
                var (winX, winY) = windowService.WindowOrigin;

                int offsetX = winX - ExpectedWindowX;
                int offsetY = winY - ExpectedWindowY;

                MouseOperations.SetWindowOffset(offsetX, offsetY);
                AppendLog($"Game window at ({winX}, {winY}), offset from reference: ({offsetX}, {offsetY})");
            }
            catch (Exception ex)
            {
                AppendLog($"Could not detect window position: {ex.Message}. Using no offset.");
                MouseOperations.ResetWindowOffset();
            }
        }
        
                private void ToggleBot()
                {
                    // For backward compatibility or "Global" control, we can toggle both
                    if (_isMovementBotRunning || _isHealManaBotRunning)
                    {
                        StopAllBots();
                    }
                    else
                    {
                        ToggleMovementBot(true);
                        ToggleHealManaBot(true);
                    }
                }

                public void RunBot()
                {
                    ToggleMovementBot();
                }

                /// <summary>
                /// Captures the full mouseover dump while the cursor hovers an NPC.
                /// Saves the dump to MouseOverValues_Log.txt for later analysis and sets
                /// ItemSellerService.SellerPointedValue to the NPC's cl value (used by the
                /// seller scan in ItemSellerService). Hover the ACTUAL seller NPC before
                /// calling — the value is the hovered object's heap address/ID and changes
                /// every game launch, so it only matches the NPC you hovered.
                /// The captured value is also persisted to MouseCalibration.json and
                /// restored automatically on the next app start.
                /// </summary>
                public void CaptureNpcMouseOver()
                {
                    if (!_isAttached) { AppendLog("Attach first."); return; }

                    ulong baseAddr = FindModuleInScanner("Ares.exe", false);
                    if (baseAddr == 0)
                    {
                        _pointerScanner?.RefreshModules();
                        baseAddr = FindModuleInScanner("Ares.exe", true);
                    }
                    if (baseAddr == 0)
                    {
                        AppendLog("Failed to resolve module base for mouseover capture.");
                        return;
                    }

                    try
                    {
                        var memoryService = new GameMemoryService(_attachedPid, DriverRead, DriverWrite, baseAddr, GetPointerSize(), AppendLog);
                        var dump = memoryService.ReadMouseOverDump();
                        if (!dump.Success || dump.Cl == 0)
                        {
                            AppendLog("=== Mouseover NPC FAILED: pointer chain broken or no hover (cl=0). Hover over an NPC and try again. ===");
                            return;
                        }

                        ItemSellerService.SellerPointedValue = dump.Cl;
                        AppendLog($"=== Mouseover NPC: SellerPointedValue={dump.Cl} (0x{(uint)dump.Cl:X8}) [obiekt: 0x{dump.Pointer48:X12}] ===");
                        SaveMouseOverDump("NPC", dump);
                        SaveMouseCalibration("NPC");
                    }
                    catch (Exception ex)
                    {
                        AppendLog($"=== Mouseover NPC FAILED: {ex.Message} ===");
                    }
                }

                /// <summary>
                /// Captures the full mouseover dump while the cursor hovers a loot item.
                /// Saves the dump to MouseOverValues_Log.txt for later analysis and sets
                /// BotConstants.GameMagicValues.LootMouseOverValue to the item's cl value —
                /// the value live loot detection compares against in
                /// GameMemoryService.IsLootMouseOver(). The captured value is also persisted
                /// to MouseCalibration.json and restored automatically on the next app start.
                ///
                /// A manual capture also marks the item value as known for the current game
                /// session, so the automatic item re-discovery (triggered by an NPC value
                /// auto-calibration) does not run a needless slow scan afterwards.
                /// </summary>
                public void CaptureItemMouseOver()
                {
                    if (!_isAttached) { AppendLog("Attach first."); return; }

                    ulong baseAddr = FindModuleInScanner("Ares.exe", false);
                    if (baseAddr == 0)
                    {
                        _pointerScanner?.RefreshModules();
                        baseAddr = FindModuleInScanner("Ares.exe", true);
                    }
                    if (baseAddr == 0)
                    {
                        AppendLog("Failed to resolve module base for mouseover capture.");
                        return;
                    }

                    try
                    {
                        var memoryService = new GameMemoryService(_attachedPid, DriverRead, DriverWrite, baseAddr, GetPointerSize(), AppendLog);
                        var dump = memoryService.ReadMouseOverDump();
                        if (!dump.Success || dump.Cl == 0)
                        {
                            AppendLog("=== Mouseover Item FAILED: pointer chain broken or no hover (cl=0). Hover over an item and try again. ===");
                            return;
                        }

                        int lockedValue = MouseOverCalibrationSession.Current.ResolveItemValue(
                            memoryService.CalibrationLaunch, dump.Cl, AppendLog);
                        if (lockedValue != dump.Cl)
                        {
                            AppendLog($"Mouseover Item: keeping verified value {lockedValue} until the game exits.");
                            return;
                        }
                        AppendLog($"=== Mouseover Item: LootMouseOverValue={dump.Cl} (0x{(uint)dump.Cl:X8}) [obiekt: 0x{dump.Pointer48:X12}] ===");
                        SaveMouseOverDump("ITEM", dump);
                        SaveMouseCalibration("ITEM");
                    }
                    catch (Exception ex)
                    {
                        AppendLog($"=== Mouseover Item FAILED: {ex.Message} ===");
                    }
                }

                /// <summary>
                /// Persists the current mouseover calibration values
                /// (SellerPointedValue + LootMouseOverValue) to MouseCalibration.json
                /// so they survive an app restart.
                /// </summary>
                private void SaveMouseCalibration(string hoverType)
                {
                    if (MouseCalibrationStore.Save(ItemSellerService.SellerPointedValue, BotConstants.GameMagicValues.LootMouseOverValue))
                    {
                        AppendLog($"=== Mouseover {hoverType}: calibration saved to {MouseCalibrationStore.FilePath} — bot will reuse it after restart. ===");
                    }
                    else
                    {
                        AppendLog($"=== Mouseover {hoverType}: could not save calibration to {MouseCalibrationStore.FilePath}. ===");
                    }
                }

                /// <summary>
                /// Logs the mouseover dump to the UI log and appends it to
                /// MouseOverValues_Log.txt (next to the exe) for later cross-session
                /// analysis of whether NPC/item detection can be automated.
                /// </summary>
                private void SaveMouseOverDump(string hoverType, MouseOverDumpData dump)
                {
                    string report = dump.FormatDump(hoverType);
                    AppendLog(report.TrimEnd('\r', '\n'));

                    try
                    {
                        string path = Path.Combine(AppContext.BaseDirectory, "MouseOverValues_Log.txt");
                        var sb = new StringBuilder();
                        string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                        sb.AppendLine($"=== {timestamp} | Hover: {hoverType} | Session refs: LootMouseOverValue={BotConstants.GameMagicValues.LootMouseOverValue} (0x{(uint)BotConstants.GameMagicValues.LootMouseOverValue:X8}), SellerPointedValue={ItemSellerService.SellerPointedValue} (0x{(uint)ItemSellerService.SellerPointedValue:X8}) ===");
                        sb.Append(report);
                        sb.Append(dump.FormatSummary(hoverType, timestamp));
                        sb.AppendLine();
                        sb.AppendLine();

                        File.AppendAllText(path, sb.ToString());
                        AppendLog($"Mouseover dump ({hoverType}) saved to {path}");
                    }
                    catch (Exception ex)
                    {
                        AppendLog($"Could not save mouseover dump to file: {ex.Message}");
                    }
                }

                public void StopAllBotsInternal()
                {
                    CancelAutoStopTimer();
                    ToggleMovementBot(false);
                    PauseController.Resume();
                    ReleaseAllBotInputs();
                    ToggleHealManaBot(false);
                    ToggleLootBot(false);
                    StopGameConnectionMonitorIfIdle();
                    AppendLog("All bots stopped.");
                }

                private void StopAllBots()
                {
                    StopAllBotsInternal();
                }

                private void ToggleMovementBot(bool? forceState = null)
                {
                    bool shouldRun = forceState ?? !_isMovementBotRunning;

                    if (!shouldRun)
                    {
                        _movementBotCts?.Cancel();
                        _isMovementBotRunning = false;
                        try { _movementSystem?.Stop(); } catch { }
                        // Also stop loot bot when movement stops
                        ToggleLootBot(false);
                        try { _movementSystem?.ReleaseCameraOwnership(); } catch { }
                        _wKeyCameraController?.EndSession();
                        AppendBotLog("Movement Bot stopped.");
                    }
                    else
                    {
                        if (!_isAttached) { AppendLog("Attach first."); return; }
                        if (BlockNormalActionForMovementDiagnostic("Start Movement Bot"))
                            return;

                        float tx;
                        float ty;
                        ulong baseAddr;
                        GameMemoryService memoryService;
                        lock (_cameraRuntimeStartupGate)
                        {
                            if (!TryEnsureNoActiveCameraRuntime("Start Movement Bot"))
                                return;
                            // A previous run may have been stopped while paused — always start unpaused.
                            PauseController.Resume();
                            FocusGameWindow();
                            if (!float.TryParse(BotTargetXText, out tx)) tx = 5000;
                            if (!float.TryParse(BotTargetYText, out ty)) ty = 5000;

                            baseAddr = FindModuleInScanner("Ares.exe", false);
                            if (baseAddr == 0)
                            {
                                _pointerScanner?.RefreshModules();
                                baseAddr = FindModuleInScanner("Ares.exe", true);
                            }
                            if (baseAddr == 0)
                            {
                                AppendLog("Failed to resolve module base for GameMemoryService.");
                                return;
                            }
                            memoryService = new GameMemoryService(_attachedPid, DriverRead, DriverWrite, baseAddr, GetPointerSize(), AppendBotLog);
                            if (WKeyCameraController.HasActiveSession(_attachedPid, baseAddr))
                            {
                                AppendBotLog("[MovementBot] Start rejected: another camera session is still active. Retry after its cleanup finishes.");
                                return;
                            }
                            try
                            {
                                _wKeyCameraController = new WKeyCameraController(memoryService, AppendBotLog);
                            }
                            catch (InvalidOperationException ex)
                            {
                                AppendBotLog($"[MovementBot] Start rejected: {ex.Message}");
                                return;
                            }
                        }
                        Interlocked.Exchange(ref _gameFailureStopHandled, 0);
                        _movementSystem = new MovementSystem(
                            memoryService, AppendBotLog, tx, ty, SelectedPrecision, null, SelectedBotMode,
                            wKeyCameraController: _wKeyCameraController)
                        {
                            PauseController = PauseController,
                            MobGroupingPausePredicate = () => PauseController.IsPaused,
                            OnGameUnresponsiveDetected = reason => HandleGameConnectionFailure(reason, movementDerived: true)
                        };
        
                        _movementBotCts = new CancellationTokenSource();
                        _isMovementBotRunning = true;
                        var movementToken = _movementBotCts.Token;
                        MovementSystem movementForTask = _movementSystem!;
                        WKeyCameraController cameraControllerForTask = _wKeyCameraController!;
                        _movementBotTask = Task.Run(
                            () => MovementBotLoop(movementToken, movementForTask, cameraControllerForTask),
                            movementToken);
                        AppendBotLog("Movement Bot started.");

                        // Auto-start loot bot when movement starts — except for OnlyMove
                        // (mandatory move: no loot/attack). Heal is independent and unaffected.
                        // MoveAndAttack also starts it: the loot system then runs the
                        // SOD/SOP pink-only post-kill scan (no normal loot).
                        if (!_isLootBotRunning &&
                            (SelectedBotMode == Services.BotMode.MoveAndAttackAndLoot ||
                             SelectedBotMode == Services.BotMode.MoveAndAttack))
                        {
                            ToggleLootBot(true);
                        }
                        if (_isMovementBotRunning || _isLootBotRunning)
                            StartGameConnectionMonitor(memoryService);
                    }
                }

                public void ToggleHealManaBotInternal() => ToggleHealManaBot();

                private void ToggleHealManaBot(bool? forceState = null)
                {
                    bool shouldRun = forceState ?? !_isHealManaBotRunning;

                    if (!shouldRun)
                    {
                        _healManaBotCts?.Cancel();
                        _isHealManaBotRunning = false;
                        AppendBotLog("Heal/Mana Bot stopped.");
                    }
                    else
                    {
                        if (!_isAttached) { AppendLog("Attach first."); return; }
                        if (BlockNormalActionForMovementDiagnostic("Start Heal/Mana Bot"))
                            return;
                        FocusGameWindow();

                        ulong baseAddr = FindModuleInScanner("Ares.exe", false);
                        if (baseAddr == 0)
                        {
                            _pointerScanner?.RefreshModules();
                            baseAddr = FindModuleInScanner("Ares.exe", true);
                        }

                        var memoryService = new GameMemoryService(_attachedPid, DriverRead, DriverWrite, baseAddr, GetPointerSize(), AppendBotLog);
                        if (!_isMovementBotRunning && !_isHealManaBotRunning && !_isLootBotRunning &&
                            _workflowCoordinator?.IsRunning != true)
                            Interlocked.Exchange(ref _gameFailureStopHandled, 0);
                        Interlocked.Exchange(ref _standalonePlayerDeathHandled, 0);
                        _healManaSystem = new HealManaSystem(memoryService, AppendBotLog, CreateHpPotionThresholdProvider(memoryService))
                        {
                            PlayerDeathDetected = HandleStandalonePlayerDeath
                        };
                        _healManaBotCts = new CancellationTokenSource();
                        _isHealManaBotRunning = true;
                        var healManaToken = _healManaBotCts.Token;
                        _healManaBotTask = Task.Run(() => HealManaBotLoop(healManaToken), healManaToken);
                        AppendBotLog("Heal/Mana Bot started.");
                        StartGameConnectionMonitor(memoryService);
                    }
                }

                private void ToggleLootBot(bool? forceState = null)
                {
                    bool shouldRun = forceState ?? !_isLootBotRunning;

                    if (!shouldRun)
                    {
                        _lootBotCts?.Cancel();
                        _isLootBotRunning = false;
                        try { _lootSystem?.Stop(); } catch (Exception ex) { AppendBotLog($"[LootBot] Stop cleanup error: {ex.Message}"); }
                        AppendBotLog("Loot Bot stopped.");
                    }
                    else
                    {
                        if (!_isAttached) { AppendLog("Attach first."); return; }
                        if (BlockNormalActionForMovementDiagnostic("Start Loot Bot"))
                            return;

                        // An active path/profile with automatic loot disabled is authoritative:
                        // a manual Loot Bot start must not silently bypass that policy.
                        if (_isMovementBotRunning && _movementSystem?.IsAutomaticLootDisabled == true)
                        {
                            AppendBotLog("[LootBot] Start refused: the active path/profile disables all automatic loot (including SOD/SOP). Player safety detection remains active.");
                            return;
                        }

                        ulong baseAddr = FindModuleInScanner("Ares.exe", false);
                        if (baseAddr == 0)
                        {
                            _pointerScanner?.RefreshModules();
                            baseAddr = FindModuleInScanner("Ares.exe", true);
                        }

                        // The runtime-state and camera-session checks, LootSystem creation
                        // and runtime registration are one atomic startup decision. A
                        // concurrent movement/workflow/operation-test start cannot create
                        // a camera session between the check and this registration.
                        GameMemoryService? connectionMonitorMemory = null;
                        lock (_cameraRuntimeStartupGate)
                        {
                            if (_isLootBotRunning)
                            {
                                AppendBotLog("[LootBot] Start ignored: the loot bot is already running.");
                                return;
                            }

                            // A profile workflow owns movement, camera and its own loot system.
                            // A separate standalone loot loop may not join it, may not start
                            // while the workflow/previous loot task is still cleaning up, and
                            // may not overlap an independent camera-owning operation test.
                            // A valid standalone movement controller is the only session a
                            // standalone loot loop is allowed to share.
                            WKeyCameraController? sharedCameraController = GetSharedCameraControllerForLoot();
                            bool foreignCameraSessionActive =
                                sharedCameraController == null &&
                                WKeyCameraController.HasActiveSession(_attachedPid, baseAddr);
                            StandaloneLootStartupDecision startupDecision = StandaloneLootStartupPolicy.Evaluate(
                                workflowRunning: IsWorkflowRunning,
                                workflowTaskActive: IsTaskActive(_workflowTask),
                                movementRunning: _isMovementBotRunning,
                                movementCameraAvailable: sharedCameraController != null,
                                lootTaskActive: IsTaskActive(_lootBotTask),
                                foreignCameraSessionActive: foreignCameraSessionActive);
                            if (!startupDecision.CanStart)
                            {
                                AppendBotLog($"[LootBot] Start rejected: {startupDecision.RejectionReason}. " +
                                    "No standalone LootSystem, scanning task or camera controller was created; the active runtime is unchanged.");
                                return;
                            }

                            FocusGameWindow();

                            var memoryService = new GameMemoryService(_attachedPid, DriverRead, DriverWrite, baseAddr, GetPointerSize(), AppendBotLog);
                            connectionMonitorMemory = memoryService;
                            var profile = _workflowCoordinator?.ActiveProfile ?? new BotProfile();
                            if (!_isMovementBotRunning && !_isHealManaBotRunning && !_isLootBotRunning &&
                                _workflowCoordinator?.IsRunning != true)
                                Interlocked.Exchange(ref _gameFailureStopHandled, 0);
                            _lootSystem = new LootSystem(memoryService, AppendBotLog, sharedCameraController);
                            _lootSystem.IsPlayerDetectionEnabled = () =>
                                _movementSystem?.IsOtherPlayerDetectionEnabled ?? true;
                            _lootSystem.ShouldStopOnOtherPlayerMarker = () => StopOnOtherPlayerDetected;
                            _lootSystem.ShouldIgnoreOtherPlayerMarker = ShouldIgnoreDetectedPlayerMarker;
                            Interlocked.Exchange(ref _standalonePlayerMarkerStopHandled, 0);
                            _lootSystem.OtherPlayerMarkerDetected =
                                () => HandleStandalonePlayerMarkerDetected(memoryService, profile);
                            if (_isMovementBotRunning && _movementSystem != null)
                                _movementSystem.LootSystemRef = _lootSystem;
                            _lootBotCts = new CancellationTokenSource();
                            _isLootBotRunning = true;
                            var lootToken = _lootBotCts.Token;
                            LootSystem lootForTask = _lootSystem;
                            _lootBotTask = Task.Run(() => LootBotLoop(lootToken, lootForTask), lootToken);
                            AppendBotLog("Loot Bot started.");
                            CameraRuntimeStartupGateHeldForTests?.Invoke();
                        }

                        if (!_isMovementBotRunning && connectionMonitorMemory != null)
                            StartGameConnectionMonitor(connectionMonitorMemory);
                    }
                }
        
                private async Task MovementBotLoop(
                    CancellationToken token,
                    MovementSystem movementForTask,
                    WKeyCameraController cameraControllerForTask)
                {
                    try
                    {
                        // Initial 5-second delay before bot starts moving
                        AppendBotLog("Movement will start in 5 seconds...");
                        await PauseController.PausableDelayAsync(5000, token);

                        // Re-assert focus right before the first W press: during the countdown
                        // the user may still be clicking around in the bot UI, and keybd_event
                        // only reaches the foreground window.
                        FocusGameWindow();

                        while (!token.IsCancellationRequested && _isAttached && _movementSystem != null)
                        {
                            // Pause checkpoint: suspend in place (inputs already released
                            // by PauseAllBots); resume continues with the same waypoint state.
                            if (PauseController.IsPaused)
                            {
                                movementForTask.CancelMobGrouping("manual movement paused");
                                movementForTask.StopMoving();
                                movementForTask.ReleaseCombatKeys();
                                await PauseController.WaitIfPausedAsync(token);
                                if (token.IsCancellationRequested) break;
                                FocusGameWindow();
                                continue;
                            }

                            await movementForTask.Update(token);

                            // Zone-block watchdog (same as PathRunnerService): if the player
                            // ends up in a zone the current path forbids (e.g. teleported to
                            // the city while the path expects the wilderness), the bot would
                            // otherwise stand idle forever. Stop it with a clear message so
                            // the user can react (e.g. start the profile workflow, which
                            // auto-repots and resumes).
                            if (movementForTask.IsZoneBlocked &&
                                movementForTask.ZoneBlockedDuration.TotalMilliseconds >= BotConstants.Delays.ZoneBlockAbortMs)
                            {
                                AppendBotLog(
                                    $"[MovementBot] Player is in the wrong zone for this path " +
                                    $"(zone-blocked for {movementForTask.ZoneBlockedDuration.TotalSeconds:F0}s — likely teleported to the city). " +
                                    $"Stopping the bot. Start the profile workflow to auto-repot and resume.");
                                break;
                            }

                            await PauseController.PausableDelayAsync(movementForTask.TickIntervalMs, token); // Update rate (50 ms in OnlyMove)
                        }
                    }
                    catch (TaskCanceledException) { }
                    catch (Exception ex)
                    {
                        Application.Current?.Dispatcher?.Invoke(() => AppendBotLog($"Movement Bot error: {ex.Message}"));
                    }
                    finally
                    {
                        Application.Current?.Dispatcher?.Invoke(() => 
                        {
                            if (ReferenceEquals(_movementSystem, movementForTask))
                                _isMovementBotRunning = false;
                            AppendBotLog("Movement Bot loop ended.");
                        });
                        
                        // Persist any pending stuck-cell data before stopping
                        movementForTask.SaveLocalMap();

                        // Ensure movement stops even on cancellation. Cleanup is scoped
                        // to this captured instance so an old loop can never release a
                        // newer run's W ownership or camera session.
                        movementForTask.CancelMobGrouping("manual movement loop stopped");
                        movementForTask.CancelWaypointSpecialRecovery();
                        movementForTask.ReleaseCombatKeys();
                        movementForTask.ReleaseCameraOwnership();
                        movementForTask.DisposeMobGroupingDetector();
                        cameraControllerForTask.EndSession();
                        StopGameConnectionMonitorIfIdle();
                    }
                }
        
                private async Task HealManaBotLoop(CancellationToken token)
                {
                    try
                    {
                        while (!token.IsCancellationRequested && _isAttached && _healManaSystem != null)
                        {
                            if (PauseController.IsPaused)
                            {
                                await PauseController.WaitIfPausedAsync(token);
                                if (token.IsCancellationRequested) break;
                                continue;
                            }
                            await _healManaSystem.Update(token);
                            await PauseController.PausableDelayAsync(100, token); // Update rate for heal/mana
                        }
                    }
                    catch (TaskCanceledException) { }
                    catch (Exception ex)
                    {
                        Application.Current?.Dispatcher?.Invoke(() => AppendBotLog($"Heal/Mana Bot error: {ex.Message}"));
                    }
                    finally
                    {
                        Application.Current?.Dispatcher?.Invoke(() =>
                        {
                            _isHealManaBotRunning = false;
                            AppendBotLog("Heal/Mana Bot loop ended.");
                        });
                        StopGameConnectionMonitorIfIdle();
                    }
                }

                private async Task LootBotLoop(CancellationToken token, LootSystem lootForTask)
                {
                    try
                    {
                        while (!token.IsCancellationRequested && _isAttached)
                        {
                            if (PauseController.IsPaused)
                            {
                                await PauseController.WaitIfPausedAsync(token);
                                if (token.IsCancellationRequested) break;
                                continue;
                            }

                            // Profile/path policy is authoritative for this tick. A path that
                            // disables all loot (including a disabled portion of a mixed route)
                            // cancels pending scans and never starts a new one.
                            bool automaticLootDisabled =
                                _movementSystem?.IsAutomaticLootDisabled == true;
                            lootForTask.AutomaticLootDisabled = automaticLootDisabled;
                            if (automaticLootDisabled)
                            {
                                lootForTask.PinkLootOnlyMode = false;
                                lootForTask.MoveAndAttackAndLootMode = false;
                                lootForTask.PlayerMarkerScanEnabled = false;
                                await PauseController.PausableDelayAsync(10, token);
                                continue;
                            }

                            // OnlyMove is mandatory above all movement-option actions:
                            // never try to loot while the current waypoint is OnlyMove.
                            // Heal stays always on (separate HealMana task).
                            // ── Recovery ownership guard ──
                            // ReverseDiagonal / waypoint special recovery / map-transition
                            // hold owns movement and camera exclusively; MovementSystem has
                            // already quiesced any in-flight scan when it took ownership.
                            if (_movementSystem?.IsRecoveryInputOwnershipActive == true)
                            {
                                lootForTask.PinkLootOnlyMode = false;
                                lootForTask.MoveAndAttackAndLootMode = false;
                                lootForTask.PlayerMarkerScanEnabled = false;
                                await PauseController.PausableDelayAsync(10, token);
                                continue;
                            }
                            if (_movementSystem?.IsWaypointSpecialRecoveryActive == true)
                            {
                                lootForTask.PinkLootOnlyMode = false;
                                lootForTask.MoveAndAttackAndLootMode = false;
                                lootForTask.PlayerMarkerScanEnabled = false;
                                await PauseController.PausableDelayAsync(10, token);
                                continue;
                            }
                            if (_movementSystem?.IsMoveOnlyActive == true)
                            {
                                lootForTask.PinkLootOnlyMode = false;
                                lootForTask.MoveAndAttackAndLootMode = false;
                                lootForTask.PlayerMarkerScanEnabled = false;
                                await PauseController.PausableDelayAsync(10, token);
                                continue;
                            }

                            // Track the current waypoint mode: MoveAndAttack waypoints use
                            // the SOD/SOP pink-only scan; MoveAndAttackAndLoot is
                            // request-driven (passive moving pre-scan + post-kill scans).
                            Services.BotMode? currentMode = _movementSystem?.CurrentMode;
                            lootForTask.PinkLootOnlyMode = currentMode == Services.BotMode.MoveAndAttack;
                            lootForTask.MoveAndAttackAndLootMode =
                                currentMode == Services.BotMode.MoveAndAttackAndLoot;
                            lootForTask.PlayerMarkerScanEnabled =
                                currentMode == Services.BotMode.MoveAndAttack ||
                                currentMode == Services.BotMode.MoveAndAttackAndLoot;

                            await lootForTask.Update(token);
                            await PauseController.PausableDelayAsync(10, token); // Update rate for loot
                        }
                    }
                    catch (TaskCanceledException) { }
                    catch (Exception ex)
                    {
                        Application.Current?.Dispatcher?.Invoke(() => AppendBotLog($"Loot Bot error: {ex.Message}"));
                    }
                    finally
                    {
                        lootForTask.Stop();
                        Application.Current?.Dispatcher?.Invoke(() =>
                        {
                            if (ReferenceEquals(_lootSystem, lootForTask))
                                _isLootBotRunning = false;
                            AppendBotLog("Loot Bot loop ended.");
                        });
                        StopGameConnectionMonitorIfIdle();
                    }
                }
        
                public (int hp, int mana, bool success) GetHpMana()
                {
                    // Live stats only need the attached game, not a running movement bot:
                    // the Bot panel shows HP/mana/potions even while it is idle.
                    if (!_isAttached)
                        return (0, 0, false);

                    ulong baseAddr = FindModuleInScanner("Ares.exe", false);
                    if (baseAddr == 0)
                    {
                        _pointerScanner?.RefreshModules();
                        baseAddr = FindModuleInScanner("Ares.exe", true);
                    }
                    if (baseAddr == 0) return (0, 0, false);

                    var mem = new GameMemoryService(_attachedPid, DriverRead, DriverWrite, baseAddr, GetPointerSize(), AppendBotLog);
                    return mem.GetHpMana();
                }

                public int GetHpPotionCount()
                {
                    if (!_isAttached) return 0;
                    ulong baseAddr = FindModuleInScanner("Ares.exe", false);
                    if (baseAddr == 0)
                    {
                        _pointerScanner?.RefreshModules();
                        baseAddr = FindModuleInScanner("Ares.exe", true);
                    }
                    if (baseAddr == 0) return 0;
                    var mem = new GameMemoryService(_attachedPid, DriverRead, DriverWrite, baseAddr, GetPointerSize(), AppendBotLog);
                    return mem.GetHpPotionCount();
                }

                public int GetManaPotionCount()
                {
                    if (!_isAttached) return 0;
                    ulong baseAddr = FindModuleInScanner("Ares.exe", false);
                    if (baseAddr == 0)
                    {
                        _pointerScanner?.RefreshModules();
                        baseAddr = FindModuleInScanner("Ares.exe", true);
                    }
                    if (baseAddr == 0) return 0;
                    var mem = new GameMemoryService(_attachedPid, DriverRead, DriverWrite, baseAddr, GetPointerSize(), AppendBotLog);
                    return mem.GetManaPotionCount();
                }

        /// <summary>
        /// Creates the memory service used by the isolated diagnostic. The diagnostic
        /// never reuses the production movement system or its input ownership.
        /// </summary>
        private GameMemoryService? CreateMovementDiagnosticMemoryService()
        {
            if (!_isAttached || _attachedPid == 0)
                return null;

            ulong baseAddr = FindModuleInScanner("Ares.exe", false);
            if (baseAddr == 0)
            {
                _pointerScanner?.RefreshModules();
                baseAddr = FindModuleInScanner("Ares.exe", true);
            }
            if (baseAddr == 0)
                return null;

            return new GameMemoryService(
                _attachedPid,
                DriverRead,
                DriverWrite,
                baseAddr,
                GetPointerSize(),
                AppendBotLog);
        }

        /// <summary>
        /// Conflict source for the diagnostic. Production runtimes are never silently
        /// stopped to make room for an experiment.
        /// </summary>
        private string? GetMovementDiagnosticConflictReason()
        {
            if (!_isAttached)
                return "Game is not attached.";

            if (_isMovementBotRunning)
                return "Movement bot is running. Stop it before starting the diagnostic.";
            if (_isHealManaBotRunning)
                return "Heal/Mana bot is running. Stop it before starting the diagnostic.";
            if (_isLootBotRunning)
                return "Loot bot is running. Stop it before starting the diagnostic.";
            if (_workflowCoordinator?.IsRunning == true)
                return "Route workflow is running. Stop it before starting the diagnostic.";
            if (_pixelDetectionTestingWindow != null)
                return "The Pixel Detection Testing window is open and may control the camera. Close it before starting the diagnostic.";
            return null;
        }

        private bool BlockNormalActionForMovementDiagnostic(string action, string logPrefix = "")
        {
            if (MovementDiagnostic?.BlocksOtherRuntimes != true)
                return false;

            AppendLog($"{logPrefix}{action} refused: the movement synchronization diagnostic (test or post-test observation) owns input/monitoring. Stop it first.");
            return true;
        }

        /// <summary>
        /// Application-exit hook for the Bot window/application close paths. Bounded
        /// cleanup; the diagnostic logs honestly if it could not finish in time.
        /// </summary>
        public void StopMovementDiagnosticForApplicationExit()
        {
            try { MovementDiagnostic?.StopForApplicationExit(); }
            catch (Exception ex) { AppendLog($"[MovementDiag] Application-exit cleanup error: {ex.Message}"); }
        }

        internal void CancelAutomaticGameOperationForShutdown()
        {
            Interlocked.Exchange(ref _chatMonitor, null)?.Dispose();
            lock (_gameRecoveryGate)
                _gameAutomationShuttingDown = true;
            CancelGameRecovery("application shutdown", suppressWatchdog: true);
        }

        private static class Native
        {
            public const uint GENERIC_READ = 0x80000000;
            public const uint GENERIC_WRITE = 0x40000000;
            public const uint FILE_SHARE_READ = 0x00000001;
            public const uint FILE_SHARE_WRITE = 0x00000002;
            public const uint OPEN_EXISTING = 3;
            public const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;

            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            public static extern SafeFileHandle CreateFile(
                string lpFileName,
                uint dwDesiredAccess,
                uint dwShareMode,
                nint lpSecurityAttributes,
                uint dwCreationDisposition,
                uint dwFlagsAndAttributes,
                nint hTemplateFile);
            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern bool DeviceIoControl(
                SafeFileHandle hDevice,
                uint dwIoControlCode,
                nint lpInBuffer,
                uint nInBufferSize,
                nint lpOutBuffer,
                uint nOutBufferSize,
                out uint lpBytesReturned,
                nint lpOverlapped);
        }

        private static SafeFileHandle CreateFile(string path, uint access, uint share, nint sec, uint disp, uint flags, nint templ) =>
            Native.CreateFile(path, access, share, sec, disp, flags, templ);

    }
}
