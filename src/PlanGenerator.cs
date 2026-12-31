using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Mastercam.Database;
using Mastercam.Database.Types;
using Mastercam.IO;
using Mastercam.Math;
using Mastercam.Operations;
using Mastercam.Support;

namespace McAutoPath
{
    /// <summary>按清单生成刀路 + 上机前自检 + 方案导出。默认只允许生成高置信度的孔系刀路。</summary>
    public class PlanGenerator
    {
        private readonly string _root;

        public PlanGenerator(string root) { _root = root; }

        public string OutDir
        {
            get
            {
                string d = Path.Combine(_root, "out");
                if (!Directory.Exists(d)) Directory.CreateDirectory(d);
                return d;
            }
        }

        /// <summary>生成勾选刀路。返回可读报告。</summary>
        public string Generate(List<PlanItem> items, bool allowTemplate)
        {
            StringBuilder report = new StringBuilder();
            int created = 0, guided = 0, failed = 0, skipped = 0;

            // 安全线：生成前先保存当前文件，避免插件异常丢刀路
            try { FileManager.Save(); report.AppendLine("已先保存当前文件。"); }
            catch (Exception ex) { report.AppendLine("保存当前文件失败（继续，请留意）：" + ex.Message); }

            foreach (PlanItem p in items)
            {
                if (!p.Selected) { skipped++; continue; }
                if (p.ToolRef == null)
                {
                    p.Status = "刀具缺失，需人工添加"; guided++;
                    report.AppendLine(p.Feature.Id + " 刀具不在文件中，跳过自动生成。");
                    continue;
                }

                bool isDrill = p.OpType == "Drill" || p.OpType == "PeckDrill" || p.OpType == "Tap";
                if (isDrill && p.Feature.Points.Count > 0)
                {
                    try
                    {
                        bool ok = CreateDrillOperation(p);
                        p.Status = ok ? "已生成" : "生成失败(Commit 返回 false)";
                        if (ok) { created++; report.AppendLine(p.Feature.Id + " 生成 " + p.OpType + "：" + p.Feature.Points.Count + " 孔，T" + p.ToolNumber); }
                        else failed++;
                    }
                    catch (Exception ex)
                    {
                        p.Status = "生成失败"; failed++;
                        report.AppendLine(p.Feature.Id + " 生成异常：" + ex.Message);
                    }
                }
                else if (allowTemplate && TryTemplateImport(p))
                {
                    p.Status = "已由模板导入(需重选几何)"; created++;
                    report.AppendLine(p.Feature.Id + " 由模板导入，请在刀路里重新选链。");
                }
                else
                {
                    PreSelectGeometry(p);
                    p.Status = "需人工(已预选几何)"; guided++;
                    report.AppendLine(p.Feature.Id + " 不适合直建，已预选几何，请人工确认刀路对话框。");
                }
            }

            report.AppendLine("");
            report.AppendLine("汇总：生成 " + created + " 条，半自动引导 " + guided +
                              " 条，失败 " + failed + " 条，未勾选跳过 " + skipped + " 条。");
            report.AppendLine("提示：生成的刀路仍是待确认状态，请人工看一遍再后处理。");
            return report.ToString();
        }

        private bool CreateDrillOperation(PlanItem p)
        {
            DrillOperation op = new DrillOperation();
            op.Name = "自动-" + p.Feature.Id + "-" + p.Feature.KindName + "-" + p.OpType;
            op.OperationTool = p.ToolRef;

            ArrayList pts = new ArrayList();
            foreach (Point3D pt in p.Feature.Points) pts.Add(pt);
            op.DrillPoints = pts;

            if (p.OpType == "PeckDrill")
            {
                op.DrillCycle = DrillCycleType.PeckDrill;
                op.Peck1 = Math.Max(1.0, p.ToolDia * 0.5);
            }
            else if (p.OpType == "Tap") op.DrillCycle = DrillCycleType.Tap;
            else op.DrillCycle = DrillCycleType.Drill;

            op.SpindleSpeed = p.Spindle;
            op.FeedRate = p.Feed;
            op.PlungeRate = p.Plunge;
            // 刀补强制 D = H = T，避免现场改错
            op.DiameterOffset = p.ToolNumber;
            op.LengthOffset = p.ToolNumber;
            return op.Commit(true);
        }

        /// <summary>模板导入路线：模板自带正确的后处理/进退刀/刀补参数。</summary>
        private bool TryTemplateImport(PlanItem p)
        {
            string tplDir = Path.Combine(_root, "Templates");
            if (!Directory.Exists(tplDir)) return false;
            string[] files = Directory.GetFiles(tplDir, p.OpType + "*.mcam");
            if (files.Length == 0) return false;
            try
            {
                OperationsManager.ImportOptions opt = new OperationsManager.ImportOptions(files[0], 0);
                opt.ImportOperationGeometry = false;
                opt.ImportOperationGroups = false;
                opt.CalcFeedsAndSpeed = true;
                int[] ids = OperationsManager.ImportAllOperations(opt);
                if (ids == null || ids.Length == 0) return false;
                foreach (int id in ids)
                {
                    Operation o = SearchManager.GetOperation(id);
                    if (o == null) continue;
                    o.Name = "模板-" + p.Feature.Id + "-" + p.OpType;
                    o.OperationTool = p.ToolRef;
                    o.SpindleSpeed = p.Spindle;
                    o.FeedRate = p.Feed;
                    o.PlungeRate = p.Plunge;
                    o.DiameterOffset = p.ToolNumber;
                    o.LengthOffset = p.ToolNumber;
                    o.Commit();
                }
                return true;
            }
            catch { return false; }
        }

