using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using SysFloat;
using SysFloat.Configuration;
using SysFloat.Tray;
using SysFloat.UI;
using SysFloat.Windows;

internal static class ManagerChecks
{
    private const string FixtureTitle = "tray-manager · 测试窗口";
    private const string Alpha = "demo.alpha";
    private const string Beta = "demo.beta";
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    public static int Fixture(string signal)
    {
        using var form = new Form { Text = FixtureTitle, Size = new Size(320, 170), FormBorderStyle = FormBorderStyle.None };
        using var menu = new ContextMenuStrip();
        menu.Items.Add("Demo action");
        using var a = new NotifyIcon { Text = "Demo Alpha", Icon = SystemIcons.Application, ContextMenuStrip = menu };
        using var b = new NotifyIcon { Text = "Demo Beta", Icon = SystemIcons.Information };
        TrayAdapter first = null, second = null;
        form.Shown += (_, _) =>
        {
            a.Visible = b.Visible = true;
            first = new TrayAdapter(Alpha, a, () => { form.BringToFront(); return true; },
                () => { menu.Show(Cursor.Position); return true; });
            second = new TrayAdapter(Beta, b, () => { form.BringToFront(); return true; }, null);
            File.WriteAllText(signal, "ready");
        };
        Application.Run(form);
        first?.Dispose();
        second?.Dispose();
        return 0;
    }

