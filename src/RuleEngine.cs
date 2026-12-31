using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Mastercam.Database;
using Mastercam.Support;

namespace McAutoPath
{
    /// <summary>
    /// 工艺决策：默认规则表 + 材料表算 S/F + 历史学习规则（SampleMiner 统计结果）。
    /// 纪律：样本数 &lt; 20 或置信度 &lt; 0.8 的学习规则只作参考，不允许自动执行。
    /// </summary>
    public class RuleEngine
    {
        private readonly string _root;
        private readonly List<FeatureRule> _rules = new List<FeatureRule>();
        private readonly List<MaterialInfo> _materials = new List<MaterialInfo>();
        private readonly Dictionary<string, LearnedRule> _learned = new Dictionary<string, LearnedRule>();
        public List<string> Log = new List<string>();

        public RuleEngine(string root)
        {
            _root = root;
            Reload();
        }

        public List<MaterialInfo> Materials { get { return _materials; } }
        public int LearnedCount { get { return _learned.Count; } }

        public void Reload()
        {
            _rules.Clear(); _materials.Clear(); _learned.Clear(); Log.Clear();
            LoadRules(Path.Combine(_root, "Rules\\feature_rules.csv"));
            LoadMaterials(Path.Combine(_root, "Rules\\material.csv"));
            LoadLearned(Path.Combine(_root, "Rules\\learned_rules.csv"));
        }

        private void LoadRules(string path)
        {
            if (!File.Exists(path)) { Log.Add("缺少规则表：" + path); return; }
            string[] lines = File.ReadAllLines(path, Encoding.UTF8);
            for (int i = 1; i < lines.Length; i++)
            {
                if (lines[i].Trim().Length == 0) continue;
                string[] c = Csv.Split(lines[i]);
                if (c.Length < 7) continue;
                FeatureRule r = new FeatureRule();
                r.Key = c[0].Trim();
                r.MinDia = Csv.D(c[1]); r.MaxDia = Csv.D(c[2]);
                r.OpType = c[3].Trim(); r.ToolTypeId = c[4].Trim();
                r.ToolDiaRule = c[5].Trim(); r.Stock = Csv.D(c[6]);
                r.Note = c.Length > 7 ? c[7].Trim() : "";
                _rules.Add(r);
            }
            Log.Add("默认规则：" + _rules.Count + " 条");
        }

        private void LoadMaterials(string path)
        {
            if (!File.Exists(path)) { Log.Add("缺少材料表：" + path); return; }
            string[] lines = File.ReadAllLines(path, Encoding.UTF8);
            for (int i = 1; i < lines.Length; i++)
            {
                if (lines[i].Trim().Length == 0) continue;
                string[] c = Csv.Split(lines[i]);
                if (c.Length < 4) continue;
                MaterialInfo m = new MaterialInfo();
                m.Name = c[0].Trim(); m.Vc = Csv.D(c[1]); m.Fz = Csv.D(c[2]); m.Flutes = Csv.I(c[3]);
                _materials.Add(m);
            }
            Log.Add("材料：" + _materials.Count + " 种");
        }

        private void LoadLearned(string path)
        {
            if (!File.Exists(path)) { Log.Add("尚无学习规则（先用默认规则；采集历史程序后可刷新）"); return; }
            string[] lines = File.ReadAllLines(path, Encoding.UTF8);
            for (int i = 1; i < lines.Length; i++)
            {
                if (lines[i].Trim().Length == 0) continue;
                string[] c = Csv.Split(lines[i]);
                if (c.Length < 9) continue;
                LearnedRule r = new LearnedRule();
                r.Family = c[0].Trim(); r.Bucket = c[1].Trim();
                r.Samples = Csv.I(c[2]); r.OpType = c[3].Trim();
                r.Confidence = Csv.D(c[4]); r.ToolTypeId = c[5].Trim();
                r.DiaBand = c[6].Trim(); r.RefS = Csv.I(c[7]); r.RefF = Csv.D(c[8]);
                if (r.OpType == "TapRight" || r.OpType == "Tap") r.OpType = "Tap";
                _learned[r.Family + "|" + r.Bucket] = r;
            }
            int good = 0;
            foreach (LearnedRule r in _learned.Values) if (r.IsAuthoritative) good++;
            Log.Add("历史学习规则：" + _learned.Count + " 档，其中可自动执行 " + good + " 档（样本≥20 且置信度≥0.8）");
        }

        /// <summary>把 SampleMiner 的统计结果同步为学习规则库。</summary>
        public string RefreshLearnedFromMiner()
        {
            string src = @"D:\MastercamDev\SampleMiner\out\规则草案.csv";
            string dst = Path.Combine(_root, "Rules\\learned_rules.csv");
            if (!File.Exists(src)) return "没有找到统计结果：" + src + "（先在 SampleMiner 里采集并跑 learn_rules.ps1）";
            File.Copy(src, dst, true);
            Reload();
            return "已同步历史学习规则：" + src + " → " + dst + "（" + _learned.Count + " 档）";
        }

