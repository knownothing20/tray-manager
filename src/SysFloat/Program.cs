using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using SysFloat.Configuration;
using SysFloat.Windows;

namespace SysFloat
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length > 0 && args[0] == UI.GpuDeviceDialog.Helper)
            {
                Application.SetHighDpiMode(HighDpiMode.SystemAware);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Environment.ExitCode = UI.GpuDeviceDialog.RunHelper(args);
                return;
            }
            using var instance = new Mutex(true, @"Local\tray-manager.v1", out bool owns);
            if (!owns) return;
            Application.SetHighDpiMode(HighDpiMode.SystemAware);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            var store = new SettingsStore();
            if (args.Contains("--recover"))
            {
                using var manager = new WindowManager(Path.GetDirectoryName(store.SettingsPath));
                if (manager.RestoreAll() != 0) Environment.ExitCode = 1;
                return;
            }

            using var context = new TrayApplicationContext(store);
            _ = context.CheckForUpdatesAsync(false);
            if (args.Contains("--settings") || args.Contains("--tray") || args.Contains("--windows"))
            {
                using var open = new System.Windows.Forms.Timer { Interval = 300 };
                open.Tick += (_, _) =>
                {
                    open.Stop();
                    if (args.Contains("--settings")) context.ShowSettings();
                    else if (args.Contains("--tray")) context.ShowTrayManager();
                    else context.ShowWindowManager();
                };
                open.Start();
                Application.Run(context);
            }
            else Application.Run(context);
        }
    }
}
