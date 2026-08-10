using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Win32;

namespace WLKSUninstaller
{
    /// <summary>
    /// 单条删除结果（用于结果弹窗标注与删除日志 JSON）。
    /// </summary>
    public sealed class DeleteOutcome
    {
        public HitItem Item;   // 对应的白名单条目
        public bool Success;   // true=已删或复验通过；false=失败/残留
        public string Result;  // 已删 / 残留 / 失败 / 拒绝
        public string Detail;  // 备份文件路径、原值记录或错误描述
    }

    /// <summary>
    /// 删除引擎（ADR D6/D7）：
    /// ① 删除前进程检查——考试程序运行中则整体拒绝（清单 §四.5）；
    /// ② 文件/目录 → 移入回收站，可恢复（Microsoft.VisualBasic.FileIO，D6.1）；
    /// ③ 注册表 → 删除前 reg export 备份到 backup\（D6.2），备份失败则整键删除保守拒绝；
    /// ④ 特殊键只删值：Volatile HELPDIR / AppListBackup / ASUS AC_FDS（D6 特殊键处理表）；
    /// ⑤ 删除后逐项复验，标注 已删/残留/失败——单条失败不中断整体（D7.3）；
    /// ⑥ 全程写 logs\删除-时间戳.json（审计用）。
    /// </summary>
    public static class DeleteEngine
    {
        /// <summary>
        /// 执行删除。
        /// items：必须是 DetectEngine 产出的白名单条目（D7.4 不接受手输路径）。
        /// baseDir：EXE 所在目录（backup/ 与 logs/ 旁挂于此，ADR D2）。
        /// report(text)：状态回显。
        /// 返回逐条结果（顺序与 items 一致）。
        /// 进程检查失败时抛出 InvalidOperationException（整体拒绝）。
        /// </summary>
        public static List<DeleteOutcome> Run(List<HitItem> items, string baseDir, Action<string> report)
        {
            // —— ① 进程检查（清单 §四.5）：任一考试程序运行中即整体拒绝，防止删除被占用的文件/注册表 ——
            var running = new List<string>();
            foreach (string name in ResidualSpec.ProcessNames)
            {
                try
                {
                    if (Process.GetProcessesByName(name).Length > 0) running.Add(name + ".EXE");
                }
                catch { /* 进程枚举失败忽略，继续进行其他检查 */ }
            }
            if (running.Count > 0)
                throw new InvalidOperationException(
                    "检测到考试系统进程仍在运行：" + string.Join("、", running) +
                    "。请先关闭相关程序后再执行删除。");

            string backupDir = Path.Combine(baseDir, "backup");
            string logsDir = Path.Combine(baseDir, "logs");
            LogUtil.EnsureDir(backupDir); // ADR D2：数据目录首次运行时自动创建
            LogUtil.EnsureDir(logsDir);

            string stamp = LogUtil.Timestamp();   // 一次删除运行共享一个时间戳（日志/备份文件名）
            int backupSeq = 0;                    // .reg 备份文件序号
            var outcomes = new List<DeleteOutcome>();

            foreach (HitItem item in items)
            {
                report("正在删除 " + item.Target + " …");
                var oc = new DeleteOutcome { Item = item };
                try
                {
                    if (item.Kind == "regkey" || item.Kind == "regval")
                    {
                        // —— ③ 注册表：先备份后删 ——
                        oc.Detail = BackupKey(item, backupDir, stamp, ref backupSeq, report);
                        bool backupFailed = oc.Detail != null && oc.Detail.StartsWith("备份失败");
                        if (backupFailed && item.Kind == "regkey")
                        {
                            // 整键备份失败 → 保守拒绝删除（不可追溯的整键删除不允许发生，D6.2）
                            oc.Success = false;
                            oc.Result = "拒绝";
                        }
                        else
                        {
                            // regval 备份失败仍继续删除：原值已记入 Detail（回退记录），可追溯；
                            // 典型场景是 Volatile 易失键（清单 §三.6，非持久注册表，reg.exe 可能无法导出）
                            DeleteRegItem(item); // 键/值删除（失败抛异常，交由外层捕获）
                            oc.Success = VerifyRegGone(item); // —— ⑤ 复验 ——
                            oc.Result = oc.Success ? "已删" : "残留";
                        }
                    }
                    else
                    {
                        // —— ② 文件/目录/快捷方式：移入回收站（可恢复，绝不物理抹除）——
                        DeletePathToRecycleBin(item.Target);
                        oc.Success = VerifyPathGone(item.Target); // —— ⑤ 复验 ——
                        oc.Result = oc.Success ? "已删" : "残留";
                        if (!oc.Success) oc.Detail = "删除后复验仍存在（可能被占用，请稍后重试）";
                    }
                }
                catch (Exception ex)
                {
                    // —— 逐项容错（D7.3）：单条失败记录原因，不中断整体 ——
                    oc.Success = false;
                    oc.Result = "失败";
                    oc.Detail = ex.Message;
                }
                outcomes.Add(oc);
            }

            // —— ⑥ 删除日志落盘（对账/审计）——
            WriteDeleteLog(logsDir, stamp, outcomes);
            return outcomes;
        }

