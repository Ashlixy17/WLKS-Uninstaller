using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace WLKSUninstaller
{
    /// <summary>
    /// 检测引擎（ADR D5）：三阶段检测，全部在后台线程执行（UI 不冻结）。
    /// 阶段1 静态文件/目录（<1 秒）；
    /// 阶段2 快捷方式与开始菜单（含损坏编码名兜底）；
    /// 阶段3 注册表（定点查询 + 全量递归扫描，发现清单外动态残留）。
    /// 输出仅含「实际存在」的残留项，即删除白名单（D7.4）。
    /// 设计原则：不做 C 盘全盘文件扫描（D5 否决方案）；单阶段异常不阻断整次检测（D7.3 逐项容错精神）。
    /// </summary>
    public static class DetectEngine
    {
        /// <summary>
        /// 执行完整检测。
        /// report(text, foundCount)：检测过程中的状态回显与「已找到 N 项」计数（进度条 + 状态栏共用）。
        /// 检测完成后将结果落盘 logs\检测-时间戳.json（ADR D5 阶段3：审计用途，供删除后对账）。
        /// </summary>
        public static List<HitItem> Detect(Action<string, int> report)
        {
            var hits = new List<HitItem>();
            try { DetectFiles(hits, report); }
            catch (Exception ex) { report("文件检测阶段出错：" + ex.Message, hits.Count); }
            try { DetectShortcutsAndStartMenu(hits, report); }
            catch (Exception ex) { report("快捷方式检测阶段出错：" + ex.Message, hits.Count); }
            try { DetectRegistry(hits, report); }
            catch (Exception ex) { report("注册表检测阶段出错：" + ex.Message, hits.Count); }

            // 检测结果落盘（零命中也写入，保留完整的审计轨迹）
            try
            {
                string logsDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs");
                LogUtil.EnsureDir(logsDir);
                WriteDetectLog(logsDir, hits);
            }
            catch { /* 日志写入失败不影响检测结果展示 */ }
            return hits;
        }

        /// <summary>
        /// 检测日志落盘（logs\检测-时间戳.json，ADR D5）：
        /// 每条含 类别/动作类型/目标/值名/说明；手写 JSON 序列化（LogUtil.Esc），保持零依赖。
        /// </summary>
        static void WriteDetectLog(string logsDir, List<HitItem> hits)
        {
            var sb = new StringBuilder(256);
            sb.Append("{\"detectedAt\":\"").Append(LogUtil.Esc(LogUtil.Timestamp()))
              .Append("\",\"count\":").Append(hits.Count).Append(",\"items\":[");
            bool first = true;
            foreach (HitItem h in hits)
            {
                if (!first) sb.Append(',');
                first = false;
                string values = "";
                if (h.OnlyValues.Count > 0) values = string.Join("|", h.OnlyValues.ToArray());
                sb.Append("{\"category\":\"").Append(LogUtil.Esc(h.Category))
                  .Append("\",\"kind\":\"").Append(LogUtil.Esc(h.Kind))
                  .Append("\",\"target\":\"").Append(LogUtil.Esc(h.Target))
                  .Append("\",\"valueName\":\"").Append(LogUtil.Esc(h.ValueName))
                  .Append("\",\"onlyValues\":\"").Append(LogUtil.Esc(values))
                  .Append("\",\"note\":\"").Append(LogUtil.Esc(h.Note))
                  .Append("\"}");
            }
            sb.Append("]}");
            LogUtil.WriteFile(Path.Combine(logsDir, "检测-" + LogUtil.Timestamp() + ".json"), sb.ToString());
        }

        // ==================== 阶段1：静态文件/目录 ====================

        /// <summary>阶段1：对清单 8 项静态路径做存在性检测；带 SHA1 要求的项先比对哈希（清单 §二、§四.4）</summary>
        static void DetectFiles(List<HitItem> hits, Action<string, int> report)
        {
            report("正在检测文件与目录…", hits.Count);
            foreach (ResidualSpec.FileCheck f in ResidualSpec.StaticFiles)
            {
                bool fileExists = File.Exists(f.Path);
                bool dirExists = Directory.Exists(f.Path);
                if (!fileExists && !dirExists) continue; // 本机已无此残留，跳过

                if (f.Sha1 != null)
                {
                    // D7.1 防误删：哈希不一致说明是系统自己的同名文件（如 vbscript.dll 与 VBSCRIPT.DLL 无关），绝不能删
                    string sha1 = ComputeSha1(f.Path);
                    if (sha1 == null || !sha1.Equals(f.Sha1, StringComparison.OrdinalIgnoreCase)) continue;
                    hits.Add(new HitItem { Category = "文件", Kind = "path", Target = f.Path, Note = f.Source + "（SHA1 与清单一致）" });
                }
                else
                {
                    hits.Add(new HitItem { Category = "文件", Kind = "path", Target = f.Path, Note = f.Source });
                }
                report("正在检测文件与目录…", hits.Count);
            }
        }

        /// <summary>计算文件 SHA1（十六进制大写）。读取失败（占用/权限）返回 null，调用方按「不判残留」处理</summary>
        static string ComputeSha1(string path)
        {
            try
            {
                using (FileStream fs = File.OpenRead(path))
                using (SHA1 sha = SHA1.Create())
                {
                    byte[] h = sha.ComputeHash(fs);
                    var sb = new StringBuilder(40);
                    foreach (byte b in h) sb.Append(b.ToString("X2"));
                    return sb.ToString();
                }
            }
            catch { return null; }
        }

        // ==================== 阶段2：快捷方式与开始菜单 ====================

        /// <summary>阶段2：检测桌面与开始菜单（用户 + 公共两份）的快捷方式与残留文件夹（清单 §二.9、§四.3）</summary>
        static void DetectShortcutsAndStartMenu(List<HitItem> hits, Action<string, int> report)
        {
            var roots = new List<string>();
            // 当前用户桌面（OneDrive 重定向等场景下取到的仍是有效桌面路径）
            AddIfExists(roots, Environment.GetFolderPath(Environment.SpecialFolder.Desktop));
            // 公共桌面（C:\Users\Public\Desktop）
            AddIfExists(roots, Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
            // 用户开始菜单（AppData\Roaming\Microsoft\Windows\Start Menu\Programs）
            AddIfExists(roots, Environment.GetFolderPath(Environment.SpecialFolder.StartMenu));
            // 公共开始菜单（ProgramData 版）
            AddIfExists(roots, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu));

            foreach (string root in roots)
            {
                // 开始菜单根目录路径固定包含 "Start Menu" 字样，用于识别「文件夹级」检测规则的作用范围
                bool isStartMenu = root.IndexOf("Start Menu", StringComparison.OrdinalIgnoreCase) >= 0;
                WalkDir(root, isStartMenu, hits, report);
            }
        }

        /// <summary>把存在的目录加入遍历根列表</summary>
        static void AddIfExists(List<string> list, string path)
        {
            if (!string.IsNullOrEmpty(path) && Directory.Exists(path)) list.Add(path);
        }

        /// <summary>
        /// 递归遍历目录：
        /// 对开始菜单目录先做「文件夹级」判断——命中则整文件夹删除、不再深入（其下层快捷方式随之消失）；
        /// 其余目录逐个检测 *.lnk。
        /// </summary>
        static void WalkDir(string dir, bool isStartMenu, List<HitItem> hits, Action<string, int> report)
        {
            string name = Path.GetFileName(dir);

            if (isStartMenu)
            {
                // ①「万维全自动网络考试系统」：目录名须同时含 万、维、系、统 四个码位（清单 §四.3）
                if (ContainsAllChars(name, ResidualSpec.StartMenuNameChars))
                {
                    hits.Add(new HitItem { Category = "开始菜单", Kind = "startfolder", Target = dir, Note = "开始菜单残留文件夹「万维全自动网络考试系统」（按 Unicode 码位匹配）" });
                    report("正在检测快捷方式…", hits.Count);
                    return; // 整文件夹删除，无需继续深入
                }

                // ② 编码损坏名文件夹（名含 U+FFFD 替换字符）：只有其中含 WLKS 快捷方式才判残留（清单 §四.3 兜底）
                if (name.IndexOf('\uFFFD') >= 0 && DirContainsWlksLnk(dir))
                {
                    hits.Add(new HitItem { Category = "开始菜单", Kind = "startfolder", Target = dir, Note = "编码损坏的开始菜单残留文件夹（按 .lnk 二进制内容匹配命中）" });
                    report("正在检测快捷方式…", hits.Count);
                    return;
                }
            }

            // 逐个检测本目录下的 .lnk 快捷方式
            foreach (string lnk in Directory.GetFiles(dir, "*.lnk"))
                CheckLnk(lnk, hits, report);

            // 递归子目录（个别无权限目录可能抛异常，单独捕获后跳过）
            foreach (string sub in Directory.GetDirectories(dir))
            {
                try { WalkDir(sub, isStartMenu, hits, report); }
                catch (UnauthorizedAccessException) { }
                catch (IOException) { }
            }
        }

        /// <summary>目录内（仅直接子级）是否存在按二进制内容命中 WLKS 的 .lnk 文件</summary>
        static bool DirContainsWlksLnk(string dir)
        {
            try
            {
                foreach (string f in Directory.GetFiles(dir, "*.lnk"))
                {
                    try { if (LnkMentionsWlks(f)) return true; }
                    catch { }
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// 单条 .lnk 检测，三种信号任一命中即判残留（清单 §二.9、§四.3）：
        /// ① 二进制内容含 WLKS（编码损坏快捷方式的兜底手段，TargetPath 可能读为空）；
        /// ② TargetPath 指向 C:\WLKS（WScript.Shell COM 读取）；
        /// ③ 文件名含「万维」或「考试」码位。
        /// </summary>
        static void CheckLnk(string lnk, List<HitItem> hits, Action<string, int> report)
        {
            string name = Path.GetFileName(lnk);
            string why = null;

            // ① 二进制内容兜底（读取异常按未命中处理，不阻断其他检测）
            bool mentionWlks = false;
            try { mentionWlks = LnkMentionsWlks(lnk); } catch { }

            // ② TargetPath 指向 C:\WLKS（大小写不敏感）
            string target = ReadLnkTarget(lnk);
            if (target != null && target.IndexOf("WLKS", StringComparison.OrdinalIgnoreCase) >= 0)
                why = "目标指向 " + target;

            // ③ 文件名含「万维」（万=U+4E07、维=U+7EF4）或「考试」（考=U+8003、试=U+8BD5）
            bool nameHasWanWei = ContainsAllChars(name, new[] { '\u4E07', '\u7EF4' });
            bool nameHasExam = ContainsAllChars(name, new[] { '\u8003', '\u8BD5' });
            if (why == null && (nameHasWanWei || nameHasExam))
                why = "文件名含「万维/考试」";

            if (why == null && mentionWlks)
                why = "按 .lnk 二进制内容匹配命中";

            if (why == null) return; // 三种信号均未命中 → 无关快捷方式

            hits.Add(new HitItem { Category = "快捷方式", Kind = "lnk", Target = lnk, Note = why });
            report("正在检测快捷方式…", hits.Count);
        }

        /// <summary>
        /// 通过 WScript.Shell COM 读取 .lnk 的 TargetPath。
        /// 用反射（ProgID 动态调用）而非早期绑定，避免引入 COM 互操作程序集，保持单文件零依赖。
        /// 读取失败（编码损坏/权限）返回 null，由二进制内容检测兜底（清单 §四.3）。
        /// </summary>
        static string ReadLnkTarget(string lnk)
        {
            try
            {
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return null;
                object shell = Activator.CreateInstance(shellType);
                object shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                object target = shortcut.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, shortcut, null);
                return target as string;
            }
            catch { return null; }
        }

        /// <summary>
        /// 按二进制内容搜索 WLKS 相关字符串（清单 §四.3 兜底方案）。
        /// .lnk 文件内同时存有 ANSI 与 Unicode（UTF-16LE）两套路径，
        /// 因此将文件字节以 Latin-1 逐字节无损映射为字符串并统一转小写后搜索：
        ///   ① 直接小写 "c:\wlks"（ANSI 存储形式）；
        ///   ② 每字符间夹 \0 的小写 "c:\wlks"（UTF-16LE 存储形式）；
        ///   ③ 纯 "wlks" 子串（无路径上下文的极端情况兜底）。
        /// </summary>
        static bool LnkMentionsWlks(string lnk)
        {
            byte[] data = File.ReadAllBytes(lnk);
            // Latin-1（代码页 28591）：字节→字符 1:1 无损映射，任何字节都不会被解释坏
            string lower = Encoding.GetEncoding(28591).GetString(data).ToLowerInvariant();
            if (lower.IndexOf("c:\\wlks", StringComparison.Ordinal) >= 0) return true;
            if (lower.IndexOf(ToUtf16View("c:\\wlks"), StringComparison.Ordinal) >= 0) return true;
            if (lower.IndexOf("wlks", StringComparison.Ordinal) >= 0) return true;
            return false;
        }

        /// <summary>把普通字符串转换成其在 UTF-16LE 字节流中的「逐字视图」字符串（每字符后补一个 \0）</summary>
        static string ToUtf16View(string s)
        {
            var sb = new StringBuilder(s.Length * 2);
            foreach (char c in s) { sb.Append(c); sb.Append('\0'); }
            return sb.ToString();
        }

        /// <summary>字符串是否同时包含给定的全部字符（码位级匹配，用于中文目录名检测）</summary>
        static bool ContainsAllChars(string s, char[] chars)
        {
            foreach (char c in chars)
                if (s.IndexOf(c) < 0) return false;
            return true;
        }

        // ==================== 阶段3：注册表 ====================

        /// <summary>
        /// 阶段3：注册表检测（D5 阶段2）。
        /// 3a 清单内定点查询（TypeLib/CLSID/文件关联/特殊键，瞬回）；
        /// 3b 全量递归扫描 HKLM\SOFTWARE + HKCU\SOFTWARE（发现清单外动态残留，数秒~数十秒）；
        /// 3c 去重与压制（整键删除项覆盖其下单值项，「只删值」条目覆盖同名扫描结果）。
        /// </summary>
        static void DetectRegistry(List<HitItem> hits, Action<string, int> report)
        {
            report("正在检测注册表（定点项）…", hits.Count);
            var fixedKeys = new List<string>();                    // 已定点判为「整键删除」的键（压制扫描中的同键重复项）
            var fixedOnlyValues = new List<KeyValuePair<string, string>>(); // 已定点「只删值」的 (键, 值名) 对（压制扫描中的同值重复项）

            // —— 3a-1 文件关联（清单 §三.1）——
            AddExistingKey(hits, report, fixedKeys, "文件关联 wwjtwants（清单 §三.1，指向 C:\\WLKS\\cf.exe）", ResidualSpec.FileAssocKey);

            // —— 3a-2 TypeLib 类型库（清单 §三.2）：64 位与 WOW6432Node 各一份 ——
            foreach (string g in ResidualSpec.TypeLibGuids)
            {
                AddExistingKey(hits, report, fixedKeys, "TypeLib 类型库（64 位，清单 §三.2）", ResidualSpec.TypeLibBase64 + "\\" + g);
                AddExistingKey(hits, report, fixedKeys, "TypeLib 类型库（WOW6432Node，清单 §三.2）", ResidualSpec.TypeLibBaseWow + "\\" + g);
            }

            // —— 3a-3 COM 类注册 CLSID（清单 §三.3，全部位于 WOW6432Node）——
            foreach (string g in ResidualSpec.ClsidGuids)
                AddExistingKey(hits, report, fixedKeys, "COM 类注册 CLSID（WOW6432Node，清单 §三.3）", ResidualSpec.ClsidBaseWow + "\\" + g);

            // —— 3a-4 ASUS 奥创中心应用追踪（清单 §三.4：只删 87/88/131 三个值，其余值保留）——
            AddOnlyValues(hits, report, fixedOnlyValues, "ASUS 奥创中心追踪（只删 87/88/131 值）", ResidualSpec.AsusDataKey, ResidualSpec.AsusValues);

            // —— 3a-5 磁贴备份 AppListBackup（清单 §三.5：只删 2 个值，勿删整键）——
            AddOnlyValues(hits, report, fixedOnlyValues, "开始菜单磁贴备份（只删 2 个值，勿删整键）", ResidualSpec.AppListBackupKey, ResidualSpec.AppListBackupValues);

            // —— 3a-6 磁贴云存储 CloudStore（清单 §三.5：4 个键，ltpid GUID 因机器而异需动态发现）——
            DetectCloudStore(hits, report, fixedKeys);

            // —— 3a-7 VBScript 类型库 Volatile HELPDIR（清单 §三.6：只删 HELPDIR 值，绝不能删整键）——
            foreach (string v in ResidualSpec.VolatileVersions)
                AddOnlyValues(hits, report, fixedOnlyValues, "VBScript 类型库易失 HELPDIR（只删值，勿删键）", ResidualSpec.VolatileTypeLibBase + "\\" + v, new[] { ResidualSpec.VolatileValueName });

            // —— 3b 全量递归扫描 HKLM\SOFTWARE + HKCU\SOFTWARE ——
            ScanRegistryTree(Registry.LocalMachine, "HKLM", @"SOFTWARE", hits, fixedKeys, fixedOnlyValues, report);
            ScanRegistryTree(Registry.CurrentUser, "HKCU", @"SOFTWARE", hits, fixedKeys, fixedOnlyValues, report);

            // —— 3c 去重与压制 ——
            Dedupe(hits);
        }

        /// <summary>定点整键检测：键存在才加入白名单（不存在说明已清理，不产生条目）</summary>
        static void AddExistingKey(List<HitItem> hits, Action<string, int> report, List<string> fixedKeys, string note, string fullKeyPath)
        {
            if (!KeyExists(fullKeyPath)) return;
            hits.Add(new HitItem { Category = "注册表", Kind = "regkey", Target = fullKeyPath, Note = note });
            fixedKeys.Add(Norm(fullKeyPath));
            report("正在检测注册表（定点项）…", hits.Count);
        }

        /// <summary>
        /// 定点「只删指定值」检测（D6 特殊键处理）。
        /// 仅当键存在且至少一个目标值存在时才加入白名单；OnlyValues 装载全部现存目标值名。
        /// </summary>
        static void AddOnlyValues(List<HitItem> hits, Action<string, int> report, List<KeyValuePair<string, string>> fixedOnlyValues, string note, string fullKeyPath, string[] valueNames)
        {
            using (RegistryKey k = OpenKey(fullKeyPath, false))
            {
                if (k == null) return;
                var existing = new List<string>();
                foreach (string v in valueNames)
                {
                    try { if (k.GetValue(v) != null) existing.Add(v); }
                    catch { } // 个别值读取失败按不存在处理
                }
                if (existing.Count == 0) return; // 目标值均已不存在
                var item = new HitItem { Category = "注册表", Kind = "regval", Target = fullKeyPath, Note = note };
                item.OnlyValues.AddRange(existing);
                hits.Add(item);
                foreach (string v in existing)
                    fixedOnlyValues.Add(new KeyValuePair<string, string>(Norm(fullKeyPath), Norm(v)));
                report("正在检测注册表（定点项）…", hits.Count);
            }
        }

        /// <summary>
        /// 磁贴云存储 CloudStore 动态发现（清单 §三.5）。
        /// 结构：DefaultAccount\{Cloud|Current}\{ltpid GUID 键}\windows.data.apps.appleveltileinfo$appleveltilelist\
        /// 其下键名含 cwlks 的磁贴键（如 windows.data.apps.appleveltileinfo$w~cwlkscf.exe）。
        /// ltpid GUID（babff91e-…）因机器而异，必须遍历发现，不能硬编码。
        /// </summary>
        static void DetectCloudStore(List<HitItem> hits, Action<string, int> report, List<string> fixedKeys)
        {
            foreach (string scaffold in ResidualSpec.CloudStoreScaffolds)
            {
                string scope = ResidualSpec.CloudStoreBase + "\\" + scaffold; // 例如 …\DefaultAccount\Cloud
                using (RegistryKey scopeKey = OpenKey(scope, false))
                {
                    if (scopeKey == null) continue;
                    foreach (string ltpid in scopeKey.GetSubKeyNames())
                    {
                        string listPath = scope + "\\" + ltpid + "\\" + ResidualSpec.CloudStoreAppTileList;
                        using (RegistryKey listKey = OpenKey(listPath, false))
                        {
                            if (listKey == null) continue;
                            foreach (string tile in listKey.GetSubKeyNames())
                            {
                                // 磁贴键名信号：含 cwlks（覆盖 w~cwlkscf.exe 与 w~cwlksc_config.exe）
                                if (tile.IndexOf("cwlks", StringComparison.OrdinalIgnoreCase) < 0) continue;
                                string full = listPath + "\\" + tile;
                                hits.Add(new HitItem { Category = "注册表", Kind = "regkey", Target = full, Note = "开始菜单磁贴云存储残留（CloudStore）" });
                                fixedKeys.Add(Norm(full));
                            }
                        }
                    }
                }
            }
        }

        /// <summary>键存在性检测（以 64 位进程视角直接访问；WOW6432Node 副本按显式路径访问）</summary>
        static bool KeyExists(string full)
        {
            try
            {
                using (RegistryKey k = OpenKey(full, false)) return k != null;
            }
            catch { return false; }
        }

        /// <summary>按 "HKLM\" / "HKCU\" 前缀把完整路径映射到对应根键并打开</summary>
        static RegistryKey OpenKey(string full, bool writable)
        {
            if (full.StartsWith("HKLM\\")) return Registry.LocalMachine.OpenSubKey(full.Substring(5), writable);
            if (full.StartsWith("HKCU\\")) return Registry.CurrentUser.OpenSubKey(full.Substring(5), writable);
            return null;
        }

        /// <summary>全量递归扫描入口（D5 阶段2）</summary>
        static void ScanRegistryTree(RegistryKey root, string rootName, string relative, List<HitItem> hits, List<string> fixedKeys, List<KeyValuePair<string, string>> fixedOnlyValues, Action<string, int> report)
        {
            using (RegistryKey start = root.OpenSubKey(relative))
            {
                if (start == null) return;
                int visited = 0; // 已扫描键计数（用于进度回显）
                ScanKey(start, rootName + "\\" + relative, hits, fixedKeys, fixedOnlyValues, report, ref visited);
            }
        }

        /// <summary>
        /// 递归扫描单个注册表键（清单 §四.2 信号规则）：
        /// ① 键名含信号 → 整键删除，并立即 return（子键与值随整键消失，无需继续枚举）；
        /// ② 字符串值内容含信号 → 单值删除（父键已整键删除、或值已被「只删值」条目覆盖时跳过）；
        /// ③ 递归子键。
        /// 排除列表子树整棵跳过；无权限/损坏的键 try/catch 跳过（HKLM 部分系统键不可枚举属正常）。
        /// </summary>
        static void ScanKey(RegistryKey key, string fullPath, List<HitItem> hits, List<string> fixedKeys, List<KeyValuePair<string, string>> fixedOnlyValues, Action<string, int> report, ref int visited)
        {
            // 排除列表过滤（ADR-001 附录 B）：整棵子树跳过，永不删除
            foreach (string token in ResidualSpec.ExcludedTokens)
                if (fullPath.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0) return;

            visited++;
            if (visited % 500 == 0)
                report("正在扫描注册表（已扫描 " + visited + " 个键）…", hits.Count);

            // —— ① 键名信号 → 整键删除 ——
            // key.Name 形如 HKEY_LOCAL_MACHINE\SOFTWARE\...，取其最后一段作为键名判断
            string name = key.Name.Substring(key.Name.LastIndexOf('\\') + 1);
            foreach (string signal in ResidualSpec.KeyNameSignals)
            {
                if (name.IndexOf(signal, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    string norm = Norm(fullPath);
                    if (!fixedKeys.Contains(norm)) // 定点项已覆盖则不再重复
                    {
                        hits.Add(new HitItem { Category = "注册表", Kind = "regkey", Target = fullPath, Note = "全量扫描命中：键名含 " + signal });
                        fixedKeys.Add(norm); // 登记压制表：其下所有单值条目不再单列
                        report("正在扫描注册表（已找到 " + hits.Count + " 项）…", hits.Count);
                    }
                    return; // 整键删除，无需再枚举值与子键
                }
            }

            // —— ② 字符串值内容信号 → 单值删除 ——
            try
            {
                string normPath = Norm(fullPath);
                foreach (string valueName in key.GetValueNames())
                {
                    object v;
                    try { v = key.GetValue(valueName); }
                    catch { continue; } // 个别值读取失败（加密/损坏）跳过
                    if (!(v is string)) continue; // 只关心字符串值（REG_SZ / REG_EXPAND_SZ）
                    string s = (string)v;
                    foreach (string signal in ResidualSpec.ValueContentSignals)
                    {
                        if (s.IndexOf(signal, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        // 已被定点「只删值」条目覆盖的值不再单列
                        if (fixedOnlyValues.Contains(new KeyValuePair<string, string>(normPath, Norm(valueName)))) break;
                        hits.Add(new HitItem
                        {
                            Category = "注册表",
                            Kind = "regval",
                            Target = fullPath,
                            ValueName = valueName,
                            Note = "全量扫描命中：值内容含 " + signal,
                        });
                        break;
                    }
                }
            }
            catch { /* 枚举失败（权限/损坏）不影响其他键 */ }

            // —— ③ 递归子键 ——
            try
            {
                foreach (string subName in key.GetSubKeyNames())
                {
                    using (RegistryKey sub = key.OpenSubKey(subName))
                    {
                        if (sub != null)
                            ScanKey(sub, fullPath + "\\" + subName, hits, fixedKeys, fixedOnlyValues, report, ref visited);
                    }
                }
            }
            catch (UnauthorizedAccessException) { /* 无权限键跳过 */ }
            catch (System.Security.SecurityException) { /* 无权限键跳过 */ }
        }

        /// <summary>
        /// 结果去重与压制：同一 (Kind, 目标, 值名) 只保留一条；并处理两类交叉：
        /// ① regkey 整键删除项压制其下同键的单值项；
        /// ② 「只删值」条目（OnlyValues）压制同键同值的扫描单值项。
        /// </summary>
        static void Dedupe(List<HitItem> hits)
        {
            // 整键删除目标集 + 「只删值」覆盖集
            var keySet = new HashSet<string>();
            var onlyValueSet = new HashSet<string>();
            foreach (HitItem h in hits)
            {
                if (h.Kind == "regkey") keySet.Add(Norm(h.Target));
                if (h.Kind == "regval" && h.OnlyValues.Count > 0)
                    foreach (string v in h.OnlyValues)
                        onlyValueSet.Add(Norm(h.Target) + "|" + Norm(v));
            }

            var seen = new HashSet<string>();
            var outList = new List<HitItem>();
            foreach (HitItem h in hits)
            {
                // ① 被整键删除覆盖的单值项不再单列
                if (h.Kind == "regval" && h.OnlyValues.Count == 0 && keySet.Contains(Norm(h.Target))) continue;
                // ② 被「只删值」条目覆盖的扫描单值项不再单列
                if (h.Kind == "regval" && h.OnlyValues.Count == 0 &&
                    onlyValueSet.Contains(Norm(h.Target) + "|" + Norm(h.ValueName))) continue;
                // ③ 完全重复条目只保留一条
                string id = h.Kind + "|" + Norm(h.Target) + "|" + Norm(h.ValueName) + "|" + string.Join(",", h.OnlyValues.ConvertAll(Norm));
                if (!seen.Add(id)) continue;
                outList.Add(h);
            }
            hits.Clear();
            hits.AddRange(outList);
        }

        /// <summary>路径规范化：去除尾部反斜杠并转大写（用于键/路径的去重与压制比较）</summary>
        static string Norm(string s)
        {
            return s == null ? "" : s.TrimEnd('\\').ToUpperInvariant();
        }
    }
}