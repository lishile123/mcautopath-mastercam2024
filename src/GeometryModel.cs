using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace McAutoPath
{
    /// <summary>历史学习规则的分档函数，与 SampleMiner/learn_rules.ps1 保持一致。</summary>
    public static class Buckets
    {
        public static string Depth(double d)
        {
            if (d <= 0.001) return "无深度";
            if (d <= 5) return "0-5";
            if (d <= 20) return "5-20";
            if (d <= 60) return "20-60";
            return "60+";
        }
        public static string Area(double a)
        {
            if (a <= 0.001) return "-";
            if (a < 100) return "<100";
            if (a < 1000) return "100-1k";
            if (a < 10000) return "1k-10k";
            return ">10k";
        }
        public static string Count(int n)
        {
            if (n <= 1) return "1";
            if (n <= 4) return "2-4";
            if (n <= 10) return "5-10";
            return ">10";
        }
        public static string Dia(double d)
        {
            if (d <= 0.001) return "-";
            if (d < 3) return "<3";
            if (d < 6) return "3-6";
            if (d < 12) return "6-12";
            if (d < 20) return "12-20";
            if (d < 40) return "20-40";
            return ">40";
        }
    }

    /// <summary>
    /// 识别层的纯数据模型。刻意不引用任何 Mastercam 命名空间：
    /// 这样识别算法可以脱离 Mastercam 主程序，用合成几何做离线回归测试。
    /// </summary>

    /// <summary>一条圆弧实体（从 ArcGeometry.Arc3D 转换而来）。</summary>
    public class ArcSeg
    {
        public double X;
        public double Y;
        public double Z;
        public double R;
        public double StartAngle;   // 度，可超出 [0,360)
        public double EndAngle;     // 度
        public int Level;
        public int Color;
        public int LineStyle;
        public bool Blanked;
        public int EntityId;

        /// <summary>真正的角度跨度（逆时针），正确处理跨 0° 与完整圆。</summary>
        public double Sweep
        {
            get
            {
                double d = EndAngle - StartAngle;
                while (d < 0) d += 360.0;
                while (d >= 360.0) d -= 360.0;
                // Mastercam 用 Start==End 表示一个完整圆
                if (Math.Abs(d) < 1e-6) return 360.0;
                return d;
            }
        }

        public bool IsFullCircleEntity
        {
            get { return Math.Abs(EndAngle - StartAngle) < 1e-6; }
        }
    }

    /// <summary>由一段或多段圆弧合并出的整圆。</summary>
    public class CircleDet
    {
        public double X;
        public double Y;
        public double Z;
        public double R;
        public int Segments;
        public double Coverage;      // 角度并集覆盖度数
        public double CenterSpread;  // 参与合并各段圆心的最大偏移
        public double RadiusSpread;
        public int Level;
        public int Color;
        public bool SingleFullEntity;
        public bool SameLevelColor;
    }

    /// <summary>链的抽象描述（Chain 的只读投影）。</summary>
    public class ChainDet
    {
        public int Index;
        public bool IsClosed;
        public double Area;
        public double Perimeter;
        public double Depth;
        public double Z;
        public int Level;
        public double MinX, MaxX, MinY, MaxY;
        public int CurveCount;
        public bool IsCircleLike;   // 链本身就是一个整圆，应当被孔系吸收，不再作为轮廓
        public double CircleR;
        public double CircleX, CircleY;

        public bool Contains(ChainDet other)
        {
            return MinX <= other.MinX + 0.001 && MaxX >= other.MaxX - 0.001 &&
                   MinY <= other.MinY + 0.001 && MaxY >= other.MaxY - 0.001 &&
                   Area > other.Area + 0.001;
        }
    }

    /// <summary>识别参数。改这些值不用重新编译算法，界面/配置可注入。</summary>
    public class ScanOptions
    {
        public double XyTol = 0.05;        // 圆心聚类容差（欧氏）
        public double ZTol = 0.05;         // Z 分层容差
        public double RTol = 0.02;         // 半径容差
        public double RTolRelative = 0.005;// 半径容差中随半径放大的比例
        public double AngleTol = 2.0;      // 弧段端点衔接容差（度）
        public double CoverageMin = 358.0;// 判定整圆所需的最小角度覆盖
        public double ChamferRatioMin = 0.5; // |ΔR/ΔZ| 在此范围视为锥面倒角
        public double ChamferRatioMax = 2.0;
        public double ChamferMaxZ = 3.0;   // 锥面倒角的最大 Z 差
        public double PlaneMinArea = 400;  // 飞面候选的最小面积
        public bool UseLevels = true;      // 启用图层/颜色一致性证据
        public bool IgnoreBlanked = true;  // 忽略被隐藏的实体

        public double RadiusTol(double r)
        {
            return Math.Min(0.25, Math.Max(RTol, r * RTolRelative));
        }

        public static ScanOptions Default { get { return new ScanOptions(); } }

        public string Describe()
        {
            return "XY≤" + Num(XyTol) + " Z≤" + Num(ZTol) + " R≤" + Num(RTol) +
                   "(相对" + Num(RTolRelative) + ") 覆盖≥" + Num(CoverageMin) + "°";
        }

        private static string Num(double v) { return v.ToString("0.###", CultureInfo.InvariantCulture); }
    }

    /// <summary>识别诊断报告：把"为什么没识别出来"量化出来。</summary>
    public class ScanReport
    {
        public int GeometryCount;
        public int ArcSegCount;
        public int ArcIgnoredBlanked;
        public int ArcIgnoredCenterline;
        public int ArcGroupCount;
        public int CircleCount;
        public int SingleEntityCircles;
        public int MergedCircles;
        public int RejectedArcGroups;      // 非整圆的弧组（倒角/圆角）
        public double RejectedMaxCoverage; // 被丢弃组里覆盖最大的一组，用来调 CoverageMin
        public double MaxCenterSpread;
        public int LevelCount;
        public string LevelHistogram = "";
        public int HoleGroupCount;
        public int HolePointCount;
        public int CounterboreCount;
        public int TapHoleCount;
        public int ChamferCount;
        public int ArrayGroupCount;
        public int ChainCount;
        public int ChainSkippedAsCircle;
        public int OutlineCount;
        public int PocketCount;
        public int OpenContourCount;
        public int PlaneCount;
        public int LowConfidenceCount;
        public double ElapsedMs;
        public List<string> Warnings = new List<string>();

        public string Text()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("识别诊断（" + new ScanOptions().Describe() + "）");
            sb.AppendLine("  几何 " + GeometryCount + " → 有效弧段 " + ArcSegCount +
                          "（忽略隐藏 " + ArcIgnoredBlanked + " / 中心线 " + ArcIgnoredCenterline + "）");
            sb.AppendLine("  弧组 " + ArcGroupCount + " → 整圆 " + CircleCount +
                          "（单实体 " + SingleEntityCircles + " / 多段合并 " + MergedCircles + "）" +
                          "；丢弃 " + RejectedArcGroups + " 组（最大覆盖 " +
                          RejectedMaxCoverage.ToString("0.0", CultureInfo.InvariantCulture) + "°）");
            sb.AppendLine("  合并圆心最大散布 " + MaxCenterSpread.ToString("0.000", CultureInfo.InvariantCulture) +
                          "；图层 " + LevelCount + " 个 " + LevelHistogram);
            sb.AppendLine("  孔组 " + HoleGroupCount + " 条 / 孔位 " + HolePointCount +
                          "（沉孔台阶 " + CounterboreCount + " / 螺纹底孔 " + TapHoleCount +
                          " / 锥面倒角 " + ChamferCount + " / 阵列规律 " + ArrayGroupCount + "）");
            sb.AppendLine("  链 " + ChainCount + "（圆形链去重跳过 " + ChainSkippedAsCircle + "）→ 外形 " + OutlineCount +
                          " / 型腔 " + PocketCount + " / 开放 " + OpenContourCount + " / 飞面候选 " + PlaneCount);
            sb.AppendLine("  低置信度(<0.8) " + LowConfidenceCount + " 条；耗时 " +
                          ElapsedMs.ToString("0.0", CultureInfo.InvariantCulture) + " ms");
            if (Warnings.Count > 0) foreach (string w in Warnings) sb.AppendLine("  [!] " + w);
            return sb.ToString();
        }
    }
}