        // ==================== 备份 ====================

        /// <summary>
        /// 注册表删除前的备份（D6.2）：
        /// regkey（整键）/ regval（单值/指定值）均备份「父键所在的整棵子树」为 .reg 文件
        /// （regval 只删个别值，备份父键可精确还原被删的值的原内容）。
        /// 返回描述文本：备份成功返回文件路径；失败返回以「备份失败」开头的描述
        /// （regkey 由调用方据此拒绝删除；regval 的值内容会记入删除日志，见下方回退逻辑）。
        /// </summary>
        static string BackupKey(HitItem item, string backupDir, string stamp, ref int backupSeq, Action<string> report)
        {
            string targetFile = Path.Combine(backupDir, "reg-" + stamp + "-" + (++backupSeq).ToString("D3") + ".reg");
            report("正在备份注册表 " + item.Target + " …");
            try
            {
                // 调用系统 reg.exe 导出（reg export <键> <文件> /y）；键路径含空格须整体加引号
                var psi = new ProcessStartInfo("reg.exe",
                    "export \"" + item.Target + "\" \"" + targetFile + "\" /y")
                {
                    CreateNoWindow = true,     // 不弹出黑窗口
                    UseShellExecute = false,   // 允许重定向输出
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                };
                using (Process p = Process.Start(psi))
                {
                    string err = p.StandardError.ReadToEnd();
                    p.WaitForExit();
                    // 以「产物存在且非空」为准判定成功（reg.exe 对无效键路径会失败并留下空文件）
                    FileInfo fi = new FileInfo(targetFile);
                    if (!fi.Exists || fi.Length == 0)
                    {
                        if (fi.Exists) { try { fi.Delete(); } catch { } }
                        throw new IOException("reg export 未产出有效文件" + (err.Trim().Length > 0 ? "：" + err.Trim() : ""));
                    }
                }
                return "备份：" + targetFile;
            }
            catch (Exception ex)
            {
                // 回退：regval（只删值/单值）备份失败时，把原值内容记入删除日志（稍后随日志落盘），保证可追溯。
                // 说明：Volatile 易失键（清单 §三.6）不属于持久注册表，reg.exe 可能无法导出，属预期情况。
                string fallback = RecordValuesForLog(item);
                return "备份失败（" + ex.Message + "）" + (fallback.Length > 0 ? "；已记录原值：" + fallback : "");
            }
        }

        /// <summary>读取 regval 条目目标值的原内容（备份失败时的日志回退记录）</summary>
        static string RecordValuesForLog(HitItem item)
        {
            var parts = new List<string>();
            try
            {
                using (RegistryKey k = OpenKey(item.Target, false))
                {
                    if (k == null) return "";
                    if (item.OnlyValues.Count > 0)
                    {
                        foreach (string v in item.OnlyValues)
                        {
                            object val = k.GetValue(v);
                            if (val != null) parts.Add(v + "=" + val.ToString());
                        }
                    }
                    else if (item.ValueName != null)
                    {
                        object val = k.GetValue(item.ValueName);
                        if (val != null) parts.Add(item.ValueName + "=" + val.ToString());
                    }
                }
            }
            catch { }
            return string.Join("; ", parts.ToArray());
        }

        // ==================== 删除 ====================

        /// <summary>
        /// 注册表删除（D6.3）：
        /// regkey → 整键删除（不含 throwOnMissing，键已不存在视为成功）；
        /// regval → 只删指定值（OnlyValues 优先），或删单值（ValueName）。
        /// 特殊键「只删值」规则在这里具体生效：绝不触碰父键本身（D6 特殊键处理表）。
        /// </summary>
        static void DeleteRegItem(HitItem item)
        {
            if (item.Kind == "regkey")
            {
                DeleteSubKeyTree(item.Target);
                return;
            }
            // regval：打开父键（可写）后逐个删值
            using (RegistryKey k = OpenKey(item.Target, true))
            {
                if (k == null) return; // 键已不存在，无需删除
                if (item.OnlyValues.Count > 0)
                {
                    foreach (string v in item.OnlyValues)
                        k.DeleteValue(v, false); // throwOnMissing=false：值已不存在视为成功
                }
                else if (!string.IsNullOrEmpty(item.ValueName))
                {
                    k.DeleteValue(item.ValueName, false);
                }
            }
        }

