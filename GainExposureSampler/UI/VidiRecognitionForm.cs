// ============================================================
// 文件：VidiRecognitionForm.cs
// 模块：UI（VIDI 模型识别窗口）
// 说明：独立的「VIDI 模型识别」窗口（与主窗体互不占用相机，可边采样边识别）：
//       ① 顶部参数区：采样文件夹下拉（运行资料\采样图片 下一级子目录 + 「浏览…」可任选
//          外部图片文件夹，用于来源非本软件输出的图片）、模型下拉
//          （运行资料\VIDI模型\*.vrws + 参考工程测试模型 + 浏览）、VIN 规则与年份码检查、
//          开始 / 停止 / 打开结果路径；
//       ② 下部三个表格页（表1 图片识别结果清单 / 表2 增益×曝光统计与推荐 / 表3 本次识别汇总），
//          表1、表2 识别过程中实时追加刷新，结束后用引擎汇总覆盖；
//          外部来源（全部图片无增益/曝光）时表1增益/曝光列显示「--」，表2 提示无组合统计，
//          结果文件仅导出表1 V码检验结果；
//       ③ 表1 右侧显示选中图片，便于人工核对读错/读不出的原因。
//       识别在 Core.RecognitionEngine 后台线程执行，界面只经事件回传 + 定时器批量刷新，
//       任何 ViDi 类型都不出现在本文件（JIT 约束见 Core/Vidi/VidiRuntime.cs）。
// ============================================================
using GainExposureSampler.Core;
using GainExposureSampler.Core.Vidi;
using GainExposureSampler.Logging;
using Sunny.UI;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace GainExposureSampler.UI
{
    /// <summary>VIDI 模型识别窗口（批量读码 → VIN 校验 → 三表 xlsx）</summary>
    public class VidiRecognitionForm : UIForm
    {
        #region 字段

        readonly VidiSettings m_settings = VidiSettings.Load();
        readonly List<string> m_folders = new List<string>();
        readonly List<string> m_models = new List<string>();
        readonly List<RecognitionRecord> m_shown = new List<RecognitionRecord>();     // 已刷到界面的记录
        readonly Queue<RecognitionRecord> m_pending = new Queue<RecognitionRecord>();  // 待刷新
        readonly object m_lock = new object();

        RecognitionEngine m_engine;
        Timer m_timer;
        volatile string m_status = "就绪";
        int m_done, m_total;
        int m_previewVersion;
        bool m_loading;

        // 顶部参数区
        UIComboBox m_cmbFolder, m_cmbModel, m_cmbRule;
        UICheckBox m_chkYear;
        UIButton m_btnRefreshFolder, m_btnBrowseFolder, m_btnRefreshModel, m_btnBrowseModel, m_btnStart, m_btnStop, m_btnOpenResult, m_btnOpenModelDir;
        UILabel m_labFolderInfo, m_labModelInfo, m_labRuleHint, m_labSummary, m_labStatus, m_labBottom;
        UIProcessBar m_progress;

        // 表格与预览
        UITabControl m_tabs;
        UIDataGridView m_grid0, m_grid1, m_grid2, m_grid3;
        UILabel m_labRecommend;
        ZoomPictureBox m_zoomPreview;
        UIButton m_btnResetView, m_btnCollectCurrent, m_btnCollectAll, m_btnOpenNgDir;

        const int RowH = 38;
        static readonly Color CGood = Color.FromArgb(22, 120, 50);
        static readonly Color CBad = Color.Firebrick;
        static readonly Color CMuted = Color.Gray;
        static readonly Color CRecBack = Color.FromArgb(226, 239, 218);
        static readonly Color CNgBack = Color.FromArgb(255, 228, 228);

        #endregion

        public VidiRecognitionForm()
        {
            try { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            BuildUi();
            m_loading = true;
            LoadFolders();
            LoadModels(m_settings.LastModelPath);
            m_cmbRule.SelectedIndex = m_settings.GetRuleMode() == VinRuleMode.Reference ? 1 : 0;
            m_chkYear.Checked = m_settings.CheckYearCode;
            m_loading = false;
            UpdateRuleHint();
            UpdateFolderInfo();
            UpdateModelInfo();
            m_labBottom.Text = BottomText();

            m_timer = new Timer { Interval = 200 };
            m_timer.Tick += (s, e) => FlushPending();
            m_timer.Start();
            SetRunning(false);
            this.FormClosing += VidiRecognitionForm_FormClosing;
        }

        #region 界面装配

        void BuildUi()
        {
            Name = "VidiRecognitionForm";
            Text = "VIDI 模型识别";
            Font = new Font("微软雅黑", 10.5F);
            ClientSize = new Size(1400, 860);
            MinimumSize = new Size(1100, 700);
            StartPosition = FormStartPosition.CenterScreen;
            WindowState = FormWindowState.Maximized;
            ZoomScaleRect = new Rectangle(15, 15, 1400, 860);

            UIPanel bottom = new UIPanel { Dock = DockStyle.Bottom, Height = 30 };
            m_labBottom = new UILabel
            {
                Name = "m_labBottom",
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = Color.DimGray,
                Padding = new Padding(8, 0, 8, 0),
                AutoEllipsis = true
            };
            bottom.Controls.Add(m_labBottom);

            BuildTabs();
            UIPanel top = BuildTopPanel();

            // 停靠顺序：Fill 先加，边缘后加
            Controls.Add(m_tabs);
            Controls.Add(bottom);
            Controls.Add(top);
        }

        UIPanel BuildTopPanel()
        {
            UIPanel p = new UIPanel { Dock = DockStyle.Top, Height = 12 + 5 * RowH + 10, Padding = new Padding(0) };
            const int lx = 12, lw = 80, cx = 94;

            // 第 0 行：采样文件夹（下拉 + 刷新 + 浏览任意文件夹，支持来源非本软件输出的图片）
            AddLabel(p, "采样文件夹", lx, 0, lw);
            m_cmbFolder = NewCombo("m_cmbFolder", cx, 0, 470);
            m_cmbFolder.SelectedIndexChanged += (s, e) => { if (!m_loading) { UpdateFolderInfo(); } };
            p.Controls.Add(m_cmbFolder);
            m_btnRefreshFolder = NewButton("m_btnRefreshFolder", "刷新", cx + 478, 0, 56, Color.FromArgb(120, 125, 132));
            m_btnRefreshFolder.Click += (s, e) => LoadFolders(true);
            p.Controls.Add(m_btnRefreshFolder);
            m_btnBrowseFolder = NewButton("m_btnBrowseFolder", "浏览…", cx + 542, 0, 70, Color.FromArgb(120, 125, 132));
            m_btnBrowseFolder.Click += (s, e) => BrowseFolder();
            p.Controls.Add(m_btnBrowseFolder);
            m_labFolderInfo = AddInfo(p, "m_labFolderInfo", cx + 620, 0, 674, Color.DimGray);

            // 第 1 行：识别模型
            AddLabel(p, "识别模型", lx, 1, lw);
            m_cmbModel = NewCombo("m_cmbModel", cx, 1, 500);
            m_cmbModel.SelectedIndexChanged += (s, e) => { if (!m_loading) { UpdateModelInfo(); } };
            p.Controls.Add(m_cmbModel);
            m_btnRefreshModel = NewButton("m_btnRefreshModel", "刷新", cx + 508, 1, 70, Color.FromArgb(120, 125, 132));
            m_btnRefreshModel.Click += (s, e) => LoadModels(SelectedModel());
            p.Controls.Add(m_btnRefreshModel);
            m_btnBrowseModel = NewButton("m_btnBrowseModel", "浏览…", cx + 586, 1, 70, Color.FromArgb(120, 125, 132));
            m_btnBrowseModel.Click += (s, e) => BrowseModel();
            p.Controls.Add(m_btnBrowseModel);
            m_labModelInfo = AddInfo(p, "m_labModelInfo", cx + 664, 1, 630, Color.DimGray);

            // 第 2 行：VIN 规则 / 年份码检查
            AddLabel(p, "VIN 规则", lx, 2, lw);
            m_cmbRule = NewCombo("m_cmbRule", cx, 2, 240);
            m_cmbRule.Items.AddRange(new[] { "国标（年份码第 10 位）", "参考工程原样（第 11 位）" });
            m_cmbRule.SelectedIndexChanged += (s, e) => { if (!m_loading) UpdateRuleHint(); };
            p.Controls.Add(m_cmbRule);
            m_chkYear = new UICheckBox
            {
                Name = "m_chkYear",
                Text = "检查年份码",
                Location = new Point(cx + 250, RowY(2) + 4),
                Size = new Size(130, 24),
                Checked = true
            };
            m_chkYear.CheckedChanged += (s, e) => { if (!m_loading) UpdateRuleHint(); };
            p.Controls.Add(m_chkYear);
            m_labRuleHint = AddInfo(p, "m_labRuleHint", cx + 388, 2, 916, Color.Gray);

            // 第 3 行：操作按钮 + 汇总条
            m_btnStart = NewButton("m_btnStart", "开始识别", lx, 3, 130, Color.FromArgb(22, 155, 81));
            m_btnStart.Click += (s, e) => StartRecognition();
            p.Controls.Add(m_btnStart);
            m_btnStop = NewButton("m_btnStop", "停止", lx + 138, 3, 90, Color.FromArgb(230, 80, 80));
            m_btnStop.Click += (s, e) => StopRecognition();
            p.Controls.Add(m_btnStop);
            m_btnOpenResult = NewButton("m_btnOpenResult", "打开结果路径", lx + 236, 3, 130, Color.FromArgb(120, 125, 132));
            m_btnOpenResult.Click += (s, e) => OpenDirectory(AppPaths.EnsureRecognitionDirectories());
            p.Controls.Add(m_btnOpenResult);
            m_btnOpenModelDir = NewButton("m_btnOpenModelDir", "模型目录", lx + 374, 3, 110, Color.FromArgb(120, 125, 132));
            m_btnOpenModelDir.Click += (s, e) =>
            {
                AppPaths.EnsureRecognitionDirectories();
                OpenDirectory(AppPaths.Info.VidiModelDirectory, "已打开模型目录：把 .vrws 放入后点「刷新」即可在下拉中选择");
            };
            p.Controls.Add(m_btnOpenModelDir);
            m_labSummary = AddInfo(p, "m_labSummary", lx + 494, 3, 886, Color.DodgerBlue);

            // 第 4 行：进度 + 状态
            m_progress = new UIProcessBar
            {
                Name = "m_progress",
                Location = new Point(lx, RowY(4)),
                Size = new Size(420, 26),
                Maximum = 100,
                Value = 0,
                ShowValue = false,
                ShowPercent = true
            };
            p.Controls.Add(m_progress);
            m_labStatus = AddInfo(p, "m_labStatus", lx + 430, 4, 946, Color.FromArgb(30, 60, 120));

            return p;
        }

        void BuildTabs()
        {
            m_tabs = new UITabControl { Dock = DockStyle.Fill, Name = "m_tabs", Font = new Font("微软雅黑", 10F) };

            // ---- 表0：图片预览 + 结果列表 + NG 收集 ----
            TabPage page0 = new TabPage("表0 图片预览与结果");
            BuildPage0(page0);

            // ---- 表1：图片识别结果清单（仅表格，无预览；除序号外其余列均分）----
            TabPage page1 = new TabPage("表1 图片识别结果清单");
            m_grid1 = NewGrid("m_grid1");
            m_grid1.AddColumn("Index", "序号", 60, DataGridViewContentAlignment.MiddleCenter, true);
            m_grid1.AddColumn("FileName", "文件名", 200, DataGridViewContentAlignment.MiddleLeft, false);
            m_grid1.AddColumn("Gain", "增益值", 90, DataGridViewContentAlignment.MiddleRight, true);
            m_grid1.AddColumn("Exposure", "曝光值", 100, DataGridViewContentAlignment.MiddleRight, true);
            m_grid1.AddColumn("ReadText", "模型识别结果", 220, DataGridViewContentAlignment.MiddleLeft, true);
            m_grid1.AddColumn("OutcomeText", "OK/NG", 90, DataGridViewContentAlignment.MiddleCenter, true);
            m_grid1.AddColumn("Reason", "分析评价", 260, DataGridViewContentAlignment.MiddleLeft, false);
            m_grid1.AddColumn("TotalMs", "耗时(ms)", 90, DataGridViewContentAlignment.MiddleRight, true);
            // 表头汉化：AddColumn 第二参数是数据属性名而非表头，须显式设置 HeaderText
            m_grid1.Columns["Index"].HeaderText = "序号";
            m_grid1.Columns["FileName"].HeaderText = "文件名";
            m_grid1.Columns["Gain"].HeaderText = "增益值";
            m_grid1.Columns["Exposure"].HeaderText = "曝光值";
            m_grid1.Columns["ReadText"].HeaderText = "模型识别结果";
            m_grid1.Columns["OutcomeText"].HeaderText = "OK/NG";
            m_grid1.Columns["Reason"].HeaderText = "分析评价";
            m_grid1.Columns["TotalMs"].HeaderText = "耗时(ms)";
            // 字符宽度 → 固定像素（每字符约 15px，全量削减 40% 向上取整）：FileName/ReadText 18、增益/曝光/结论 6、耗时 5；分析评价占余量
            m_grid1.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            m_grid1.Columns["Index"].AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
            m_grid1.Columns["Index"].Width = 50;
            m_grid1.Columns["FileName"].AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
            m_grid1.Columns["FileName"].Width = 270;
            m_grid1.Columns["Gain"].AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
            m_grid1.Columns["Gain"].Width = 90;
            m_grid1.Columns["Exposure"].AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
            m_grid1.Columns["Exposure"].Width = 90;
            m_grid1.Columns["ReadText"].AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
            m_grid1.Columns["ReadText"].Width = 270;
            m_grid1.Columns["OutcomeText"].AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
            m_grid1.Columns["OutcomeText"].Width = 90;
            m_grid1.Columns["TotalMs"].AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
            m_grid1.Columns["TotalMs"].Width = 80;
            m_grid1.Columns["Reason"].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            m_grid1.Columns["Reason"].FillWeight = 100;
            m_grid1.RowTemplate.Height = 32;
            page1.Controls.Add(m_grid1);

            // ---- 表2：增益×曝光统计与推荐 ----
            TabPage page2 = new TabPage("表2 增益×曝光统计与推荐");
            m_grid2 = NewGrid("m_grid2");
            m_grid2.AddColumn("Gain", "增益值", 100, DataGridViewContentAlignment.MiddleRight, true);
            m_grid2.AddColumn("Exposure", "曝光值", 110, DataGridViewContentAlignment.MiddleRight, true);
            m_grid2.AddColumn("Total", "图片数", 90, DataGridViewContentAlignment.MiddleCenter, true);
            m_grid2.AddColumn("Correct", "正确数", 90, DataGridViewContentAlignment.MiddleCenter, true);
            m_grid2.AddColumn("Wrong", "错误数", 90, DataGridViewContentAlignment.MiddleCenter, true);
            m_grid2.AddColumn("ReadFail", "读取失败数", 110, DataGridViewContentAlignment.MiddleCenter, true);
            m_grid2.AddColumn("Rate", "正确率", 100, DataGridViewContentAlignment.MiddleCenter, true);
            m_grid2.AddColumn("AvgMs", "平均耗时ms", 110, DataGridViewContentAlignment.MiddleRight, true);
            m_grid2.AddColumn("Note", "备注", 200, DataGridViewContentAlignment.MiddleLeft, true);
            // 表头汉化：显式设置 HeaderText
            m_grid2.Columns["Gain"].HeaderText = "增益值";
            m_grid2.Columns["Exposure"].HeaderText = "曝光值";
            m_grid2.Columns["Total"].HeaderText = "图片数";
            m_grid2.Columns["Correct"].HeaderText = "正确数";
            m_grid2.Columns["Wrong"].HeaderText = "错误数";
            m_grid2.Columns["ReadFail"].HeaderText = "读取失败数";
            m_grid2.Columns["Rate"].HeaderText = "正确率";
            m_grid2.Columns["AvgMs"].HeaderText = "平均耗时(ms)";
            m_grid2.Columns["Note"].HeaderText = "备注";
            m_grid2.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            m_grid2.Columns["Note"].FillWeight = 140;
            foreach (DataGridViewColumn col in m_grid2.Columns)
            {
                if (col.Name == "Note") continue;
                col.FillWeight = 100;
                col.MinimumWidth = 70;
            }
            m_grid2.RowTemplate.Height = 30;
            m_labRecommend = new UILabel
            {
                Name = "m_labRecommend",
                Dock = DockStyle.Top,
                Height = 58,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = Color.FromArgb(192, 0, 0),
                Padding = new Padding(10, 4, 10, 4),
                Text = "识别完成后在此给出推荐组合（排序：正确率降序 → 读取失败数升序 → 平均耗时升序）"
            };
            page2.Controls.Add(m_grid2);
            page2.Controls.Add(m_labRecommend);

            // ---- 表3：本次识别汇总 ----
            TabPage page3 = new TabPage("表3 本次识别汇总");
            m_grid3 = NewGrid("m_grid3");
            m_grid3.AddColumn("Key", "项目", 240, DataGridViewContentAlignment.MiddleLeft, true);
            m_grid3.AddColumn("Value", "值", 700, DataGridViewContentAlignment.MiddleLeft, false);
            m_grid3.Columns["Key"].HeaderText = "项目";
            m_grid3.Columns["Value"].HeaderText = "值";
            m_grid3.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            m_grid3.Columns["Key"].AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
            m_grid3.Columns["Key"].Width = 240;
            m_grid3.RowTemplate.Height = 30;
            m_grid3.ClearRows();
            m_grid3.AddRow(new object[] { "说明", "识别完成后显示本次识别的完整汇总（与输出 xlsx 的表3 一致）" });
            page3.Controls.Add(m_grid3);

            m_tabs.TabPages.Add(page0);
            m_tabs.TabPages.Add(page1);
            m_tabs.TabPages.Add(page2);
            m_tabs.TabPages.Add(page3);
        }

        void BuildPage0(TabPage page)
        {
            TableLayoutPanel root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Margin = new Padding(0),
                Padding = new Padding(0)
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            // 左半：图片预览（缩放 / 拖拽平移 / 右上角恢复）
            UIPanel previewPanel = new UIPanel { Dock = DockStyle.Fill, Padding = new Padding(4) };
            UIPanel topBar = new UIPanel { Dock = DockStyle.Top, Height = 38, Padding = new Padding(4, 4, 4, 0) };
            m_btnResetView = new UIButton
            {
                Name = "m_btnResetView",
                Text = "恢复",
                Size = new Size(72, 30),
                Radius = 4,
                Dock = DockStyle.Right,
                FillColor = Color.FromArgb(120, 125, 132)
            };
            m_btnResetView.Click += (s, e) => { if (m_zoomPreview != null) m_zoomPreview.ResetView(); };
            topBar.Controls.Add(m_btnResetView);
            m_zoomPreview = new ZoomPictureBox { Name = "m_zoomPreview", Dock = DockStyle.Fill };
            previewPanel.Controls.Add(m_zoomPreview);
            previewPanel.Controls.Add(topBar);

            // 右半：上 70% 结果列表 + 下 30% 功能按键
            TableLayoutPanel right = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                Margin = new Padding(0),
                Padding = new Padding(0)
            };
            right.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            right.RowStyles.Add(new RowStyle(SizeType.Percent, 70f));
            right.RowStyles.Add(new RowStyle(SizeType.Percent, 30f));

            m_grid0 = NewGrid("m_grid0");
            m_grid0.AddColumn("Index", "序号", 64, DataGridViewContentAlignment.MiddleCenter, true);
            m_grid0.AddColumn("ReadText", "模型识别结果", 220, DataGridViewContentAlignment.MiddleLeft, false);
            m_grid0.AddColumn("Outcome", "OK/NG", 90, DataGridViewContentAlignment.MiddleCenter, true);
            m_grid0.Columns["Index"].HeaderText = "序号";
            m_grid0.Columns["ReadText"].HeaderText = "模型识别结果";
            m_grid0.Columns["Outcome"].HeaderText = "OK/NG";
            m_grid0.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            m_grid0.Columns["Index"].AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
            m_grid0.Columns["Index"].Width = 64;
            m_grid0.RowTemplate.Height = 30;
            m_grid0.SelectionChanged += (s, e) => OnGrid0SelectionChanged();

            TableLayoutPanel btnPanel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3,
                Padding = new Padding(8, 6, 8, 6),
                Margin = new Padding(0)
            };
            btnPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            btnPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 33.33f));
            btnPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 33.33f));
            btnPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 33.34f));

            m_btnCollectCurrent = NewNgButton("当前图片收集");
            m_btnCollectCurrent.Click += (s, e) => CollectCurrent();
            m_btnCollectAll = NewNgButton("一键图片收集");
            m_btnCollectAll.Click += (s, e) => CollectAllNg();
            m_btnOpenNgDir = NewNgButton("打开存储文件夹");
            m_btnOpenNgDir.Click += (s, e) => OpenDirectory(NgDir());

            btnPanel.Controls.Add(m_btnCollectCurrent, 0, 0);
            btnPanel.Controls.Add(m_btnCollectAll, 0, 1);
            btnPanel.Controls.Add(m_btnOpenNgDir, 0, 2);

            right.Controls.Add(m_grid0, 0, 0);
            right.Controls.Add(btnPanel, 0, 1);

            root.Controls.Add(previewPanel, 0, 0);
            root.Controls.Add(right, 1, 0);

            page.Controls.Add(root);
        }

        static UIButton NewNgButton(string text)
        {
            return new UIButton
            {
                Text = text,
                Dock = DockStyle.Fill,
                Radius = 4,
                Margin = new Padding(0, 3, 0, 3),
                FillColor = Color.FromArgb(46, 92, 156)
            };
        }

        UIDataGridView NewGrid(string name)
        {
            return new UIDataGridView
            {
                Name = name,
                Dock = DockStyle.Fill,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                ReadOnly = true,
                RowHeadersVisible = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = false,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
                ColumnHeadersHeight = 28,
                RowTemplate = { Height = 26 }
            };
        }

        static int RowY(int row) { return 12 + row * RowH; }

        static UIButton NewButton(string name, string text, int x, int row, int w, Color fill)
        {
            UIButton b = new UIButton { Name = name, Text = text, Location = new Point(x, RowY(row)), Size = new Size(w, 32), Radius = 4 };
            if (fill != Color.Empty) b.FillColor = fill;
            return b;
        }

        static UIComboBox NewCombo(string name, int x, int row, int w)
        {
            return new UIComboBox
            {
                Name = name,
                Location = new Point(x, RowY(row)),
                Size = new Size(w, 29),
                DropDownStyle = UIDropDownStyle.DropDownList
            };
        }

        static void AddLabel(Control host, string text, int x, int row, int w)
        {
            host.Controls.Add(new UILabel
            {
                Text = text,
                Location = new Point(x, RowY(row) + 5),
                Size = new Size(w, 24),
                TextAlign = ContentAlignment.MiddleLeft
            });
        }

        static UILabel AddInfo(Control host, string name, int x, int row, int w, Color color)
        {
            UILabel l = new UILabel
            {
                Name = name,
                Location = new Point(x, RowY(row) + 3),
                Size = new Size(w, 26),
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = color,
                AutoEllipsis = true
            };
            host.Controls.Add(l);
            return l;
        }

        #endregion

        #region 文件夹与模型列表

        string SelectedFolder()
        {
            int i = m_cmbFolder == null ? -1 : m_cmbFolder.SelectedIndex;
            return i >= 0 && i < m_folders.Count ? m_folders[i] : null;
        }

        string SelectedModel()
        {
            int i = m_cmbModel == null ? -1 : m_cmbModel.SelectedIndex;
            return i >= 0 && i < m_models.Count ? m_models[i] : null;
        }

        /// <summary>刷新采样文件夹下拉（优先选中上次使用的文件夹；keepCurrent 为 true 时保持当前选中）</summary>
        void LoadFolders(bool keepCurrent)
        {
            string current = SelectedFolder();
            bool old = m_loading;
            m_loading = true;
            try
            {
                m_folders.Clear();
                m_folders.AddRange(RecognitionEngine.ListImageFolders());
                m_cmbFolder.Items.Clear();
                foreach (string d in m_folders) m_cmbFolder.Items.Add(FolderDisplay(d));
                int sel = -1;
                if (keepCurrent && current != null) sel = m_folders.FindIndex(f => string.Equals(f, current, StringComparison.OrdinalIgnoreCase));
                if (sel < 0 && !string.IsNullOrEmpty(m_settings.LastFolderName))
                    sel = m_folders.FindIndex(f => string.Equals(Path.GetFileName(f), m_settings.LastFolderName, StringComparison.OrdinalIgnoreCase));
                m_cmbFolder.SelectedIndex = m_folders.Count > 0 ? Math.Max(0, sel) : -1;
            }
            finally { m_loading = old; }
            UpdateFolderInfo();
        }

        void LoadFolders()
        {
            LoadFolders(false);
        }

        static string FolderDisplay(string dir)
        {
            int n = RecognitionEngine.EnumerateImages(dir).Count;
            return Path.GetFileName(dir) + "   （" + n.ToString(CultureInfo.InvariantCulture) + " 张）";
        }

        /// <summary>刷新模型下拉：运行资料\VIDI模型\*.vrws + 参考工程测试模型；优先选中 preferPath</summary>
        void LoadModels(string preferPath)
        {
            bool old = m_loading;
            m_loading = true;
            try
            {
                m_models.Clear();
                foreach (string m in VidiSettings.ListModelDirectory()) AddModel(m);
                string test = VidiSettings.FindTestModel();
                if (test != null) AddModel(test);

                m_cmbModel.Items.Clear();
                for (int i = 0; i < m_models.Count; i++) m_cmbModel.Items.Add(ModelDisplay(m_models[i]));

                int sel = -1;
                if (!string.IsNullOrEmpty(preferPath))
                    sel = m_models.FindIndex(m => string.Equals(m, preferPath, StringComparison.OrdinalIgnoreCase));
                if (sel < 0) sel = m_models.Count > 0 ? 0 : -1;
                m_cmbModel.SelectedIndex = sel;
            }
            finally { m_loading = old; }
            UpdateModelInfo();
        }

        void AddModel(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            if (m_models.Exists(m => string.Equals(m, path, StringComparison.OrdinalIgnoreCase))) return;
            m_models.Add(Path.GetFullPath(path));
        }

        string ModelDisplay(string path)
        {
            string name = Path.GetFileName(path);
            return string.Equals(path, VidiSettings.FindTestModel(), StringComparison.OrdinalIgnoreCase)
                ? name + "（参考工程测试模型）"
                : name;
        }

        void BrowseModel()
        {
            using (OpenFileDialog dlg = new OpenFileDialog { Title = "选择 ViDi 工作区（.vrws）", Filter = "ViDi 工作区 (*.vrws)|*.vrws|所有文件 (*.*)|*.*", CheckFileExists = true })
            {
                string cur = SelectedModel();
                if (!string.IsNullOrEmpty(cur)) dlg.InitialDirectory = Path.GetDirectoryName(cur);
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                int idx = m_models.FindIndex(m => string.Equals(m, dlg.FileName, StringComparison.OrdinalIgnoreCase));
                if (idx < 0)
                {
                    m_models.Add(dlg.FileName);
                    m_cmbModel.Items.Add(ModelDisplay(dlg.FileName));
                    idx = m_models.Count - 1;
                }
                m_cmbModel.SelectedIndex = idx;
            }
        }

        /// <summary>浏览并任选图片文件夹（可为本软件采样输出，也可为来源任意的图片目录）</summary>
        void BrowseFolder()
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog
            {
                Description = "选择待识别图片所在文件夹（支持来源非本软件输出的图片，此时仅保留表1 V码检验结果，增益/曝光以「--」代替）",
                ShowNewFolderButton = false
            })
            {
                string cur = SelectedFolder();
                if (!string.IsNullOrEmpty(cur) && Directory.Exists(cur)) dlg.SelectedPath = cur;
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                string dir = Path.GetFullPath(dlg.SelectedPath);
                if (RecognitionEngine.EnumerateImages(dir).Count == 0)
                {
                    UIMessageTip.ShowWarning("该文件夹内没有可识别的图片（bmp/png/jpg/tif）");
                    return;
                }
                int idx = m_folders.FindIndex(f => string.Equals(f, dir, StringComparison.OrdinalIgnoreCase));
                if (idx < 0)
                {
                    m_folders.Add(dir);
                    m_cmbFolder.Items.Add(FolderDisplay(dir));
                    idx = m_folders.Count - 1;
                }
                m_cmbFolder.SelectedIndex = idx;
                Log.Info("已浏览选择识别文件夹：" + dir);
            }
        }

        void UpdateFolderInfo()
        {
            if (m_labFolderInfo == null) return;
            string dir = SelectedFolder();
            m_labFolderInfo.Text = dir == null
                ? (m_folders.Count == 0 ? "运行资料\\采样图片 下暂无子文件夹（先在主窗体采样或试拍，或点「浏览…」选择外部图片文件夹）" : "未选择文件夹")
                : "路径：" + dir;
        }

        void UpdateModelInfo()
        {
            if (m_labModelInfo == null) return;
            string m = SelectedModel();
            m_labModelInfo.Text = m == null
                ? "未找到模型：请把 .vrws 放入「运行资料\\VIDI模型」后点「刷新」，或点「浏览…」选择"
                : "路径：" + m;
        }

        void UpdateRuleHint()
        {
            if (m_labRuleHint == null) return;
            m_labRuleHint.Text = VinValidator.RuleText(CurrentRule(), m_chkYear.Checked);
        }

        VinRuleMode CurrentRule()
        {
            return m_cmbRule.SelectedIndex == 1 ? VinRuleMode.Reference : VinRuleMode.Standard;
        }

        string BottomText()
        {
            string dir = AppPaths.Info.RecognitionDirectory;
            string rt;
            string err;
            rt = VidiRuntime.CheckAvailable(m_settings, out err) ? "ViDi 运行库：就绪" : "ViDi 运行库：" + FirstLine(err);
            return "结果输出目录：" + dir + "    ｜    " + rt;
        }

        static string FirstLine(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            int i = s.IndexOfAny(new[] { '\r', '\n' });
            return i < 0 ? s : s.Substring(0, i);
        }

        void OpenDirectory(string dir)
        {
            OpenDirectory(dir, "已打开：" + dir);
        }

        void OpenDirectory(string dir, string okText)
        {
            if (string.IsNullOrEmpty(dir)) return;
            try
            {
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            }
            catch (Exception ex)
            {
                UIMessageTip.ShowError("目录无法访问：" + ex.GetType().Name + "：" + ex.Message);
                return;
            }
            string via, lastError;
            if (ShellOpen.OpenFolder(dir, out via, out lastError)) { UIMessageTip.ShowOk(okText); return; }

            string clipNote;
            try { Clipboard.SetText(dir); clipNote = "路径已复制到剪贴板，请在资源管理器地址栏粘贴打开。"; }
            catch { clipNote = "请手动打开以下路径：" + dir; }
            UIMessageTip.ShowWarning("系统拦截了自动打开。" + clipNote, 8000);
            Log.Warn("自动打开目录失败（" + lastError + "）：" + dir);
        }

        #endregion

        #region 识别流程

        void StartRecognition()
        {
            if (m_engine != null && m_engine.IsRunning) return;
            string folder = SelectedFolder();
            if (folder == null) { UIMessageTip.ShowWarning("请先选择采样文件夹"); return; }
            string model = SelectedModel();
            if (string.IsNullOrEmpty(model) || !File.Exists(model)) { UIMessageTip.ShowWarning("请先选择存在的模型文件（.vrws）"); return; }
            int count = RecognitionEngine.EnumerateImages(folder).Count;
            if (count == 0) { UIMessageTip.ShowWarning("该文件夹内没有可识别的图片（bmp/png/jpg/tif）"); return; }

            // 保存设置为本次选择（下次打开窗口沿用）
            m_settings.CheckYearCode = m_chkYear.Checked;
            m_settings.SetRuleMode(CurrentRule());
            m_settings.LastFolderName = Path.GetFileName(folder);
            m_settings.LastModelPath = model;
            m_settings.Save();

            string err;
            if (!VidiRuntime.CheckAvailable(m_settings, out err))
            {
                Log.Error("VIDI 识别不可用：" + err);
                UIMessageBox.ShowError(err);
                m_labStatus.Text = "不可用：" + FirstLine(err);
                m_labBottom.Text = BottomText();
                return;
            }

            lock (m_lock) m_pending.Clear();
            m_shown.Clear();
            m_grid0.ClearRows();
            m_grid1.ClearRows();
            m_grid2.ClearRows();
            m_grid3.ClearRows();
            m_grid3.AddRow(new object[] { "状态", "识别进行中……" });
            m_labRecommend.Text = "识别中，表 2 实时统计（最终推荐在完成后给出）";
            m_labRecommend.ForeColor = Color.FromArgb(30, 60, 120);
            ClearPreview();
            m_done = 0;
            m_total = count;
            m_status = "正在启动…";
            m_progress.Maximum = Math.Max(1, count);
            m_progress.Value = 0;

            m_engine = new RecognitionEngine(folder, model, m_settings);
            m_engine.StatusChanged += OnEngineStatus;
            m_engine.ItemCompleted += OnItemCompleted;
            m_engine.Progress += OnEngineProgress;
            m_engine.Finished += OnEngineFinished;
            m_engine.Start();
            SetRunning(true);
            Log.Info("VIDI 识别开始：文件夹=" + folder + "，模型=" + model + "，图片 " + count + " 张，规则=" + VinValidator.RuleText(CurrentRule(), m_chkYear.Checked));
        }

        void StopRecognition()
        {
            if (m_engine == null || !m_engine.IsRunning) return;
            m_engine.Cancel();
            m_btnStop.Enabled = false;
        }

        void SetRunning(bool running)
        {
            m_btnStart.Enabled = !running;
            m_btnStop.Enabled = running;
            m_btnRefreshFolder.Enabled = !running;
            m_btnBrowseFolder.Enabled = !running;
            m_btnRefreshModel.Enabled = !running;
            m_btnBrowseModel.Enabled = !running;
            m_cmbFolder.Enabled = !running;
            m_cmbModel.Enabled = !running;
            m_cmbRule.Enabled = !running;
            m_chkYear.Enabled = !running;
        }

        // ---- 引擎事件（后台线程）----

        void OnEngineStatus(string text)
        {
            m_status = text;
        }

        void OnItemCompleted(RecognitionRecord rec)
        {
            lock (m_lock) if (m_pending.Count < 100000) m_pending.Enqueue(rec);
        }

        void OnEngineProgress(int done, int total)
        {
            m_done = done;
            m_total = total;
        }

        void OnEngineFinished(RecognitionSummary s)
        {
            try { BeginInvoke(new Action(() => RenderFinished(s))); } catch { }
        }

        // ---- 界面刷新（UI 线程，定时 200ms）----

        void FlushPending()
        {
            if (IsDisposed) return;
            List<RecognitionRecord> batch = new List<RecognitionRecord>();
            lock (m_lock)
            {
                while (m_pending.Count > 0 && batch.Count < 400) batch.Add(m_pending.Dequeue());
            }
            if (batch.Count > 0)
            {
                foreach (RecognitionRecord r in batch)
                {
                    m_shown.Add(r);
                    int idx = m_grid1.AddRow(Grid1Row(r));
                    StyleResultRow(m_grid1, idx, r);
                    int idx0 = m_grid0.AddRow(Grid0Row(r));
                    StyleResultRow(m_grid0, idx0, r);
                }
                if (m_engine != null && m_engine.IsRunning) RenderLiveCombos();
            }
            int done = Math.Min(m_done, m_total);
            m_progress.Maximum = Math.Max(1, m_total);
            m_progress.Value = Math.Min(done, m_progress.Maximum);
            bool running = m_engine != null && m_engine.IsRunning;
            m_labStatus.Text = running ? m_status + "（" + done + "/" + m_total + "）" : m_status;
            if (running) m_labSummary.Text = LiveSummary(done);
        }

        static object[] Grid1Row(RecognitionRecord r)
        {
            return new object[]
            {
                r.Index, r.FileName,
                r.Gain.HasValue ? (object)r.Gain.Value : "--",
                r.Exposure.HasValue ? (object)r.Exposure.Value : "--",
                string.IsNullOrEmpty(r.ReadText) ? "-" : r.ReadText,
                r.OutcomeText, r.Reason, r.TotalMs
            };
        }

        /// <summary>表0 列表行：序号 / 识别文本（VIN码） / 识别结论（OK/NG）</summary>
        static object[] Grid0Row(RecognitionRecord r)
        {
            return new object[]
            {
                r.Index,
                string.IsNullOrEmpty(r.ReadText) ? "-" : r.ReadText,
                r.Outcome == RecognitionOutcome.Correct ? "OK" : "NG"
            };
        }

        static Color OutcomeColor(RecognitionOutcome o)
        {
            return o == RecognitionOutcome.Correct ? CGood : o == RecognitionOutcome.Wrong ? CBad : CMuted;
        }

        /// <summary>结果行着色：前景按结论取色，NG（非 Correct）整行淡红底色。</summary>
        static void StyleResultRow(DataGridView grid, int idx, RecognitionRecord r)
        {
            if (idx < 0 || idx >= grid.Rows.Count) return;
            grid.Rows[idx].DefaultCellStyle.ForeColor = OutcomeColor(r.Outcome);
            if (r.Outcome != RecognitionOutcome.Correct)
                grid.Rows[idx].DefaultCellStyle.BackColor = CNgBack;
        }

        string LiveSummary(int done)
        {
            int correct = 0, wrong = 0, readFail = 0, error = 0;
            foreach (RecognitionRecord r in m_shown)
            {
                switch (r.Outcome)
                {
                    case RecognitionOutcome.Correct: correct++; break;
                    case RecognitionOutcome.Wrong: wrong++; break;
                    case RecognitionOutcome.ReadFailed: readFail++; break;
                    default: error++; break;
                }
            }
            double rate = done > 0 ? (double)correct / done : 0;
            return string.Format(CultureInfo.InvariantCulture, "已识别 {0} ｜ 正确 {1} ｜ 错误 {2} ｜ 读取失败 {3}{4} ｜ 正确率 {5:0.0}%（识别中）",
                done, correct, wrong, readFail, error > 0 ? " ｜ 异常 " + error : string.Empty, rate * 100);
        }

        void RenderLiveCombos()
        {
            List<ComboStat> combos = RecognitionEngine.AggregateCombos(m_shown);
            string rec = RecognitionEngine.BuildRecommendationText(combos, 0, m_shown.Count);
            FillGrid2(combos);
            m_labRecommend.Text = "识别中 · 当前领先：" + rec;
        }

        void FillGrid2(List<ComboStat> combos)
        {
            m_grid2.ClearRows();
            foreach (ComboStat c in combos)
            {
                int idx = m_grid2.AddRow(new object[]
                {
                    c.Gain, c.Exposure, c.Total, c.Correct, c.Wrong, c.ReadFail,
                    (c.CorrectRate * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%",
                    Math.Round(c.AvgMs, 1),
                    c.Recommended ? "推荐" : string.Empty
                });
                if (idx >= 0 && idx < m_grid2.Rows.Count && c.Recommended)
                {
                    m_grid2.Rows[idx].DefaultCellStyle.BackColor = CRecBack;
                    m_grid2.Rows[idx].DefaultCellStyle.ForeColor = CGood;
                }
            }
            if (combos.Count == 0 && m_shown.Count > 0)
            {
                // 全部已识别图片均无增益/曝光 → 外部来源；否则只是个别图片解析失败
                bool allMissing = true;
                foreach (RecognitionRecord r in m_shown)
                    if (r.Gain.HasValue && r.Exposure.HasValue) { allMissing = false; break; }
                m_grid2.AddRow(new object[] { "-", "-", "-", "-", "-", "-", "-", "-",
                    allMissing ? RecognitionEngine.ExternalSourceText() : "未能解析出增益/曝光（需 采样清单.csv 或标准文件名）" });
            }
        }

        void RenderFinished(RecognitionSummary s)
        {
            FlushPending();
            SetRunning(false);
            if (s == null)
            {
                string err = m_engine != null ? m_engine.Error : "未知错误";
                m_status = "启动失败：" + FirstLine(err);
                m_labStatus.Text = m_status;
                m_labRecommend.Text = "识别未能完成：" + FirstLine(err);
                m_labRecommend.ForeColor = CBad;
                m_grid3.ClearRows();
                m_grid3.AddRow(new object[] { "失败原因", err });
                UIMessageBox.ShowError("VIDI 识别失败：\r\n" + err);
                return;
            }

            // 以引擎汇总覆盖实时表（最终排序、推荐标记、停止时的截断统计均以引擎为准）
            if (m_shown.Count != s.Total)
            {
                m_shown.Clear();
                foreach (RecognitionRecord r in m_engine.Records) m_shown.Add(r);
                m_grid1.ClearRows();
                m_grid0.ClearRows();
                foreach (RecognitionRecord r in m_shown)
                {
                    int idx = m_grid1.AddRow(Grid1Row(r));
                    StyleResultRow(m_grid1, idx, r);
                    int idx0 = m_grid0.AddRow(Grid0Row(r));
                    StyleResultRow(m_grid0, idx0, r);
                }
            }
            FillGrid2(s.Combos);
            FillGrid3(s);

            m_labRecommend.ForeColor = Color.FromArgb(192, 0, 0);
            m_labRecommend.Text = s.ExternalSource
                ? RecognitionEngine.ExternalSourceText()
                : s.RecommendationText + (s.Cancelled ? "（本次为中途停止，仅统计已识别部分）" : string.Empty);
            m_labSummary.Text = s.BriefText + (s.Cancelled ? " ｜ 已中途停止" : string.Empty);
            m_status = "完成";
            m_labStatus.Text = "识别完成，用时 " + (s.Elapsed.TotalSeconds).ToString("0.0", CultureInfo.InvariantCulture) + " 秒";
            m_labModelInfo.Text = string.Format(CultureInfo.InvariantCulture, "模型 {0}：{1} 个读码 Stream，设备 {2}，加载 {3} ms ｜ 路径：{4}",
                s.ModelName, s.StreamCount, s.ComputeDevice, s.ModelLoadMs, s.ModelPath);

            if (string.IsNullOrEmpty(s.OutputFile))
            {
                m_labBottom.Text = "结果文件生成失败：" + s.OutputError + "    ｜    输出目录：" + AppPaths.Info.RecognitionDirectory;
                UIMessageTip.ShowWarning("识别完成，但结果文件生成失败：" + s.OutputError, 8000);
            }
            else
            {
                m_labBottom.Text = "结果文件：" + s.OutputFile;
                UIMessageTip.ShowOk("识别完成：" + s.BriefText, 6000);
            }
        }

        void FillGrid3(RecognitionSummary s)
        {
            m_grid3.ClearRows();
            Action<string, object> kv = (k, v) => m_grid3.AddRow(new object[] { k, v });
            kv("识别时间", s.StartTime.ToString("yyyy-MM-dd HH:mm:ss") + " ~ " + s.EndTime.ToString("HH:mm:ss"));
            kv("源文件夹", s.Folder);
            kv("图片来源", s.ExternalSource ? "非本软件输出（仅保留表1 V码检验结果，增益/曝光以「--」代替）" : "本软件采样输出");
            kv("模型文件", s.ModelPath);
            kv("模型内读码 Stream 数", s.StreamCount);
            kv("计算设备", s.ComputeDevice);
            kv("ViDi 运行库", s.Runtime);
            kv("VIN 校验规则", VinValidator.RuleText(s.RuleMode, s.YearCheckEnabled));
            kv("图片总数", s.Total);
            kv("正确数", s.Correct);
            kv("错误数", s.Wrong);
            kv("读取失败数", s.ReadFail);
            kv("处理异常数", s.Error);
            kv("未能解析增益/曝光的图片数", s.Unparsed);
            kv("正确率（正确/总数）", Percent(s.CorrectRate));
            kv("识别率（非读取失败/总数）", Percent(s.ReadRate));
            kv("读出正确率（正确/读出数）", Percent(s.CorrectOfReadRate));
            kv("平均单张耗时 ms", Math.Round(s.AvgMs, 1));
            kv("最长单张耗时 ms", s.MaxMs);
            kv("识别耗时（不含模型加载）秒", Math.Round(s.TotalMs / 1000.0, 2));
            kv("模型加载耗时 ms", s.ModelLoadMs);
            kv("是否中途停止", s.Cancelled ? "是" : "否");
            kv("推荐组合", s.RecommendationText);
            kv("结果文件", string.IsNullOrEmpty(s.OutputFile) ? "（未生成：" + s.OutputError + "）" : s.OutputFile);
        }

        static string Percent(double v)
        {
            return (v * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%";
        }

        #endregion

        #region 图片预览与 NG 收集

        void OnGrid0SelectionChanged()
        {
            if (m_grid0.CurrentRow == null || m_loading) return;
            int idx = m_grid0.CurrentRow.Index;
            if (idx < 0 || idx >= m_shown.Count) return;
            ShowPreview(m_shown[idx]);
        }

        void ShowPreview(RecognitionRecord rec)
        {
            int version = ++m_previewVersion;
            string path = rec.FilePath;
            Task.Run(() =>
            {
                Bitmap bmp = null;
                try
                {
                    // 以只读共享方式打开，不锁定文件；拷贝一份脱离流，避免 GDI+ 持有句柄
                    using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    using (Image img = Image.FromStream(fs))
                        bmp = new Bitmap(img);
                }
                catch { bmp = null; }
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        if (version != m_previewVersion) { if (bmp != null) bmp.Dispose(); return; }
                        m_zoomPreview.Image = bmp;
                    }));
                }
                catch { if (bmp != null) bmp.Dispose(); }
            });
        }

        void ClearPreview()
        {
            m_previewVersion++;
            if (m_zoomPreview != null) m_zoomPreview.Image = null;
        }

        /// <summary>NG 图片收集目录：运行资料\NG图片收集</summary>
        static string NgDir()
        {
            return Path.Combine(AppPaths.Info.DataRoot, "NG图片收集");
        }

        /// <summary>识别结论非正确即视为 NG（错误 / 读取失败 / 处理异常）</summary>
        static bool IsNg(RecognitionRecord r)
        {
            return r != null && r.Outcome != RecognitionOutcome.Correct;
        }

        /// <summary>收集当前选中的一张图片</summary>
        void CollectCurrent()
        {
            if (m_grid0.CurrentRow == null)
            {
                UIMessageTip.ShowWarning("请先在表0列表中选择一张图片");
                return;
            }
            int idx = m_grid0.CurrentRow.Index;
            if (idx < 0 || idx >= m_shown.Count) return;
            string file = m_shown[idx].FilePath;
            CopyToNgDir(new[] { file });
        }

        /// <summary>一键收集所有 NG 图片</summary>
        void CollectAllNg()
        {
            List<string> files = new List<string>();
            foreach (RecognitionRecord r in m_shown)
                if (IsNg(r) && !string.IsNullOrEmpty(r.FilePath)) files.Add(r.FilePath);
            if (files.Count == 0)
            {
                UIMessageTip.ShowWarning("当前没有 NG 图片可收集");
                return;
            }
            CopyToNgDir(files.ToArray());
        }

        /// <summary>复制图片到 NG 收集目录（保留原文件名，同名覆盖，不单独命名）</summary>
        void CopyToNgDir(string[] files)
        {
            if (files == null || files.Length == 0)
            {
                UIMessageTip.ShowWarning("没有可收集的图片");
                return;
            }
            string dir = NgDir();
            try { if (!Directory.Exists(dir)) Directory.CreateDirectory(dir); }
            catch (Exception ex) { UIMessageTip.ShowError("无法创建存储目录：" + ex.Message); return; }

            int ok = 0;
            foreach (string f in files)
            {
                try
                {
                    File.Copy(f, Path.Combine(dir, Path.GetFileName(f)), true);
                    ok++;
                }
                catch (Exception ex) { Log.Warn("收集图片失败：" + f + " → " + ex.Message); }
            }
            UIMessageTip.ShowOk("已收集 " + ok + " 张图片到：" + dir, 6000);
            Log.Info("NG 图片收集完成：" + ok + " 张 → " + dir);
        }

        #endregion

        #region 收尾

        void VidiRecognitionForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (m_engine != null && m_engine.IsRunning)
            {
                if (!UIMessageBox.ShowAsk("识别任务正在运行，确定关闭窗口吗？（当前张识别完后停止，已识别部分照常导出）"))
                {
                    e.Cancel = true;
                    return;
                }
                m_engine.Cancel();
                // 等待后台线程收尾（含 xlsx 导出），最多 8 秒，避免结果文件写一半
                if (!m_engine.Join(8000))
                {
                    UIMessageTip.ShowWarning("识别线程尚未结束，请稍后再关闭窗口");
                    e.Cancel = true;
                    return;
                }
            }
            if (m_timer != null) m_timer.Stop();
            // 保存上次选择（文件夹、模型、规则），下次打开窗口沿用
            string folder = SelectedFolder();
            string model = SelectedModel();
            if (!string.IsNullOrEmpty(folder)) m_settings.LastFolderName = Path.GetFileName(folder);
            if (!string.IsNullOrEmpty(model)) m_settings.LastModelPath = model;
            m_settings.CheckYearCode = m_chkYear.Checked;
            m_settings.SetRuleMode(CurrentRule());
            m_settings.Save();
            ClearPreview();
            Log.Info("VIDI 识别窗口关闭");
        }

        #endregion
    }
}
