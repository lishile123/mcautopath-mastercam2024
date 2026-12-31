using System;
using System.Collections.Generic;
using System.Globalization;

namespace McAutoPath
{
    /// <summary>
    /// 纯算法识别引擎：只吃 GeometryModel 的 DTO，不调用任何 Mastercam API。
    /// 因此可以在 Mastercam 外面用合成几何跑回归测试（见 tests/RecognizerTests.cs）。
    ///
    /// 相比旧版 FeatureScanner 的关键修正：
    ///  1) 角度跨度按逆时针归一化，修复跨 0° 弧被算成 340° 的错误；
    ///  2) 用容差网格聚类合并多段弧，取代 F3 字符串精确键（导入图纸的圆心常有 0.01~0.05 偏差）；
    ///  3) 用"角度区间并集覆盖"判定整圆，取代简单求和（重叠弧虚增 / 间隙弧漏判）；
    ///  4) 圆心聚类改欧氏距离 + 自适应容差，并用空间哈希从 O(n²) 降到近 O(n)；
    ///  5) 台阶/沉孔按 Z 层结构判定，另识别锥面倒角/沉头，避免把倒角圆当成台阶孔；
    ///  6) 外形按"同层最大闭合链"判定，并跳过本身就是整圆的链，消除与孔系的重复计数；
    ///  7) 置信度由可解释的证据加权得出，不再硬编码。
    /// </summary>
    public class FeatureRecognizer
    {
        private readonly ScanOptions _opt;
        private readonly ScanReport _rep;
        public List<string> Log = new List<string>();

        // 常用公制粗牙螺纹底孔直径（M3~M24）
        private static readonly double[] TapDrills = { 2.5, 3.3, 4.2, 5.0, 6.8, 8.5, 10.2, 12.0, 14.0, 17.5, 21.0 };
        private static readonly string[] TapNames = { "M3", "M4", "M5", "M6", "M8", "M10", "M12", "M14", "M16", "M20", "M24" };

        public FeatureRecognizer(ScanOptions opt, ScanReport rep)
        {
            _opt = opt ?? ScanOptions.Default;
            _rep = rep ?? new ScanReport();
        }

        private void Say(string s) { Log.Add(s); }

        public List<Feature> Recognize(List<ArcSeg> arcs, List<ChainDet> chains)
        {
            DateTime t0 = DateTime.Now;
            List<Feature> result = new List<Feature>();

            List<CircleDet> circles = MergeArcs(arcs);
            Say("弧段 " + (arcs == null ? 0 : arcs.Count) + " → 整圆 " + circles.Count +
                "（丢弃非整圆弧组 " + _rep.RejectedArcGroups + "）");

            List<Feature> holes = RecognizeHoles(circles);
            result.AddRange(holes);

            List<Feature> contours = RecognizeChains(chains, circles);
            result.AddRange(contours);

            for (int i = 0; i < result.Count; i++) result[i].Id = "F" + (i + 1).ToString("000");
            foreach (Feature f in result)
            {
                if (f.Confidence < 0.8) _rep.LowConfidenceCount++;
                if (!string.IsNullOrEmpty(f.Evidence) && f.Note.IndexOf("证据:") < 0)
                    f.Note = f.Note + "｜证据:" + f.Evidence;
            }
            _rep.ElapsedMs = (DateTime.Now - t0).TotalMilliseconds;
            Say("识别特征：" + result.Count + " 条；" + _opt.Describe());
            return result;
        }

        // ------------------------------------------------------------------
        // 1. 圆弧 → 整圆
        // ------------------------------------------------------------------

        private class ArcGroup
        {
            public List<ArcSeg> Segs = new List<ArcSeg>();
        }