    public static void Run(Action<bool, string> check, string output, bool interactive)
    {
        var temp = Path.Combine(output, "manager-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var settings = Migration.ParseMonitor("{\"layout\":0,\"scalePercent\":125}");
        check(settings.ScalePercent == 125, "legacy monitor configuration parsed");
        check(Migration.ReadRules("[General]\n[Example]\nExe=Example.exe").SequenceEqual(new[] { "Example" }),
            "legacy window-rule format parsed");
        var destination = Path.Combine(temp, "new.json");
        check(Migration.WriteNew(destination, "first") && !Migration.WriteNew(destination, "second") &&
            File.ReadAllText(destination) == "first", "configuration import is repeatable and preserves destination");
        check(ManagementDialog.Fit(new Size(900, 675), new Size(1920, 1040), 16) == new Size(900, 675),
            "manager fits its preferred size on a roomy display");
        check(ManagementDialog.Fit(new Size(1800, 1350), new Size(1280, 720), 32) == new Size(1216, 656),
            "manager caps both dimensions on a small high-DPI work area");
        var appearanceStore = new SettingsStore(Path.Combine(temp, "appearance.json"));
        File.WriteAllText(appearanceStore.SettingsPath, "{\"visible\":false}");
        check(appearanceStore.Load().Theme == AppTheme.Light, "configs without an appearance preference use light");
        appearanceStore.Save(new AppSettings { Theme = AppTheme.Dark });
        check(appearanceStore.Load().Theme == AppTheme.Dark, "appearance preference survives a settings reload");
        var invalidAppearance = new AppSettings { Theme = (AppTheme)99 };
        invalidAppearance.Normalize();
        check(invalidAppearance.Theme == AppTheme.Light, "invalid appearance preference falls back to light");

        if (!interactive) return;
        string ready = Path.Combine(temp, "fixture.ready");
        var fixtureStart = new ProcessStartInfo(Application.ExecutablePath) { UseShellExecute = false, CreateNoWindow = true };
        fixtureStart.ArgumentList.Add("--tray-fixture");
        fixtureStart.ArgumentList.Add(ready);
        using var fixture = Process.Start(fixtureStart);
        try
        {
            check(Wait(() => File.Exists(ready), 12000), "two-icon fixture started");
            using var manager = new WindowManager(temp);
            var entry = manager.GetWindows().SingleOrDefault(item => item.Pid == fixture.Id && item.Title == FixtureTitle);
            check(entry != null, "window inventory finds the borderless fixture");
            check(manager.Hide(entry) && Wait(() => !IsWindowVisible(entry.Handle)), "hide changes the real fixture window");
            check(manager.RestoreAll() == 0 && Wait(() => IsWindowVisible(entry.Handle)), "restore all returns the real window");
            string rule = "[Fixture]\nExe=" + Path.GetFileName(entry.File) + "\nProcessPath=" + entry.File +
                "\nTitleContains=" + FixtureTitle + "\nHideOnLaunch=0\nHideWhenMinimized=1";
            check(manager.SetRules(rule, true), "rule hooks registered");
            Wait(() => false, 1700);
            ShowWindowAsync(entry.Handle, 6);
            check(Wait(() => !IsWindowVisible(entry.Handle), 5000), "minimize event triggers configured hiding");
            manager.SetRules("", false);
            check(manager.RestoreAll() == 0 && Wait(() => IsWindowVisible(entry.Handle)), "rule-hidden window restored");

            string workerReady = Path.Combine(temp, "owner.ready");
            var start = new ProcessStartInfo(Application.ExecutablePath) { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("--window-owner");
            start.ArgumentList.Add(temp);
            start.ArgumentList.Add(fixture.Id.ToString());
            start.ArgumentList.Add(workerReady);
            using (var worker = Process.Start(start))
            {
                try
                {
                    check(Wait(() => File.Exists(workerReady), 5000) && !IsWindowVisible(entry.Handle),
                        "separate test owner saves recovery record before hiding");
                    worker.Kill();
                    worker.WaitForExit(5000);
                }
                finally { if (!worker.HasExited) { worker.Kill(); worker.WaitForExit(5000); } }
            }
            using (var recovery = new WindowManager(temp))
                check(Wait(() => IsWindowVisible(entry.Handle)), "next start recovers a window after its manager was terminated");

            using (var a = Finish(TrayConnection.Connect(Alpha)))
            using (var b = Finish(TrayConnection.Connect(Beta)))
            {
                check(Finish(a.Send(5)) && Finish(b.Send(5)), "same-process adapter icons are independently connected");
                check(Finish(a.Send(1)) && a.Hidden && !Finish(a.Send(5)) && Finish(b.Send(5)),
                    "collecting one icon leaves the second icon visible");
                check(Finish(a.Send(3)) && Finish(a.Send(4)), "adapter forwards activation and original-menu requests");
                check(Finish(a.Send(2)) && Finish(a.Send(5)), "adapter explicitly restores its own icon");
                check(Finish(a.Send(1)), "fixture collects before disconnect");
                a.Dispose();
                b.Dispose();
            }
            using (var recovered = Finish(TrayConnection.Connect(Alpha)))
                check(Finish(recovered.Send(5)), "adapter restores the icon on lease disconnect");

            var shell = Finish(Task.Run(ShellTrayInventory.Read));
            Console.WriteLine("Shell inventory counts: visible=" + shell.Count(x => x.Location == ShellTrayInventory.Area.Visible) +
                ", overflow=" + shell.Count(x => x.Location == ShellTrayInventory.Area.Overflow));
            CaptureProduct(temp, output);
            check(File.Exists(Path.Combine(output, "manager-menu.png")) && File.Exists(Path.Combine(output, "manager-tray.png")) &&
                File.Exists(Path.Combine(output, "manager-widget.png")) && File.Exists(Path.Combine(output, "manager-windows.png")), "product screenshots captured with isolated demo content");
        }
        finally
        {
            if (!fixture.HasExited)
            {
                fixture.CloseMainWindow();
                if (!fixture.WaitForExit(2000)) { fixture.Kill(); fixture.WaitForExit(5000); }
            }
        }
    }

    public static int WindowOwner(string directory, int pid, string signal)
    {
        using var manager = new WindowManager(directory);
        var window = manager.GetWindows().SingleOrDefault(x => x.Pid == pid && x.Title == FixtureTitle);
        if (window == null || !manager.Hide(window) || !Wait(() => !IsWindowVisible(window.Handle))) return 1;
        File.WriteAllText(signal, "ready");
        Thread.Sleep(12000);
        return 0;
    }

    private static void CaptureProduct(string temp, string output)
    {
        var store = new SettingsStore(Path.Combine(temp, "monitor.json"));
        store.Save(new AppSettings { Language = UILanguage.Chinese, Visible = false, ScalePercent = 100,
            EdgeAutoHide = false, HighLoadAlertsEnabled = false });
        using var context = new TrayApplicationContext(store);
        var icon = (NotifyIcon)typeof(TrayApplicationContext).GetField("_notifyIcon", Private).GetValue(context);
        var widget = (WidgetForm)typeof(TrayApplicationContext).GetField("_widgetForm", Private).GetValue(context);
        var manager = (ManagerPanels)typeof(TrayApplicationContext).GetField("_manager", Private).GetValue(context);
        try
        {
            var menu = icon.ContextMenuStrip;
            var sections = menu.Items.OfType<ToolStripLabel>().Select(item => item.Text).ToArray();
            if (!sections.SequenceEqual(new[] { "管理", "监控", "应用" }))
                throw new InvalidOperationException("Tray menu group order differs");
            var gpuUsage = menu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == "显卡占用");
            if (!gpuUsage.Enabled) throw new InvalidOperationException("GPU usage entry disabled");
            var center = menu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == "管理中心…");
            var restoreWindow = menu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == "恢复窗口");
            var appearance = menu.Items.OfType<ToolStripMenuItem>().Single(item => Equals(item.Tag, "menu.appearance"));
            var light = appearance.DropDownItems.OfType<ToolStripMenuItem>().Single(item => Equals(item.Tag, "menu.appearanceLight"));
            var dark = appearance.DropDownItems.OfType<ToolStripMenuItem>().Single(item => Equals(item.Tag, "menu.appearanceDark"));

            var connections = (System.Collections.Generic.List<TrayConnection>)typeof(ManagerPanels)
                .GetField("connections", Private).GetValue(manager);
            var connection = Finish(TrayConnection.Connect(Beta));
            var second = Finish(TrayConnection.Connect(Alpha));
            connections.Add(connection);
            connections.Add(second);
            // The real list renders this fixture snapshot without reading personal tray names.
            var shellSnapshot = new TaskCompletionSource<System.Collections.Generic.List<ShellTrayInventory.Entry>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            typeof(ManagerPanels).GetField("inventoryTask", Private).SetValue(manager, shellSnapshot.Task);
            manager.ShowTray();
            var panel = (Form)typeof(ManagerPanels).GetField("managementPanel", Private).GetValue(manager);
            var tabs = panel.Controls.OfType<TabControl>().Single();
            var trayBody = tabs.TabPages[1].Controls[0];
            var view = trayBody.Controls.OfType<ManagementGrid>().Single();
            var longLabel = "Demo Alpha · " + string.Concat(Enumerable.Repeat("后台状态与资源监控状态报告 ", 7));
            var longEntry = new ShellTrayInventory.Entry(longLabel, ShellTrayInventory.Area.Overflow);
            shellSnapshot.SetResult(new()
            {
                longEntry,
                new ShellTrayInventory.Entry("Demo Gamma", ShellTrayInventory.Area.Visible)
            });
            if (!Wait(() => view.EntryCount == 4))
                throw new InvalidOperationException("Tray inventory did not render both Windows groups");
            view.SelectEntry(longEntry);
            var bar = trayBody.Controls.OfType<FlowLayoutPanel>().Single();
            bar.Controls.OfType<Button>().Single(button => button.Text == "收纳所有已接入图标").PerformClick();
            if (!Wait(() => connection.Hidden && second.Hidden))
                throw new InvalidOperationException("Bulk collection did not collect both adapter icons");
            var restoreIcons = bar.Controls.OfType<Button>().Single(button => button.Text == "恢复已收纳图标");
            if (!Wait(() => restoreIcons.Enabled)) throw new InvalidOperationException("Bulk restore was not enabled");
            restoreIcons.PerformClick();
            if (!Wait(() => !connection.Hidden && !second.Hidden))
                throw new InvalidOperationException("Bulk restore did not restore both adapter icons");
            if (bar.Controls[0].Text != "显示到任务栏…")
                throw new InvalidOperationException("Standard icons must use Windows taskbar settings");
            var detail = trayBody.Controls.OfType<TextBox>().Single();
            if (detail.Text != longLabel || !detail.ReadOnly || !detail.WordWrap ||
                view.Selection?.Cells[0].ToolTipText != longLabel)
                throw new InvalidOperationException("The long tray label was not retained in the full-name field");
            center.PerformClick();
            if (!ReferenceEquals(panel, typeof(ManagerPanels).GetField("managementPanel", Private).GetValue(manager)) || tabs.SelectedIndex != 0)
                throw new InvalidOperationException("Both management entries must share the same window");
            var windowBody = tabs.TabPages[0].Controls[0];
            var search = windowBody.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<TextBox>().Single();
            search.Text = FixtureTitle;
            var displayed = windowBody.Controls.OfType<ManagementGrid>().Single();
            var results = displayed.Rows.Cast<DataGridViewRow>().Where(row => row.Tag != null).ToArray();
            if (results.Length != 1 || !Equals(results[0].Cells[0].Value, FixtureTitle))
                throw new InvalidOperationException("Window search did not isolate the test fixture");
            displayed.SelectEntry(results[0].Tag);
            var fixture = (WindowManager.WindowEntry)results[0].Tag;
            var windowActions = windowBody.Controls.OfType<FlowLayoutPanel>().Single();
            var toggle = windowActions.Controls.OfType<Button>().Single(button => button.Text == "最小化时收纳");
            toggle.PerformClick();
            if (toggle.Text != "关闭最小化收纳" || !File.Exists(Path.Combine(temp, "manager.json")))
                throw new InvalidOperationException("Auto-collection was not enabled and saved from the window page");
            ShowWindowAsync(fixture.Handle, 6);
            if (!Wait(() => !IsWindowVisible(fixture.Handle), 5000))
                throw new InvalidOperationException("Minimize did not collect the configured window");
            manager.PopulateHidden(restoreWindow.DropDownItems);
            restoreWindow.DropDownItems.OfType<ToolStripMenuItem>().Single(item => item.Text == FixtureTitle).PerformClick();
            if (!Wait(() => IsWindowVisible(fixture.Handle))) throw new InvalidOperationException("Tray menu failed to restore the window");
            displayed.SelectEntry(fixture);
            toggle.PerformClick();
            ShowWindowAsync(fixture.Handle, 6);
            Wait(() => false, 800);
            if (!IsWindowVisible(fixture.Handle)) throw new InvalidOperationException("Opting out did not restore ordinary minimize");
            ShowWindowAsync(fixture.Handle, 9);
            displayed.SelectEntry(fixture);
            windowActions.Controls.OfType<Button>().Single(button => button.Text == "收进托盘").PerformClick();
            if (!Wait(() => !IsWindowVisible(fixture.Handle))) throw new InvalidOperationException("Collect to tray did not hide the window");
            manager.PopulateHidden(restoreWindow.DropDownItems);
            restoreWindow.DropDownItems.OfType<ToolStripMenuItem>().Single(item => item.Text == FixtureTitle).PerformClick();
            if (!Wait(() => IsWindowVisible(fixture.Handle))) throw new InvalidOperationException("Manually collected window could not be restored");
            displayed.SelectEntry(fixture);
            using (var options = new MonitoringOptionsDialog(new AppSettings()))
            {
                options.Show();
                Wait(() => false, 160);
                var workArea = Screen.FromControl(options).WorkingArea;
                var clipped = options.Controls.Cast<Control>().FirstOrDefault(control => !options.ClientRectangle.Contains(control.Bounds));
                if (!workArea.Contains(options.Bounds) || clipped != null)
                    throw new InvalidOperationException($"Monitoring settings layout: window={options.Bounds} workArea={workArea}, " +
                        $"client={options.ClientRectangle} clipped={clipped?.Bounds}");
                var original = panel.BackColor;
                foreach (var theme in new[] { AppTheme.Dark, AppTheme.Light })
                {
                    (theme == AppTheme.Light ? light : dark).PerformClick();
                    if (store.Load().Theme != theme || light.Checked == dark.Checked || dark.Checked != (theme == AppTheme.Dark) ||
                        panel.BackColor != SettingsSurface.Window ||
                        options.BackColor != SettingsSurface.Window || (!SystemInformation.HighContrast && menu.BackColor != SettingsSurface.Window) ||
                        view.BackgroundColor != SettingsSurface.Panel || detail.ForeColor != SettingsSurface.Text ||
                        search.Text != FixtureTitle || detail.Text != longLabel ||
                        (!SystemInformation.HighContrast && (panel.BackColor == original) != (theme == AppTheme.Light)))
                        throw new InvalidOperationException($"Theme {theme} did not update the live surfaces and preserve selection");

                    string suffix = theme == AppTheme.Dark ? "-dark" : "";
                    menu.Show(new Point(60, 60));
                    Wait(() => false, 120);
                    Capture(menu, Path.Combine(output, $"manager-menu{suffix}.png"));
                    menu.Close();
                    tabs.SelectedIndex = 1;
                    VerifyPanelLayout(panel, view, bar);
                    CapturePanel(panel, Path.Combine(output, $"manager-tray{suffix}.png"));
                    tabs.SelectedIndex = 0;
                    VerifyPanelLayout(panel, displayed, windowActions);
                    CapturePanel(panel, Path.Combine(output, $"manager-windows{suffix}.png"));
                    CaptureClient(options, options.ClientSize, Path.Combine(output, $"manager-monitor-settings{suffix}.png"));
                }
                options.Close();
            }
            panel.Close();
            widget.ShowWidget(false);
            Wait(() => false, 4200);
            Capture(widget, Path.Combine(output, "manager-widget.png"));
        }
        finally { typeof(TrayApplicationContext).GetMethod("ExitThreadCore", Private).Invoke(context, null); }
    }

    private static void VerifyPanelLayout(Form panel, ManagementGrid grid, FlowLayoutPanel actions)
    {
        var original = panel.Size;
        foreach (var size in new[] { original, panel.MinimumSize })
        {
            panel.Size = size;
            Wait(() => false, 120);
            var workArea = Screen.FromControl(panel).WorkingArea;
            var clippedButton = actions.Controls.Cast<Control>().FirstOrDefault(button => button.Visible && !actions.ClientRectangle.Contains(button.Bounds));
            var detail = actions.Parent.Controls.OfType<TextBox>().Single();
            int totalColumnWidth = grid.Columns.Cast<DataGridViewColumn>().Sum(column => column.Width);
            if (!workArea.Contains(panel.Bounds) || grid.Height < grid.ColumnHeadersHeight + grid.Font.Height ||
                detail.ClientSize.Height < 3 * detail.Font.Height ||
                totalColumnWidth > grid.ClientSize.Width || clippedButton != null)
                throw new InvalidOperationException($"Manager layout at {size}: window={panel.Bounds} workArea={workArea}, " +
                    $"grid={grid.ClientSize} columns={totalColumnWidth}, actions={actions.ClientRectangle} clipped={clippedButton?.Bounds}");
        }
        panel.Size = original;
    }

    private static void CapturePanel(Form panel, string path)
    {
        Wait(() => false, 160);
        var tabs = panel.Controls.OfType<TabControl>().Single();
        using var image = new Bitmap(panel.ClientSize.Width, panel.ClientSize.Height);
        tabs.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
        var pageContent = tabs.SelectedTab.Controls[0];
        pageContent.DrawToBitmap(image, new Rectangle(tabs.DisplayRectangle.Location, pageContent.Size));
        SaveRenderedClient(image, path);
    }

    private static void CaptureClient(Control content, Size size, string path)
    {
        using var image = new Bitmap(size.Width, size.Height);
        content.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
        SaveRenderedClient(image, path);
    }

    private static void SaveRenderedClient(Bitmap image, string path)
    {
        var sampledColors = new System.Collections.Generic.HashSet<int>();
        for (int y = 8; y < image.Height; y += 13)
            for (int x = 8; x < image.Width; x += 13)
                sampledColors.Add(image.GetPixel(x, y).ToArgb());
        if (sampledColors.Count < 4)
            throw new InvalidOperationException("Manager panel screenshot has no rendered client area");
        image.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    private static void Capture(Control control, string path)
    {
        using var image = new Bitmap(control.Width, control.Height);
        using (var g = Graphics.FromImage(image))
        {
            var dc = g.GetHdc();
            try { if (!PrintWindow(control.Handle, dc, 2)) throw new InvalidOperationException("Window screenshot failed"); }
            finally { g.ReleaseHdc(dc); }
        }
        image.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    public static void Performance(string output)
    {
        var directory = Path.Combine(output, "performance-" + Guid.NewGuid().ToString("N"));
        var store = new SettingsStore(Path.Combine(directory, "settings.json"));
        store.Save(new AppSettings { Visible = false, PowerSavingMode = false, HighLoadAlertsEnabled = false,
            EdgeAutoHide = false, AlwaysOnTop = false });
        using var context = new TrayApplicationContext(store);
        var widget = (WidgetForm)typeof(TrayApplicationContext).GetField("_widgetForm", Private).GetValue(context);
        var icon = (NotifyIcon)typeof(TrayApplicationContext).GetField("_notifyIcon", Private).GetValue(context);
        var manager = (ManagerPanels)typeof(TrayApplicationContext).GetField("_manager", Private).GetValue(context);
        try
        {
            Wait(() => false, 8000);
            Measure("widget-hidden", 12000);
            widget.ShowWidget(false);
            Wait(() => false, 4000);
            Measure("widget-visible", 12000);
            Measure("menu-and-settings-12-cycles", 12000, () =>
            {
                icon.ContextMenuStrip.Show(new Point(60, 60));
                Wait(() => false, 80);
                icon.ContextMenuStrip.Close();
                manager.ShowSettings();
                var panel = (Form)typeof(ManagerPanels).GetField("settingsPanel", Private).GetValue(manager);
                Wait(() => false, 100);
                panel.Close();
            });
            Wait(() => false, 3000);
            Measure("after-menu-and-settings", 12000);
        }
        finally { typeof(TrayApplicationContext).GetMethod("ExitThreadCore", Private).Invoke(context, null); }
    }

    private static void Measure(string name, int milliseconds, Action operation = null)
    {
        using var process = Process.GetCurrentProcess();
        int count = milliseconds / 1000;
        var frames = new (double Workset, double Private, int Threads, int Handles)[count + 1];
        var time = Stopwatch.StartNew();
        var cpuStart = process.TotalProcessorTime;
        for (int i = 0; i <= count; i++)
        {
            if (i != 0) Wait(() => time.ElapsedMilliseconds >= i * 1000, 1100);
            process.Refresh();
            frames[i] = (process.WorkingSet64 / 1048576d, process.PrivateMemorySize64 / 1048576d,
                process.Threads.Count, process.HandleCount);
            if (i != count) operation?.Invoke();
        }
        double cpu = 100 * (process.TotalProcessorTime - cpuStart).TotalSeconds /
            time.Elapsed.TotalSeconds / Environment.ProcessorCount;
        double Median(Func<(double Workset, double Private, int Threads, int Handles), double> selector) =>
            frames.Select(selector).OrderBy(v => v).ElementAt(frames.Length / 2);
        Console.WriteLine(FormattableString.Invariant(
            $"PERF {name} seconds={time.Elapsed.TotalSeconds:0.0} cpu={cpu:0.000}% ws={Median(x => x.Workset):0.0} MiB private={Median(x => x.Private):0.0} MiB threads={Median(x => x.Threads)} handles={Median(x => x.Handles)} handle-change={frames[^1].Handles - frames[0].Handles}"));
    }

    private static bool Wait(Func<bool> condition, int milliseconds = 2400)
    {
        var clock = Stopwatch.StartNew();
        do
        {
            Application.DoEvents();
            if (condition()) return true;
            Thread.Sleep(12);
        } while (clock.ElapsedMilliseconds < milliseconds);
        return false;
    }
    private static T Finish<T>(Task<T> task)
    {
        if (!Wait(() => task.IsCompleted, 6200)) throw new TimeoutException("Verification operation exceeded time limit");
        return task.GetAwaiter().GetResult();
    }

    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
}
