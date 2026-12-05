using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using SysFloat.Configuration;

namespace SysFloat.UI
{
    internal static class SettingsSurface
    {
        private static AppTheme theme;
        private static event Action ThemeChanged;

        public static AppTheme Theme
        {
            get => theme;
            set
            {
                if (theme == value) return;
                theme = value;
                ThemeChanged?.Invoke();
            }
        }

        private static Color Pick(int light, int dark) => Color.FromArgb(unchecked((int)0xff000000) | (Theme == AppTheme.Dark ? dark : light));

        public static Color Window => SystemInformation.HighContrast ? SystemColors.Window : Pick(0xf8fafd, 0x202631);
        public static Color Panel => SystemInformation.HighContrast ? SystemColors.Window : Pick(0xffffff, 0x272e3b);
        public static Color Border => SystemInformation.HighContrast ? SystemColors.WindowText : Pick(0xd5dfeb, 0x353e4e);
        public static Color Text => SystemInformation.HighContrast ? SystemColors.WindowText : Pick(0x1d2734, 0xf1f4f9);
        public static Color Muted => SystemInformation.HighContrast ? SystemColors.WindowText : Pick(0x536376, 0xa6b0c1);
        public static Color Accent => SystemInformation.HighContrast ? SystemColors.Highlight : Pick(0x1e5cb0, 0x4891ef);
        public static Color AccentText => SystemInformation.HighContrast ? SystemColors.HighlightText : Pick(0xffffff, 0x0c1829);
        public static Color AccentHover => SystemInformation.HighContrast ? Accent : Pick(0x194e95, 0x6ba9fa);
        public static Color Input => SystemInformation.HighContrast ? SystemColors.Window : Pick(0xf1f5fa, 0x1f2530);
        public static Color Selection => SystemInformation.HighContrast ? SystemColors.Highlight : Pick(0xe1ecfc, 0x314869);
        public static Color SelectedText => SystemInformation.HighContrast ? SystemColors.HighlightText : Text;
        public static Color GroupText => SystemInformation.HighContrast ? Text : Pick(0x194e95, 0xaaccf5);
        public static Color SwitchOff => SystemInformation.HighContrast ? SystemColors.GrayText : Pick(0x687b93, 0x4b5565);

        public static void Bind(Control control, Action apply)
        {
            apply();
            ThemeChanged += apply;
            control.Disposed += (_, _) => ThemeChanged -= apply;
        }

        public static T StyleInput<T>(T control) where T : TextBoxBase
        {
            Bind(control, () => { control.BackColor = Input; control.ForeColor = Text; });
            return control;
        }

        internal static void StyleButton(Button button, bool primary = false)
        {
            if (SystemInformation.HighContrast)
            {
                button.FlatStyle = FlatStyle.System;
                return;
            }
            button.FlatStyle = FlatStyle.Flat;
            button.UseVisualStyleBackColor = false;
            void Refresh()
            {
                bool active = primary && button.Enabled;
                button.BackColor = active ? Accent : Panel;
                button.ForeColor = active ? AccentText : button.Enabled ? Text : Muted;
                button.FlatAppearance.BorderColor = active ? Accent : Border;
                button.FlatAppearance.MouseOverBackColor = active ? AccentHover : Selection;
                button.FlatAppearance.MouseDownBackColor = active ? Accent : Input;
            }
            button.EnabledChanged += (_, _) => Refresh();
            Bind(button, Refresh);
        }
    }

    internal sealed class ManagementDialog : Form
    {
        private readonly Size preferredClient;
        private readonly Size minimumFrame;

        public ManagementDialog(string title, Size preferred, Size minimum)
        {
            preferredClient = preferred;
            minimumFrame = minimum;
            Text = title + " · tray-manager";
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = preferred;
            ShowIcon = false;
            StartPosition = FormStartPosition.Manual;
            // Seed the display before DPI-sensitive controls create their handles.
            var screen = Screen.FromPoint(Cursor.Position).WorkingArea;
            Location = new Point(screen.Left + 16, screen.Top + 16);
            DoubleBuffered = true;
            SettingsSurface.Bind(this, () =>
            {
                BackColor = SettingsSurface.Window;
                ForeColor = SettingsSurface.Text;
                if (IsHandleCreated) ApplyCaption();
            });
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyCaption();
        }