        public MaterialInfo FindMaterial(string name)
        {
            foreach (MaterialInfo m in _materials) if (m.Name == name) return m;
            return _materials.Count > 0 ? _materials[0] : new MaterialInfo { Name = "45#", Vc = 120, Fz = 0.08, Flutes = 4 };
        }

        public List<PlanItem> BuildPlan(List<Feature> features, string materialName)
        {
            Tool[] tools = SafeGetTools();
            if (tools == null || tools.Length == 0) Log.Add("当前文件读不到刀具：配刀按建议值给出，生成前需从刀具库添加");

            int nextNo = 1;
            foreach (Tool t in tools) if (t != null && t.Number >= nextNo) nextNo = t.Number + 1;

            MaterialInfo mat = FindMaterial(materialName);
            List<PlanItem> list = new List<PlanItem>();
            foreach (Feature f in features) list.Add(BuildOne(f, mat, tools, ref nextNo));
            return list;
        }

        private PlanItem BuildOne(Feature f, MaterialInfo mat, Tool[] tools, ref int nextNo)
        {
            FeatureRule rule = MatchRule(f);
            double wantDia = ResolveDia(rule.ToolDiaRule, f);

            PlanItem p = new PlanItem();
            p.Feature = f;
            p.OpType = rule.OpType;
            p.ToolTypeId = rule.ToolTypeId;
            p.ToolDia = wantDia;
            p.Stock = rule.Stock;
            p.Source = "默认规则库";
            p.Confidence = f.Confidence;
            p.Status = "待确认";
            p.Note = rule.Note;

            // 深径比 > 3 自动改啄钻（规则表备注里写明，这里硬编码为工艺纪律）
            if (p.OpType == "Drill" && f.Depth > 0 && f.Dia > 0 && f.Depth / f.Dia > 3)
            { p.OpType = "PeckDrill"; p.Note = "深径比 " + Csv.N(f.Depth / f.Dia) + " > 3，自动改啄钻"; }

            // 历史学习：用"算出的刀具直径"重算几何档，保证与 learn_rules.ps1 的分档口径一致
            string bucket = f.Family == "孔系"
                ? "孔数" + Buckets.Count(f.Count) + "/孔径" + Buckets.Dia(wantDia)
                : f.ShapeBucket;
            LearnedRule lr;
            if (_learned.TryGetValue(f.Family + "|" + bucket, out lr))
            {
                if (lr.IsAuthoritative)
                {
                    p.OpType = lr.OpType;
                    p.ToolTypeId = lr.ToolTypeId;
                    p.ToolDia = BandMid(lr.DiaBand, wantDia);
                    p.Source = "历史学习(自动)";
                    p.Confidence = Math.Min(1.0, f.Confidence * lr.Confidence);
                    p.Note = "历史程序 " + lr.Samples + " 条样本，置信度 " + Csv.N(lr.Confidence);
                }
                else
                {
                    p.Source = "默认规则(学习仅参考)";
                    p.Note = "该档历史样本 " + lr.Samples + " 条/置信度 " + Csv.N(lr.Confidence) +
                             "，不足自动执行门槛；参考 S=" + lr.RefS + " F=" + Csv.N(lr.RefF) +
                             "（当前按默认规则）";
                    p.Status = lr.Confidence >= 0.5 && lr.Confidence < 0.8 ? "需人工二选一" : "待确认";
                }
            }

            // 配刀：优先同类型最接近，其次任意最接近
            p.ToolRef = FindTool(tools, p.ToolTypeId, p.ToolDia);
            if (p.ToolRef != null)
            {
                p.ToolName = p.ToolRef.Name;
                p.ToolDia = p.ToolRef.Diameter;
                p.ToolNumber = p.ToolRef.Number;
            }
            else
            {
                p.ToolName = "建议 " + p.ToolTypeId + " D" + Csv.N(p.ToolDia) + "（文件中无此刀）";
                p.ToolNumber = nextNo++;
                p.Note += "；刀具缺失，需从刀具库添加后才能自动生成";
            }

            int flutes = p.ToolRef != null && p.ToolRef.Flutes > 0 ? p.ToolRef.Flutes : mat.Flutes;
            if (flutes < 1) flutes = 2;
            double d = p.ToolDia > 0.1 ? p.ToolDia : 10;
            // 材料表的 Vc 基准是硬质合金立铣；钻/攻丝/面铣按刀具类型折减，避免直接套用导致断刀
            double vc = mat.Vc * VcFactor(p.ToolTypeId);
            int s = (int)(1000.0 * vc / (Math.PI * d));
            int sCap = p.OpType == "Tap" ? 800 : (p.ToolTypeId == "Drill" || p.ToolTypeId == "TapRight" ? 3500 : 12000);
            if (s < 100) s = 100;
            if (s > sCap) s = sCap;

            double feed;
            if (p.OpType == "Tap")
                feed = TapPitch(d) * s;                 // 攻丝：F = 螺距 × S
            else
                feed = mat.Fz * flutes * s;              // 铣/钻：F = fz × 刃数 × S
            if (feed < 20) feed = 20;
            if (feed > 5000) feed = 5000;
            p.Spindle = s;
            p.Feed = Math.Round(feed, 0);
            p.Plunge = Math.Round(feed * (p.OpType == "Tap" ? 0.9 : 0.4), 0);

            // 置信度低的不默认勾选，遵守"人工只做确认"的安全线
            p.Selected = p.ToolRef != null && p.Confidence >= 0.8 && p.Source != "默认规则(学习仅参考)";
            return p;
        }

