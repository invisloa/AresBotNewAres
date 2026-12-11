using System.IO;
using System.Reflection;
using System.Text.Json;
using DriverScanTester.Models;
using DriverScanTester.Services;
using DriverScanTester.ViewModels;
using Xunit;

namespace DriverScanTester.Tests
{
    public sealed class WaypointCoordinateModeTests
    {
        private const ulong PlayerPointer = 0x489BC8;
        private const ulong PlayerBase = 0x100000;
        private const float PreciseX = 100.85f;
        private const float PreciseY = 100.45f;
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

        [Fact]
        public void LegacyJsonKeepsLegacyPositionSource()
        {
            var path = JsonSerializer.Deserialize<PathSegment>("""{"Points":[{"X":100,"Y":101}]}""");
            var point = Assert.Single(path!.CreateWaypoints());
            Assert.Equal(WaypointCoordinateMode.Legacy, point.CoordinateMode);
            Assert.Equal((100f, 101f), (point.X, point.Y));
        }

        [Fact]
        public void SinglePairPreciseRoutesKeepTheRecordedTargetWhenOpened()
        {
            var path = JsonSerializer.Deserialize<PathSegment>(
                """{"CoordinateMode":2,"Points":[{"X":513.48474,"Y":576.5444}]}""");
            var point = Assert.Single(path!.Points);
            Assert.Equal((513.48474f, 576.5444f), (point.X, point.Y));
            var route = Assert.Single(path.CreateWaypoints());
            Assert.Equal((513.48474f, 576.5444f), (route.X, route.Y));
        }

        [Fact]
        public void FilesWithTwoCoordinatePairsKeepOnlyThePairUsedByEachWaypoint()
        {
            var path = JsonSerializer.Deserialize<PathSegment>(
                """
                {"SeparateCoordinatePairs":true,"Points":[
                    {"X":10,"Y":572,"PreciseX":10.75,"PreciseY":572.25},
                    {"CoordinateMode":2,"X":10,"Y":572,"PreciseX":10.5,"PreciseY":572.25},
                    {"CoordinateMode":2,"X":null,"Y":null,"PreciseX":513.48474,"PreciseY":576.5444}
                ]}
                """);
            Assert.Collection(path!.CreateWaypoints(),
                legacy => Assert.Equal((10f, 572f), (legacy.X, legacy.Y)),
                precise => Assert.Equal((10.5f, 572.25f), (precise.X, precise.Y)),
                preciseOnly => Assert.Equal((513.48474f, 576.5444f), (preciseOnly.X, preciseOnly.Y)));

            var json = JsonSerializer.Serialize(path);
            Assert.DoesNotContain("PreciseX", json);
            Assert.DoesNotContain("PreciseY", json);
            Assert.DoesNotContain("SeparateCoordinatePairs", json);
            using var saved = JsonDocument.Parse(json);
            var points = saved.RootElement.GetProperty("Points");
            Assert.Equal("10.0", points[0].GetProperty("X").GetRawText());
            Assert.Equal("10.5", points[1].GetProperty("X").GetRawText());
            Assert.Equal(path.Points[2].X, JsonSerializer.Deserialize<PathSegment>(json)!.Points[2].X);
        }

        [Fact]
        public void PathEditorCapturesAndPersistsTheRouteDefaultAndIndividualOverride()
        {
            string fileName = $"Coordinates_{Guid.NewGuid():N}.json";
            string filePath = Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "SavedPaths", fileName));
            var game = new SampleMemory().CreateEditorAccess();
            var editor = new PathEditorViewModel(game);
            Assert.Equal(WaypointCoordinateMode.Precise, editor.SegmentCoordinateMode);
            editor.SegmentCoordinateMode = WaypointCoordinateMode.Legacy;
            editor.NewPathCommand.Execute(null);
            Assert.Equal(WaypointCoordinateMode.Precise, editor.SegmentCoordinateMode);
            editor.SegmentName = fileName;
            editor.CapturePositionCommand.Execute(null);
            var inherited = Assert.Single(editor.Points);
            Assert.Equal((PreciseX, PreciseY), (inherited.X, inherited.Y));

            var legacy = new PathPoint { CoordinateMode = WaypointCoordinateMode.Legacy };
            editor.Points.Add(legacy);
            editor.SelectedPoint = legacy;
            editor.CaptureSelectedPositionCommand.Execute(null);
            Assert.Equal((100f, 100f), (legacy.X, legacy.Y));

