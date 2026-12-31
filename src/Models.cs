using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Mastercam.Database;
using Mastercam.Math;

namespace McAutoPath
{
    /// <summary>特征类型：与 Rules/feature_rules.csv 的"特征"列对应。</summary>
    public enum FeatureKind
    {
        Hole,          // 直孔（通孔/盲孔）
        Counterbore,   // 沉孔 / 台阶孔
        TapHole,       // 螺纹底孔
        Outline,       // 外形轮廓
        Pocket,        // 型腔 / 凹槽
        OpenContour,   // 开放轮廓
        Plane,         // 飞面
        Unknown
    }

    /// <summary>识别出来的一个特征（或一组同规格孔）。只读结果，不写 Mastercam。</summary>
    public class Feature
    {
        public string Id;
        public FeatureKind Kind;
        public string KindName;
        public double X;
        public double Y;
        public double Z;
        public double Dia;         // 孔径 / 轮廓等效直径
        public double Depth;
        public double Area;
        public double Perimeter;
        public int Count;          // 同规格特征数量（孔组）
        public double Confidence;  // 识别置信度
        public string Note;
        public List<Point3D> Points = new List<Point3D>();
        public Chain[] Chains;
        public string Family;      // 历史学习用的特征族
        public string ShapeBucket; // 历史学习用的几何档
        public string RuleKey;     // 默认规则表查表键
        public int Level;          // 图层（识别证据 / 同规格合并的一致性条件）
        public int Color;          // 颜色（识别证据）
        public string Evidence;    // 可解释的识别证据链，供诊断与备注展示
        public int[] ChainIndexes; // 对应的原始链序号，由 FeatureScanner 回填为 Chains
    }

    /// <summary>一条加工方案：特征 + 配刀 + 参数，界面上可勾选、可改。</summary>
    public class PlanItem
    {
        public bool Selected;
        public Feature Feature;
        public string OpType;      // Drill / PeckDrill / Tap / CircleMill / Contour / Pocket / Facing
        public string ToolTypeId;  // EndMill / Drill / TapRight / FaceMill ...
        public string ToolName;
        public double ToolDia;
        public int ToolNumber;
        public int Spindle;
        public double Feed;
        public double Plunge;
        public double Stock;
        public string Source;      // 默认规则库 / 历史学习 / 人工
        public double Confidence;
        public string Status;
        public Tool ToolRef;       // 文件中实际可用的刀具（null 表示要人工添加）
        public string Note;
    }

    public class FeatureRule
    {
        public string Key;
        public double MinDia;
        public double MaxDia;
        public string OpType;
        public string ToolTypeId;
        public string ToolDiaRule;   // SAME / HALF / NEAREST / FIXED:63 / MINOR
        public double Stock;
        public string Note;
    }

    public class MaterialInfo
    {
        public string Name;
        public double Vc;
        public double Fz;
        public int Flutes;
    }

    public class LearnedRule
    {
        public string Family;
        public string Bucket;
        public int Samples;
        public string OpType;
        public double Confidence;
        public string ToolTypeId;
        public string DiaBand;
        public int RefS;
        public double RefF;
        public bool IsAuthoritative { get { return Samples >= 20 && Confidence >= 0.8; } }
    }

    /// <summary>极简 CSV 工具：支持带引号字段，避免引入第三方库。</summary>
    public static class Csv
    {
        public static string[] Split(string line)
        {
            List<string> cells = new List<string>();
            StringBuilder cur = new StringBuilder();
            bool quoted = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"')
                {
                    if (quoted && i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; }
                    else quoted = !quoted;
                }
                else if (c == ',' && !quoted) { cells.Add(cur.ToString()); cur.Length = 0; }
                else cur.Append(c);
            }
            cells.Add(cur.ToString());
            return cells.ToArray();
        }

        public static string Cell(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ");
            if (s.IndexOf(',') >= 0 || s.IndexOf('"') >= 0)
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            return s;
        }

        public static double D(string s)
        {
            double v;
            if (double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out v)) return v;
            return 0;
        }

        public static int I(string s)
        {
            int v;
            if (int.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out v)) return v;
            return 0;
        }

        public static string N(double v)
        {
            return v.ToString("0.###", CultureInfo.InvariantCulture);
        }
    }
}