        /// <summary>读刀具库。Mastercam 底层是原生 DLL，异常状态可能抛损坏状态异常，单独兜住避免插件拖垮主程序。</summary>
        [System.Runtime.ExceptionServices.HandleProcessCorruptedStateExceptions]
        private static Tool[] SafeGetTools()
        {
            try { return SearchManager.GetTools(); }
            catch { return new Tool[0]; }
        }

        private FeatureRule MatchRule(Feature f)
        {
            FeatureRule fallback = null;
            foreach (FeatureRule r in _rules)
            {
                if (r.Key != f.RuleKey) continue;
                if (fallback == null) fallback = r;
                if (f.Dia >= r.MinDia && f.Dia <= r.MaxDia) return r;
            }
            if (fallback != null) return fallback;
            return new FeatureRule
            {
                Key = f.RuleKey, MinDia = 0, MaxDia = 100000, OpType = "Contour",
                ToolTypeId = "EndMill", ToolDiaRule = "NEAREST:10", Stock = 0.3, Note = "无匹配规则，用通用值"
            };
        }

        private static double ResolveDia(string rule, Feature f)
        {
            if (string.IsNullOrEmpty(rule)) return 10;
            string r = rule.Trim().ToUpperInvariant();
            if (r == "SAME") return f.Dia > 0 ? f.Dia : 10;
            if (r == "HALF") return Math.Max(2, f.Dia > 0 ? f.Dia * 0.5 : 8);
            if (r == "MINOR") return Math.Max(2, f.Dia > 0 ? f.Dia * 0.8 : 8);
            if (r.StartsWith("FIXED:")) return Csv.D(r.Substring(6));
            if (r.StartsWith("NEAREST:")) return Csv.D(r.Substring(8));
            return 10;
        }

        private static double BandMid(string band, double fallback)
        {
            if (string.IsNullOrEmpty(band)) return fallback;
            string b = band.Trim();
            if (b.StartsWith(">")) { double v = Csv.D(b.Substring(1)); return v > 0 ? v * 1.2 : fallback; }
            if (b.StartsWith("<")) { double v = Csv.D(b.Substring(1)); return v > 0 ? v * 0.8 : fallback; }
            string[] parts = b.Split('-');
            if (parts.Length == 2)
            {
                double a = Csv.D(parts[0].Replace("k", "000").Replace("K", "000"));
                double c = Csv.D(parts[1].Replace("k", "000").Replace("K", "000"));
                if (a > 0 && c > a) return (a + c) / 2;
            }
            return fallback;
        }

        private static double VcFactor(string toolTypeId)
        {
            if (toolTypeId == "Drill" || toolTypeId == "SpotDrill" || toolTypeId == "CenterDrill" ||
                toolTypeId == "BradPointDrill" || toolTypeId == "Reamer" || toolTypeId == "TapRight" || toolTypeId == "TapLeft")
                return 0.30;
            if (toolTypeId == "FaceMill") return 0.85;
            return 1.0;
        }

        /// <summary>公制粗牙螺距，按底孔直径就近取值（攻丝 F = 螺距 × S）。</summary>
        private static double TapPitch(double dia)
        {
            double[] drills = { 2.5, 3.3, 4.2, 5.0, 6.8, 8.5, 10.2, 12.0, 14.0, 17.5, 21.0 };
            double[] pitches = { 0.5, 0.7, 0.8, 1.0, 1.25, 1.5, 1.75, 2.0, 2.0, 2.5, 3.0 };
            int best = 0;
            double diff = double.MaxValue;
            for (int i = 0; i < drills.Length; i++)
                if (Math.Abs(drills[i] - dia) < diff) { diff = Math.Abs(drills[i] - dia); best = i; }
            return pitches[best];
        }

        private static Tool FindTool(Tool[] tools, string typeId, double wantDia)
        {
            Tool best = null;
            double bestDiff = double.MaxValue;
            foreach (Tool t in tools)
            {
                if (t == null) continue;
                double diff = Math.Abs(t.Diameter - wantDia);
                bool sameType = t.ToolTypeID.ToString().Equals(typeId, StringComparison.OrdinalIgnoreCase);
                double score = diff + (sameType ? 0 : 1000);
                if (score < bestDiff) { bestDiff = score; best = t; }
            }
            return best;
        }
    }
}
