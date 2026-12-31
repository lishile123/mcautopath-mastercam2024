using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;
using Mastercam.App;
using Mastercam.App.Types;
using Mastercam.IO;
using Mastercam.IO.Types;

namespace McAutoPath
{
    /// <summary>NET-Hook 入口：Alt+C 选 McAutoPath.dll，或功能区调用 Run。</summary>
    public class McAutoPathHook : NetHook3App
    {
        public override MCamReturn Run(int param)
        {
            try
            {
                using (MainForm form = new MainForm())
                {
                    form.ShowDialog();
                }
                return MCamReturn.NoErrors;
            }
            catch (Exception ex)
            {
                DialogManager.Error("启动失败：" + ex.Message, "智能刀路助手");
                return MCamReturn.ErrorOccurred;
            }
        }
    }

    public class MainForm : Form
    {
        private const string Root = @"D:\MastercamDev\McAutoPath";

        private RuleEngine _engine;
        private PlanGenerator _gen;
        private List<PlanItem> _items = new List<PlanItem>();
        private FeatureScanner _scanner = new FeatureScanner();

        private DataGridView _grid;
        private TextBox _log;
        private ComboBox _material;
        private CheckBox _allowTemplate;
        private CheckBox _onlySelected;
        private Label _summary;

        public MainForm()
        {
            Text = "智能刀路助手 - Mastercam 2024（识别几何 / 配刀填参数 / 历史学习）";
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(1320, 720);
            MinimumSize = new Size(1060, 520);
            _engine = new RuleEngine(Root);
            _gen = new PlanGenerator(Root);
            BuildUi();
            foreach (string s in _engine.Log) Log(s);
            Log("就绪。点「扫描几何并出方案」开始；默认只勾选高置信度项，生成后仍需人工复核。");
        }

        private void BuildUi()
        {
            int y = 12;

            Label lblMat = new Label();
            lblMat.Text = "材料：";
            lblMat.SetBounds(12, y + 3, 48, 22);
            Controls.Add(lblMat);

            _material = new ComboBox();
            _material.DropDownStyle = ComboBoxStyle.DropDownList;
            _material.SetBounds(62, y, 140, 24);
            foreach (var m in _engine.Materials) _material.Items.Add(m.Name);
            if (_material.Items.Count > 0) _material.SelectedIndex = 0;
            Controls.Add(_material);

            AddButton("扫描几何并出方案", 214, y, 160, delegate { ScanAndPlan(); });
            AddButton("刷新历史学习规则", 382, y, 150, delegate { RefreshLearned(); });
            AddButton("识别诊断", 540, y, 90, delegate { ShowDiagnostics(); });
            AddButton("自检报告", 638, y, 90, delegate { ShowValidate(); });
            AddButton("导出方案CSV", 736, y, 110, delegate { Export(); });
            AddButton("生成勾选刀路", 854, y, 120, delegate { Generate(); });
            AddButton("只选高置信度", 982, y, 110, delegate { SelectHighConfidence(); });
            AddButton("全部取消", 1100, y, 80, delegate { ClearSelection(); });

            _summary = new Label();
            _summary.Text = "尚未扫描";
            _summary.SetBounds(12, y + 34, 720, 20);
            _summary.ForeColor = Color.FromArgb(60, 60, 60);
            Controls.Add(_summary);

            _onlySelected = new CheckBox();
            _onlySelected.Text = "仅识别选中几何";
            _onlySelected.SetBounds(742, y + 32, 160, 24);
            Controls.Add(_onlySelected);

            _allowTemplate = new CheckBox();
            _allowTemplate.Text = "允许模板导入(Templates/*.mcam)";
            _allowTemplate.SetBounds(910, y + 32, 220, 24);
            Controls.Add(_allowTemplate);

            _grid = new DataGridView();
            _grid.SetBounds(12, y + 60, 1280, 480);
            _grid.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            _grid.AllowUserToAddRows = false;
            _grid.AllowUserToDeleteRows = false;
            _grid.RowHeadersVisible = false;
            _grid.SelectionMode = DataGridViewSelectionMode.CellSelect;
            _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
            SetupColumns();
            Controls.Add(_grid);

            _log = new TextBox();
            _log.Multiline = true;
            _log.ScrollBars = ScrollBars.Vertical;
            _log.ReadOnly = true;
            _log.SetBounds(12, y + 550, 1280, 110);
            _log.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(_log);
        }

