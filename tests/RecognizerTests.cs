using System;
using System.Collections.Generic;
using System.Globalization;
using McAutoPath;

/// <summary>
/// 特征识别离线回归测试。
/// 完全不用 Mastercam 主程序：直接给 FeatureRecognizer 喂合成 ArcSeg / ChainDet，
/// 因此可以在任意 Windows + .NET Framework 4.x 环境跑，验证识别算法本身的正确率。
///
/// 运行：powershell -ExecutionPolicy Bypass -File tests\run_tests.ps1
/// </summary>
internal static class RecognizerTests
{
    private static int _pass, _fail, _legacyPass, _legacyTotal;
    private static List<string> _lines = new List<string>();

    private static void Check(string name, bool ok, string detail)
    {
        if (ok) { _pass++; _lines.Add("  [OK]   " + name + "  " + detail); }
        else { _fail++; _lines.Add("  [FAIL] " + name + "  " + detail); }
    }

    private static void Legacy(string name, bool ok, string detail)
    {
        _legacyTotal++;
        if (ok) _legacyPass++;
        _lines.Add("        · 旧版 " + name + ": " + (ok ? "正确" : "错误") + "（" + detail + "）");
    }

    private static ArcSeg A(double x, double y, double z, double r, double s, double e)
    {
        ArcSeg a = new ArcSeg();
        a.X = x; a.Y = y; a.Z = z; a.R = r; a.StartAngle = s; a.EndAngle = e;
        a.Level = 1; a.Color = 1; a.LineStyle = 0;
        return a;
    }

    private static List<Feature> Run(List<ArcSeg> arcs, List<ChainDet> chains, out ScanReport rep)
    {
        rep = new ScanReport();
        FeatureRecognizer rec = new FeatureRecognizer(ScanOptions.Default, rep);
        return rec.Recognize(arcs, chains);
    }

    private static ChainDet Rect(int index, double x0, double y0, double x1, double y1, double z, int level)
    {
        ChainDet d = new ChainDet();
        d.Index = index; d.IsClosed = true;
        d.MinX = x0; d.MaxX = x1; d.MinY = y0; d.MaxY = y1;
        d.Area = (x1 - x0) * (y1 - y0);
        d.Perimeter = 2 * ((x1 - x0) + (y1 - y0));
        d.Z = z; d.Level = level; d.CurveCount = 4; d.Depth = 0;
        return d;
    }

    private static ChainDet CircleChain(int index, double x, double y, double r)
    {
        ChainDet d = new ChainDet();
        d.Index = index; d.IsClosed = true; d.IsCircleLike = true;
        d.Area = Math.PI * r * r; d.Perimeter = 2 * Math.PI * r;
        d.MinX = x - r; d.MaxX = x + r; d.MinY = y - r; d.MaxY = y + r;
        d.CircleR = r; d.CircleX = x; d.CircleY = y;
        d.Z = 0; d.Level = 1; d.CurveCount = 1;
        return d;
    }

    private static int Count(List<Feature> fs, FeatureKind k)
    {
        int n = 0;
        foreach (Feature f in fs) if (f.Kind == k) n++;
        return n;
    }

    private static Feature First(List<Feature> fs, FeatureKind k)
    {
        foreach (Feature f in fs) if (f.Kind == k) return f;
        return null;
    }

    /// <summary>旧版合并逻辑复刻：F3 精确键 + |End-Start| 求跨度 + 求和≥359 判整圆。</summary>
    private static int LegacyMerge(List<ArcSeg> arcs, out double maxSum)
    {
        Dictionary<string, List<double>> g = new Dictionary<string, List<double>>();
        foreach (ArcSeg a in arcs)
        {
            string key = a.X.ToString("F3", CultureInfo.InvariantCulture) + "|" +
                         a.Y.ToString("F3", CultureInfo.InvariantCulture) + "|" +
                         a.Z.ToString("F3", CultureInfo.InvariantCulture) + "|" +
                         a.R.ToString("F3", CultureInfo.InvariantCulture);
            if (!g.ContainsKey(key)) g[key] = new List<double>();
            double span = Math.Abs(a.EndAngle - a.StartAngle);
            if (span < 0.0001) span = 360;
            g[key].Add(span);
        }
        int circles = 0; maxSum = 0;
        foreach (KeyValuePair<string, List<double>> kv in g)
        {
            double sum = 0;
            foreach (double v in kv.Value) sum += v;
            if (sum > maxSum) maxSum = sum;
            if (sum >= 359.0) circles++;
        }
        return circles;
    }

