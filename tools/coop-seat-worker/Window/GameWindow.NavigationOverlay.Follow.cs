using CameraLeg = SoulLink.CoopSeat.RouteSurfaceReview.Leg;
using System.Text.Json;
using OpenCvSharp;
using V3 = System.Numerics.Vector3;

namespace SoulLink.CoopSeat;

internal sealed partial class GameWindow
{
    internal sealed partial class NavigationOverlay
    {
        internal sealed record Fixture(V3 Base, int Site, bool Surveyed);

        // Input is a frozen review export, never a source of motion or altitude fixes.
        // The overview and the camera share the same triangles, node order and handedness.
        internal static Dictionary<int, Backdrop> ReadPreview(JsonElement route, string source)
        {
            if (route.GetProperty("source").GetString() != source || source.Length != 64)
                throw new InvalidDataException("三维图与路线来源不一致。");
            Dictionary<int, Backdrop> result = [];
            var reference = route.TryGetProperty("fixtureReference", out var model)
                ? model.GetProperty("faces").GetBytesFromBase64() : [];
            if (reference.Length % 36 != 0 || reference.Length > 12 * 12288)
                throw new InvalidDataException("灯具模型数据无效。");
            var lamp = new V3[reference.Length/12];
            System.Runtime.InteropServices.MemoryMarshal.Cast<byte,V3>(reference).CopyTo(lamp);
            if (lamp.Any(v => !(v.LengthSquared() <= 25))) throw new InvalidDataException("灯具顶点不合法。");
            foreach (var part in route.GetProperty("sections").EnumerateArray())
            {
                int id = part.GetProperty("teleport").GetInt32();
                var legs = part.GetProperty("legs").EnumerateArray().Select(l =>
                    new CameraLeg(l.GetProperty("node").GetInt32(), l.GetProperty("points").EnumerateArray()
                        .Select(p => new V3(p[0].GetSingle(), p[1].GetSingle(), p[2].GetSingle())).ToArray(),
                        l.GetProperty("motion").GetString()!)).ToArray();
                if (legs.Length == 0) continue;
                var guide = legs.Select(l => l.Points.Select(p => new WorldPoint(p.X, p.Y)).ToArray()).ToArray();
                var path = guide.SelectMany(line => line).ToArray();
                const int ppm = 8;
                double west = path.Max(p => p.X) + 32, north = path.Max(p => p.Y) + 23;
                int w = checked((int)Math.Ceiling((west - path.Min(p => p.X) + 32) * ppm));
                int h = checked((int)Math.Ceiling((north - path.Min(p => p.Y) + 23) * ppm));
                if (w <= 0 || h <= 0 || (long)w * h > 16_000_000)
                    throw new InvalidDataException("三维预览范围过大。");
                using var map = new Mat(h, w, MatType.CV_8UC4, new Scalar(57, 42, 28, 255));
                var bytes = part.GetProperty("mesh").GetBytesFromBase64();
                if (bytes.Length == 0 || bytes.Length % 40 != 0) throw new InvalidDataException("无效的外表面。");
                var xyz = new float[bytes.Length / 4];
                Buffer.BlockCopy(bytes, 0, xyz, 0, bytes.Length);
                // Preserve real scene transforms for objects that have a visual mesh
                // but no matching collider. A separate tag keeps these display-only.
                if (part.TryGetProperty("originalFixtures", out var originals))
                {
                    var buffers = originals.EnumerateArray().Select(f => f.GetProperty("faces").GetBytesFromBase64()).ToArray();
                    if (buffers.Any(b => b.Length == 0 || b.Length % 36 != 0) ||
                        buffers.Sum(b => (long)b.Length) > 16 * 1024 * 1024)
                        throw new InvalidDataException("原图摆位模型数据无效。");
                    int offset = xyz.Length;
                    Array.Resize(ref xyz, checked(offset + buffers.Sum(b => b.Length / 36) * 10));
                    foreach (var buffer in buffers)
                    for (int face = 0; face < buffer.Length; face += 36)
                    {
                        Buffer.BlockCopy(buffer, face, xyz, offset * 4, 36);
                        xyz[offset + 9] = -1;
                        offset += 10;
                    }
                }
                if (xyz.Any(v => !float.IsFinite(v))) throw new InvalidDataException("外表面坐标无效。");
                Point Pixel(int i) => new((west - xyz[i]) * ppm, (north - xyz[i + 1]) * ppm);
                var triangle = new Point[3];
                foreach (var i in Enumerable.Range(0, xyz.Length / 10).Select(k => k * 10)
                    .OrderBy(i => xyz[i + 2] + xyz[i + 5] + xyz[i + 8]))
                {
                    double shade = Math.Clamp(85 + xyz[i + 9] * 40 +
                        (xyz[i + 2] + xyz[i + 5] + xyz[i + 8]) % 27, 50, 159);
                    triangle[0] = Pixel(i); triangle[1] = Pixel(i + 3); triangle[2] = Pixel(i + 6);
                    Cv2.FillConvexPoly(map, triangle, xyz[i + 9] < 0 ? new Scalar(44, 139, 202, 255) : xyz[i + 9] > .66
                        ? new(shade, shade, shade * .58, 255) : new(shade * 1.05, shade * .85, shade * .66, 255));
                }
                Cv2.ImEncode(".png", map, out var png);
                var lights = part.TryGetProperty("fixtures", out var items) ? items.EnumerateArray().Select(item =>
                    new Fixture(new(item[0].GetSingle(), item[1].GetSingle(), item[2].GetSingle()),
                        item[3].GetInt32(), item[4].GetBoolean())).ToArray() : [];
                if (lights.Length > 512 || lights.Any(f => !float.IsFinite(f.Base.LengthSquared()) ||
                    lamp.Length == 0 || f.Site < 0)) throw new InvalidDataException("灯具数据无效。");
                result.Add(id, new(png, west, north, ppm, guide, new FollowView(xyz, legs, lights, lamp), new RouteSurfaceReview(xyz, legs)));
            }
            return result;
        }

