using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;

namespace WLKSUninstaller
{
    /// <summary>
    /// 主窗体（ADR D4 UI 形态）：
    /// - 两个按钮：「检测」（初始可点）、「删除」（初始灰色不可点）；
    /// - StatusStrip 状态栏：进度条（不定进度 Marquee）+ 文案；
    /// - 检测在后台线程执行（注册表全量扫描需数秒~数十秒，UI 不冻结）；
    /// - 检测结果以只读非模态弹窗（ResultsForm）呈现；命中数 > 0 时「删除」按钮亮起；
    /// - 所有操作均保留在主窗体，弹窗内无任何按钮。
    /// </summary>
    public sealed class MainForm : Form
    {
        // —— UI 控件 ——
        readonly Button btnDetect = new Button();
        readonly Button btnDelete = new Button();
        readonly Label lblHint = new Label();
        readonly StatusStrip statusStrip = new StatusStrip();
        readonly ToolStripStatusLabel lblStatus = new ToolStripStatusLabel();
        readonly ToolStripProgressBar pBar = new ToolStripProgressBar();

        // —— 后台任务（检测/删除各一个，串行使用）——
        readonly BackgroundWorker bwDetect = new BackgroundWorker();
        readonly BackgroundWorker bwDelete = new BackgroundWorker();

        ResultsForm results;            // 只读结果弹窗（惰性创建，非模态）
        List<HitItem> currentItems;     // 最近一次检测的删除白名单（空表 = 已清空）

        public MainForm()
        {
            // —— 窗体基础（Win11 中文字体；固定尺寸，极简形态）——
            Text = "万维考试系统残留清理工具";
            Size = new Size(520, 190);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            Font = new Font("Microsoft YaHei UI", 9F);

            // —— “检测”按钮：启动后台检测 ——
            btnDetect.Text = "检测";
            btnDetect.SetBounds(16, 16, 110, 36);
            btnDetect.Click += BtnDetect_Click;

            // —— “删除”按钮：初始置灰（ADR D4：未检测或零命中时不可点，杜绝盲删）——
            btnDelete.Text = "删除";
            btnDelete.SetBounds(140, 16, 110, 36);
            btnDelete.Enabled = false;
            btnDelete.Click += BtnDelete_Click;

            // —— 提示文案 ——
            lblHint.Text = "提示：检测结果仅供审阅；文件将移入回收站（可恢复），注册表删除前自动备份到 backup\\ 目录。";
            lblHint.SetBounds(16, 66, 488, 40);
            lblHint.ForeColor = Color.DimGray;

            // —— 状态栏：进度条 + 文案 ——
            pBar.Style = ProgressBarStyle.Marquee; // 不定进度（检测耗时不固定）
            pBar.Visible = false;
            statusStrip.Items.Add(lblStatus);
            statusStrip.Items.Add(pBar);
            lblStatus.Text = "就绪";
            lblStatus.Spring = true;

            Controls.Add(btnDetect);
            Controls.Add(btnDelete);
            Controls.Add(lblHint);
            Controls.Add(statusStrip);

            // —— 后台任务接线 ——
            bwDetect.WorkerReportsProgress = true;
            bwDetect.DoWork += BwDetect_DoWork;
            bwDetect.ProgressChanged += BwDetect_ProgressChanged;
            bwDetect.RunWorkerCompleted += BwDetect_Completed;

            bwDelete.WorkerReportsProgress = true;
            bwDelete.DoWork += BwDelete_DoWork;
            bwDelete.ProgressChanged += BwDelete_ProgressChanged;
            bwDelete.RunWorkerCompleted += BwDelete_Completed;

            // 任务进行中禁止关窗（避免删除/检测中途被关闭导致状态不清）
            FormClosing += MainForm_FormClosing;
        }

        // ==================== 检测 ====================

        void BtnDetect_Click(object sender, EventArgs e)
        {
            if (bwDetect.IsBusy || bwDelete.IsBusy) return;
            btnDetect.Enabled = false;
            btnDelete.Enabled = false;
            lblStatus.Text = "正在检测…";
            pBar.Visible = true;
            bwDetect.RunWorkerAsync();
        }

        /// <summary>后台执行三阶段检测（D5）；检测过程中的进度回调转发为 ReportProgress（UI 线程安全）</summary>
        void BwDetect_DoWork(object sender, DoWorkEventArgs e)
        {
            e.Result = DetectEngine.Detect((text, count) => bwDetect.ReportProgress(0, text + "，已找到 " + count + " 项"));
        }

        void BwDetect_ProgressChanged(object sender, ProgressChangedEventArgs e)
        {
            lblStatus.Text = (string)e.UserState;
        }

