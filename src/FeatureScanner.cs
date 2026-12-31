using System;
using System.Collections.Generic;
using Mastercam.Curves;
using Mastercam.Database;
using Mastercam.Support;

namespace McAutoPath
{
    /// <summary>
    /// Mastercam SDK 适配层（薄）：只负责把 SDK 几何读成 GeometryModel 的 DTO，
    /// 交给 FeatureRecognizer 做识别，再把真实 Chain 引用回填给方案生成器。
    /// 识别算法本身不在这里，因此可离线回归测试。
    /// </summary>
    public class FeatureScanner
    {
        public List<string> Log = new List<string>();
        public ScanOptions Options = ScanOptions.Default;
        public ScanReport Report = new ScanReport();

        private void Say(string s) { Log.Add(s); }

        public List<Feature> Scan() { return Scan(false); }

        public List<Feature> Scan(bool onlySelected)
        {
            Log.Clear();
            Report = new ScanReport();
            List<ArcSeg> arcs = ReadArcs(onlySelected);
            Say("几何实体 " + Report.GeometryCount + " 个" + (onlySelected ? "（仅选中）" : "") +
                "；有效弧段 " + Report.ArcSegCount);
            List<ChainDet> chains = ReadChains();

            FeatureRecognizer rec = new FeatureRecognizer(Options, Report);
            List<Feature> features = rec.Recognize(arcs, chains);
            foreach (string s in rec.Log) Say("  " + s);

            RestoreChains(features);
            Say("识别完成：" + features.Count + " 条特征；诊断见「识别诊断」");
            return features;
        }

        // ------------------------------------------------------------------
        // SDK 几何 → ArcSeg
        // ------------------------------------------------------------------

        [System.Runtime.ExceptionServices.HandleProcessCorruptedStateExceptions]
        private List<ArcSeg> ReadArcs(bool onlySelected)
        {
            List<ArcSeg> list = new List<ArcSeg>();
            Geometry[] geoms = null;
            try
            {
                geoms = onlySelected ? SearchManager.GetSelectedGeometry() : SearchManager.GetGeometry();
            }
            catch (Exception ex) { Say("读取几何失败：" + ex.Message); return list; }
            if (geoms == null) return list;
            Report.GeometryCount = geoms.Length;

            foreach (Geometry g in geoms)
            {
                ArcGeometry arc = g as ArcGeometry;
                if (arc == null) continue;
                try
                {
                    Mastercam.Math.Arc3D d = arc.Data;
                    if (d.Radius <= 0) continue;
                    ArcSeg a = new ArcSeg();
                    a.X = d.CenterPoint.x; a.Y = d.CenterPoint.y; a.Z = d.CenterPoint.z;
                    a.R = d.Radius;
                    a.StartAngle = d.StartAngleDegrees; a.EndAngle = d.EndAngleDegrees;
                    try { a.Level = Convert.ToInt32(g.Level); } catch { }
                    try { a.Color = Convert.ToInt32(g.Color); } catch { }
                    try { a.LineStyle = Convert.ToInt32(g.LineStyle); } catch { }
                    a.Blanked = g.Blanked;
                    try { a.EntityId = g.GetEntityID(); } catch { }
                    list.Add(a);
                }
                catch { /* 单个实体读失败不影响整体 */ }
            }
            return list;
        }

        // ------------------------------------------------------------------
        // SDK 链 → ChainDet
        // ------------------------------------------------------------------

