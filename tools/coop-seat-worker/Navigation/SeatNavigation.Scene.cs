using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    private SceneSensor? _scene;
    private enum Passage { ClearView, Approach, LowEdge, Left, Right, Recheck }

    // One visual observation can restrict speed or break a tie between legal
    // probes. It cannot certify a surface, erase a route or authorize a jump.
    private sealed record SceneReading(WorldPoint Point, double Heading, Passage Action, bool PassageVisible, long Stamp)
    {
        internal bool Current(WorldPoint here, double angle, long now) =>
            now - Stamp is >= 0 and <= 350 && here.DistanceTo(Point) <= 3 &&
            Math.Abs(SeatVision.AngleDifference(angle, Heading)) < 25;

        internal static Passage Decide(SceneObstacle[] obstacles, int feet, int span, bool corridor)
        {
            var nearest = obstacles.Where(x => x.OnPath && x.Coverage >= .14 && x.Confidence >= .55 &&
                x.Support >= 3 && x.Bounds.Bottom >= feet - span * .60)
                .OrderByDescending(x => x.Bounds.Bottom).FirstOrDefault();
            if (nearest == null) return Passage.ClearView;
            var r = nearest.Bounds;
            double scale = Math.Clamp(1 + (r.Bottom - feet) / (double)span, .35, 1);
            // Shape in perspective, not a metric height from a single image.
            double aspect = r.Height / (double)Math.Max(1, r.Width);
            if (corridor && (nearest.Coverage > .60 || r.Height > 180 * scale))
                return Passage.Approach;
            if (aspect < .45 && r.Height < 75 * scale) return Passage.LowEdge;
            if (nearest.Coverage >= .78 || nearest.LeftGap < .30 && nearest.RightGap < .30)
                return Passage.Recheck;
            if (Math.Abs(nearest.LeftGap - nearest.RightGap) < .12) return Passage.Recheck;
            return nearest.LeftGap > nearest.RightGap ? Passage.Left : Passage.Right;
        }
    }

    // Consume the existing world capture. Never queue stale motion, capture
    // additional frames or make movement wait for display, OCR or optical flow.
    private sealed class SceneSensor(GameWindow.NavigationOverlay overlay) : IDisposable
    {
        private readonly Mat buffer = new();
        private readonly SceneGround ground = new();
        private readonly SceneObstacles obstacles = new();
        private readonly SceneEntities entities = new();
        private readonly SceneTracking tracking = new();
        private readonly SceneTargets targets = new();
        private GameHud? actionHud;
        private SceneTargets.Window slots;
        private bool layerChanged;
        private int revision;
        private long detected, actionDetected;
        private bool actionFrame, closed;
        private volatile bool movingMarks;
        private readonly object publish = new();
        private Task processing = Task.CompletedTask;
        private int generation, processed;
        private long last;
        private volatile SceneReading? reading;

        internal SceneReading? Get(WorldPoint here, double angle, long now) =>
            reading is { } r && r.Current(here, angle, now) ? r : null;

        internal void Select(SeatWaypoint[] nodes, int index, WorldPoint? landing)
        {
            if (nodes[index].Type == "teleport") layerChanged = false;
            var next = SceneTargets.Select(nodes, index, layerChanged ? null : landing);
            if (next == slots) return;
            lock (publish)
            {
                slots = next;
                revision++;
                last = 0;
            }
        }

        internal void ChangeLayer()
        {
            layerChanged = true;
            slots = slots with { Arrival = null };
            Reset();
        }

        internal void Reset()
        {
            lock (publish)
            {
                generation++;
                reading = null;
                last = 0;
                overlay.ClearPath();
            }
        }

        internal void SampleAction(Mat frame, long at, WorldPoint? here, double rotation) =>
            Sample(frame, at, here ?? new(double.NaN, double.NaN), null, rotation, null, null, false, true);

        internal void Sample(Mat frame, long at, WorldPoint here, double? bearing, double rotation,
            RouteProjection? plan, WorldPoint? destination, bool reliable, bool action = false)
        {
            lock (publish)
            {
                if (closed || !processing.IsCompleted || action == actionFrame && at - last < (movingMarks ? 45 : 95) ||
                    Environment.TickCount64 - at > 250 || frame.Width != 1920 || frame.Height != 1080 ||
                    frame.Type() != MatType.CV_8UC3) return;
                Queue(frame, at, here, bearing, rotation, plan, destination, reliable, action);
            }
        }

        private void Queue(Mat frame, long at, WorldPoint here, double? bearing, double rotation,
            RouteProjection? plan, WorldPoint? destination, bool reliable, bool action)
        {
            bool transition = actionFrame != action;
            actionFrame = action;
            last = at;
            int version = generation;
            var route = slots;
            int step = revision;
            WorldPoint[] path = plan?.Near(here) ?? (destination is { } end ? [here, end] : []);
            frame.CopyTo(buffer);
            processing = Task.Run(() =>
            {
                try
                {
                    if (action && !(actionHud ??= new GameHud()).Visible(buffer))
                    {
                        // A late menu frame must not clear a newer node.
                        lock (publish)
                            if (!closed && generation == version && revision == step) Reset();
                        return;
                    }
                    if (version != processed)
                    {
                        ground.Reset();
                        obstacles.Reset();
                        entities.Reset();
                        tracking.Reset();
                        targets.Reset();
                        detected = actionDetected = 0;
                        processed = version;
                    }
                    double? sector = SeatCameraSector.Heading(buffer);
                    double heading = sector + rotation ?? bearing ?? double.NaN;
                    var line = action ? [] : ground.Project(buffer, here, path, heading, at);
                    bool detect = transition || at - (action ? actionDetected : detected) >= 95;
                    var hints = targets.Update(route, here, action ? heading : ground.ViewHeading(heading), ground.FeetY,
                        ground.SpanPixels, at, reliable, detect);
                    SceneObstacle[]? found = null;
                    SceneEntity[]? labels = null;
                    SceneReading? measured = null;
                    if (detect)
                    {
                        labels = entities.Observe(buffer, at, hints);
                        if (action) actionDetected = at;
                        else
                        {
                            detected = at;
                            found = obstacles.Observe(buffer, line, at, ground.FeetY, ground.SpanPixels);
                            bool corridor = sector.HasValue && SceneMapPassage.Visible(buffer, sector.Value);
                            if (reliable && double.IsFinite(heading))
                                measured = new(here, heading, SceneReading.Decide(found, ground.FeetY, ground.SpanPixels, corridor), corridor, at);
                        }
                    }
                    var visual = tracking.Update(buffer, found, labels, at);
                    targets.Assign(visual.Entities, sector.HasValue);
                    movingMarks = visual.Obstacles.Length > 0 || visual.Entities.Length > 0 ||
                        targets.Current != null || targets.Next != null;
                    lock (publish)
                    {
                        if (generation != version || revision != step || Environment.TickCount64 - at > 350) return;
                        if (!action && (detect || !reliable)) reading = measured;
                        overlay.Present(line, ground.FeetY, ground.SpanPixels, action ? [] : visual.Obstacles, visual.Entities, at,
                            targets.Next, targets.Current);
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // An optional sensor may fail on machines without OCR support.
                    reading = null;
                    processed = -1;
                }
            });
        }

        public void Dispose()
        {
            lock (publish) closed = true;
            Reset();
            processing.GetAwaiter().GetResult();
            actionHud?.Dispose();
            entities.Dispose();
            tracking.Dispose();
            targets.Dispose();
            obstacles.Dispose();
            ground.Dispose();
            buffer.Dispose();
        }
    }

    private static void VerifyScene()
    {
        SceneMapPassage.Verify();
        SceneGround.Verify();
        SceneObstacles.Verify();
        SceneEntities.Verify();
        SceneTracking.Verify();
        VerifyTargets();
        GameWindow.NavigationOverlay.Verify();
        var side = new SceneObstacle([],new Rect(850,490,170,230),.41,.43,.16,.82){Support=7};
        var low = side with { Bounds = new Rect(820,695,305,35) };
        var full = side with { Coverage=.92, LeftGap=.05, RightGap=.03 };
        var sample = new SceneReading(new(4,5),0,Passage.Left,false,200);
        if (SceneReading.Decide([side],804,488,false)!=Passage.Left ||
            SceneReading.Decide([side with { LeftGap=.16, RightGap=.43 }],804,488,false)!=Passage.Right ||
            SceneReading.Decide([side with { Bounds=new Rect(600,200,170,180) }],804,488,false)!=Passage.ClearView ||
            SceneReading.Decide([low],804,488,false)!=Passage.LowEdge ||
            SceneReading.Decide([full],804,488,false)!=Passage.Recheck ||
            SceneReading.Decide([full],804,488,true)!=Passage.Approach ||
            sample.Current(new(4,5),0,555) || sample.Current(new(4,5),40,300) ||
            sample.Current(new(10,5),0,275) || !sample.Current(new(4,5),-1,290))
            throw new InvalidDataException("近障、通道或视觉时效检查失败");
        Console.WriteLine("Scene: ground, near obstacles, minimap passage, entities and stale frames passed.");
    }
}