        /// <summary>整键删除（按 HKLM\ / HKCU\ 前缀定位根键；相对路径不含首段分隔符）</summary>
        static void DeleteSubKeyTree(string full)
        {
            if (full.StartsWith("HKLM\\"))
                Registry.LocalMachine.DeleteSubKeyTree(full.Substring(5), false);
            else if (full.StartsWith("HKCU\\"))
                Registry.CurrentUser.DeleteSubKeyTree(full.Substring(5), false);
        }

        /// <summary>
        /// 文件/目录移入回收站（D6.1，Microsoft.VisualBasic.FileIO 提供原生回收站能力）。
        /// 目录优先整体删除（FileSystem.DeleteDirectory 会连带所有子项，含 PUA 名子目录）；
        /// 文件使用 DeleteFile；两者都不存在视为已清理，直接通过（删除目标不存在不算失败）。
        /// </summary>
        static void DeletePathToRecycleBin(string target)
        {
            if (Directory.Exists(target))
            {
                // 整体移入回收站：OnlyErrorDialogs 抑制对话框（被占用文件会抛异常，由外层逐项容错处理）
                FileSystem.DeleteDirectory(target, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
                return;
            }
            if (File.Exists(target))
            {
                FileSystem.DeleteFile(target, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
                return;
            }
            // 目标已不存在：视为已清理
        }

        // ==================== 复验 ====================

        /// <summary>注册表删除后复验：键/值不再存在才判定为「已删」</summary>
        static bool VerifyRegGone(HitItem item)
        {
            try
            {
                using (RegistryKey k = OpenKey(item.Target, false))
                {
                    if (k == null) return true;                 // 整键已消失
                    if (item.Kind == "regkey") return false;    // 键仍存在 → 残留
                    if (item.OnlyValues.Count > 0)
                    {
                        foreach (string v in item.OnlyValues)
                            if (k.GetValue(v) != null) return false; // 任一目标值仍在 → 残留
                        return true;
                    }
                    if (!string.IsNullOrEmpty(item.ValueName))
                        return k.GetValue(item.ValueName) == null;
                    return true;
                }
            }
            catch { return false; } // 无法访问时按残留报告（宁严勿松）
        }

        /// <summary>文件/目录删除后复验</summary>
        static bool VerifyPathGone(string target)
        {
            try { return !Directory.Exists(target) && !File.Exists(target); }
            catch { return false; }
        }

        /// <summary>按 "HKLM\" / "HKCU\" 前缀打开注册表键</summary>
        static RegistryKey OpenKey(string full, bool writable)
        {
            if (full.StartsWith("HKLM\\")) return Registry.LocalMachine.OpenSubKey(full.Substring(5), writable);
            if (full.StartsWith("HKCU\\")) return Registry.CurrentUser.OpenSubKey(full.Substring(5), writable);
            return null;
        }

        // ==================== 删除日志 ====================

        /// <summary>
        /// 删除日志落盘（logs\删除-时间戳.json，ADR D6.2/D5）：
        /// 每条含 类别/目标/结果/明细（备份文件或错误），供删除后对账与恢复参考。
        /// JSON 手写序列化（LogUtil.Esc 转义），保持零依赖。
        /// </summary>
        static void WriteDeleteLog(string logsDir, string stamp, List<DeleteOutcome> outcomes)
        {
            int ok = 0, fail = 0;
            foreach (DeleteOutcome oc in outcomes) { if (oc.Success) ok++; else fail++; }

            var sb = new StringBuilder(256);
            sb.Append("{\"deletedAt\":\"").Append(LogUtil.Esc(stamp)).Append("\",\"summary\":\"").Append(LogUtil.Esc("成功 " + ok + " / 失败 " + fail)).Append("\",\"items\":[");
            bool first = true;
            foreach (DeleteOutcome oc in outcomes)
            {
                if (!first) sb.Append(',');
                first = false;
                HitItem it = oc.Item;
                sb.Append("{\"category\":\"").Append(LogUtil.Esc(it.Category))
                  .Append("\",\"kind\":\"").Append(LogUtil.Esc(it.Kind))
                  .Append("\",\"target\":\"").Append(LogUtil.Esc(it.Target))
                  .Append("\",\"valueName\":\"").Append(LogUtil.Esc(it.ValueName))
                  .Append("\",\"result\":\"").Append(LogUtil.Esc(oc.Result))
                  .Append("\",\"detail\":\"").Append(LogUtil.Esc(oc.Detail))
                  .Append("\"}");
            }
            sb.Append("]}");
            try
            {
                LogUtil.WriteFile(Path.Combine(logsDir, "删除-" + stamp + ".json"), sb.ToString());
            }
            catch { /* 日志写入失败不影响删除结果展示（异常时已有逐条记录） */ }
        }
    }
}