        private List<CircleDet> MergeArcs(List<ArcSeg> arcs)
        {
            List<CircleDet> circles = new List<CircleDet>();
            if (arcs == null || arcs.Count == 0) return circles;

            double cell = Math.Max(0.1, _opt.XyTol * 2.0);
            double cellz = Math.Max(0.1, _opt.ZTol * 2.0);
            double cellr = Math.Max(0.5, _opt.RTol * 2.0);
            Dictionary<string, List<ArcGroup>> grid = new Dictionary<string, List<ArcGroup>>();
            List<ArcGroup> groups = new List<ArcGroup>();

            foreach (ArcSeg a in arcs)
            {
                if (a == null || a.R <= 0) continue;
                _rep.ArcSegCount++;
                if (_opt.IgnoreBlanked && a.Blanked) { _rep.ArcIgnoredBlanked++; continue; }
                // 中心线/虚线通常是构造线或中心标记，不参与孔口识别
                if (a.LineStyle >= 2 && a.LineStyle <= 4) { _rep.ArcIgnoredCenterline++; continue; }

                double tolR = _opt.RadiusTol(a.R);
                long ix = (long)Math.Floor(a.X / cell);
                long iy = (long)Math.Floor(a.Y / cell);
                long iz = (long)Math.Floor(a.Z / cellz);
                long ir = (long)Math.Floor(a.R / cellr);
                ArcGroup target = null;
                // 3×3×3×3 邻域内找同组；半径容差 ≤0.25 < cellr，±1 邻格足够
                for (int dx = -1; dx <= 1 && target == null; dx++)
                    for (int dy = -1; dy <= 1 && target == null; dy++)
                        for (int dz = -1; dz <= 1 && target == null; dz++)
                            for (int dr = -1; dr <= 1 && target == null; dr++)
                            {
                                string k = Key(ix + dx, iy + dy, iz + dz, ir + dr);
                                List<ArcGroup> bucket;
                                if (!grid.TryGetValue(k, out bucket)) continue;
                                foreach (ArcGroup g in bucket)
                                {
                                    ArcSeg b = g.Segs[0];
                                    double dist = Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
                                    if (dist > Math.Max(_opt.XyTol, tolR)) continue;
                                    if (Math.Abs(a.Z - b.Z) > _opt.ZTol) continue;
                                    if (Math.Abs(a.R - b.R) > tolR) continue;
                                    if (_opt.UseLevels && a.Level > 0 && b.Level > 0 && a.Level != b.Level) continue;
                                    target = g; break;
                                }
                            }
                if (target == null)
                {
                    target = new ArcGroup();
                    groups.Add(target);
                    string k = Key(ix, iy, iz, ir);
                    if (!grid.ContainsKey(k)) grid[k] = new List<ArcGroup>();
                    grid[k].Add(target);
                }
                target.Segs.Add(a);
            }

            _rep.ArcGroupCount = groups.Count;
            Dictionary<int, int> levels = new Dictionary<int, int>();

            foreach (ArcGroup g in groups)
            {
                double coverage = AngleCoverage(g.Segs);
                if (coverage < _opt.CoverageMin)
                {
                    _rep.RejectedArcGroups++;
                    if (coverage > _rep.RejectedMaxCoverage) _rep.RejectedMaxCoverage = coverage;
                    continue;
                }
                CircleDet c = MakeCircle(g.Segs, coverage);
                circles.Add(c);
                if (c.SingleFullEntity) _rep.SingleEntityCircles++; else _rep.MergedCircles++;
                if (c.CenterSpread > _rep.MaxCenterSpread) _rep.MaxCenterSpread = c.CenterSpread;
                if (c.Level > 0)
                {
                    if (!levels.ContainsKey(c.Level)) levels[c.Level] = 0;
                    levels[c.Level]++;
                }
            }

            _rep.CircleCount = circles.Count;
            _rep.LevelCount = levels.Count;
            List<int> keys = new List<int>(levels.Keys);
            keys.Sort();
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            sb.Append("[");
            for (int i = 0; i < keys.Count && i < 8; i++)
                sb.Append(i == 0 ? "" : ",").Append(keys[i]).Append(":").Append(levels[keys[i]]);
            sb.Append("]");
            _rep.LevelHistogram = sb.ToString();
            if (_rep.RejectedArcGroups > 0 && _rep.RejectedMaxCoverage > 350)
                _rep.Warnings.Add("有 " + _rep.RejectedArcGroups + " 组弧覆盖接近 360° 但被丢弃（最大 " +
                                  _rep.RejectedMaxCoverage.ToString("0.0", CultureInfo.InvariantCulture) +
                                  "°）；若确认是整圆，可把 CoverageMin 调到 " +
                                  Math.Floor(_rep.RejectedMaxCoverage - 1).ToString("0", CultureInfo.InvariantCulture) + "°");
            if (_rep.MaxCenterSpread > _opt.XyTol)
                _rep.Warnings.Add("合并圆心散布 " + _rep.MaxCenterSpread.ToString("0.000", CultureInfo.InvariantCulture) +
                                  " 超过 XY 容差，建议检查图纸导入精度");
            return circles;
        }