        internal sealed class FollowView
        {
            private readonly record struct Face(V3 A, V3 B, V3 C, int Color);
            private readonly Dictionary<(int, int), List<Face>> tiles = [];
            private readonly CameraLeg[] legs;
            private static int Bin(float v) => (int)Math.Floor(v / 16);

            internal Fixture[] Lights { get; }
            private readonly V3[] lampVertices;
            internal FollowView(float[] mesh, CameraLeg[] path, Fixture[] lights, V3[] lamp)
            {
                lampVertices = lamp;
                Lights = lights;
                legs = path;
                V3 Vertex(int i) => new(mesh[i], mesh[i + 1], mesh[i + 2]);
                for (int i = 0; i < mesh.Length; i += 10)
                {
                    var a = Vertex(i); var b = Vertex(i + 3); var c = Vertex(i + 6);
                    var lo = V3.Min(a, V3.Min(b, c)); var hi = V3.Max(a, V3.Max(b, c));
                    var n = V3.Cross(b - a, c - a);
                    if (n.LengthSquared() < 1e-10) continue;
                    int light = (int)(Math.Abs(V3.Dot(V3.Normalize(n), new(.32f, .42f, .84f))) * 66);
                    int color = (mesh[i + 9] < 0 ? 0x986323 : mesh[i + 9] > .66 ? 0x336c69 : 0x374459) + 0x010101 * light;
                    if (hi.X - lo.X > 1024 || hi.Y - lo.Y > 1024)
                        throw new InvalidDataException("无效的三维面范围。");
                    for (int x = Bin(lo.X); x <= Bin(hi.X); x++)
                    for (int y = Bin(lo.Y); y <= Bin(hi.Y); y++)
                    {
                        if (!tiles.TryGetValue((x, y), out var batch)) tiles[(x, y)] = batch = [];
                        batch.Add(new(a, b, c, color));
                    }
                }
            }

