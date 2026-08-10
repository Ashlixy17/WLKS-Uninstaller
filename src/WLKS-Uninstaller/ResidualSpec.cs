using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace WLKSUninstaller
{
    /// <summary>
    /// 检测结果条目：一条待删除/可删除的残留项。
    /// 字段与《万维考试系统残留清理清单.md》、《ADR-001 附录 A/B》一一对应。
    /// 该类同时充当「删除白名单」的载体：删除引擎只接受本类条目（D7.4 白名单化），
    /// 不接受任何用户手输路径。
    /// </summary>
    public sealed class HitItem
    {
        /// <summary>分组展示类别：文件 / 注册表 / 快捷方式 / 开始菜单（结果弹窗按此分组）</summary>
        public string Category;

        /// <summary>
        /// 删除动作类型（决定 DeleteEngine 的处理分支）：
        /// path        文件或目录 → 移入回收站；
        /// lnk         快捷方式文件 → 移入回收站；
        /// startfolder 开始菜单残留文件夹 → 整体移入回收站；
        /// regkey      注册表整键删除（删除前先 reg export 备份）；
        /// regval      删除指定值（OnlyValues 非空时只删这些值，绝不删键本身）。
        /// </summary>
        public string Kind;

        /// <summary>目标：文件完整路径，或注册表键完整路径（以 HKLM\ 或 HKCU\ 开头）</summary>
        public string Target;

        /// <summary>Kind==regval 且 OnlyValues 为空时：要删除的单值名（全量扫描命中的值）</summary>
        public string ValueName;

        /// <summary>
        /// 非空：该键上只删除列出的值，绝不删除键本身。
        /// 用于 D6「特殊键处理」三类：Volatile HELPDIR、AppListBackup 磁贴值、ASUS AC_FDS 追踪值。
        /// </summary>
        public List<string> OnlyValues;

        /// <summary>弹窗中的补充说明（SHA1 依据、指向文件、命中的信号等）</summary>
        public string Note;

        public HitItem()
        {
            OnlyValues = new List<string>();
        }
    }

    /// <summary>
    /// 残留规格：从《万维考试系统残留清理清单.md》与《ADR-001》固化的全部常量与规则。
    /// 本类只承载数据与「白名单」，不含任何执行逻辑；检测引擎与删除引擎均以此为准（单一事实来源）。
    /// </summary>
    public static class ResidualSpec
    {
        /// <summary>
        /// 静态文件/目录检测项（清单 §二：9 项中的 8 项静态路径；桌面快捷方式为动态检测，见 DetectEngine）。
        /// Sha1 非空表示：候选文件必须与清单记录的历史哈希完全一致才判定为残留（D7.1 防误删系统同名文件，
        /// 对应 SysWOW64 的 MD5.dll / Command.ocx，以及 C:\Pdos.def）。
        /// </summary>
        public sealed class FileCheck
        {
            public string Path;   // 待检测的完整路径
            public string Sha1;   // 已知哈希（十六进制大写）；null 表示仅做存在性检测
            public string Source; // 清单中的出处（弹窗说明用）
        }

        /// <summary>静态文件/目录清单（清单 §二.1~§二.8）</summary>
        public static readonly FileCheck[] StaticFiles =
        {
            new FileCheck { Path = @"C:\WLKS",             Source = "主程序目录（清单 §二.1）" },
            new FileCheck { Path = @"C:\Ucdos",            Source = "UCDOS 完整副本（清单 §二.2）" },
            new FileCheck { Path = @"C:\考试素材",          Source = "素材库副本（清单 §二.3，目录名按码位匹配）" },
            new FileCheck { Path = @"C:\Exam",             Source = "考试数据目录（清单 §二.4）" },
            new FileCheck { Path = @"C:\Recycled",         Source = "考试系统自建假回收站（清单 §二.5，含 PUA 名子目录，非系统 $Recycle.Bin）" },
            new FileCheck { Path = @"C:\Pdos.def",         Source = "PDOS 配置散落副本（清单 §二.6）", Sha1 = "554FDA5A8E0245CB6701A37F81571F569FE9D6A0" },
            new FileCheck { Path = @"C:\Windows\SysWOW64\MD5.dll",     Source = "系统目录残留副本（清单 §二.7）", Sha1 = "C4680076776A420C92C4EE4AACE8D2307FBEBDE4" },
            new FileCheck { Path = @"C:\Windows\SysWOW64\Command.ocx", Source = "系统目录残留副本（清单 §二.8）", Sha1 = "B3F30FF83EDC6768E2868E72E669BE776B2E44EB" },
        };

        // —— 开始菜单残留文件夹「万维全自动网络考试系统」的 Unicode 码位（清单 §四.3 通用检测方法）——
        // 万=U+4E07、维=U+7EF4、系=U+7CFB、统=U+7EDF；目录名须同时包含这 4 个码位才命中。
        public static readonly char[] StartMenuNameChars = { '\u4E07', '\u7EF4', '\u7CFB', '\u7EDF' };

        // —— 文件关联（清单 §三.1）：HKLM\SOFTWARE\Classes\wwjtwants，整键删除 ——
        public static readonly string FileAssocKey = @"HKLM\SOFTWARE\Classes\wwjtwants";

        // —— TypeLib 类型库（清单 §三.2）：各 GUID 在 64 位与 WOW6432Node 各有一份，均整键删除 ——
        public static readonly string TypeLibBase64 = @"HKLM\SOFTWARE\Classes\TypeLib";
        public static readonly string TypeLibBaseWow = @"HKLM\SOFTWARE\Classes\WOW6432Node\TypeLib";
        public static readonly string[] TypeLibGuids =
        {
            "{E95A2510-F3D1-416D-823B-4F840FE98091}", // COMMAND.OCX
            "{F239C4FD-09EB-4DF2-AFB5-09AD8B77B010}", // XpForm.ocx
            "{F28A8333-F8BD-4827-BDD8-52C8C3D5DD0F}", // VBInterface.dll
        };

        // —— COM 类注册 CLSID（清单 §三.3）：全部位于 WOW6432Node，整键删除 ——
        public static readonly string ClsidBaseWow = @"HKLM\SOFTWARE\Classes\WOW6432Node\CLSID";
        public static readonly string[] ClsidGuids =
        {
            "{620BE5F1-B799-4CFF-B3C2-C4DFA793CFD3}", // VBInterface.dll
            "{6953154F-559F-4CDF-BD85-43F87DF127B9}", // XpForm.ocx
            "{70B96884-21C5-483D-9DFB-7198366A6B1A}", // CNetShare.dll
            "{71C36D83-BFB7-4957-B324-40B40174BD29}", // XpForm.ocx
            "{7A48FE8C-862F-40FC-A0CE-E1346A479251}", // COMMAND.OCX
            "{9F70130E-4F38-4DB8-8E4F-72899736D9C9}", // COMMAND.OCX
            "{A170B510-36B9-44A2-9BCE-10FC02F3A0B2}", // COMMAND.OCX
            "{B3237E77-E08E-42B4-A299-B234B2E415C7}", // NetModule.dll
            "{FDBC4B72-E774-42C8-800B-DE115E9EB280}", // NetModule.dll
        };

        // —— ASUS 奥创中心（Armoury Crate）应用追踪（清单 §三.4）：只删 87/88/131 三个值，其余值保留 ——
        public static readonly string AsusDataKey = @"HKLM\SOFTWARE\ASUS\AC_FDS\Data";
        public static readonly string[] AsusValues = { "87", "88", "131" };

        // —— 开始菜单磁贴备份 AppListBackup（清单 §三.5）：只删 2 个值，勿删整键 ——
        public static readonly string AppListBackupKey = @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\AppListBackup";
        public static readonly string[] AppListBackupValues =
        {
            "ListOfEventDrivenBackedUpTiles_3880976169",
            "ListOfEventDrivenBackedUpTiles_3880977815",
        };

        // —— 开始菜单磁贴云存储 CloudStore（清单 §三.5）：删除 4 个键（键路径含 ltpid GUID，需动态发现，见 DetectEngine）——
        public static readonly string CloudStoreBase = @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\CloudStore\Store\DefaultAccount";
        public static readonly string[] CloudStoreScaffolds = { "Cloud", "Current" }; // 磁贴来源分「云」与「本地」两个容器
        public static readonly string CloudStoreAppTileList = "windows.data.apps.appleveltileinfo$appleveltilelist";
        // 磁贴键名信号：含 cwlks 即命中（w~cwlkscf.exe / w~cwlksc_config.exe），与注册表扫描信号复用

        // —— VBScript 类型库 Volatile HELPDIR（清单 §三.6）：只删 HELPDIR 值，绝不能删 {3F4DACA7…} 整键 ——
        // 这是系统 VBScript 的类型库（指向 vbscript.dll），删整键会破坏系统脚本；该键属易失注册表，不删也会重启复原。
        public static readonly string VolatileTypeLibBase = @"HKLM\SOFTWARE\WOW6432Node\Volatile\00\MACHINE\SOFTWARE\Classes\TypeLib\{3F4DACA7-160D-11D2-A8E9-00104B365C9F}";
        public static readonly string[] VolatileVersions = { "1.0", "5.5" }; // 两个版本节的 HELPDIR 都被改指向 C:\WLKS
        public static readonly string VolatileValueName = "HELPDIR";

        // —— 删除前必须确认未运行的考试程序进程（D6.4 / 清单 §四.5）——
        public static readonly string[] ProcessNames = { "CF", "K_CLIENT", "C_CONFIG", "SQFU", "VFGRADE" };

        // —— 排除列表（ADR-001 附录 B）：检测与删除双重过滤，永不删除 ——
        // 命中条件是「键路径/目录名包含以下任一标记」，大小写不敏感。
        // 说明：这些是手工清理时确认的与本工具无关的项（沁恒驱动、剪映缓存、系统/AMD/Xbox 文件等）。
        public static readonly string[] ExcludedTokens =
        {
            "WCH.CN",            // 沁恒 CH341 驱动（独立软件）
            "common_attachment", // 剪映 clipflow 缓存
            "IpxlatCfgSvc",      // 无关服务
            "TriggerPad",        // 无关 GUID 键
            "ee1cf67c-85fd-59a3-8444-c23175fe9728", // TriggerPad 的 GUID 键
            "piliplus",          // Flutter 视频应用数据
            ".GamingRoot",       // Xbox 相关文件
        };

        // —— 注册表全量扫描信号（D5 阶段2 / 清单 §四.2）——
        // ① 键名信号：子键名包含以下任一子串即命中「整键删除」
        //    （Office ClickToRun 加密串偶发的 iwLkS 因不含 "c:\wlks" 前缀不会误报）。
        public static readonly string[] KeyNameSignals = { "WLKS", "wwjt", "cwlks" };

        // ② 值内容信号：字符串值（REG_SZ/REG_EXPAND_SZ）包含以下任一子串即命中「单值删除」。
        //    "c:\wlks" 为精确路径前缀匹配（大小写不敏感），覆盖 C:\WLKS 及其子路径引用。
        public static readonly string[] ValueContentSignals = { "c:\\wlks", "wwjtwants" };
    }

    /// <summary>
    /// 日志工具：检测/删除结果 JSON 落盘（ADR D2/D5：logs\ 目录，审计用途）。
    /// 为保证零依赖单 EXE，JSON 采用手写转义序列化，只输出本工具的固定字段。
    /// </summary>
    internal static class LogUtil
    {
        /// <summary>生成形如 20260810-153000 的时间戳（日志/备份文件名用）</summary>
        public static string Timestamp()
        {
            return DateTime.Now.ToString("yyyyMMdd-HHmmss");
        }

        /// <summary>JSON 字符串转义（引号、反斜杠、回车、换行、制表符）</summary>
        public static string Esc(string s)
        {
            if (s == null) return "";
            var sb = new StringBuilder(s.Length + 16);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\t': sb.Append("\\t"); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        /// <summary>确保目录存在（backup/ 与 logs/ 由程序自动创建，ADR D2）</summary>
        public static void EnsureDir(string dir)
        {
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
        }

        /// <summary>以 UTF-8（无 BOM）写文本文件；中文内容记事本兼容</summary>
        public static void WriteFile(string path, string content)
        {
            File.WriteAllText(path, content, new UTF8Encoding(false));
        }
    }
}