        private static string Key(long x, long y, long z, long r)
        {
            return x.ToString(CultureInfo.InvariantCulture) + "|" + y.ToString(CultureInfo.InvariantCulture) + "|" +
                   z.ToString(CultureInfo.InvariantCulture) + "|" + r.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>角度区间并集覆盖度数。跨 0° 自动拆成两段，端点间隙 ≤AngleTol 视为衔接。</summary>
        private double AngleCoverage(List<ArcSeg> segs)
        {
            List<double[]> iv = new List<double[]>();
            foreach (ArcSeg a in segs)
            {
                double sweep = a.Sweep;
                if (sweep >= 359.999) return 360.0;
                double s = a.StartAngle % 360.0;
                if (s < 0) s += 360.0;
                double e = s + sweep;
                if (e <= 360.0 + 1e-9) iv.Add(new double[] { s, Math.Min(e, 360.0) });
                else { iv.Add(new double[] { s, 360.0 }); iv.Add(new double[] { 0, e - 360.0 }); }
            }
            if (iv.Count == 0) return 0;
            iv.Sort(delegate (double[] p, double[] q) { return p[0].CompareTo(q[0]); });
            List<double[]> merged = new List<double[]>();
            double cs = iv[0][0], ce = iv[0][1];
            for (int i = 1; i < iv.Count; i++)
            {
                if (iv[i][0] <= ce + _opt.AngleTol)
                {
                    if (iv[i][1] > ce) ce = iv[i][1];
                }
                else { merged.Add(new double[] { cs, ce }); cs = iv[i][0]; ce = iv[i][1]; }
            }
            merged.Add(new double[] { cs, ce });
            // 首尾衔接（0° 与 360° 是同一点）
            double total = 0;
            if (merged.Count > 1 && merged[0][0] <= _opt.AngleTol &&
                merged[merged.Count - 1][1] >= 360.0 - _opt.AngleTol)
            {
                double last = merged[merged.Count - 1][1];
                double first = merged[0][1];
                if (last - 360.0 + first <= _opt.AngleTol + 1e-9) return 360.0;
            }
            foreach (double[] m in merged) total += m[1] - m[0];
            return Math.Min(360.0, total);
        }

        private CircleDet MakeCircle(List<ArcSeg> segs, double coverage)
        {
            double wx = 0, wy = 0, wz = 0, wr = 0, wsum = 0;
            foreach (ArcSeg a in segs)
            {
                double w = a.Sweep;
                if (w < 0.001) w = 1;
                wx += a.X * w; wy += a.Y * w; wz += a.Z * w; wr += a.R * w; wsum += w;
            }
            CircleDet c = new CircleDet();
            c.X = wx / wsum; c.Y = wy / wsum; c.Z = wz / wsum; c.R = wr / wsum;
            c.Segments = segs.Count;
            c.Coverage = coverage;
            double spread = 0, rspread = 0;
            foreach (ArcSeg a in segs)
            {
                double d = Math.Sqrt((a.X - c.X) * (a.X - c.X) + (a.Y - c.Y) * (a.Y - c.Y));
                if (d > spread) spread = d;
                double rd = Math.Abs(a.R - c.R);
                if (rd > rspread) rspread = rd;
            }
            c.CenterSpread = spread;
            c.RadiusSpread = rspread;
            c.SingleFullEntity = segs.Count == 1 && segs[0].IsFullCircleEntity;
            c.Level = segs[0].Level; c.Color = segs[0].Color;
            c.SameLevelColor = true;
            foreach (ArcSeg a in segs)
                if (a.Level != c.Level || a.Color != c.Color) { c.SameLevelColor = false; break; }
            return c;
        }

        // ------------------------------------------------------------------
        // 2. 整圆 → 孔系特征
        // ------------------------------------------------------------------

        private class Layer
        {
            public double Z;
            public double R;
            public int Count;
            public int Level;
            public int Color;
            public bool IsChamfer;
            public double ChamferAngle;
        }

        private class Site
        {
            public double X, Y;
            public List<Layer> Layers = new List<Layer>();
            public List<CircleDet> Circles = new List<CircleDet>();
        }

        private List<Feature> RecognizeHoles(List<CircleDet> circles)
        {
            List<Site> sites = ClusterSites(circles);
            List<Feature> raw = new List<Feature>();

            foreach (Site site in sites)
            {
                List<Layer> layers = BuildLayers(site);
                if (layers.Count == 0) continue;
                double topZ = layers[0].Z;
                double bottomZ = layers[layers.Count - 1].Z;

                // 锥面沉头 / 倒角层：相邻两层半径随 Z 变化且斜率接近 1
                int chamfers = 0;
                double chamferAngle = 0;
                for (int i = 0; i < layers.Count - 1; i++)
                {
                    double dz = layers[i].Z - layers[i + 1].Z;
                    // 同 Z 的多个半径是台阶/环槽，不构成锥面；且两端 Z 上必须只有一个半径
                    if (dz <= 0.0001) continue;
                    if (!IsOnlyAtZ(layers, i) || !IsOnlyAtZ(layers, i + 1)) continue;
                    double dr = Math.Abs(layers[i].R - layers[i + 1].R);
                    if (dr <= _opt.RTol) continue;
                    double ratio = dr / dz;
                    if (dz <= _opt.ChamferMaxZ && ratio >= _opt.ChamferRatioMin && ratio <= _opt.ChamferRatioMax)
                    {
                        layers[i].IsChamfer = true;
                        layers[i].ChamferAngle = 2.0 * Math.Atan(ratio) * 180.0 / Math.PI;
                        chamferAngle = layers[i].ChamferAngle;
                        chamfers++;
                        _rep.ChamferCount++;
                    }
                }

                List<Layer> structural = new List<Layer>();
                foreach (Layer l in layers) if (!l.IsChamfer) structural.Add(l);
                if (structural.Count == 0) structural.Add(layers[0]);

                double maxR = 0, minR = double.MaxValue, maxRz = topZ, minRz = bottomZ;
                foreach (Layer l in structural)
                {
                    if (l.R > maxR) { maxR = l.R; maxRz = l.Z; }
                    if (l.R < minR) { minR = l.R; minRz = l.Z; }
                }
                double topZs = structural[0].Z;
                double bottomZs = structural[structural.Count - 1].Z;
                double depth = Math.Max(0, topZs - bottomZs);

                bool stepped = (maxR - minR) > _opt.RadiusTol(maxR) && structural.Count > 1;
                bool bigOnTop = stepped && maxRz >= minRz - _opt.ZTol;
                bool sameZMultiRadius = false;
                if (structural.Count > 1)
                    for (int i = 0; i < structural.Count - 1; i++)
                        if (Math.Abs(structural[i].Z - structural[i + 1].Z) <= _opt.ZTol &&
                            Math.Abs(structural[i].R - structural[i + 1].R) > _opt.RadiusTol(maxR))
                            sameZMultiRadius = true;

                double baseScore = ScoreCircle(site.Circles, depth > 0.0001);
                string evidence = EvidenceOf(site.Circles, depth > 0.0001);

                // 主孔（最小径）
                string tap = MatchTapDrill(minR * 2);
                Feature hole;
                if (tap != null)
                {
                    hole = NewFeature(FeatureKind.TapHole, "螺纹底孔(" + tap + ")", site.X, site.Y, topZs, minR * 2);
                    hole.RuleKey = "螺纹孔";
                    hole.Note = "孔径匹配 " + tap + " 底孔；攻丝规格/螺距请人工确认";
                    baseScore += 0.02;
                    evidence += ",底孔表" + tap;
                    _rep.TapHoleCount++;
                }
                else
                {
                    hole = NewFeature(FeatureKind.Hole, "直孔", site.X, site.Y, topZs, minR * 2);
                    hole.RuleKey = "通孔";
                    hole.Note = depth > 0.0001 ? "上下层 Z 差推得深度" : "深度未知，需人工确认（清单里可直接改）";
                }
                hole.Depth = depth;
                hole.Family = "孔系";
                hole.Points.Add(new Mastercam.Math.Point3D(site.X, site.Y, topZs));
                hole.Level = structural[0].Level;
                hole.Color = structural[0].Color;
                hole.Evidence = evidence;
                if (chamfers > 0)
                {
                    hole.Note += "；孔口有锥面沉头/倒角，锥角≈" + Csv.N(chamferAngle) + "°（按 ΔR/ΔZ 推算，需确认）";
                    evidence += ",锥面倒角";
                    baseScore += 0.02;
                }
                if (stepped && !bigOnTop)
                {
                    hole.Note += "；大径在下层（疑背沉孔/倒扣），置信度已下调";
                    baseScore -= 0.12;
                }
                if (sameZMultiRadius)
                {
                    hole.Note += "；同 Z 层出现多个半径（疑环形槽），置信度已下调";
                    baseScore -= 0.10;
                }
                hole.Confidence = Clamp(baseScore);
                raw.Add(hole);

                if (stepped && bigOnTop)
                {
                    // 沉孔/台阶：深度取台阶差（大径层 Z - 小径层 Z），不是总深度
                    double stepDepth = Math.Max(0, maxRz - minRz);
                    Feature cb = NewFeature(FeatureKind.Counterbore, "沉孔/台阶孔", site.X, site.Y, maxRz, maxR * 2);
                    cb.Depth = stepDepth;
                    cb.RuleKey = "沉孔";
                    cb.Family = "孔系";
                    cb.Points.Add(new Mastercam.Math.Point3D(site.X, site.Y, maxRz));
                    cb.Level = structural[0].Level;
                    cb.Color = structural[0].Color;
                    cb.Evidence = evidence + ",多半径台阶";
                    cb.Confidence = Clamp(Math.Min(0.86, baseScore + 0.01));
                    cb.Note = "同圆心多半径；大径 " + Csv.N(maxR * 2) + " / 底孔 " + Csv.N(minR * 2) +
                              "；台阶深 " + Csv.N(stepDepth) +
                              (stepDepth <= 0.0001 ? "（同 Z 层，需人工确认台阶深）" : "");
                    if (stepDepth <= 0.0001) cb.Confidence = Clamp(cb.Confidence - 0.12);
                    raw.Add(cb);
                    _rep.CounterboreCount++;
                }
            }

            List<Feature> merged = MergeSameSpec(raw);
            foreach (Feature f in merged) DetectArray(f);
            _rep.HoleGroupCount = merged.Count;
            foreach (Feature f in merged) _rep.HolePointCount += f.Count;
            return merged;
        }

        /// <summary>圆心 XY 聚类（跨 Z），空间哈希 + 欧氏距离 + 自适应容差。</summary>
        private List<Site> ClusterSites(List<CircleDet> circles)
        {
            List<Site> sites = new List<Site>();
            double cell = Math.Max(0.1, _opt.XyTol * 2.0);
            Dictionary<string, List<Site>> grid = new Dictionary<string, List<Site>>();
            foreach (CircleDet c in circles)
            {
                double tol = Math.Max(_opt.XyTol, _opt.RadiusTol(c.R));
                long ix = (long)Math.Floor(c.X / cell);
                long iy = (long)Math.Floor(c.Y / cell);
                Site target = null;
                for (int dx = -1; dx <= 1 && target == null; dx++)
                    for (int dy = -1; dy <= 1 && target == null; dy++)
                    {
                        string k = Key2(ix + dx, iy + dy);
                        List<Site> bucket;
                        if (!grid.TryGetValue(k, out bucket)) continue;
                        foreach (Site s in bucket)
                        {
                            double t = Math.Max(tol, Math.Max(_opt.XyTol, _opt.RadiusTol(s.Circles[0].R)));
                            double d = Math.Sqrt((c.X - s.X) * (c.X - s.X) + (c.Y - s.Y) * (c.Y - s.Y));
                            if (d <= t) { target = s; break; }
                        }
                    }
                if (target == null)
                {
                    target = new Site();
                    target.X = c.X; target.Y = c.Y;
                    sites.Add(target);
                    string k = Key2(ix, iy);
                    if (!grid.ContainsKey(k)) grid[k] = new List<Site>();
                    grid[k].Add(target);
                }
                target.Circles.Add(c);
                // 用半径加权更新簇心，让大径圆主导
                double wsum = 0, wx = 0, wy = 0;
                foreach (CircleDet q in target.Circles) { double w = Math.Max(0.01, q.R); wx += q.X * w; wy += q.Y * w; wsum += w; }
                target.X = wx / wsum; target.Y = wy / wsum;
            }
            return sites;
        }

        /// <summary>同一 XY 簇内按 (Z,R) 分层，Z 从高到低。</summary>
        private List<Layer> BuildLayers(Site site)
        {
            List<Layer> layers = new List<Layer>();
            foreach (CircleDet c in site.Circles)
            {
                double tolR = _opt.RadiusTol(c.R);
                Layer target = null;
                foreach (Layer l in layers)
                    if (Math.Abs(l.Z - c.Z) <= _opt.ZTol && Math.Abs(l.R - c.R) <= Math.Max(tolR, _opt.RadiusTol(l.R)))
                    { target = l; break; }
                if (target == null) { target = new Layer(); target.Z = c.Z; target.R = c.R; target.Level = c.Level; target.Color = c.Color; layers.Add(target); }
                target.Count++;
            }
            // 固定 (Z desc, R desc) 次序：List.Sort 不稳定，同 Z 层顺序不定会让相邻层对判断出错
            layers.Sort(delegate (Layer a, Layer b)
            {
                int c = b.Z.CompareTo(a.Z);
                return c != 0 ? c : b.R.CompareTo(a.R);
            });
            return layers;
        }

        private bool IsOnlyAtZ(List<Layer> layers, int idx)
        {
            for (int j = 0; j < layers.Count; j++)
            {
                if (j == idx) continue;
                if (Math.Abs(layers[j].Z - layers[idx].Z) <= _opt.ZTol) return false;
            }
            return true;
        }

        private List<Feature> MergeSameSpec(List<Feature> raw)
        {
            List<Feature> result = new List<Feature>();
            foreach (Feature f in raw)
            {
                Feature same = null;
                foreach (Feature e in result)
                {
                    if (e.Kind != f.Kind || e.RuleKey != f.RuleKey) continue;
                    if (Math.Abs(e.Dia - f.Dia) > _opt.RadiusTol(f.Dia) * 2) continue;
                    if (Math.Abs(e.Z - f.Z) > _opt.ZTol) continue;
                    if (Math.Abs(e.Depth - f.Depth) > _opt.ZTol) continue;
                    if (_opt.UseLevels && e.Level > 0 && f.Level > 0 && e.Level != f.Level) continue;
                    same = e; break;
                }
                if (same == null)
                {
                    f.Count = 1;
                    f.ShapeBucket = "孔数" + Buckets.Count(1) + "/孔径" + Buckets.Dia(f.Dia);
                    result.Add(f);
                }
                else
                {
                    same.Count++;
                    same.Points.AddRange(f.Points);
                    // 组内证据取较保守的一条
                    if (f.Confidence < same.Confidence) { same.Confidence = f.Confidence; same.Evidence = f.Evidence; }
                    same.ShapeBucket = "孔数" + Buckets.Count(same.Count) + "/孔径" + Buckets.Dia(same.Dia);
                }
            }
            foreach (Feature f in result)
                if (f.Count >= 3) { f.Confidence = Clamp(f.Confidence + 0.02); f.Evidence += ",同规格" + f.Count + "孔"; }
            return result;
        }

        /// <summary>矩形栅格 / 圆周阵列规律：给置信度加成并写进证据，便于人一眼看出是阵列孔。</summary>
        private void DetectArray(Feature f)
        {
            if (f.Count < 3 || f.Points.Count < 3) return;
            List<double> xs = Distinct(f.Points, true);
            List<double> ys = Distinct(f.Points, false);
            if (xs.Count >= 2 && ys.Count >= 2 && f.Points.Count >= 4 &&
                f.Points.Count >= 0.8 * xs.Count * ys.Count)
            {
                double dx = UniformSpacing(xs), dy = UniformSpacing(ys);
                if (dx > 0 && dy > 0)
                {
                    f.Evidence += ",矩形阵列" + xs.Count + "x" + ys.Count;
                    f.Note += "；矩形阵列 " + xs.Count + "×" + ys.Count + "，间距 " + Csv.N(dx) + "×" + Csv.N(dy);
                    f.Confidence = Clamp(f.Confidence + 0.03);
                    _rep.ArrayGroupCount++;
                    return;
                }
            }
            // 圆周阵列：点到质心距离一致，角度近似等分
            double cx = 0, cy = 0;
            foreach (Mastercam.Math.Point3D p in f.Points) { cx += p.x; cy += p.y; }
            cx /= f.Points.Count; cy /= f.Points.Count;
            double r0 = -1; bool equalR = true;
            foreach (Mastercam.Math.Point3D p in f.Points)
            {
                double r = Math.Sqrt((p.x - cx) * (p.x - cx) + (p.y - cy) * (p.y - cy));
                if (r0 < 0) r0 = r;
                else if (Math.Abs(r - r0) > Math.Max(0.1, r0 * 0.02)) { equalR = false; break; }
            }
            if (equalR && r0 > 0.5 && f.Points.Count >= 4)
            {
                f.Evidence += ",圆周阵列" + f.Points.Count + "孔";
                f.Note += "；圆周阵列 " + f.Points.Count + " 孔，节圆 D" + Csv.N(2 * r0);
                f.Confidence = Clamp(f.Confidence + 0.03);
                _rep.ArrayGroupCount++;
            }
        }

        private static string Key2(long x, long y)
        {
            return x.ToString(CultureInfo.InvariantCulture) + "|" + y.ToString(CultureInfo.InvariantCulture);
        }

        private static List<double> Distinct(List<Mastercam.Math.Point3D> pts, bool xAxis)
        {
            List<double> v = new List<double>();
            foreach (Mastercam.Math.Point3D p in pts) v.Add(xAxis ? p.x : p.y);
            v.Sort();
            List<double> d = new List<double>();
            double sum = 0; int n = 0;
            for (int i = 0; i < v.Count; i++)
            {
                // 以"当前组均值"为基准做单维聚类；注意判断条件是 n>0（组内已有元素），不是 d.Count>0
                if (n > 0 && Math.Abs(v[i] - (sum / n)) > 0.1)
                { d.Add(sum / n); sum = 0; n = 0; }
                sum += v[i]; n++;
            }
            if (n > 0) d.Add(sum / n);
            return d;
        }

        private static double UniformSpacing(List<double> d)
        {
            if (d.Count < 2) return -1;
            double avg = (d[d.Count - 1] - d[0]) / (d.Count - 1);
            if (avg <= 0.001) return -1;
            for (int i = 1; i < d.Count; i++)
                if (Math.Abs((d[i] - d[i - 1]) - avg) > avg * 0.15) return -1;
            return avg;
        }

        // ------------------------------------------------------------------
        // 3. 链 → 轮廓 / 飞面
        // ------------------------------------------------------------------

        private List<Feature> RecognizeChains(List<ChainDet> chains, List<CircleDet> circles)
        {
            List<Feature> result = new List<Feature>();
            if (chains == null) return result;
            _rep.ChainCount = chains.Count;

            // 按 Z 层（或图层）分组，避免不同高度的外形互相干扰
            Dictionary<string, List<ChainDet>> groups = new Dictionary<string, List<ChainDet>>();
            foreach (ChainDet ch in chains)
            {
                if (ch == null) continue;
                if (ch.IsCircleLike) { _rep.ChainSkippedAsCircle++; continue; }
                string k = _opt.UseLevels && ch.Level > 0 ? "L" + ch.Level : "Z" + Math.Round(ch.Z / 0.5).ToString(CultureInfo.InvariantCulture);
                if (!groups.ContainsKey(k)) groups[k] = new List<ChainDet>();
                groups[k].Add(ch);
            }

            foreach (KeyValuePair<string, List<ChainDet>> kv in groups)
            {
                List<ChainDet> closed = new List<ChainDet>();
                foreach (ChainDet ch in kv.Value) if (ch.IsClosed && Math.Abs(ch.Area) > 0.001) closed.Add(ch);
                closed.Sort(delegate (ChainDet a, ChainDet b) { return Math.Abs(b.Area).CompareTo(Math.Abs(a.Area)); });
                ChainDet outline = closed.Count > 0 ? closed[0] : null;

                foreach (ChainDet ch in kv.Value)
                {
                    double area = Math.Abs(ch.Area);
                    Feature f;
                    if (ch == outline)
                    {
                        f = NewFeature(FeatureKind.Outline, "外形轮廓", 0, 0, ch.Z, 0);
                        f.RuleKey = "外形轮廓";
                        f.Confidence = Clamp(0.82 + (closed.Count == 1 ? 0.03 : 0));
                        f.Note = "同层面积最大闭合链（" + kv.Key + "）";
                        f.Evidence = "同层最大闭合链,面积" + Csv.N(area);
                        _rep.OutlineCount++;
                    }
                    else if (ch.IsClosed)
                    {
                        f = NewFeature(FeatureKind.Pocket, "型腔/凹槽", 0, 0, ch.Z, 0);
                        f.RuleKey = "型腔";
                        bool inside = outline != null && outline.Contains(ch);
                        f.Confidence = Clamp(0.72 + (inside ? 0.06 : 0));
                        f.Note = "闭合内轮廓" + (inside ? "，位于同层外形内部" : "") + "；请确认底面与余量";
                        f.Evidence = "闭合内轮廓" + (inside ? ",在外形内部" : "");
                        _rep.PocketCount++;
                    }
                    else
                    {
                        f = NewFeature(FeatureKind.OpenContour, "开放轮廓", 0, 0, ch.Z, 0);
                        f.RuleKey = "开放轮廓";
                        f.Confidence = 0.65;
                        f.Note = "开放链，可能为开口槽/局部修形";
                        f.Evidence = "开放链";
                        _rep.OpenContourCount++;
                    }
                    f.Area = area;
                    f.Perimeter = Math.Abs(ch.Perimeter);
                    f.Depth = Math.Abs(ch.Depth);
                    f.Dia = Math.Sqrt(4.0 * area / Math.PI); // 等效直径，仅用于选刀
                    f.Count = 1;
                    f.Level = ch.Level;
                    f.ChainIndexes = new int[] { ch.Index };
                    f.Family = ch.IsClosed ? "闭合轮廓" : "开放轮廓";
                    f.ShapeBucket = ch.IsClosed
                        ? "面积" + Buckets.Area(area) + "/深" + Buckets.Depth(f.Depth)
                        : "链" + Buckets.Count(1) + "/深" + Buckets.Depth(f.Depth);
                    result.Add(f);
                }

                // 飞面候选：最大闭合链面积足够大时给出一条低置信度方案（不自动勾选）
                if (outline != null && Math.Abs(outline.Area) >= _opt.PlaneMinArea)
                {
                    Feature pl = NewFeature(FeatureKind.Plane, "飞面", 0, 0, outline.Z, Math.Sqrt(4.0 * Math.Abs(outline.Area) / Math.PI));
                    pl.RuleKey = "飞面";
                    pl.Confidence = 0.62;
                    pl.Area = Math.Abs(outline.Area);
                    pl.Perimeter = Math.Abs(outline.Perimeter);
                    pl.Count = 1;
                    pl.Level = outline.Level;
                    pl.ChainIndexes = new int[] { outline.Index };
                    pl.Family = "平面";
                    pl.ShapeBucket = "面积" + Buckets.Area(pl.Area);
                    pl.Note = "由最大闭合链包围盒推得；需人工确认毛坯顶面、余量与飞面刀直径";
                    pl.Evidence = "最大闭合链包围盒";
                    result.Add(pl);
                    _rep.PlaneCount++;
                }
            }
            return result;
        }

        // ------------------------------------------------------------------
        // 4. 置信度与工具
        // ------------------------------------------------------------------

        private double ScoreCircle(List<CircleDet> cs, bool depthKnown)
        {
            if (cs == null || cs.Count == 0) return 0.5;
            CircleDet c = cs[0];
            double baseScore;
            if (c.SingleFullEntity) baseScore = 0.92;
            else if (c.Coverage >= 359.9 && c.Segments <= 4 && c.CenterSpread <= 0.01) baseScore = 0.90;
            else if (c.Coverage >= 359.0) baseScore = 0.85;
            else baseScore = 0.78;

            if (c.CenterSpread > 0.02) baseScore -= 0.08;
            else if (c.CenterSpread > 0.005) baseScore -= 0.03;
            if (c.SameLevelColor && c.Segments > 1) baseScore += 0.02;
            if (depthKnown) baseScore += 0.04; else baseScore -= 0.06;
            return Clamp(baseScore);
        }

        private string EvidenceOf(List<CircleDet> cs, bool depthKnown)
        {
            if (cs == null || cs.Count == 0) return "无几何证据";
            CircleDet c = cs[0];
            string s = c.SingleFullEntity ? "单实体整圆" :
                       ("多段弧合并" + c.Segments + "段/覆盖" + c.Coverage.ToString("0.0", CultureInfo.InvariantCulture) + "°");
            if (c.SameLevelColor && c.Segments > 1) s += ",同层同色";
            if (c.CenterSpread > 0.005) s += ",圆心散布" + c.CenterSpread.ToString("0.000", CultureInfo.InvariantCulture);
            s += depthKnown ? ",Z层深度已知" : ",深度未知";
            return s;
        }

        private static double Clamp(double v)
        {
            if (v < 0.35) return 0.35;
            if (v > 0.97) return 0.97;
            return Math.Round(v, 2);
        }

        private static Feature NewFeature(FeatureKind kind, string name, double x, double y, double z, double dia)
        {
            Feature f = new Feature();
            f.Kind = kind; f.KindName = name;
            f.X = x; f.Y = y; f.Z = z; f.Dia = dia;
            f.Count = 1; f.Confidence = 0.7; f.Note = ""; f.RuleKey = name;
            f.Evidence = "";
            return f;
        }

        /// <summary>相对容差匹配底孔表，避免大规格用绝对容差误匹配。</summary>
        private string MatchTapDrill(double dia)
        {
            for (int i = 0; i < TapDrills.Length; i++)
            {
                double tol = Math.Max(0.08, dia * 0.02);
                if (Math.Abs(TapDrills[i] - dia) <= tol) return TapNames[i];
            }
            return null;
        }
    }
}