            // A presentation-only camera reference on this node's authored geometry.
            // Never move a player marker to this point or report it as a match.
            internal bool Camera(int node, WorldPoint here, out V3 eyeTarget, out double yaw, out double gap)
            {
                eyeTarget = default; yaw = 0; gap = double.PositiveInfinity;
                // A teleport or a stationary command has no tangent. Keep
                // the preceding view from the same teleport section instead
                // of clearing the entire panel on a zero-length instruction.
                var active = legs.Where(l => l.Node == node);
                if (!active.Any(HasTravel))
                {
                    int index = Array.FindLastIndex(legs, l => l.Node < node && HasTravel(l));
                    if (index < 0) index = Array.FindIndex(legs, HasTravel);
                    if (index < 0) return false;
                    active = [legs[index]];
                }
                static bool HasTravel(CameraLeg l) => l.Points.Length > 1 &&
                    l.Points.Any(p => Math.Abs(p.X-l.Points[0].X) + Math.Abs(p.Y-l.Points[0].Y) > .001f);
                foreach (var leg in active)
                {
                    for (int i = 1; i < leg.Points.Length; i++)
                    {
                        var a = leg.Points[i - 1]; var d = leg.Points[i] - a;
                        double q = d.X * d.X + d.Y * d.Y;
                        if (q < 1e-7) continue;
                        float u = (float)Math.Clamp(((here.X - a.X) * d.X + (here.Y - a.Y) * d.Y) / q, 0, 1);
                        var p = a + u * d;
                        double error = here.DistanceTo(new(p.X, p.Y));
                        if (error >= gap) continue;
                        eyeTarget = p; gap = error; yaw = Math.Atan2(-d.Y, -d.X);
                    }
                }
                return double.IsFinite(gap);
            }

            private const int W = 400, H = 150;
            private readonly float[] depth = new float[W * H];
            internal unsafe void Render(Mat image, V3 target, double yaw)
            {
                Array.Clear(depth);
                image.SetTo(new Scalar(65, 47, 30, 255));
                var (sn, cs) = MathF.SinCos((float)yaw);
                V3 CameraSpace(V3 v)
                {
                    var d = target - v;
                    float forward = cs * d.X + sn * d.Y + 5.4f, up = -d.Z - 3.15f;
                    return new(cs * d.Y - sn * d.X, -.36f * forward - .933f * up, .933f * forward - .36f * up);
                }
                static V3 Project(V3 v) => new(200 + 180 * v.X / v.Z, 75 + 180 * v.Y / v.Z, 1 / v.Z);
                static V3 Cut(V3 a, V3 b) => V3.Lerp(a, b, (.25f - a.Z) / (b.Z - a.Z));
                void Draw(V3 a, V3 b, V3 c, int color)
                {
                    a = Project(a); b = Project(b); c = Project(c);
                    int x0 = Math.Max(0, (int)MathF.Min(a.X, MathF.Min(b.X, c.X)));
                    int x1 = Math.Min(W - 1, (int)MathF.Max(a.X, MathF.Max(b.X, c.X)));
                    int y0 = Math.Max(0, (int)MathF.Min(a.Y, MathF.Min(b.Y, c.Y)));
                    int y1 = Math.Min(H - 1, (int)MathF.Max(a.Y, MathF.Max(b.Y, c.Y)));
                    b -= a; c -= a;
                    float det = b.X * c.Y - b.Y * c.X;
                    if (Math.Abs(det) < .001f || x0 > x1 || y0 > y1) return;
                    for (int y = y0; y <= y1; y++)
                    {
                        uint* pixels = (uint*)image.Ptr(y);
                        for (int x = x0; x <= x1; x++)
                        {
                            float dx = x - a.X, dy = y - a.Y;
                            float u = (dx * c.Y - dy * c.X) / det, v = (dy * b.X - dx * b.Y) / det;
                            if (u < 0 || v < 0 || u + v > 1) continue;
                            float z = a.Z + u * b.Z + v * c.Z;
                            if (z <= depth[y * W + x]) continue;
                            depth[y * W + x] = z;
                            pixels[x] = 0xff000000u | (uint)color;
                        }
                    }
                }
                void Clip(V3 a, V3 b, V3 c, int color)
                {
                    if (a.Z < .25f && b.Z < .25f && c.Z < .25f) return;
                    if (a.Z < .25f) (a, b, c) = b.Z >= .25f ? (b, c, a) : (c, a, b);
                    if (b.Z < .25f && c.Z < .25f) Draw(a, Cut(a, b), Cut(a, c), color);
                    else if (b.Z < .25f || c.Z < .25f)
                    {
                        if (b.Z < .25f) (b, c) = (c, b);
                        var e = Cut(b, c);
                        Draw(a, b, e, color);
                        Draw(a, e, Cut(a, c), color);
                    }
                    else Draw(a, b, c, color);
                }
                for (int x = Bin(target.X - 26); x <= Bin(target.X + 26); x++)
                for (int y = Bin(target.Y - 26); y <= Bin(target.Y + 26); y++)
                    if (tiles.TryGetValue((x, y), out var faces))
                        foreach (var face in faces)
                            Clip(CameraSpace(face.A), CameraSpace(face.B), CameraSpace(face.C), face.Color);
                // This model is read from the atlas and is for identification
                // only. Authoritative collision faces are already in the terrain.
                foreach (var f in Lights)
                {
                    if (V3.DistanceSquared(target, f.Base) > 26*26) continue;
                    for (int j = 0; j < lampVertices.Length; j += 3)
                    {
                        var a = lampVertices[j]; var b = lampVertices[j+1]; var c = lampVertices[j+2];
                        var normal = V3.Cross(b-a,c-a);
                        if (normal.LengthSquared() < 1e-12) continue;
                        int light = (int)(Math.Abs(V3.Normalize(normal).Z)*75);
                        Clip(CameraSpace(f.Base+a), CameraSpace(f.Base+b), CameraSpace(f.Base+c),
                            (f.Surveyed ? 0xb44223 : 0xa57a24) + 0x010101*light);
                    }
                }
                foreach (var leg in legs)
                for (int i = 1; i < leg.Points.Length; i++)
                {
                    var a = CameraSpace(leg.Points[i - 1]); var b = CameraSpace(leg.Points[i]);
                    if (a.Z < .25f || b.Z < .25f) continue;
                    a = Project(a); b = Project(b);
                    int count = (int)Math.Clamp(V3.Distance(a, b), 1, 500);
                    for (int j = 0; j <= count; j++)
                    {
                        var p = V3.Lerp(a, b, j / (float)count);
                        int x = (int)p.X, y = (int)p.Y;
                        if ((uint)x >= W || (uint)y >= H || depth[y * W + x] > p.Z * 1.025f) continue;
                        Cv2.Circle(image, new(x, y), 1, new(198, 245, 59, 255), -1);
                    }
                }
            }
        }