        void BwDetect_Completed(object sender, RunWorkerCompletedEventArgs e)
        {
            pBar.Visible = false;
            btnDetect.Enabled = true;

            if (e.Error != null) // 阶段级异常已在引擎内兜底，此处仅防御
            {
                lblStatus.Text = "检测失败：" + e.Error.Message;
                return;
            }

            currentItems = (List<HitItem>)e.Result;
            lblStatus.Text = "检测完成：找到 " + currentItems.Count + " 项残留（已写入 logs\\）";

            // —— 刷新/新建只读结果弹窗（重复检测直接替换内容，避免展示过期结果）——
            if (results == null || results.IsDisposed) results = new ResultsForm(this);
            results.RefreshAll(currentItems);
            if (!results.Visible) results.Show(); // 非模态：看列表的同时可点主窗体「删除」
            results.Activate();

            // —— 命中数 > 0 时删除按钮亮起（ADR D4 交互流程）——
            btnDelete.Enabled = currentItems.Count > 0;
        }

        // ==================== 删除 ====================

        void BtnDelete_Click(object sender, EventArgs e)
        {
            if (bwDelete.IsBusy || bwDetect.IsBusy || currentItems == null || currentItems.Count == 0) return;

            // 审阅式删除确认（D1 核心需求形态）：明确列出将删除的条目数
            DialogResult confirm = MessageBox.Show(this,
                "即将删除检测到的 " + currentItems.Count + " 项残留。\r\n\r\n" +
                "• 文件/目录将移入回收站，可恢复\r\n" +
                "• 注册表删除前自动备份 .reg 到 backup\\ 目录\r\n" +
                "• 删除后自动复验并写入 logs\\ 日志\r\n\r\n" +
                "是否继续？",
                "确认删除",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);
            if (confirm != DialogResult.Yes) return;

            btnDetect.Enabled = false;
            btnDelete.Enabled = false;
            lblStatus.Text = "正在删除…";
            pBar.Visible = true;
            bwDelete.RunWorkerAsync(currentItems); // 白名单随任务传入（快照，防并发修改）
        }

        /// <summary>后台执行删除（D6）；进度回调转发为 ReportProgress</summary>
        void BwDelete_DoWork(object sender, DoWorkEventArgs e)
        {
            var items = (List<HitItem>)e.Argument;
            // baseDir = EXE 同目录：backup/ 与 logs/ 旁挂于此（ADR D2 部署形态）
            e.Result = DeleteEngine.Run(items, AppDomain.CurrentDomain.BaseDirectory, text => bwDelete.ReportProgress(0, text));
        }

        void BwDelete_ProgressChanged(object sender, ProgressChangedEventArgs e)
        {
            lblStatus.Text = (string)e.UserState;
        }

        void BwDelete_Completed(object sender, RunWorkerCompletedEventArgs e)
        {
            pBar.Visible = false;
            btnDetect.Enabled = true;

            if (e.Error != null)
            {
                // 删除被整体拒绝（典型：考试进程仍在运行，清单 §四.5 / D6.4）
                btnDelete.Enabled = currentItems != null && currentItems.Count > 0;
                lblStatus.Text = "删除未执行";
                MessageBox.Show(this, e.Error.Message, "删除未执行",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var outcomes = (List<DeleteOutcome>)e.Result;
            int ok = 0, fail = 0;
            foreach (DeleteOutcome oc in outcomes) { if (oc.Success) ok++; else fail++; }
            lblStatus.Text = "删除完成：成功 " + ok + " 项 / 失败 " + fail + " 项（备份与日志见 backup\\、logs\\）";

            // —— 结果弹窗同步标注「[已删]/[失败]」——
            if (results != null && !results.IsDisposed) results.ApplyOutcomes(outcomes);

            if (fail > 0)
            {
                // 展示失败明细（最多 3 条），其余见 logs\ 删除日志
                var sb = new System.Text.StringBuilder("以下条目未能删除（详见 logs\\ 删除日志）：\r\n\r\n");
                int shown = 0;
                foreach (DeleteOutcome oc in outcomes)
                {
                    if (oc.Success || shown >= 3) continue;
                    sb.Append("• ").Append(oc.Item.Target).Append("\r\n  ").Append(oc.Result).Append("：").Append(oc.Detail).Append("\r\n");
                    shown++;
                }
                MessageBox.Show(this, sb.ToString(), "部分删除失败",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            // 只要当前白名单非空，「删除」按钮保持可重试（已删项会幂等跳过：复验判定其已不存在）
            btnDelete.Enabled = currentItems != null && currentItems.Count > 0;
        }

        /// <summary>任务进行中拦截关窗（防中途退出导致状态不清）</summary>
        void MainForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (bwDetect.IsBusy || bwDelete.IsBusy)
            {
                e.Cancel = true;
                lblStatus.Text = "任务进行中，请稍候…";
            }
        }
    }
}