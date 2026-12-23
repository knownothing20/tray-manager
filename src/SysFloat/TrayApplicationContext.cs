using System;
using System.Drawing;
using System.IO;
using SysFloat.Tray;
using SysFloat.Windows;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using SysFloat.Configuration;
using SysFloat.Monitoring;
using SysFloat.UI;

namespace SysFloat
{
    public class TrayApplicationContext : ApplicationContext
    {
        private NotifyIcon _notifyIcon;
        private MonitorService _monitorService;
        private SettingsStore _settingsStore;
        private AppSettings _settings;
        private WidgetForm _widgetForm;

        private Icon _normalIcon;
        private Icon _alertIcon;
        private Icon _disabledIcon;

        private readonly HighLoadAlertTracker _alertTracker = new HighLoadAlertTracker();
        private long _lastPopupAt = -1;
        private bool _closing;
        private bool _memoryCleanupBusy;
        private bool _checkingUpdates;
        private Version _availableUpdate;
        private ManagementDialog _gpuDialog;
        private volatile System.Collections.Generic.IReadOnlyList<GpuMemoryInfo> _latestGpus;
        private readonly ManagerPanels _manager;
        private System.Windows.Forms.Timer _showTimer;

        public TrayApplicationContext(SettingsStore settingsStore = null)
        {
            _settingsStore = settingsStore ?? new SettingsStore();
            _settings = _settingsStore.Load();
            _settings.Normalize();
            UIStrings.SetLanguage(_settings.Language);
            SettingsSurface.Theme = _settings.Theme;
            _monitorService = new MonitorService();
            _manager = new ManagerPanels(Path.GetDirectoryName(_settingsStore.SettingsPath), _settingsStore.SettingsPath, ApplyImportedMonitor);

            CreateIcons();
            CreateTrayIcon();
            CreateWidgetForm();

            _monitorService.OnDataUpdated += OnDataUpdated;
            _monitorService.Start();

            var timer = _showTimer = new System.Windows.Forms.Timer();
            timer.Interval = 200;
            timer.Tick += (s, e) =>
            {
                timer.Dispose();
                if (_settings.Visible)
                    _widgetForm.ShowWidget(false);
            };
            timer.Start();
        }

        private void CreateIcons()
        {
            _normalIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath)
                ?? (Icon)SystemIcons.Application.Clone();
            _alertIcon = CreateStatusIcon(_normalIcon, Color.FromArgb(255, 159, 50));
            _disabledIcon = CreateStatusIcon(_normalIcon, Color.FromArgb(100, 108, 120));
        }

