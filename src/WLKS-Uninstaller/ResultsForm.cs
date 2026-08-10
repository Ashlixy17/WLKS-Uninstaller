using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace WLKSUninstaller
{
    /// <summary>
    /// 只读结果弹窗（ADR D4）：
    /// - 非模态（Show + Owner 主窗体）：用户看列表时无需关窗即可点主窗体「删除」按钮；
    /// - Owner 保证弹窗永远在主窗体之上，主窗体关闭时自动一并关闭；
    /// - 弹窗内无任何按钮，所有操作均保留在主窗体（单一职责原则）；
    /// - 列表按「文件 / 注册表 / 快捷方式 / 开始菜单」分组展示。
    /// </summary>
    public sealed class ResultsForm : Form
    {
        readonly ListView lv = new ListView();
        List<HitItem> items = new List<HitItem>(); // 当前展示的白名单条目（与主窗体 currentItems 同步）

        public ResultsForm(Form owner)
        {
            Owner = owner; // 永远置顶于主窗体之上
            Text = "检测结果 — 共 0 项";
            Size = new Size(960, 540);
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;  // 归属主窗体的附属窗体，不占任务栏
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); // 与主窗体一致的 EXE 嵌入图标

            // —— 只读列表初始设置 ——
            lv.Dock = DockStyle.Fill;
            lv.View = View.Details;
            lv.FullRowSelect = true;
            lv.GridLines = true;
            lv.MultiSelect = false;
            lv.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            lv.Columns.Add("类别", 90);
            lv.Columns.Add("目标", 560);
            lv.Columns.Add("说明", 280);
            Controls.Add(lv);
        }

        /// <summary>
        /// 用最新检测结果刷新窗口（再次检测时直接替换旧内容，避免展示过期结果；D4 技术细节）。
        /// </summary>
        public void RefreshAll(List<HitItem> newItems)
        {
            items = newItems;
            Rebuild();
        }

        /// <summary>
        /// 删除完成后刷新窗口：按删除结果给行加状态前缀并更新说明列（D4 技术细节）。
        /// outcomes 与 items 顺序一一对应（DeleteEngine 保持传入顺序）。
        /// </summary>
        public void ApplyOutcomes(List<DeleteOutcome> outcomes)
        {
            // 按条目引用建立结果映射（同一轮删除内对象引用稳定）
            var map = new Dictionary<HitItem, DeleteOutcome>();
            foreach (DeleteOutcome oc in outcomes)
                if (!map.ContainsKey(oc.Item)) map[oc.Item] = oc;
            foreach (ListViewItem row in lv.Items)
            {
                HitItem item = row.Tag as HitItem;
                DeleteOutcome oc;
                if (item == null || !map.TryGetValue(item, out oc)) continue;
                if (oc.Success)
                {
                    // 成功：行目标前加「[已删]」前缀并置灰（灰显历史行，视觉上区分已处理项）
                    row.ForeColor = Color.Gray;
                    row.Text = "[已删] " + row.Text;
                    if (oc.Detail != null && oc.Detail.Length > 0) row.SubItems[2].Text = oc.Detail;
                }
                else
                {
                    // 失败/拒绝/残留：醒目红色标注原因
                    row.ForeColor = Color.Firebrick;
                    row.Text = "[失败] " + row.Text;
                    if (oc.Detail != null && oc.Detail.Length > 0) row.SubItems[2].Text = oc.Result + "：" + oc.Detail;
                    else row.SubItems[2].Text = oc.Result;
                }
            }
        }

        /// <summary>整窗重建列表（按类别分组）</summary>
        void Rebuild()
        {
            lv.BeginUpdate();
            lv.Items.Clear();
            lv.Groups.Clear();

            // 分组顺序固定：文件 → 注册表 → 快捷方式 → 开始菜单
            AddGroup("文件");
            AddGroup("注册表");
            AddGroup("快捷方式");
            AddGroup("开始菜单");

            foreach (HitItem item in items)
            {
                var row = new ListViewItem(item.Category);
                row.SubItems.Add(item.Target);
                row.SubItems.Add(item.Note);
                row.Group = FindGroup(item.Category);
                row.Tag = item; // 删除完成后按引用回标状态（ApplyOutcomes 使用）
                lv.Items.Add(row);
            }

            // 标题同步展示总数
            Text = "检测结果 — 共 " + items.Count + " 项";
            lv.EndUpdate();
        }

        void AddGroup(string key)
        {
            lv.Groups.Add(new ListViewGroup(key, HorizontalAlignment.Left));
        }

        ListViewGroup FindGroup(string key)
        {
            foreach (ListViewGroup g in lv.Groups)
                if (g.Header == key) return g;
            return null;
        }
    }
}