        [System.Runtime.ExceptionServices.HandleProcessCorruptedStateExceptions]
        private List<ChainDet> ReadChains()
        {
            List<ChainDet> dets = new List<ChainDet>();
            _chains = new List<Chain>();
            Chain[] chains = null;
            try { chains = ChainManager.ChainAll(); }
            catch (Exception ex) { Say("链式几何读取失败（不影响孔系）：" + ex.Message); return dets; }
            if (chains == null || chains.Length == 0) { Say("没有可读的链（纯点/孔文件属正常）"); return dets; }

            for (int i = 0; i < chains.Length; i++)
            {
                Chain ch = chains[i];
                if (ch == null) continue;
                try
                {
                    _chains.Add(ch);
                    ChainDet d = new ChainDet();
                    d.Index = dets.Count;
                    d.IsClosed = ch.IsClosed;
                    d.Area = ch.Area;
                    d.Perimeter = ch.Perimeter;
                    d.Depth = ch.Depth;

                    double minx = double.MaxValue, maxx = double.MinValue;
                    double miny = double.MaxValue, maxy = double.MinValue;
                    double zsum = 0; int zn = 0;
                    Dictionary<int, int> levels = new Dictionary<int, int>();
                    int curves = 0;
                    try
                    {
                        CurveGeometry[] cs = ChainManager.GetGeometryInChain(ch);
                        if (cs != null)
                        {
                            curves = cs.Length;
                            foreach (CurveGeometry cg in cs)
                            {
                                if (cg == null) continue;
                                try
                                {
                                    int lv = Convert.ToInt32(cg.Level);
                                    if (!levels.ContainsKey(lv)) levels[lv] = 0;
                                    levels[lv]++;
                                }
                                catch { }
                                Mastercam.Math.Point3D p1, p2;
                                if (!Endpoints(cg, out p1, out p2)) continue;
                                AddBound(ref minx, ref maxx, ref miny, ref maxy, p1);
                                AddBound(ref minx, ref maxx, ref miny, ref maxy, p2);
                                zsum += p1.z + p2.z; zn += 2;
                            }
                        }
                    }
                    catch { /* 包围盒只是辅助证据 */ }

                    d.CurveCount = curves;
                    if (zn > 0)
                    {
                        d.Z = zsum / zn;
                        d.MinX = minx; d.MaxX = maxx; d.MinY = miny; d.MaxY = maxy;
                    }
                    else { d.Z = ch.Depth; }
                    int bestLv = 0, bestN = 0;
                    foreach (KeyValuePair<int, int> kv in levels)
                        if (kv.Value > bestN) { bestN = kv.Value; bestLv = kv.Key; }
                    d.Level = bestLv;

                    // 闭合链若本身就是一个圆（面积≈πR²、周长≈2πR），交给孔系处理，避免重复计数
                    double area = Math.Abs(d.Area);
                    if (d.IsClosed && area > 0.001 && Math.Abs(d.Perimeter) > 0.001)
                    {
                        double r = Math.Sqrt(area / Math.PI);
                        double circumference = 2 * Math.PI * r;
                        if (Math.Abs(Math.Abs(d.Perimeter) - circumference) <= circumference * 0.05 + 0.5)
                        {
                            d.IsCircleLike = true;
                            d.CircleR = r;
                            d.CircleX = (d.MinX + d.MaxX) / 2;
                            d.CircleY = (d.MinY + d.MaxY) / 2;
                        }
                    }
                    dets.Add(d);
                }
                catch (Exception ex) { Say("链 " + i + " 分析失败：" + ex.Message); }
            }
            Say("链：" + dets.Count + " 条（其中圆形链 " + CountCircleLike(dets) + " 条由孔系吸收）");
            return dets;
        }

        private static int CountCircleLike(List<ChainDet> dets)
        {
            int n = 0;
            foreach (ChainDet d in dets) if (d.IsCircleLike) n++;
            return n;
        }

        private static bool Endpoints(CurveGeometry cg, out Mastercam.Math.Point3D p1, out Mastercam.Math.Point3D p2)
        {
            p1 = new Mastercam.Math.Point3D(); p2 = new Mastercam.Math.Point3D();
            LineGeometry line = cg as LineGeometry;
            if (line != null)
            {
                Mastercam.Math.Line3D ld = line.Data;
                p1 = ld.Point1; p2 = ld.Point2;
                return true;
            }
            ArcGeometry arc = cg as ArcGeometry;
            if (arc != null)
            {
                Mastercam.Math.Arc3D ad = arc.Data;
                double s = ad.StartAngleDegrees * Math.PI / 180.0;
                double e = ad.EndAngleDegrees * Math.PI / 180.0;
                p1 = new Mastercam.Math.Point3D(ad.CenterPoint.x + ad.Radius * Math.Cos(s),
                                                ad.CenterPoint.y + ad.Radius * Math.Sin(s), ad.CenterPoint.z);
                p2 = new Mastercam.Math.Point3D(ad.CenterPoint.x + ad.Radius * Math.Cos(e),
                                                ad.CenterPoint.y + ad.Radius * Math.Sin(e), ad.CenterPoint.z);
                return true;
            }
            return false;
        }

        private static void AddBound(ref double minx, ref double maxx, ref double miny, ref double maxy,
                                     Mastercam.Math.Point3D p)
        {
            if (p.x < minx) minx = p.x;
            if (p.x > maxx) maxx = p.x;
            if (p.y < miny) miny = p.y;
            if (p.y > maxy) maxy = p.y;
        }

        // ------------------------------------------------------------------
        // 回填真实 Chain 引用（PlanGenerator 的半自动引导要用）
        // ------------------------------------------------------------------

        private List<Chain> _chains = new List<Chain>();

        private void RestoreChains(List<Feature> features)
        {
            foreach (Feature f in features)
            {
                if (f.ChainIndexes == null || f.ChainIndexes.Length == 0) continue;
                List<Chain> picked = new List<Chain>();
                foreach (int idx in f.ChainIndexes)
                    if (idx >= 0 && idx < _chains.Count && _chains[idx] != null) picked.Add(_chains[idx]);
                if (picked.Count > 0) f.Chains = picked.ToArray();
            }
        }
    }
}
