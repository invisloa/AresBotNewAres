using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using MessageBox = System.Windows.MessageBox;
using DriverScanTester.Models;
using DriverScanTester.Services;
using DriverScanTester.Utils;

namespace DriverScanTester.ViewModels
{
    public class PathEditorViewModel : BaseViewModel
    {
        private static readonly string SAVE_DIR = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "SavedPaths"));

        // --- Profile Editor (Tab 2) ---
        private ProfileEditorViewModel _profileEditor;
        public ProfileEditorViewModel ProfileEditor
        {
            get => _profileEditor;
            set => SetProperty(ref _profileEditor, value);
        }

        // --- Editor State (Tab 1) ---
        private ObservableCollection<PathPoint> _points = new ObservableCollection<PathPoint>();
        public ObservableCollection<PathPoint> Points
        {
            get => _points;
            set => SetProperty(ref _points, value);
        }

        private PathPoint? _selectedPoint;
        public PathPoint? SelectedPoint
        {
            get => _selectedPoint;
            set => SetProperty(ref _selectedPoint, value);
        }

        private string _segmentName = "NewSegment";
        public string SegmentName
        {
            get => _segmentName;
            set => SetProperty(ref _segmentName, value);
        }

        private MovementPrecision _segmentPrecision = MovementPrecision.Medium;
        public MovementPrecision SegmentPrecision
        {
            get => _segmentPrecision;
            set => SetProperty(ref _segmentPrecision, value);
        }

        private WaypointCoordinateMode _segmentCoordinateMode = WaypointCoordinateMode.Precise;
        public WaypointCoordinateMode SegmentCoordinateMode
        {
            get => _segmentCoordinateMode;
            set => SetProperty(ref _segmentCoordinateMode, value);
        }

        private WaypointCoordinateMode _newPointCoordinateMode;
        public WaypointCoordinateMode NewPointCoordinateMode
        {
            get => _newPointCoordinateMode;
            set => SetProperty(ref _newPointCoordinateMode, value);
        }

        private BotMode _segmentBotMode = BotMode.OnlyMove;
        public BotMode SegmentBotMode
        {
            get => _segmentBotMode;
            set => SetProperty(ref _segmentBotMode, value);
        }

        private MovementSteeringMode _segmentSteeringMode = MovementSteeringMode.KeyboardTurn;
        /// <summary>
        /// Steering default applied to newly added/captured points. WAD (KeyboardTurn) by
        /// default; each point in the grid can be overridden individually.
        /// </summary>
        public MovementSteeringMode SegmentSteeringMode
        {
            get => _segmentSteeringMode;
            set => SetProperty(ref _segmentSteeringMode, value);
        }

        private string _segmentCameraDistanceLockText = PathPoint.DefaultCameraDistanceLock.ToString();
        public string SegmentCameraDistanceLockText
        {
            get => _segmentCameraDistanceLockText;
            set => SetProperty(ref _segmentCameraDistanceLockText, value);
        }

        private string _segmentAttackDisengageDistanceText = PathPoint.DefaultAttackDisengageDistance.ToString();
        public string SegmentAttackDisengageDistanceText
        {
            get => _segmentAttackDisengageDistanceText;
            set => SetProperty(ref _segmentAttackDisengageDistanceText, value);
        }

        private ZoneRestriction _segmentZoneRestriction = ZoneRestriction.OutsideOnly;
        public ZoneRestriction SegmentZoneRestriction
        {
            get => _segmentZoneRestriction;
            set => SetProperty(ref _segmentZoneRestriction, value);
        }

        // --- Saved Segment Library (Tab 1) ---
        private ObservableCollection<string> _availableSegments = new ObservableCollection<string>();
        public ObservableCollection<string> AvailableSegments
        {
            get => _availableSegments;
            set => SetProperty(ref _availableSegments, value);
        }

        public IReadOnlyList<string> AvailableWaypointRecoveryOperations { get; } =
            BotOperations.KnownNames;

        private string? _selectedAvailableSegment;
        public string? SelectedAvailableSegment
        {
            get => _selectedAvailableSegment;
            set => SetProperty(ref _selectedAvailableSegment, value);
        }

        private bool _loopRoute = false;
        public bool LoopRoute
        {
            get => _loopRoute;
            set => SetProperty(ref _loopRoute, value);
        }

        private bool _disableAllLoot = false;
        /// <summary>
        /// Path-level policy: when true, running this path performs no automatic loot
        /// work (normal scans, SOD/SOP scans, loot camera/screenshots, collection).
        /// Persisted in <see cref="PathSegment.DisableAllLoot"/> and applied to every
        /// waypoint generated from the editor's points.
        /// </summary>
        public bool DisableAllLoot
        {
            get => _disableAllLoot;
            set => SetProperty(ref _disableAllLoot, value);
        }

        private bool _ignoreAlliancePlayers = false;
        /// <summary>
        /// Path-level policy: when true, an Alliance (green) faction marker no longer stops
        /// the bot, returns it to the city or blocks an attack while this path runs.
        /// Persisted in <see cref="PathSegment.IgnoreAlliancePlayers"/> and applied to every
        /// waypoint generated from the editor's points.
        /// </summary>
        public bool IgnoreAlliancePlayers
        {
            get => _ignoreAlliancePlayers;
            set => SetProperty(ref _ignoreAlliancePlayers, value);
        }

        private bool _ignoreEmpirePlayers = false;
        /// <summary>
        /// Path-level policy: when true, an Empire (yellow) faction marker no longer stops
        /// the bot, returns it to the city or blocks an attack while this path runs.
        /// Persisted in <see cref="PathSegment.IgnoreEmpirePlayers"/> and applied to every
        /// waypoint generated from the editor's points.
        /// </summary>
        public bool IgnoreEmpirePlayers
        {
            get => _ignoreEmpirePlayers;
            set => SetProperty(ref _ignoreEmpirePlayers, value);
        }

        /// <summary>Global runtime-only mob grouping toggle, shared with the main window.</summary>
        public bool MobGroupingEnabled
        {
            get => MobGroupingRuntimeSettings.Enabled;
            set
            {
                if (MobGroupingRuntimeSettings.Enabled == value)
                    return;

                MobGroupingRuntimeSettings.Enabled = value;
                OnPropertyChanged();
                _log($"[MobGrouping] global runtime setting {(value ? "enabled" : "disabled")} from Path Editor.");
            }
        }

        private string _statusText = "Ready";
        public string StatusText
        {
            get => _statusText;
            set => SetProperty(ref _statusText, value);
        }

        // --- Dependencies ---
        // Late-bound game access: every capture reads the CURRENT attachment state, so
        // the editor can be opened offline and starts capturing the moment the user
        // attaches. Plain editing/saving of paths never touches the game at all.
        private readonly BotGameAccess _gameAccess;
        private readonly Action<string> _log;
        internal uint AttachedGameProcessId => _gameAccess.IsAttached() ? _gameAccess.GetPid() : 0;

        // --- Commands ---
        // Editor
        public ICommand AddPointCommand { get; }
        public ICommand AddMethodStepCommand { get; }
        public ICommand RemovePointCommand { get; }
        public ICommand MovePointUpCommand { get; }
        public ICommand MovePointDownCommand { get; }
        public ICommand CapturePositionCommand { get; }
        public ICommand CaptureSelectedPositionCommand { get; }
        public ICommand CaptureCameraAngleCommand { get; }
        public ICommand ClearPathCommand { get; }
        public ICommand NewPathCommand { get; }
        public ICommand ClearArrivalOperationCommand { get; }
        public ICommand SaveSegmentCommand { get; }
        public ICommand LoadSegmentCommand { get; } // Load into editor
        public ICommand DeleteSegmentCommand { get; }
        public ICommand RunCurrentSegmentCommand { get; }

        // Saved Segment Library
        public ICommand RefreshLibraryCommand { get; }
        public ICommand StopBotCommand { get; }

        public event Action<List<DriverScanTester.Services.Waypoint>, bool>? OnRunPath;
        public Action? OnStopBot;

        // Offsets
        private const ulong PlayerPtrOffset = BotConstants.MemoryOffsets.PlayerPtr;
        private const ulong CameraPtrOffset = BotConstants.MemoryOffsets.CameraPtr;
        private const ulong CameraAngleOffset = BotConstants.MemoryOffsets.CameraAngle;
        private const ulong XOffset = 0x144;
        private const ulong YOffset = 0xEE8;

        // Map number (int at +0x5F8) — same read as GameMemoryService.GetMapNumber().
        private const ulong MapOffset = 0x5F8;

        public PathEditorViewModel(BotGameAccess gameAccess, Action<string>? log = null)
        {
            _gameAccess = gameAccess ?? throw new ArgumentNullException(nameof(gameAccess));
            _log = log ?? (_ => { });

            // Editor Commands
            AddPointCommand = new RelayCommand(_ => AddPoint());
            AddMethodStepCommand = new RelayCommand(_ => AddMethodStep());
            RemovePointCommand = new RelayCommand(_ => RemovePoint(), _ => SelectedPoint != null);
            MovePointUpCommand = new RelayCommand(_ => MovePoint(-1), _ => SelectedPoint != null);
            MovePointDownCommand = new RelayCommand(_ => MovePoint(1), _ => SelectedPoint != null);
            CapturePositionCommand = new RelayCommand(_ => CapturePosition());
            CaptureSelectedPositionCommand = new RelayCommand(_ => CapturePosition(SelectedPoint),
                _ => SelectedPoint is { IsOperationStep: false });
            CaptureCameraAngleCommand = new RelayCommand(_ => CaptureCameraAngle(), _ => SelectedPoint != null);
            ClearPathCommand = new RelayCommand(_ => Points.Clear());
            NewPathCommand = new RelayCommand(_ => NewPath());
            ClearArrivalOperationCommand = new RelayCommand(_ => ClearArrivalOperation(), _ => SelectedPoint != null);
            SaveSegmentCommand = new RelayCommand(_ => SaveSegment());
            LoadSegmentCommand = new RelayCommand(_ => LoadSegmentIntoEditor(), _ => !string.IsNullOrEmpty(SelectedAvailableSegment));
            DeleteSegmentCommand = new RelayCommand(_ => DeleteSegment(), _ => !string.IsNullOrEmpty(SelectedAvailableSegment));
            RunCurrentSegmentCommand = new RelayCommand(_ => RunEditorPath(), _ => Points.Count > 0);

            // Library Commands
            RefreshLibraryCommand = new RelayCommand(_ => RefreshLibrary());
            StopBotCommand = new RelayCommand(_ => OnStopBot?.Invoke());

            // Init
            if (!Directory.Exists(SAVE_DIR)) Directory.CreateDirectory(SAVE_DIR);
            RefreshLibrary();

            // Profile Editor (no game process dependencies)
            _profileEditor = new ProfileEditorViewModel(
                log: _log,
                capturePosition: CaptureGameState,
                isGameAttached: () => _gameAccess.IsAttached());
        }

        /// <summary>
        /// Reads the player's CURRENT in-game state: position (X, Y) and the current
        /// map number. Used by the profile editor's "Set from current position" button
        /// to fill the start position / protection values.
        /// </summary>
        private (float X, float Y, int Map, bool Success) CaptureGameState()
            => ReadGamePosition(includePrecise: false, readMap: true) is { } position
                ? (position.X, position.Y, position.Map, true)
                : (0, 0, 0, false);

        private (float X, float Y, int Map)? ReadGamePosition(
            bool includePrecise, bool readMap = false)
        {
            if (!_gameAccess.IsAttached())
                return null;

            ulong moduleBase = _gameAccess.GetModuleBase();
            int ptrSize = _gameAccess.GetPointerSize();
            uint pid = _gameAccess.GetPid();
            if (moduleBase == 0 || ptrSize == 0 || pid == 0) return null;

            // 1. Read Player Ptr
            ulong ptrAddr = moduleBase + PlayerPtrOffset;
            byte[] buf = new byte[ptrSize];
            if (!_gameAccess.ReadMemory(pid, ptrAddr, buf, 0)) return null;

            ulong playerBase = (ptrSize == 4) ? BitConverter.ToUInt32(buf, 0) : BitConverter.ToUInt64(buf, 0);
            if (playerBase == 0) return null;

            byte[] xBuf = new byte[2];
            byte[] yBuf = new byte[2];
            byte[] mapBuf = new byte[4];
            if ((readMap || includePrecise) && !_gameAccess.ReadMemory(pid, playerBase + MapOffset, mapBuf, 0))
                return null;
            int map = BitConverter.ToInt32(mapBuf, 0);

            if (!_gameAccess.ReadMemory(pid, playerBase + XOffset, xBuf, 0)) return null;
            if (!_gameAccess.ReadMemory(pid, playerBase + YOffset, yBuf, 0)) return null;

            float x = BitConverter.ToInt16(xBuf, 0);
            float y = BitConverter.ToInt16(yBuf, 0);
            if (!includePrecise)
                return (x, y, map);

            var position = new byte[PrecisePlayerPosition.ReadLength];
            if (map <= 0 ||
                !_gameAccess.ReadMemory(pid, playerBase + PrecisePlayerPosition.XOffset, position, 0) ||
                !_gameAccess.ReadMemory(pid, playerBase + MapOffset, mapBuf, 0) ||
                BitConverter.ToInt32(mapBuf, 0) != map ||
                !_gameAccess.ReadMemory(pid, ptrAddr, buf, 0) ||
                (ptrSize == 4 ? BitConverter.ToUInt32(buf, 0) : BitConverter.ToUInt64(buf, 0)) != playerBase ||
                PrecisePlayerPosition.Decode(position, x, y) is not { } exact)
                return null;

            return (exact.X, exact.Y, map);
        }

        // ========================== EDITOR LOGIC ==========================

        private void AddPoint()
        {
            short cameraDistanceLock = GetSegmentCameraDistanceLock();
            short attackDisengageDistance = GetSegmentAttackDisengageDistance();
            Points.Add(new PathPoint(0, 0, SegmentPrecision, SegmentBotMode, cameraDistanceLock,
                attackDisengageDistance, SegmentZoneRestriction, steeringMode: SegmentSteeringMode)
            {
                CoordinateMode = NewPointCoordinateMode
            });
            StatusText = $"Added new point (0,0) with cam lock {cameraDistanceLock}, attack disengage {attackDisengageDistance} and {DescribeSteering(SegmentSteeringMode)} steering.";
        }

        private void AddMethodStep()
        {
            var pt = new PathPoint(
                0,
                0,
                SegmentPrecision,
                SegmentBotMode,
                GetSegmentCameraDistanceLock(),
                GetSegmentAttackDisengageDistance(),
                SegmentZoneRestriction,
                steeringMode: SegmentSteeringMode)
            {
                IsOperationStep = true
            };
            Points.Add(pt);
            SelectedPoint = pt;
            StatusText = "Added standalone method step — pick the method in 'Selected point – method on arrival', then Save.";
        }

        private void RemovePoint()
        {
            if (SelectedPoint != null)
            {
                Points.Remove(SelectedPoint);
            }
        }

        private void ClearArrivalOperation()
        {
            if (SelectedPoint != null)
            {
                SelectedPoint.OnArrivalOperation = "";
                StatusText = "Cleared on-arrival method for the selected point.";
            }
        }

        private void MovePoint(int direction)
        {
            if (SelectedPoint == null) return;

            int oldIndex = Points.IndexOf(SelectedPoint);
            int newIndex = oldIndex + direction;

            if (newIndex >= 0 && newIndex < Points.Count)
            {
                Points.Move(oldIndex, newIndex);
            }
        }

        /// <summary>
        /// Reads the CURRENT horizontal camera yaw from the game (the same 32-bit float
        /// at +0x1A8 that GetCameraAngle exposes) and writes its exact bit pattern into
        /// the selected path point. The field then shows the concrete radian value.
        /// </summary>
        private void CaptureCameraAngle()
        {
            if (SelectedPoint == null)
            {
                StatusText = "Select a path point first.";
                return;
            }

            if (!_gameAccess.IsAttached())
            {
                StatusText = "Not attached — attach to the game to capture the current camera angle.";
                return;
            }

            ulong moduleBase = _gameAccess.GetModuleBase();
            int ptrSize = _gameAccess.GetPointerSize();
            uint pid = _gameAccess.GetPid();
            if (moduleBase == 0 || ptrSize == 0 || pid == 0)
            {
                StatusText = "Error: Invalid module base, pointer size or PID.";
                return;
            }

            byte[] ptrBuf = new byte[ptrSize];
            if (!_gameAccess.ReadMemory(pid, moduleBase + CameraPtrOffset, ptrBuf, 0))
            {
                StatusText = "Error: Failed to read the camera pointer.";
                return;
            }

            ulong cameraBase = (ptrSize == 4)
                ? BitConverter.ToUInt32(ptrBuf, 0)
                : BitConverter.ToUInt64(ptrBuf, 0);
            if (cameraBase == 0)
            {
                StatusText = "Error: Camera base is 0.";
                return;
            }

            byte[] angleBuf = new byte[4];
            if (!_gameAccess.ReadMemory(pid, cameraBase + CameraAngleOffset, angleBuf, 0))
            {
                StatusText = "Error: Failed to read the current camera angle.";
                return;
            }

            int angleBits = BitConverter.ToInt32(angleBuf, 0);
            float radians = BitConverter.Int32BitsToSingle(angleBits);
            if (!float.IsFinite(radians))
            {
                StatusText = $"Error: Current camera angle is not a finite value (0x{angleBits:X8}).";
                return;
            }

            SelectedPoint.StartCameraAngleBits = angleBits;
            StatusText = $"Captured current camera angle {CameraAngleValue.Describe(angleBits)} into the selected point.";
        }

        private void CapturePosition(PathPoint? point = null)
        {
            if (!_gameAccess.IsAttached())
            {
                StatusText = "Not attached — attach to the game to capture the player position.";
                return;
            }

            var pointMode = point?.CoordinateMode ?? NewPointCoordinateMode;
            var source = ResolveCoordinateMode(pointMode);
            if (ReadGamePosition(includePrecise: source == WaypointCoordinateMode.Precise) is not { } position)
            {
                StatusText = $"Could not read {source} X/Y. Try again once the map and position have loaded.";
                return;
            }

            if (point == null)
            {
                Points.Add(new PathPoint(position.X, position.Y, SegmentPrecision, SegmentBotMode,
                    GetSegmentCameraDistanceLock(), GetSegmentAttackDisengageDistance(),
                    SegmentZoneRestriction, steeringMode: SegmentSteeringMode) { CoordinateMode = pointMode });
            }
            else
            {
                point.X = position.X;
                point.Y = position.Y;
            }
            StatusText = $"Captured {source} X/Y ({WaypointCoordinateText.Format(position.X)}, {WaypointCoordinateText.Format(position.Y)}).";
        }

        private WaypointCoordinateMode ResolveCoordinateMode(WaypointCoordinateMode mode)
            => mode == WaypointCoordinateMode.UsePathDefault ? SegmentCoordinateMode : mode;

        private void NewPath()
        {
            Points.Clear();
            SelectedPoint = null;
            SegmentName = "NewSegment";
            SegmentCoordinateMode = WaypointCoordinateMode.Precise;
            NewPointCoordinateMode = WaypointCoordinateMode.UsePathDefault;
            SegmentPrecision = MovementPrecision.Medium;
            SegmentBotMode = BotMode.OnlyMove;
            SegmentSteeringMode = MovementSteeringMode.KeyboardTurn;
            SegmentCameraDistanceLockText = PathPoint.DefaultCameraDistanceLock.ToString();
            SegmentAttackDisengageDistanceText = PathPoint.DefaultAttackDisengageDistance.ToString();
            SegmentZoneRestriction = ZoneRestriction.OutsideOnly;
            LoopRoute = false;
            DisableAllLoot = false;
            IgnoreAlliancePlayers = false;
            IgnoreEmpirePlayers = false;
            StatusText = "New path uses Precise coordinates.";
        }

        private PathSegment CreateSegment() => new()
        {
            Name = SegmentName,
            Precision = SegmentPrecision,
            Mode = SegmentBotMode,
            CoordinateMode = SegmentCoordinateMode,
            NewPointCoordinateMode = NewPointCoordinateMode,
            LoopRoute = LoopRoute,
            DisableAllLoot = DisableAllLoot,
            IgnoreAlliancePlayers = IgnoreAlliancePlayers,
            IgnoreEmpirePlayers = IgnoreEmpirePlayers,
            ZoneRestriction = SegmentZoneRestriction,
            Points = Points.ToList()
        };

        private void SaveSegment()
        {
            if (Points.Count == 0)
            {
                StatusText = "No points to save.";
                return;
            }

            string cleanName = SegmentName.Trim();
            if (string.IsNullOrEmpty(cleanName))
            {
                StatusText = "Enter a path name.";
                return;
            }

            if (!cleanName.EndsWith(".json")) cleanName += ".json";

            string path = Path.Combine(SAVE_DIR, cleanName);

            try
            {
                string json = JsonSerializer.Serialize(CreateSegment());
                File.WriteAllText(path, json);
                StatusText = $"Saved '{cleanName}' ({Points.Count} points with per-point precision/mode/cam lock/attack disengage, loop={LoopRoute}).";
                int emptyMethodSteps = Points.Count(p => p.IsOperationStep && string.IsNullOrWhiteSpace(p.OnArrivalOperation));
                if (emptyMethodSteps > 0)
                    StatusText += $" WARNING: {emptyMethodSteps} method step(s) have no method assigned and will do nothing — pick one in On Arrival!";
                RefreshLibrary();
            }
            catch (Exception ex)
            {
                StatusText = "Error saving: " + ex.Message;
            }
        }

        private void DeleteSegment()
        {
            if (string.IsNullOrEmpty(SelectedAvailableSegment)) return;

            var result = MessageBox.Show($"Are you sure you want to delete '{SelectedAvailableSegment}'?", 
                                       "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            
            if (result == MessageBoxResult.Yes)
            {
                try
                {
                    string path = Path.Combine(SAVE_DIR, SelectedAvailableSegment);
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                        StatusText = $"Deleted '{SelectedAvailableSegment}'.";
                        RefreshLibrary();
                    }
                }
                catch (Exception ex)
                {
                    StatusText = "Error deleting: " + ex.Message;
                }
            }
        }

        private void LoadSegmentIntoEditor()
        {
            if (string.IsNullOrEmpty(SelectedAvailableSegment)) return;

            string path = Path.Combine(SAVE_DIR, SelectedAvailableSegment);
            if (!File.Exists(path))
            {
                StatusText = "File not found.";
                RefreshLibrary();
                return;
            }

            try
            {
                string json = File.ReadAllText(path);
                var loaded = JsonSerializer.Deserialize<PathSegment>(json);
                if (loaded != null)
                {
                    var loadedPoints = loaded.Points ?? new List<PathPoint>();

                    // Legacy path files have no per-point steering field. Normalize them to
                    // WAD (KeyboardTurn) so the editor shows the effective mode of a normal
                    // route; explicit values from newer files are preserved.
                    foreach (var p in loadedPoints)
                    {
                        if (p.SteeringMode == null)
                            p.SteeringMode = MovementSteeringMode.KeyboardTurn;
                    }

                    Points = new ObservableCollection<PathPoint>(loadedPoints);
                    SegmentName = loaded.Name;
                    SegmentPrecision = loaded.Precision;
                    SegmentBotMode = loaded.Mode;
                    SegmentCoordinateMode = loaded.CoordinateMode == WaypointCoordinateMode.Precise
                        ? WaypointCoordinateMode.Precise
                        : WaypointCoordinateMode.Legacy;
                    NewPointCoordinateMode = loaded.NewPointCoordinateMode;
                    LoopRoute = loaded.LoopRoute;
                    DisableAllLoot = loaded.DisableAllLoot;
                    IgnoreAlliancePlayers = loaded.IgnoreAlliancePlayers;
                    IgnoreEmpirePlayers = loaded.IgnoreEmpirePlayers;
                    SegmentZoneRestriction = loaded.ZoneRestriction;
                    if (loadedPoints.Count > 0)
                    {
                        SegmentCameraDistanceLockText = loadedPoints[0].CameraDistanceLock.ToString();
                        SegmentAttackDisengageDistanceText = loadedPoints[0].AttackDisengageDistance.ToString();
                        SegmentSteeringMode = loadedPoints[0].SteeringMode ?? MovementSteeringMode.KeyboardTurn;
                    }
                    else
                    {
                        SegmentCameraDistanceLockText = PathPoint.DefaultCameraDistanceLock.ToString();
                        SegmentAttackDisengageDistanceText = PathPoint.DefaultAttackDisengageDistance.ToString();
                    }
                    StatusText = $"Loaded '{SelectedAvailableSegment}' ({SegmentPrecision}/{SegmentBotMode}) into Path Editor with cam/attack defaults and loop={LoopRoute}.";
                }
            }
            catch (Exception ex)
            {
                StatusText = "Error loading: " + ex.Message;
            }
        }

        private void RunEditorPath()
        {
            if (!_gameAccess.IsAttached())
            {
                StatusText = "Not attached — attach to the game before running a path.";
                return;
            }

            List<Waypoint> list;
            try
            {
                list = CreateSegment().CreateWaypoints();
            }
            catch (InvalidDataException ex)
            {
                StatusText = ex.Message;
                return;
            }
            OnRunPath?.Invoke(list, LoopRoute);
            StatusText = "Running current editor path...";
        }

        // ========================== SAVED SEGMENT LIBRARY LOGIC ==========================

        private void RefreshLibrary()
        {
            try
            {
                AvailableSegments.Clear();
                if (!Directory.Exists(SAVE_DIR)) Directory.CreateDirectory(SAVE_DIR);

                var files = Directory.GetFiles(SAVE_DIR, "*.json");
                foreach (var f in files)
                {
                    AvailableSegments.Add(Path.GetFileName(f));
                }
            }
            catch (Exception ex)
            {
                StatusText = "Library Error: " + ex.Message;
            }
        }

        private static string DescribeSteering(MovementSteeringMode? mode) =>
            mode == MovementSteeringMode.DirectCamera ? "camera-angle" : "WAD";

        private short GetSegmentCameraDistanceLock()
        {
            if (short.TryParse(SegmentCameraDistanceLockText, out short cameraDistanceLock))
            {
                return cameraDistanceLock;
            }

            return PathPoint.DefaultCameraDistanceLock;
        }

        private short GetSegmentAttackDisengageDistance()
        {
            if (short.TryParse(SegmentAttackDisengageDistanceText, out short attackDisengageDistance))
            {
                return attackDisengageDistance;
            }

            return PathPoint.DefaultAttackDisengageDistance;
        }
    }
}
