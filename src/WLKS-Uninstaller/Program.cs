using System;
using System.Windows.Forms;

namespace WLKSUninstaller
{
    /// <summary>
    /// 程序入口（ADR D1）：C# WinForms + .NET Framework 4.8 单 EXE。
    /// 应用清单已声明 requireAdministrator，进程启动即完成一次 UAC 提权（D3）。
    /// </summary>
    internal static class Program
    {
        [STAThread] // WinForms 要求单线程单元模型
        static void Main()
        {
            Application.EnableVisualStyles();           // 启用系统视觉样式（Win11 原生控件外观）
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }
}