            try
            {
                editor.SaveSegmentCommand.Execute(null);
                var waypoints = new SavedPathLoader(_ => { }).LoadSegment(fileName);
                Assert.NotNull(waypoints);
                Assert.Equal(WaypointCoordinateMode.Precise, waypoints[0].CoordinateMode);
                Assert.Equal((PreciseX, PreciseY), (waypoints[0].X, waypoints[0].Y));
                Assert.Equal(WaypointCoordinateMode.Legacy, waypoints[1].CoordinateMode);

                var reopened = new PathEditorViewModel(game) { SelectedAvailableSegment = fileName };
                reopened.LoadSegmentCommand.Execute(null);
                Assert.Equal(WaypointCoordinateMode.Precise, reopened.SegmentCoordinateMode);
                Assert.Equal(WaypointCoordinateMode.UsePathDefault, reopened.Points[0].CoordinateMode);
                Assert.Equal((PreciseX, PreciseY),
                    (reopened.Points[0].X, reopened.Points[0].Y));
                Assert.Equal(WaypointCoordinateMode.Legacy, reopened.Points[1].CoordinateMode);
            }
            finally
            {
                File.Delete(filePath);
            }
        }

        [Fact]
        public void NewPointSourceCapturesPrecisePointsInAnExistingLegacyPath()
        {
            string pathName = $"LegacyCapture_{Guid.NewGuid():N}.json";
            string filePath = Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "SavedPaths", pathName));
            var game = new SampleMemory().CreateEditorAccess();
            var editor = new PathEditorViewModel(game) { SelectedAvailableSegment = pathName };
            File.WriteAllText(filePath, """{"Points":[{"X":100,"Y":101}]}""");
            try
            {
                editor.LoadSegmentCommand.Execute(null);
                Assert.Equal(WaypointCoordinateMode.Legacy, editor.SegmentCoordinateMode);
                Assert.Equal(WaypointCoordinateMode.UsePathDefault, editor.NewPointCoordinateMode);

                editor.SegmentName = pathName;
                editor.NewPointCoordinateMode = WaypointCoordinateMode.Precise;
                editor.CapturePositionCommand.Execute(null);
                Assert.Equal((100f, 101f, WaypointCoordinateMode.UsePathDefault),
                    (editor.Points[0].X, editor.Points[0].Y, editor.Points[0].CoordinateMode));
                Assert.Equal((PreciseX, PreciseY, WaypointCoordinateMode.Precise),
                    (editor.Points[1].X, editor.Points[1].Y, editor.Points[1].CoordinateMode));

                editor.SaveSegmentCommand.Execute(null);
                var reopened = new PathEditorViewModel(game) { SelectedAvailableSegment = pathName };
                reopened.LoadSegmentCommand.Execute(null);
                Assert.Equal(WaypointCoordinateMode.Legacy, reopened.SegmentCoordinateMode);
                Assert.Equal(WaypointCoordinateMode.Precise, reopened.NewPointCoordinateMode);
                Assert.Equal(WaypointCoordinateMode.Precise, reopened.Points[1].CoordinateMode);
            }
            finally
            {
                File.Delete(filePath);
            }
        }

        [Fact]
        public async Task AdvancementChecksEachWaypointUsingItsOwnPositionSource()
        {
            var memory = new SampleMemory();
            var movement = new MovementSystem(memory.CreateService(), _ => { }, 120, 100,
                customPath:
                [
                    Point(99, WaypointCoordinateMode.Legacy),
                    Point(102, WaypointCoordinateMode.Precise),
                    Point(120, WaypointCoordinateMode.Legacy)
                ]);
            SamplePosition(movement);

            Assert.True(await AdvanceAsync(movement));
            Assert.Equal(120f, GetNextWaypoint(movement).X);
        }

        [Fact]
        public async Task PreciseWaypointDoesNotAdvanceOnAnIncoherentPosition()
        {
            var memory = new SampleMemory { ChangesMapDuringPreciseRead = true };
            var movement = new MovementSystem(memory.CreateService(), _ => { }, 100, 100,
                customPath: [Point(100, WaypointCoordinateMode.Precise)]);
            SamplePosition(movement);

            Assert.False(await AdvanceAsync(movement));
            Assert.Equal(100f, GetNextWaypoint(movement).X);
        }

        private static Waypoint Point(float x, WaypointCoordinateMode mode)
            => new(x, 100, MovementPrecision.Exact, BotMode.OnlyMove, coordinateMode: mode);

        private static void SamplePosition(MovementSystem movement)
            => typeof(MovementSystem).GetMethod("ReadMovementPosition", PrivateInstance)!
                .Invoke(movement, null);

        private static Task<bool> AdvanceAsync(MovementSystem movement)
            => (Task<bool>)typeof(MovementSystem).GetMethod("AdvanceReachedWaypoints", PrivateInstance)!
                .Invoke(movement, [100f, 100f, CancellationToken.None])!;

        private static Waypoint GetNextWaypoint(MovementSystem movement)
            => ((Queue<Waypoint>)typeof(MovementSystem).GetField("_waypoints", PrivateInstance)!
                .GetValue(movement)!).Peek();

        private sealed class SampleMemory
        {
            private int _map = 17;
            internal bool ChangesMapDuringPreciseRead { get; set; }

            internal bool Read(uint pid, ulong address, byte[] buffer, out uint bytesRead)
            {
                byte[]? value = address switch
                {
                    PlayerPointer => BitConverter.GetBytes((uint)PlayerBase),
                    PlayerBase + 0x5F8 => BitConverter.GetBytes(_map),
                    PlayerBase + 0x144 or PlayerBase + 0xEE8 => BitConverter.GetBytes((short)100),
                    _ => null
                };
                if (address == PlayerBase + 0x134 && buffer.Length == 12)
                {
                    value = new byte[12];
                    BitConverter.GetBytes(PreciseX).CopyTo(value, 0);
                    BitConverter.GetBytes(PreciseY).CopyTo(value, 8);
                    if (ChangesMapDuringPreciseRead)
                        _map = 67;
                }

                bytesRead = 0;
                if (value == null || value.Length != buffer.Length)
                    return false;
                value.CopyTo(buffer, 0);
                bytesRead = (uint)value.Length;
                return true;
            }

            internal GameMemoryService CreateService()
                => new(1, Read, (uint pid, ulong address, byte[] buffer, out uint count) =>
                {
                    count = 0;
                    return false;
                }, 0, 4, _ => { });

            internal BotGameAccess CreateEditorAccess()
                => new(() => true, () => 1, () => 4, () => 0x400000,
                    (pid, address, buffer, size) => Read(pid,
                        address == 0x400000 + PlayerPointer ? PlayerPointer : address, buffer, out _));
        }
    }
}
