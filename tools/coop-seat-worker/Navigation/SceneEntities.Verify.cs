using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SceneEntities
{
    // Offline only. Exercise the real compressed glyphs, bar detector and
    // hand-off without starting a Windows language service or touching a game.
    internal static void Verify()
    {
        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidDataException("场景实体识别 · " + message);
        }

        Check(Templates.Value.Length == 414 && Monsters.Count == 435 && Items.Count == 510 &&
            Exact("大型 水 史 莱 姆", false, 120, 20, 0, 120) == "大型水史莱姆" &&
            Exact("薄荷", false, 45, 22, 0, 45) == null &&
            Exact("薄荷", true, 90, 22, 45, 90) == null &&
            Exact("调查", true, 46, 22, 0, 46) == null &&
            Exact("丘丘人", false, 110, 20, 0, 110) == null &&
            Exact("Lv.93", false, 70, 20, 0, 70) == null, "图鉴和完整文字校验");

        using var scene = new SceneEntities { unavailable = true };
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(38));
        using var key = GameVision.Load("F_Dialogue.png");
        void Key(int y)
        {
            using var row = new Mat(frame, new Rect(1098, y - key.Height / 2, key.Width, key.Height));
            key.CopyTo(row);
        }
        void Draw(string name, int y, Vec3b color)
        {
            var g = Templates.Value.First(t => t.Name == name);
            for (int j = 0; j < g.Height; j++)
            for (int i = 0; i < g.Width; i++)
                if ((g.Bits[3 * j + i / 64] & (1UL << (i & 63))) != 0)
                    frame.Set(y - g.Height / 2 + j, 1220 + i, color);
        }

        Vec3b white = new(255, 255, 255);
        Draw("调查", 396, white);
        Draw("薄荷", 468, white);
        Draw("薄荷", 540, white);
        Draw("史莱姆清", 612, new(69, 255, 172));
        Draw("帕蒂沙兰", 684, white);
        Check(scene.Observe(frame, 1000).Length == 0 && scene.Observe(frame, 1125).Length == 0, "缺少拾取键");
        Key(540);
        Check(scene.Observe(frame, 1250).Length == 4 && scene.Observe(frame, 1310).Length == 4, "完整拾取字形首帧");
        var rows = scene.Observe(frame, 1375);
        Check(rows.Select(r => r.Name).SequenceEqual(["薄荷", "薄荷", "史莱姆清", "帕蒂沙兰"]) &&
            rows.All(r => r.IsUi && r.Identified && !r.Monster && r.Confidence >= .9 && r.Bounds.Left == 1220) &&
            rows[0].Bounds.Y != rows[1].Bounds.Y, "同名行、彩色掉落和交互排除");
        Key(612);
        Check(scene.Observe(frame, 1500).Length == 0, "双键歧义");
        frame.SetTo(Scalar.All(38));
        Key(540);
        Draw("薄荷", 540, white);
        Cv2.Rectangle(frame, new Rect(1286, 530, 20, 20), Scalar.White, -1);
        Check(scene.Observe(frame, 1625).Length == 0 && scene.Observe(frame, 1750).Length == 0, "不得只认前缀");

        frame.SetTo(Scalar.All(38));
        Key(540);
        Draw("薄荷", 540, white);
        int stroke = 0;
        for (int y = 520; y < 560; y++)
        for (int x = 1220; x < 1280; x++)
            if (frame.At<Vec3b>(y, x).Item0 > 200 && ++stroke % 6 == 0)
                frame.Set(y, x, new Vec3b(38, 38, 38));
        Check(scene.Observe(frame, 1825).Length == 0, "残缺字形不得首帧确认");

        frame.SetTo(Scalar.All(38));
        var red = new Scalar(90, 92, 240);
        foreach (Rect bad in new Rect[] { new(607, 200, 24, 4), new(700, 250, 150, 44), new(200, 160, 80, 6),
            new(545, 90, 830, 8), new(1670, 350, 110, 7), new(580, 560, 180, 1), new(790, 980, 160, 6) })
            Cv2.Rectangle(frame, bad, red, -1);
        Check(scene.Observe(frame, 1875).Length == 0 && scene.Observe(frame, 2000).Length == 0,
            "远处碎片、大片红色、HUD 和角色血条");
        frame.SetTo(Scalar.All(38));
        Cv2.Rectangle(frame, new Rect(740, 397, 120, 6), red, -1);
        for (int i = 0; i < 4; i++) Cv2.Rectangle(frame, new Rect(760 + i * 20, 354, 18, 18), Scalar.White, 2);
        Check(scene.Observe(frame, 2125).Length == 0 && scene.previous is [{ Label: not null }], "头标定位");
        void Complete(long time)
        {
            scene.submitted = time;
            scene.pending = Task.FromResult<(Track, string?)[]>([(scene.previous[0].History, "水史莱姆")]);
        }
        Complete(2125);
        Check(scene.Observe(frame, 2250) is [{ Monster: true, Identified: false, IsUi: false }],
            "不能凭单帧命名");
        Complete(2250);
        Check(scene.Observe(frame, 2375) is [{ Name: "水史莱姆", Identified: true, IsUi: false }],
            "两次整行读取");
        Complete(2375);
        scene.Reset();
        Check(scene.Observe(frame, 2500).Length == 0 && scene.Observe(frame, 2625) is [{ Identified: false }],
            "跨场景的迟到结果");
        Complete(2625);
        frame.SetTo(Scalar.Black);
        Check(scene.Observe(frame, 2750).Length == 0, "离开画面立即清空");

        // Relocate the same lattice to a different position. A feature
        // without its own bar, or its uniform mean colour, is insufficient.
        var pattern = Patterns.First(t => t.Name == "水史莱姆");
        const int x0 = 612, y0 = 464;
        int side = 4 * (2 * pattern.Radius + 1);
        var box = new Rect(x0, y0, side, side);
        void PaintPattern()
        {
            for (int i = 0; i < 81; i++)
            {
                int u = pattern.Radius + (int)Math.Round((i % 9 - 4) * pattern.Radius / 4d);
                int v = pattern.Radius + (int)Math.Round((i / 9 - 4) * pattern.Radius / 4d);
                var f = pattern.Features;
                Cv2.Rectangle(frame, new Rect(x0 + 4 * u, y0 + 4 * v, 4, 4),
                    new Scalar(f[i * 3], f[i * 3 + 1], f[i * 3 + 2]), -1);
            }
        }
        PaintPattern();
        Check(scene.Observe(frame, 2875).Length == 0 && scene.Observe(frame, 3000).Length == 0, "外观缺少血条");
        Cv2.Rectangle(frame, new Rect(614, 404, 80, 6), red, -1);
        Check(scene.Observe(frame, 3125).Length == 0 &&
            scene.Observe(frame, 3250) is [{ Monster: true, Name: "疑似水史莱姆", Identified: false } hit] &&
            hit.Bounds == box, "实物形状随画面移动");
        Cv2.Rectangle(frame, box, new Scalar(210, 188, 74), -1);
        Check(scene.Observe(frame, 3375).Length == 0 && scene.Observe(frame, 3500) is [{ Name: "未知怪物" }],
            "单色区域不得继承种类");

        VerifyCrystals(scene, frame);
        VerifyFlowers(scene, frame);
    }

    private static void VerifyFlowers(SceneEntities scene, Mat frame)
    {
        scene.Reset();
        frame.SetTo(new Scalar(49, 129, 66));
        SceneHint[] hints = [new("甜甜花", 550, 7, false)];
        void Head(int x, int y, bool shaded)
        {
            for (int j = -9; j <= 9; j++)
            for (int i = -9; i <= 9; i++)
            {
                if (i * i + j * j > 81) continue;
                int v = shaded ? 202 - j * 3 : 202;
                Cv2.Rectangle(frame, new Rect(x + 2 * i, y + 2 * j, 2, 2),
                    new Scalar(v * .4, v * .8, v), -1);
            }
        }
        Head(534, 480, true);
        Head(564, 526, false);
        if (scene.Observe(frame, 5000, hints).Length != 0)
            throw new InvalidDataException("单枚花头和单色色块不能确认为甜甜花。");
        Head(564, 526, true);
        if (scene.Observe(frame, 5125, [new("甜甜花", 1330, 8, false)]).Length != 0 ||
            scene.Observe(frame, 5250, hints) is not [{ Name: "甜甜花", Identified: true, IsUi: false }])
            throw new InvalidDataException("双花头、叶茎和同方向预告需要同时满足。");
    }

    private static void VerifyCrystals(SceneEntities scene, Mat frame)
    {
        // A quantized silhouette of the slanted prism, rendered away from
        // the observation site. W = highlight, Y = warm facet, P = lilac.
        string[] shape =
        [
            ".........................WWW",
            "......................WWWWWW",
            "...................WYWWWWWWW",
            ".................WYYYWWWWWWW",
            "................WYYYWWWWWWW.",
            "...............WYYWWWYWWWW..",
            "..............WWWWWWYYWWW...",
            "..............WWWYYYYYWWW...",
            ".............YYWYYYYYYYW....",
            ".........WW..YYYYYYYYYYW....",
            ".........YYPWYYYYYYYYYYW....",
            ".........YWYWYYYYYYYYYY.....",
            ".........WPWYYYYYYYYYYY.....",
            ".........PPPWYYWYYYYYYY.W...",
            ".........PPPPWWYPYYYYYY.....",
            ".....WPPPPPPPPWWPPYYYYY.....",
            "..WYYPPPP.WPPPPPPPYYYYW.....",
            "WWYYYPPPP...WWPPPPPPPPP.....",
            "WWYYPPPPW.....WPPPPPPPP.....",
            "...PPPPPPPPW...PPPPPPPP.....",
            ".....WWWWPPW...WPPPPPPP.....",
            ".......WWYWPP....PPPPPP..WW.",
            "........WYYWP.........PYYY..",
            ".........YWY.........PPPYW..",
            "..........W..........WPPY...",
            ".....................WPP...."
        ];
        void Place(int left, int top, bool reverse = false)
        {
            for (int y = 0; y < shape.Length; y++)
            for (int x = 0; x < shape[y].Length; x++)
            {
                var c = shape[y][x];
                if (c == '.') continue;
                var color = c == 'W' ? Scalar.All(215) :
                    (c == 'Y') != reverse ? new Scalar(181, 202, 226) : new Scalar(218, 163, 209);
                Cv2.Rectangle(frame, new Rect(left + x * 2, top + y * 2, 2, 2), color, -1);
            }
        }
        scene.Reset();
        frame.SetTo(new Scalar(79, 50, 30));
        Place(504, 540);
        Place(564, 542);
        Place(628, 550);
        Place(788, 430, true);
        var hints = new[] { new SceneHint(CrystalName, 595, 16, false) };
        SceneHint[] wrong = [new("水晶块", 595, 16, false), new(CrystalName, 595, 90, false),
            new(CrystalName, 1410, 10, false), new(CrystalName, 595, 16, true)];
        if (scene.Observe(frame, 3750).Length != 3)
            throw new InvalidDataException("轮廓、分面与岩座完整时首帧应能直接确认。");
        scene.Reset();
        frame.ConvertTo(frame, MatType.CV_8UC3, .8);
        if (scene.Observe(frame, 4000, wrong).Length != 0 || scene.Observe(frame, 4060).Length != 0 ||
            scene.Observe(frame, 4125) is not { Length: 3 } group ||
            group.Any(e => e.Name != CrystalName || e.IsUi || e.Monster || !e.Identified))
            throw new InvalidDataException("晶矿需分开确认，排除错误先验、反向色带和缓存帧。");
        scene.Reset();
        if (scene.Observe(frame, 4250, hints).Length != 3)
            throw new InvalidDataException("同方向、同类别近处先验与独立外观特征同时满足，可首帧显示。");
        frame.SetTo(new Scalar(79, 50, 30));
        Cv2.Circle(frame, new Point(590, 550), 24, new Scalar(210, 163, 210), -1);
        Cv2.Circle(frame, new Point(590, 541), 15, new Scalar(182, 212, 232), -1);
        Cv2.Circle(frame, new Point(710, 490), 15, Scalar.White, -1);
        if (scene.Observe(frame, 4375, hints).Length != 0 || scene.Observe(frame, 4500, hints).Length != 0)
            throw new InvalidDataException("点位、圆形跟宠或高光不能单独生成矿物标签。");
    }
}