        private sealed partial class Canvas
        {
            private static readonly Rect FollowPanel = new(24, 438, 400, 182);
            private void DrawFollow(Mat pixels, Tracker tracker, FollowView view)
            {
                var p = Local(FollowPanel.TopLeft);
                using var panel = new Mat(pixels, new Rect(p, new Size(Scale(400), Scale(182))));
                panel.SetTo(Ink);
                string label = "跟随试算   ·   等待水平定位";
                var here = tracker.Here ?? tracker.Goal;
                if (view.Camera(tracker.Node, here, out var target, out var yaw, out var gap))
                {
                    label = $"跟随试算   ·   #{tracker.Node}   ·   平面偏差 {gap:F2} 米" + (tracker.Live ? "" : "   ·   上次");
                    if (tracker.Here == null) label = "落点预览  ·  等待实测";
                    if (tracker.Here != null)
                    {
                        var light = view.Lights.Where(l => Math.Abs(l.Base.Z-target.Z) < 3)
                            .MinBy(l => here.DistanceTo(new(l.Base.X,l.Base.Y)));
                        if (light != null && here.DistanceTo(new(light.Base.X, light.Base.Y)) is var d && d < 8)
                            label = $"跟随试算  #{tracker.Node}   灯具{(light.Surveyed ? "测位·参考模型" : "估位·参考模型")}  {d:F1} 米" +
                                (tracker.Live ? "" : " · 上次");
                    }
                    using var buffer = new Mat(150, 400, MatType.CV_8UC4);
                    view.Render(buffer, target, yaw);
                    using var crop = new Mat(panel, new Rect(0, Scale(32), panel.Width, panel.Height - Scale(32)));
                    Cv2.Resize(buffer, crop, crop.Size());
                }
                nint old = SelectObject(_dc, Font(Stroke(16)));
                try
                {
                    var r = new NativeRect { Left = p.X + Scale(11), Right = p.X + Scale(396),
                        Top = p.Y + Scale(1), Bottom = p.Y + Scale(31) };
                    SetTextColor(_dc, 0x8affdf);
                    DrawTextW(_dc, label, -1, ref r, 0x8824);
                }
                finally { if (old != 0) SelectObject(_dc, old); GdiFlush(); }
                unsafe
                {
                    for (int y = 0; y < Scale(32); y++)
                        foreach (ref var v in new Span<Vec4b>((void*)panel.Ptr(y), panel.Width)) v.Item3 = 255;
                }
            }
        }
    }
}