        private void ApplyCaption()
        {
            if (SystemInformation.HighContrast) return;
            int darkTitleBar = SettingsSurface.Theme == AppTheme.Dark ? 1 : 0;
            int captionColor = ColorTranslator.ToWin32(SettingsSurface.Window);
            int textColor = ColorTranslator.ToWin32(SettingsSurface.Text);
            DwmSetWindowAttribute(Handle, 20, ref darkTitleBar, sizeof(int));
            DwmSetWindowAttribute(Handle, 35, ref captionColor, sizeof(int));
            DwmSetWindowAttribute(Handle, 36, ref textColor, sizeof(int));
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            var area = Screen.FromControl(this).WorkingArea;
            int gutter = Math.Max(8, LogicalToDeviceUnits(16));
            MinimumSize = Fit(LogicalToDeviceUnits(minimumFrame), area.Size, gutter);
            Size = Fit(SizeFromClientSize(LogicalToDeviceUnits(preferredClient)), area.Size, gutter);
            Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);
        }

        internal static Size Fit(Size requested, Size work, int gutter)
        {
            return new Size(Math.Min(requested.Width, Math.Max(1, work.Width - 2 * gutter)),
                Math.Min(requested.Height, Math.Max(1, work.Height - 2 * gutter)));
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    }

    internal sealed class ManagementGrid : DataGridView
    {
        private string currentSection;

        public ManagementGrid(string name, string state)
        {
            AccessibleName = name;
            Dock = DockStyle.Fill;
            Margin = Padding.Empty;
            ReadOnly = true;
            MultiSelect = false;
            SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            RowHeadersVisible = false;
            AllowUserToAddRows = false;
            AllowUserToDeleteRows = false;
            AllowUserToResizeRows = false;
            AllowUserToResizeColumns = true;
            EnableHeadersVisualStyles = false;
            AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.DisplayedCellsExceptHeaders;
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            StandardTab = true;
            ShowCellToolTips = true;
            DoubleBuffered = true;

            BorderStyle = BorderStyle.FixedSingle;
            CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
            ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
            Columns.Add(new DataGridViewTextBoxColumn { HeaderText = name, FillWeight = 77, MinimumWidth = 140,
                SortMode = DataGridViewColumnSortMode.NotSortable });
            Columns.Add(new DataGridViewTextBoxColumn { HeaderText = state, FillWeight = 23, MinimumWidth = 80,
                SortMode = DataGridViewColumnSortMode.NotSortable });
            SettingsSurface.Bind(this, ApplyPalette);
        }

        private void ApplyPalette()
        {
            BackgroundColor = SettingsSurface.Panel;
            GridColor = SettingsSurface.Border;
            DefaultCellStyle = MakeStyle(SettingsSurface.Panel, SettingsSurface.Text);
            ColumnHeadersDefaultCellStyle = MakeStyle(SettingsSurface.Input, SettingsSurface.Muted);
            foreach (DataGridViewRow row in Rows)
                if (row.Tag == null) row.DefaultCellStyle = MakeStyle(SettingsSurface.Input, SettingsSurface.GroupText);
        }

        private static DataGridViewCellStyle MakeStyle(Color background, Color text)
        {
            return new DataGridViewCellStyle
            {
                BackColor = background, ForeColor = text, SelectionBackColor = SettingsSurface.Selection,
                SelectionForeColor = SettingsSurface.SelectedText, WrapMode = DataGridViewTriState.True,
                Padding = new Padding(10, 6, 10, 6), Alignment = DataGridViewContentAlignment.MiddleLeft
            };
        }

        public DataGridViewRow Selection => SelectedRows.Count > 0 && SelectedRows[0].Tag != null ? SelectedRows[0] : null;
        public int EntryCount { get; private set; }

        public void ClearEntries()
        {
            Rows.Clear();
            currentSection = null;
            EntryCount = 0;
        }

        public void AddEntry(string section, string name, string state, object value)
        {
            name ??= string.Empty;
            if (currentSection != section)
            {
                currentSection = section;
                int heading = Rows.Add(section, null);
                Rows[heading].DefaultCellStyle = MakeStyle(SettingsSurface.Input, SettingsSurface.GroupText);
            }

            // Very long tooltips have a full, copyable field below the list.
            const int previewLimit = 320;
            var preview = name.Length > previewLimit ? name.Substring(0, previewLimit) + "…" : name;
            var row = Rows[Rows.Add(preview, state)];
            row.Tag = value;
            row.Cells[0].ToolTipText = name;
            row.Cells[1].ToolTipText = state;
            EntryCount++;
        }

        public void SelectEntry(object value)
        {
            foreach (DataGridViewRow row in Rows)
            {
                if (row.Tag == null || !Equals(row.Tag, value)) continue;
                CurrentCell = row.Cells[0];
                row.Selected = true;
                return;
            }
            CurrentCell = null;
            ClearSelection();
        }
    }
}