        /// <summary>半自动引导：把该特征的几何设为选中，人只点刀路对话框的确定。</summary>
        private void PreSelectGeometry(PlanItem p)
        {
            if (p.Feature.Chains == null) return;
            try
            {
                foreach (Chain ch in p.Feature.Chains)
                {
                    if (ch == null) continue;
                    CurveGeometry[] geoms = ChainManager.GetGeometryInChain(ch);
                    if (geoms == null) continue;
                    foreach (CurveGeometry g in geoms)
                    {
                        if (g == null) continue;
                        g.Selected = true;
                        g.Commit();
                    }
                }
            }
            catch { /* 预选只是辅助，失败不阻断 */ }
        }

        /// <summary>上机前自检：刀号重复 / 刀补不匹配 / S 或 F 为 0 / 刀具缺失 / 低置信度勾选。</summary>
        public string Validate(List<PlanItem> items)
        {
            List<string> warnings = new List<string>();
            Dictionary<int, string> usedNo = new Dictionary<int, string>();
            foreach (PlanItem p in items)
            {
                if (!p.Selected) continue;
                string tag = p.Feature.Id + "(" + p.Feature.KindName + ")";
                if (usedNo.ContainsKey(p.ToolNumber))
                    warnings.Add(tag + " 与 " + usedNo[p.ToolNumber] + " 刀号 T" + p.ToolNumber + " 重复（同刀复用请确认是否同直径同类型）");
                else usedNo[p.ToolNumber] = tag;
                if (p.ToolRef == null) warnings.Add(tag + " 刀具不在文件中，生成会跳过");
                if (p.Spindle <= 0) warnings.Add(tag + " S 转速为 0");
                if (p.Feed <= 0) warnings.Add(tag + " F 进给为 0");
                if (p.Confidence < 0.8) warnings.Add(tag + " 识别/规则置信度 " + Csv.N(p.Confidence) + " < 0.8，却已勾选");
                if (p.Status == "需人工二选一") warnings.Add(tag + " 历史学习置信度不足，需人工在两种做法里选一种");
            }
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("自检项：" + items.Count + " 条方案，勾选 " + CountSelected(items) + " 条；告警 " + warnings.Count + " 条。");
            if (warnings.Count == 0) sb.AppendLine("结论：0 告警，可进入人工复核刀路环节。");
            else foreach (string w in warnings) sb.AppendLine("  [!] " + w);
            return sb.ToString();
        }

        private static int CountSelected(List<PlanItem> items)
        {
            int n = 0;
            foreach (PlanItem p in items) if (p.Selected) n++;
            return n;
        }

        public string ExportCsv(List<PlanItem> items, string materialName)
        {
            string path = Path.Combine(OutDir, "方案清单_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv");
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("特征ID,类型,圆心X,圆心Y,顶Z,直径,深度,数量,面积,周长,识别置信度,建议刀路,刀具类型,刀具,刀具直径,刀号,S转速,F进给,F下刀,余量,规则置信度,规则来源,状态,备注");
            foreach (PlanItem p in items)
            {
                Feature f = p.Feature;
                sb.Append(Csv.Cell(f.Id)).Append(',').Append(Csv.Cell(f.KindName)).Append(',')
                  .Append(Csv.N(f.X)).Append(',').Append(Csv.N(f.Y)).Append(',').Append(Csv.N(f.Z)).Append(',')
                  .Append(Csv.N(f.Dia)).Append(',').Append(Csv.N(f.Depth)).Append(',').Append(f.Count).Append(',')
                  .Append(Csv.N(f.Area)).Append(',').Append(Csv.N(f.Perimeter)).Append(',')
                  .Append(Csv.N(f.Confidence)).Append(',').Append(Csv.Cell(p.OpType)).Append(',')
                  .Append(Csv.Cell(p.ToolTypeId)).Append(',').Append(Csv.Cell(p.ToolName)).Append(',')
                  .Append(Csv.N(p.ToolDia)).Append(',').Append(p.ToolNumber).Append(',')
                  .Append(p.Spindle).Append(',').Append(Csv.N(p.Feed)).Append(',').Append(Csv.N(p.Plunge)).Append(',')
                  .Append(Csv.N(p.Stock)).Append(',').Append(Csv.N(p.Confidence)).Append(',')
                  .Append(Csv.Cell(p.Source)).Append(',').Append(Csv.Cell(p.Status)).Append(',')
                  .Append(Csv.Cell(p.Note)).AppendLine();
            }
            sb.AppendLine("# 材料," + Csv.Cell(materialName));
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
            return path;
        }
    }
}