        private static Icon CreateStatusIcon(Icon sourceIcon, Color color)
        {
            using (var source = sourceIcon.ToBitmap())
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            using (var attributes = new ImageAttributes())
            {
                // Preserve the logo silhouette and transparency for status colors.
                attributes.SetColorMatrix(new ColorMatrix(new float[][]
                {
                    new float[] { 0, 0, 0, 0, 0 },
                    new float[] { 0, 0, 0, 0, 0 },
                    new float[] { 0, 0, 0, 0, 0 },
                    new float[] { 0, 0, 0, 1, 0 },
                    new float[] { color.R / 255f, color.G / 255f, color.B / 255f, 0, 1 }
                }));
                g.DrawImage(source, new Rectangle(0, 0, 32, 32),
                    0, 0, source.Width, source.Height, GraphicsUnit.Pixel, attributes);

                var handle = bmp.GetHicon();
                try { return (Icon)Icon.FromHandle(handle).Clone(); }
                finally { DestroyIcon(handle); }
            }
        }

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr icon);

        private void CreateTrayIcon()
        {
            _notifyIcon = new NotifyIcon();
            _notifyIcon.Icon = _normalIcon;
            _notifyIcon.Text = "tray-manager";
            _notifyIcon.Visible = true;

            _notifyIcon.MouseClick += OnTrayMouseClick;
            _notifyIcon.MouseDoubleClick += OnTrayMouseDoubleClick;

            _notifyIcon.ContextMenuStrip = CreateTrayMenu();
        }

        private ToolStripMenuItem TrayMenuItem(string key, EventHandler onClick)
        {
            var item = new ToolStripMenuItem(UIStrings.Get(key)) { Tag = key };
            if (onClick != null) item.Click += onClick;
            return item;
        }

        private ContextMenuStrip CreateTrayMenu()
        {
            var menu = new ContextMenuStrip();
            var renderer = new TrayMenuRenderer();
            renderer.Style(menu);

            var hidden = ManagerItem("恢复窗口", "Restore window", null);
            _manager.PopulateHidden(hidden.DropDownItems);
            hidden.DropDownOpening += (_, _) => _manager.PopulateHidden(hidden.DropDownItems);
            menu.Items.Add(Section("管理", "Manage"));
            menu.Items.Add(ManagerItem("管理中心…", "Management center…", (_, _) => _manager.ShowWindows()));
            menu.Items.Add(hidden);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(Section("监控", "Monitoring"));
            var resource = ManagerItem("悬浮条", "Floating monitor", null);
            menu.Items.Add(resource);
            resource.DropDownItems.Add(TrayMenuItem("menu.show", (s, e) => _widgetForm.ShowWidget()));
            resource.DropDownItems.Add(ManagerItem("隐藏悬浮条", "Hide widget", (_, _) => _widgetForm.HideWidget()));
            resource.DropDownItems.Add(new ToolStripSeparator());
            resource.DropDownItems.Add(TrayMenuItem("menu.horizontal", (s, e) => _widgetForm.ApplyLayout(WidgetLayout.Horizontal)));
            resource.DropDownItems.Add(TrayMenuItem("menu.vertical", (s, e) => _widgetForm.ApplyLayout(WidgetLayout.Vertical)));
            resource.DropDownItems.Add(TrayMenuItem("menu.expanded", (s, e) => _widgetForm.ApplyLayout(WidgetLayout.Expanded)));
            resource.DropDownItems.Add(TrayMenuItem("menu.mini", (s, e) => _widgetForm.ApplyLayout(WidgetLayout.Mini)));

            var sizeMenu = TrayMenuItem("menu.size", null);
            sizeMenu.DropDownItems.Add(TrayMenuItem("menu.scale75", (s, e) => { _widgetForm.ApplyScale(75); UpdateTrayMenuChecks(menu); }));
            sizeMenu.DropDownItems.Add(TrayMenuItem("menu.scale100", (s, e) => { _widgetForm.ApplyScale(100); UpdateTrayMenuChecks(menu); }));
            sizeMenu.DropDownItems.Add(TrayMenuItem("menu.scale125", (s, e) => { _widgetForm.ApplyScale(125); UpdateTrayMenuChecks(menu); }));
            sizeMenu.DropDownItems.Add(TrayMenuItem("menu.scale150", (s, e) => { _widgetForm.ApplyScale(150); UpdateTrayMenuChecks(menu); }));
            sizeMenu.DropDownItems.Add(new ToolStripSeparator());
            var trayScaleHint = TrayMenuItem("menu.sizeHint", null);
            trayScaleHint.Enabled = false;
            sizeMenu.DropDownItems.Add(trayScaleHint);
            resource.DropDownItems.Add(sizeMenu);

            resource.DropDownItems.Add(new ToolStripSeparator());

            resource.DropDownItems.Add(TrayMenuItem("menu.topMost", (s, e) =>
            {
                _widgetForm.SetTopMost(!_settings.AlwaysOnTop);
                UpdateTrayMenuChecks(menu);
            }));
            resource.DropDownItems.Add(TrayMenuItem("menu.lock", (s, e) =>
            {
                _settings.Locked = !_settings.Locked;
                _settingsStore.Save(_settings);
                _widgetForm.UpdateMenuChecks();
                UpdateTrayMenuChecks(menu);
            }));
            resource.DropDownItems.Add(TrayMenuItem("menu.snap", (s, e) =>
            {
                _settings.SnapToEdges = !_settings.SnapToEdges;
                _settingsStore.Save(_settings);
                _widgetForm.UpdateMenuChecks();
                UpdateTrayMenuChecks(menu);
            }));
            resource.DropDownItems.Add(TrayMenuItem("menu.edgeHide", (s, e) =>
            {
                _widgetForm.SetEdgeAutoHide(!_settings.EdgeAutoHide);
                UpdateTrayMenuChecks(menu);
            }));

            resource.DropDownItems.Add(new ToolStripSeparator());

            resource.DropDownItems.Add(TrayMenuItem("menu.opacityOpaque", (s, e) => { _widgetForm.SetOpacity(WidgetOpacity.Opaque); UpdateTrayMenuChecks(menu); }));
            resource.DropDownItems.Add(TrayMenuItem("menu.opacity75", (s, e) => { _widgetForm.SetOpacity(WidgetOpacity.Percent75); UpdateTrayMenuChecks(menu); }));
            resource.DropDownItems.Add(TrayMenuItem("menu.opacity50", (s, e) => { _widgetForm.SetOpacity(WidgetOpacity.Percent50); UpdateTrayMenuChecks(menu); }));

            menu.Items.Add(ManagerItem("显卡占用", "GPU usage", (_, _) => ShowGpuUsage()));
            menu.Items.Add(TrayMenuItem("menu.monitorSettings", (s, e) => ShowMonitoringOptions()));
            menu.Items.Add(TrayMenuItem("menu.cleanMemory", (s, e) => CleanMemory()));

            menu.Items.Add(new ToolStripSeparator());

            menu.Items.Add(Section("应用", "Application"));
            menu.Items.Add(ManagerItem("规则与热键…", "Rules and hotkeys…", (_, _) => _manager.ShowSettings()));
            var appearance = TrayMenuItem("menu.appearance", null);
            appearance.DropDownItems.Add(TrayMenuItem("menu.appearanceLight", (_, _) => SetTheme(AppTheme.Light)));
            appearance.DropDownItems.Add(TrayMenuItem("menu.appearanceDark", (_, _) => SetTheme(AppTheme.Dark)));
            menu.Items.Add(appearance);
            menu.Items.Add(TrayMenuItem("menu.autoStart", (s, e) =>
            {
                StartupRegistration.SetEnabled(!StartupRegistration.IsEnabled());
                bool actual = StartupRegistration.IsEnabled();
                _widgetForm.UpdateMenuChecks();
                UpdateTrayMenuChecks(menu);
                ShowAutoStartFeedback(actual);
            }));
            menu.Items.Add(TrayMenuItem("menu.update", async (_, _) => await CheckForUpdatesAsync(true)));
            menu.Items.Add(TrayMenuItem("menu.about", (s, e) => MessageBox.Show(
                "tray-manager v" + ReleaseCheck.Current + "\n" + UIStrings.Get("about.body"), UIStrings.Get("about.title"),
                MessageBoxButtons.OK, MessageBoxIcon.Information)));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(TrayMenuItem("menu.exit", OnExitClick));

            foreach (var entry in new[] { hidden, resource, sizeMenu, appearance }) renderer.Style(entry.DropDown);

            menu.Opening += (s, e) => UpdateTrayMenuChecks(menu);

            return menu;
        }

        internal async Task CheckForUpdatesAsync(bool manual)
        {
            if (_closing || _checkingUpdates) return;
            _checkingUpdates = true;
            UpdateTrayMenuChecks(_notifyIcon.ContextMenuStrip);
            try
            {
                var latest = await Task.Run(ReleaseCheck.LatestAsync);
                if (_closing) return;
                _availableUpdate = latest > ReleaseCheck.Current ? latest : null;
                if (_availableUpdate == null)
                {
                    if (manual) MessageBox.Show(UIStrings.Format("update.current", ReleaseCheck.Current), "tray-manager");
                    return;
                }
                if (!manual)
                {
                    _notifyIcon.ShowBalloonTip(5000, "tray-manager",
                        UIStrings.Format("update.notice", latest), ToolTipIcon.Info);
                    return;
                }
                if (MessageBox.Show(UIStrings.Format("update.prompt", ReleaseCheck.Current, latest),
                    "tray-manager", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                        ReleaseCheck.ReleasePage + latest) { UseShellExecute = true })?.Dispose();
                }
            }
            catch (Exception)
            {
                if (manual && !_closing) MessageBox.Show(UIStrings.Get("update.failed"), "tray-manager");
            }
            finally
            {
                _checkingUpdates = false;
                if (!_closing) UpdateTrayMenuChecks(_notifyIcon.ContextMenuStrip);
            }
        }

        private void UpdateTrayMenuChecks(ContextMenuStrip menu)
        {
            UpdateTrayItemsChecks(menu.Items);
        }

        private void SetTheme(AppTheme theme)
        {
            if (_settings.Theme == theme) return;
            _settings.Theme = theme;
            SettingsSurface.Theme = theme;
            _settingsStore.Save(_settings);
            UpdateTrayMenuChecks(_notifyIcon.ContextMenuStrip);
        }

        private void UpdateTrayItemsChecks(ToolStripItemCollection items)
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i] is ToolStripMenuItem item)
                {
                    if (item.Tag is string key)
                    {
                        bool isChecked;
                        switch (key)
                        {
                            case "menu.horizontal": isChecked = _widgetForm.GetCurrentLayout() == WidgetLayout.Horizontal; break;
                            case "menu.vertical": isChecked = _widgetForm.GetCurrentLayout() == WidgetLayout.Vertical; break;
                            case "menu.expanded": isChecked = _widgetForm.GetCurrentLayout() == WidgetLayout.Expanded; break;
                            case "menu.mini": isChecked = _widgetForm.GetCurrentLayout() == WidgetLayout.Mini; break;
                            case "menu.topMost": isChecked = _settings.AlwaysOnTop; break;
                            case "menu.lock": isChecked = _settings.Locked; break;
                            case "menu.snap": isChecked = _settings.SnapToEdges; break;
                            case "menu.edgeHide": isChecked = _settings.EdgeAutoHide; break;
                            case "menu.autoStart": isChecked = StartupRegistration.IsEnabled(); break;
                            case "menu.appearanceLight": isChecked = _settings.Theme == AppTheme.Light; break;
                            case "menu.appearanceDark": isChecked = _settings.Theme == AppTheme.Dark; break;
                            case "menu.opacityOpaque": isChecked = _settings.Opacity == WidgetOpacity.Opaque; break;
                            case "menu.opacity75": isChecked = _settings.Opacity == WidgetOpacity.Percent75; break;
                            case "menu.opacity50": isChecked = _settings.Opacity == WidgetOpacity.Percent50; break;
                            case "menu.scale75": isChecked = _settings.ScalePercent == 75; break;
                            case "menu.scale100": isChecked = _settings.ScalePercent == 100; break;
                            case "menu.scale125": isChecked = _settings.ScalePercent == 125; break;
                            case "menu.scale150": isChecked = _settings.ScalePercent == 150; break;
                            default: isChecked = false; break;
                        }
                        item.Checked = isChecked;
                        item.Text = UIStrings.Get(key);
                        if (key == "menu.update")
                        {
                            item.Enabled = !_checkingUpdates;
                            if (_checkingUpdates) item.Text = UIStrings.Get("update.checking");
                            else if (_availableUpdate != null) item.Text = UIStrings.Format("update.available", _availableUpdate);
                        }
                        if (key == "menu.cleanMemory")
                        {
                            item.Enabled = !_memoryCleanupBusy;
                            item.Text = UIStrings.Get(_memoryCleanupBusy ? "memory.cleaning" : key);
                        }
                    }
                    if (item.DropDownItems.Count > 0)
                        UpdateTrayItemsChecks(item.DropDownItems);
                }
            }
        }

        /// <summary>语言切换后刷新托盘菜单文本（悬浮窗菜单由 WidgetForm 自行刷新）。</summary>
        private void RefreshTrayLanguage()
        {
            if (_notifyIcon?.ContextMenuStrip == null) return;
            void Apply(ToolStripItemCollection items)
            {
                foreach (ToolStripItem entry in items)
                {
                    if (entry.Tag is ValueTuple<string, string> captions)
                        entry.Text = UIStrings.Language == UILanguage.English ? captions.Item2 : captions.Item1;
                    if (entry is ToolStripMenuItem item)
                    {
                        if (item.Tag is string key) item.Text = UIStrings.Get(key);
                        if (item.DropDownItems.Count > 0) Apply(item.DropDownItems);
                    }
                }
            }
            Apply(_notifyIcon.ContextMenuStrip.Items);
            UpdateTrayMenuChecks(_notifyIcon.ContextMenuStrip);
        }

        private static ToolStripLabel Section(string zh, string en) =>
            new ToolStripLabel(UIStrings.Language == UILanguage.English ? en : zh) { Tag = (zh, en) };

        private static ToolStripMenuItem ManagerItem(string zh, string en, EventHandler action)
        {
            var title = (zh, en);
            var item = new ToolStripMenuItem(UIStrings.Language == UILanguage.English ? en : zh) { Tag = title };
            if (action != null) item.Click += action;
            return item;
        }

        private void ShowGpuUsage()
        {
            if (_gpuDialog == null || _gpuDialog.IsDisposed)
            {
                _gpuDialog = GpuUsageDialog.Create(findWindow: _manager.SingleWindow,
                    desktop: () => DesktopGpuSnapshot.Read(_latestGpus));
                _gpuDialog.FormClosed += (_, _) => _gpuDialog = null;
            }
            GpuUsageDialog.ShowOrActivate(_gpuDialog);
        }

        internal void ShowSettings() => _manager.ShowSettings();
        internal void ShowTrayManager() => _manager.ShowTray();
        internal void ShowWindowManager() => _manager.ShowWindows();

        internal void RestoreAndExit()
        {
            _manager.RestoreFromMenu();
            OnExitClick(this, EventArgs.Empty);
        }

        private void ApplyImportedMonitor(AppSettings settings)
        {
            _widgetForm.Dispose();
            _settings = settings;
            _alertTracker.Reset();
            UIStrings.SetLanguage(settings.Language);
            SettingsSurface.Theme = settings.Theme;
            CreateWidgetForm();
            if (settings.Visible) _widgetForm.ShowWidget(false);
            RefreshTrayLanguage();
        }
        private void CreateWidgetForm()
        {
            _widgetForm = new WidgetForm(_monitorService, _settingsStore, _settings);
            _widgetForm.CloseClicked += () => OnExitClick(this, EventArgs.Empty);
            _widgetForm.MonitoringOptionsRequested += ShowMonitoringOptions;
            _widgetForm.AutoStartChanged += ShowAutoStartFeedback;
            _widgetForm.MemoryCleanupRequested += CleanMemory;
            _widgetForm.SetInitialPosition();
            _ = _widgetForm.Handle;
            _widgetForm.ApplyMonitoringSettings();
        }

        // 开关自启后弹托盘气泡确认；菜单点完即关，没有这条反馈用户无从得知结果。
        // 注：Windows 免打扰/专注模式下系统可能不显示气泡，重开菜单看 ● 仍可确认状态。
        private void ShowAutoStartFeedback(bool enabled)
        {
            _notifyIcon.ShowBalloonTip(2500, "tray-manager",
                UIStrings.Get(enabled ? "toast.autoStartOn" : "toast.autoStartOff"), ToolTipIcon.Info);
        }

        private async void CleanMemory()
        {
            if (_closing || _memoryCleanupBusy) return;
            _memoryCleanupBusy = true;
            _widgetForm.SetMemoryCleanupBusy(true);
            UpdateTrayMenuChecks(_notifyIcon.ContextMenuStrip);
            string message;
            MessageBoxIcon icon = MessageBoxIcon.Information;
            try
            {
                var result = await Task.Run(() => new MemoryCleanupService().Clean());
                message = UIStrings.Format("memory.result", result.Trimmed, result.Skipped, result.Failed,
                    AvailableMemoryText(result.AvailableBefore), AvailableMemoryText(result.AvailableAfter));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Memory cleanup: " + ex.GetType().Name);
                message = UIStrings.Get("memory.failed");
                icon = MessageBoxIcon.Warning;
            }
            finally
            {
                _memoryCleanupBusy = false;
                if (!_closing)
                {
                    _widgetForm.SetMemoryCleanupBusy(false);
                    UpdateTrayMenuChecks(_notifyIcon.ContextMenuStrip);
                }
            }
            if (!_closing) MessageBox.Show(message, UIStrings.Get("memory.title"), MessageBoxButtons.OK, icon);
        }

        private static string AvailableMemoryText(ulong? bytes) => bytes.HasValue
            ? string.Format("{0:0.00} GiB", bytes.Value / (1024.0 * 1024 * 1024))
            : UIStrings.Get("memory.unavailable");

        private void ShowMonitoringOptions()
        {
            using (var dialog = new MonitoringOptionsDialog(_settings))
            {
                dialog.TopMost = _settings.AlwaysOnTop;
                if (dialog.ShowDialog() != DialogResult.OK) return;
            }
            _settingsStore.Save(_settings);
            if (UIStrings.Language != _settings.Language)
            {
                UIStrings.SetLanguage(_settings.Language);
                _widgetForm.RefreshLanguage();
                RefreshTrayLanguage();
            }
            _alertTracker.Reset();
            _notifyIcon.Icon = _normalIcon;
            _widgetForm.SetAlertState(new AlertEvaluation(false, false, string.Empty));
            _widgetForm.ApplyMonitoringSettings();
        }

        private void OnTrayMouseClick(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                _widgetForm.ToggleVisibility();
            }
        }

        private void OnTrayMouseDoubleClick(object sender, MouseEventArgs e)
        {
            _widgetForm.MoveToVisibleArea();
        }

        private void OnDataUpdated(MetricSnapshot snapshot)
        {
            _latestGpus = snapshot.Gpus;
            var form = _widgetForm;
            if (_closing || form == null || form.IsDisposed || !form.IsHandleCreated) return;
            if (form.InvokeRequired)
            {
                try { form.BeginInvoke(new Action(() => OnDataUpdated(snapshot))); }
                catch (InvalidOperationException) { }
                return;
            }

            long now = Environment.TickCount64;
            var alert = _alertTracker.Evaluate(snapshot, _settings, now);
            _widgetForm.SetAlertState(alert);
            bool allOk = snapshot.CpuPercent >= 0 && snapshot.MemoryPercent >= 0;
            var desiredIcon = alert.IsHighLoad ? _alertIcon : allOk ? _normalIcon : _disabledIcon;
            if (!ReferenceEquals(_notifyIcon.Icon, desiredIcon)) _notifyIcon.Icon = desiredIcon;
            // 托盘文本只在内容变化时更新（通常是整百分比变化才变），避免每秒无效赋值。
            string trayText = $"tray-manager\nCPU {FormatPercent(snapshot.CpuPercent)} · RAM {FormatPercent(snapshot.MemoryPercent)} · VRAM {GpuDisplay.Summary(snapshot)}";
            if (trayText.Length > 63) trayText = trayText.Substring(0, 62) + "…";
            if (!string.Equals(_notifyIcon.Text, trayText, StringComparison.Ordinal))
                _notifyIcon.Text = trayText;

            if (alert.JustActivated && _settings.AlertPopupEnabled &&
                (_lastPopupAt < 0 || now - _lastPopupAt >= 300000))
            {
                _lastPopupAt = now;
                _notifyIcon.ShowBalloonTip(5000, UIStrings.Get("alert.title"), alert.Message, ToolTipIcon.Warning);
            }
        }

        private static string FormatPercent(float value)
        {
            return float.IsNaN(value) || float.IsInfinity(value) || value < 0
                ? "--" : $"{Math.Round(Math.Min(value, 100)):0}%";
        }

        private void OnExitClick(object sender, EventArgs e)
        {
            if (_closing) return;
            _closing = true;
            var persistPosition = _widgetForm.GetPersistPosition();
            _settings.Left = persistPosition.X;
            _settings.Top = persistPosition.Y;
            if (File.Exists(_settingsStore.SettingsPath)) _settingsStore.Save(_settings);
            _manager.Dispose();

            _monitorService.Stop();
            _monitorService.Dispose();
            _widgetForm.Close();
            _notifyIcon.Visible = false;
            Application.Exit();
        }

        protected override void ExitThreadCore()
        {
            _closing = true;
            if (_monitorService != null)
            {
                _monitorService.OnDataUpdated -= OnDataUpdated;
                _monitorService.Stop();
                _monitorService.Dispose();
            }
            _gpuDialog?.Dispose();
            _showTimer?.Dispose();
            _manager.Dispose();
            _widgetForm?.Dispose();
            _notifyIcon?.ContextMenuStrip?.Dispose();
            _notifyIcon?.Dispose();
            _normalIcon?.Dispose();
            _alertIcon?.Dispose();
            _disabledIcon?.Dispose();
            base.ExitThreadCore();
        }
    }
}