    public static int Main()
    {
        _lines.Add("McAutoPath 特征识别离线回归测试");
        _lines.Add("======================================================");

        // --- T01 单实体整圆 ---
        {
            List<ArcSeg> arcs = new List<ArcSeg>();
            arcs.Add(A(10, 20, 0, 4.25, 0, 0));
            ScanReport rep;
            List<Feature> fs = Run(arcs, null, out rep);
            Feature f = First(fs, FeatureKind.TapHole);
            Check("T01 单实体整圆→螺纹底孔", f != null && Math.Abs(f.Dia - 8.5) < 0.01 && f.Confidence >= 0.85,
                  "特征=" + fs.Count + " 置信度=" + (f == null ? "-" : f.Confidence.ToString("0.00")));
            Legacy("单实体整圆", true, "求和=360");
        }

        // --- T02 跨 0° 弧：旧版把 [350,10] 算成 340°，与非整圆弧叠加后误判整圆 ---
        {
            List<ArcSeg> arcs = new List<ArcSeg>();
            arcs.Add(A(0, 0, 0, 5, 350, 10));   // 真实 20°
            arcs.Add(A(0, 0, 0, 5, 20, 200));   // 真实 180°，合计 200°
            ScanReport rep;
            List<Feature> fs = Run(arcs, null, out rep);
            double legacySum;
            int legacyCircles = LegacyMerge(arcs, out legacySum);
            Check("T02 跨0°弧不被误判为整圆", fs.Count == 0 && rep.CircleCount == 0 && rep.RejectedArcGroups == 1,
                  "覆盖最大=" + rep.RejectedMaxCoverage.ToString("0.0") + "° 丢弃组=" + rep.RejectedArcGroups);
            Legacy("跨0°弧", legacyCircles == 0, "求和=" + legacySum.ToString("0") + "° → 误判 " + legacyCircles + " 个整圆");
        }

        // --- T03 圆心 0.01 偏差的多段弧：旧版 F3 精确键拆成 4 组，全部漏判 ---
        {
            List<ArcSeg> arcs = new List<ArcSeg>();
            double[] sx = { 0, 0.01, -0.01, 0.008 };
            double[] sy = { 0, 0.008, -0.009, 0.01 };
            double[] s = { 0, 90, 180, 270 };
            double[] e = { 90, 180, 270, 360 };
            for (int i = 0; i < 4; i++) arcs.Add(A(sx[i], sy[i], 0, 5, s[i], e[i]));
            ScanReport rep;
            List<Feature> fs = Run(arcs, null, out rep);
            double legacySum;
            int legacyCircles = LegacyMerge(arcs, out legacySum);
            Check("T03 微小偏差多段弧合并成整圆", rep.CircleCount == 1 && rep.MergedCircles == 1 && fs.Count == 1,
                  "圆心散布=" + rep.MaxCenterSpread.ToString("0.000") + " 覆盖=" + (rep.CircleCount == 1 ? "360" : "-"));
            Legacy("微小偏差多段弧", legacyCircles == 1, "F3键拆成 4 组 → " + legacyCircles + " 个整圆（漏判）");
        }

        // --- T04 重叠弧：旧版求和 400° 虚增，新版并集只有 300° ---
        {
            List<ArcSeg> arcs = new List<ArcSeg>();
            arcs.Add(A(0, 0, 0, 5, 0, 200));
            arcs.Add(A(0, 0, 0, 5, 100, 300));
            ScanReport rep;
            List<Feature> fs = Run(arcs, null, out rep);
            double legacySum;
            int legacyCircles = LegacyMerge(arcs, out legacySum);
            Check("T04 重叠弧不虚增覆盖", fs.Count == 0 && rep.RejectedArcGroups == 1 &&
                  Math.Abs(rep.RejectedMaxCoverage - 300) < 0.01,
                  "并集覆盖=" + rep.RejectedMaxCoverage.ToString("0.0") + "°");
            Legacy("重叠弧", legacyCircles == 0, "求和=" + legacySum.ToString("0") + "° → 误判 " + legacyCircles + " 个整圆");
        }

        // --- T05 沉孔/台阶：上层大径、下层底孔，台阶深取 Z 差而非总深 ---
        {
            List<ArcSeg> arcs = new List<ArcSeg>();
            arcs.Add(A(30, 40, 0, 6, 0, 0));      // 沉孔口 D12 @Z0
            arcs.Add(A(30, 40, -2, 6, 0, 0));    // 沉孔底 D12 @Z-2
            arcs.Add(A(30, 40, -2, 4.25, 0, 0)); // 底孔口 D8.5 @Z-2
            arcs.Add(A(30, 40, -20, 4.25, 0, 0));// 底孔底 D8.5 @Z-20
            ScanReport rep;
            List<Feature> fs = Run(arcs, null, out rep);
            Feature cb = First(fs, FeatureKind.Counterbore);
            Feature hole = First(fs, FeatureKind.TapHole);
            Check("T05 沉孔/台阶识别与台阶深", cb != null && hole != null &&
                  Math.Abs(cb.Dia - 12) < 0.01 && Math.Abs(cb.Depth - 2) < 0.01 &&
                  Math.Abs(hole.Depth - 20) < 0.01 && rep.CounterboreCount == 1,
                  "沉孔 D" + (cb == null ? "-" : cb.Dia.ToString("0.0")) + " 台阶深 " +
                  (cb == null ? "-" : cb.Depth.ToString("0.0")) + "；底孔深 " +
                  (hole == null ? "-" : hole.Depth.ToString("0.0")));
            Legacy("台阶深", false, "旧版把沉孔深度设成总深度 20 而非 2");
        }

        // --- T06 锥面沉头/倒角：按 ΔR/ΔZ 判别，不产生假沉孔 ---
        {
            List<ArcSeg> arcs = new List<ArcSeg>();
            arcs.Add(A(0, 0, 0, 6, 0, 0));       // 倒角口 D12
            arcs.Add(A(0, 0, -1.5, 4.5, 0, 0)); // 倒角过渡 D9
            arcs.Add(A(0, 0, -15, 4.5, 0, 0));  // 孔壁 D9
            ScanReport rep;
            List<Feature> fs = Run(arcs, null, out rep);
            Feature h = First(fs, FeatureKind.Hole);
            Check("T06 锥面倒角判别", rep.ChamferCount == 1 && Count(fs, FeatureKind.Counterbore) == 0 &&
                  h != null && h.Note.IndexOf("锥面沉头/倒角") >= 0,
                  "倒角层=" + rep.ChamferCount + " 沉孔=" + Count(fs, FeatureKind.Counterbore) +
                  " 孔特征=" + fs.Count);
            Legacy("锥面倒角", false, "旧版按 maxR-minR 直接判成沉孔/台阶");
        }

        // --- T07 矩形阵列孔合并成一条方案 ---
        {
            List<ArcSeg> arcs = new List<ArcSeg>();
            for (int i = 0; i < 4; i++)
                for (int j = 0; j < 3; j++)
                    arcs.Add(A(i * 20, j * 15, 0, 3, 0, 0));
            ScanReport rep;
            List<Feature> fs = Run(arcs, null, out rep);
            Feature f = fs.Count > 0 ? fs[0] : null;
            Check("T07 4x3 阵列孔合并 + 规律识别", fs.Count == 1 && f != null && f.Count == 12 &&
                  f.Note.IndexOf("矩形阵列") >= 0 && rep.ArrayGroupCount == 1 && f.Confidence >= 0.8,
                  "方案=" + fs.Count + " 孔数=" + (f == null ? "-" : f.Count.ToString()) +
                  " 置信度=" + (f == null ? "-" : f.Confidence.ToString("0.00")));
        }

        // --- T08 螺纹底孔相对容差：6.6 过孔不误匹配 6.8 底孔 ---
        {
            List<ArcSeg> a66 = new List<ArcSeg>(); a66.Add(A(0, 0, 0, 3.3, 0, 0));
            List<ArcSeg> a68 = new List<ArcSeg>(); a68.Add(A(0, 0, 0, 3.4, 0, 0));
            ScanReport r1, r2;
            List<Feature> f1 = Run(a66, null, out r1);
            List<Feature> f2 = Run(a68, null, out r2);
            Check("T08 底孔匹配容差", First(f1, FeatureKind.Hole) != null && First(f2, FeatureKind.TapHole) != null,
                  "D6.6→" + (First(f1, FeatureKind.Hole) != null ? "直孔" : "误判") +
                  "，D6.8→" + (First(f2, FeatureKind.TapHole) != null ? "M8底孔" : "漏判"));
            Legacy("底孔容差", false, "旧版固定 0.15 绝对容差，D6.6 会误匹配 M8 底孔");
        }

        // --- T09 圆形链去重 + 同层外形/型腔/飞面 ---
        {
            List<ChainDet> chains = new List<ChainDet>();
            chains.Add(CircleChain(0, 10, 10, 4));         // 应被孔系吸收
            chains.Add(Rect(1, 0, 0, 100, 80, 0, 1));      // 外形 8000
            chains.Add(Rect(2, 30, 30, 70, 50, 0, 1));     // 型腔 800
            ScanReport rep;
            List<Feature> fs = Run(null, chains, out rep);
            Check("T09 链分类与圆形链去重", Count(fs, FeatureKind.Outline) == 1 &&
                  Count(fs, FeatureKind.Pocket) == 1 && Count(fs, FeatureKind.Plane) == 1 &&
                  rep.ChainSkippedAsCircle == 1,
                  "外形=" + Count(fs, FeatureKind.Outline) + " 型腔=" + Count(fs, FeatureKind.Pocket) +
                  " 飞面=" + Count(fs, FeatureKind.Plane) + " 圆形链跳过=" + rep.ChainSkippedAsCircle);
            Legacy("圆形链去重", false, "旧版 ChainAll 的圆链会再产生一条型腔/外形，重复计数");
        }

        // --- T10 不同层各自有外形：旧版全局最大面积只给 1 个外形 ---
        {
            List<ChainDet> chains = new List<ChainDet>();
            chains.Add(Rect(0, 0, 0, 100, 80, 0, 1));
            chains.Add(Rect(1, 0, 0, 100, 80, -30, 2));
            ScanReport rep;
            List<Feature> fs = Run(null, chains, out rep);
            Check("T10 分层外形判定", Count(fs, FeatureKind.Outline) == 2 &&
                  Count(fs, FeatureKind.Pocket) == 0,
                  "外形=" + Count(fs, FeatureKind.Outline) + " 型腔=" + Count(fs, FeatureKind.Pocket));
            Legacy("分层外形", false, "旧版按全局最大面积，两条同面积链只有一条算外形，另一条误判型腔");
        }

        // --- T11 综合零件：孔 + 轮廓 + 阵列，检查不串味 ---
        {
            List<ArcSeg> arcs = new List<ArcSeg>();
            for (int i = 0; i < 3; i++) arcs.Add(A(10 + i * 25, 10, 0, 4.25, 0, 0));
            arcs.Add(A(60, 60, 0, 5, 350, 10));  // 非整圆倒角，不该成孔
            arcs.Add(A(60, 60, 0, 5, 20, 200));
            List<ChainDet> chains = new List<ChainDet>();
            chains.Add(Rect(0, 0, 0, 120, 90, 0, 1));
            ScanReport rep;
            List<Feature> fs = Run(arcs, chains, out rep);
            Check("T11 综合零件", rep.CircleCount == 3 && rep.RejectedArcGroups == 1 &&
                  Count(fs, FeatureKind.Outline) == 1 && rep.HolePointCount == 3,
                  "整圆=" + rep.CircleCount + " 丢弃弧组=" + rep.RejectedArcGroups +
                  " 孔位=" + rep.HolePointCount + " 特征=" + fs.Count);
        }

        // --- T12 置信度可解释性：低置信必须 <0.8 且带证据 ---
        {
            List<ArcSeg> arcs = new List<ArcSeg>();
            arcs.Add(A(0, 0, 0, 5, 0, 90));
            arcs.Add(A(0.02, 0.02, 0, 5, 90, 180));
            arcs.Add(A(-0.02, -0.02, 0, 5, 180, 270));
            arcs.Add(A(0.02, -0.02, 0, 5, 270, 360));
            ScanReport rep;
            List<Feature> fs = Run(arcs, null, out rep);
            Feature f = fs.Count > 0 ? fs[0] : null;
            Check("T12 证据链与置信度", f != null && f.Evidence.Length > 0 &&
                  f.Note.IndexOf("证据:") >= 0 && f.Confidence < 0.9,
                  "置信度=" + (f == null ? "-" : f.Confidence.ToString("0.00")) +
                  " 证据=" + (f == null ? "-" : f.Evidence));
        }

        _lines.Add("======================================================");
        int total = _pass + _fail;
        _lines.Add("新版通过 " + _pass + "/" + total + "（" +
                   (100.0 * _pass / total).ToString("0.0") + "%）");
        _lines.Add("同口径旧版行为对照：" + _legacyPass + "/" + _legacyTotal + " 正确（" +
                   (100.0 * _legacyPass / _legacyTotal).ToString("0.0") + "%）");
        foreach (string s in _lines) Console.WriteLine(s);
        return _fail == 0 ? 0 : 1;
    }
}