        private void SetupColumns()
        {
            _grid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "勾选", Width = 46 });
            AddCol("特征ID", 66, true);
            AddCol("类型", 108, true);
            AddCol("位置 / 尺寸", 150, true);
            AddCol("数量", 50, true);
            AddCol("深度", 62, true);
            AddCol("建议刀路", 92, false);
            AddCol("刀具", 190, true);
            AddCol("刀号", 54, false);
            AddCol("S", 66, false);
            AddCol("F", 66, false);
            AddCol("下刀F", 66, false);
            AddCol("余量", 54, false);
            AddCol("置信度", 66, true);
            AddCol("规则来源", 150, true);
            AddCol("状态", 130, true);
            AddCol("备注", 300, true);
        }

        private void AddCol(string name, int width, bool readOnly)
        {
            DataGridViewTextBoxColumn c = new DataGridViewTextBoxColumn();
            c.HeaderText = name;
            c.Width = width;
            c.ReadOnly = readOnly;
            _grid.Columns.Add(c);
        }

        private void AddButton(string text, int x, int y, int w, EventHandler onClick)
        {
            Button b = new Button();
            b.Text = text;
            b.SetBounds(x, y, w, 30);
            b.Click += onClick;
            Controls.Add(b);
        }

        private void Log(string s)
        {
            _log.AppendText(DateTime.Now.ToString("HH:mm:ss") + "  " + s + Environment.NewLine);
            Application.DoEvents();
        }

        private void ScanAndPlan()
        {
            try
            {
                Log("--- 开始扫描 ---");
                List<Feature> features = _scanner.Scan(_onlySelected.Checked);
                foreach (string s in _scanner.Log) Log("  " + s);
                _engine.Reload();
                string mat = _material.SelectedItem == null ? "45#" : _material.SelectedItem.ToString();
                _items = _engine.BuildPlan(features, mat);
                foreach (string s in _engine.Log) Log("  " + s);
                RefreshGrid();
                int high = 0;
                foreach (PlanItem p in _items) if (p.Selected) high++;
                ScanReport r = _scanner.Report;
                _summary.Text = "识别 " + features.Count + " 个特征（整圆 " + r.CircleCount +
                                " / 孔位 " + r.HolePointCount + " / 轮廓 " +
                                (r.OutlineCount + r.PocketCount + r.OpenContourCount) +
                                " / 低置信 " + r.LowConfidenceCount + "）→ " + _items.Count +
                                " 条方案；默认勾选 " + high + " 条；学习规则 " + _engine.LearnedCount + " 档；材料 " + mat;
                Log("完成：" + _summary.Text);
                if (r.Warnings.Count > 0) foreach (string w in r.Warnings) Log("  [诊断提示] " + w);
            }
            catch (Exception ex)
            {
                Log("扫描失败：" + ex.Message);
                DialogManager.Error("扫描失败：" + ex.Message, "智能刀路助手");
            }
        }

        private void RefreshLearned()
        {
            string r = _engine.RefreshLearnedFromMiner();
            Log(r);
            foreach (string s in _engine.Log) Log("  " + s);
            if (_items.Count > 0) ScanAndPlan();
            DialogManager.OK(r, "历史学习规则");
        }

        /// <summary>识别诊断：把几何→弧段→整圆→特征各层的数量与丢弃原因摊开给人看。</summary>
        private void ShowDiagnostics()
        {
            string text = _scanner.Report.Text();
            Log("--- 识别诊断 ---");
            foreach (string line in text.Split(new char[] { '\n' })) if (line.Trim().Length > 0) Log("  " + line.Trim());
            try
            {
                string p = Path.Combine(_gen.OutDir, "识别诊断_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".txt");
                File.WriteAllText(p, text, Encoding.UTF8);
                Log("诊断报告已保存：" + p);
            }
            catch { /* 保存失败不影响弹窗 */ }
            DialogManager.OK(text, "识别诊断");
        }

        private void ShowValidate()
        {
            SyncFromGrid();
            string r = _gen.Validate(_items);
            Log("--- 上机前自检 ---");
            foreach (string line in r.Split(new char[] { '\n' })) if (line.Trim().Length > 0) Log("  " + line.Trim());
            DialogManager.OK(r, "上机前自检");
        }

        private void Export()
        {
            SyncFromGrid();
            if (_items.Count == 0) { Log("还没有方案可导出。"); return; }
            try
            {
                string mat = _material.SelectedItem == null ? "45#" : _material.SelectedItem.ToString();
                string p = _gen.ExportCsv(_items, mat);
                Log("方案清单已导出：" + p);
                DialogManager.OK("已导出方案清单：\n" + p, "导出方案");
            }
            catch (Exception ex) { Log("导出失败：" + ex.Message); }
        }

        private void Generate()
        {
            SyncFromGrid();
            int n = 0;
            foreach (PlanItem p in _items) if (p.Selected) n++;
            if (n == 0) { Log("没有勾选任何方案。"); return; }
            DialogReturnType ok = DialogManager.YesNo(
                "将按勾选的 " + n + " 条方案生成刀路。\n\n" +
                "安全线：只会直建高置信度的孔系刀路，其余走半自动引导；\n" +
                "生成后必须人工复核刀路，才允许后处理出程序。\n\n继续吗？", "生成刀路");
            if (ok != DialogReturnType.Yes) return;
            try
            {
                string report = _gen.Generate(_items, _allowTemplate.Checked);
                foreach (string line in report.Split(new char[] { '\n' })) if (line.Trim().Length > 0) Log("  " + line.Trim());
                RefreshGrid();
                File.WriteAllText(Path.Combine(_gen.OutDir, "生成报告_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".txt"), report);
                DialogManager.OK(report, "生成结果");
            }
            catch (Exception ex) { Log("生成失败：" + ex.Message); DialogManager.Error(ex.Message, "生成刀路"); }
        }

        private void SelectHighConfidence()
        {
            SyncFromGrid();
            foreach (PlanItem p in _items) p.Selected = p.ToolRef != null && p.Confidence >= 0.8;
            RefreshGrid();
            Log("已只勾选高置信度项。");
        }

        private void ClearSelection()
        {
            SyncFromGrid();
            foreach (PlanItem p in _items) p.Selected = false;
            RefreshGrid();
        }

        private void RefreshGrid()
        {
            _grid.Rows.Clear();
            foreach (PlanItem p in _items)
            {
                Feature f = p.Feature;
                string pos = f.Kind == FeatureKind.Outline || f.Kind == FeatureKind.Pocket || f.Kind == FeatureKind.OpenContour
                    ? "面积 " + Csv.N(f.Area) + " / 周长 " + Csv.N(f.Perimeter)
                    : "(" + Csv.N(f.X) + "," + Csv.N(f.Y) + ") D" + Csv.N(f.Dia);
                _grid.Rows.Add(
                    p.Selected, f.Id, f.KindName, pos, f.Count, Csv.N(f.Depth),
                    p.OpType, p.ToolName, p.ToolNumber.ToString(), p.Spindle.ToString(),
                    Csv.N(p.Feed), Csv.N(p.Plunge), Csv.N(p.Stock), Csv.N(p.Confidence),
                    p.Source, p.Status, p.Note);
                DataGridViewRow row = _grid.Rows[_grid.Rows.Count - 1];
                if (p.Confidence < 0.8) row.Cells[13].Style.BackColor = Color.FromArgb(255, 235, 200);
                if (p.ToolRef == null) row.Cells[7].Style.BackColor = Color.FromArgb(255, 220, 220);
                if (p.Source == "历史学习(自动)") row.Cells[14].Style.BackColor = Color.FromArgb(215, 240, 215);
            }
        }

        /// <summary>把界面上改过的刀路/刀号/S/F 读回方案对象。</summary>
        private void SyncFromGrid()
        {
            if (_grid.Rows.Count != _items.Count) return;
            for (int i = 0; i < _items.Count; i++)
            {
                PlanItem p = _items[i];
                DataGridViewRow row = _grid.Rows[i];
                try
                {
                    object chk = row.Cells[0].Value;
                    p.Selected = chk != null && Convert.ToBoolean(chk);
                    p.OpType = Cell(row, 6, p.OpType);
                    p.ToolNumber = ParseInt(Cell(row, 8, p.ToolNumber.ToString()), p.ToolNumber);
                    p.Spindle = ParseInt(Cell(row, 9, p.Spindle.ToString()), p.Spindle);
                    p.Feed = ParseDouble(Cell(row, 10, Csv.N(p.Feed)), p.Feed);
                    p.Plunge = ParseDouble(Cell(row, 11, Csv.N(p.Plunge)), p.Plunge);
                    p.Stock = ParseDouble(Cell(row, 12, Csv.N(p.Stock)), p.Stock);
                    if (p.Selected && p.Source != "人工" && p.Status == "待确认") { /* 参数被人工改过不强制改来源 */ }
                }
                catch { /* 单格输入错误不影响其它行 */ }
            }
        }

        private static string Cell(DataGridViewRow row, int idx, string fallback)
        {
            object o = row.Cells[idx].Value;
            return o == null ? fallback : o.ToString();
        }
        private static int ParseInt(string s, int fallback) { int v; return int.TryParse(s, out v) ? v : fallback; }
        private static double ParseDouble(string s, double fallback) { double v; return double.TryParse(s, out v) ? v : fallback; }
    }
}
