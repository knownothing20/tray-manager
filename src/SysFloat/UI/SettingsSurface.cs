using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace SysFloat.UI
{
    internal static class SettingsSurface
    {
        public static Color Window => SystemInformation.HighContrast ? SystemColors.Window : Color.FromArgb(32, 38, 49);
        public static Color Panel => SystemInformation.HighContrast ? SystemColors.Window : Color.FromArgb(39, 46, 59);
        public static Color Border => SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(53, 62, 78);
        public static Color Text => SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(241, 244, 249);
        public static Color Muted => SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(166, 176, 193);
        public static Color Accent => SystemInformation.HighContrast ? SystemColors.Highlight : Color.FromArgb(72, 145, 239);
        public static Color Input => SystemInformation.HighContrast ? SystemColors.Window : Color.FromArgb(31, 37, 48);
        public static Color Selection => SystemInformation.HighContrast ? SystemColors.Highlight : Color.FromArgb(49, 72, 105);
        public static Color SelectedText => SystemInformation.HighContrast ? SystemColors.HighlightText : Text;
        public static Color GroupText => SystemInformation.HighContrast ? Text : Color.FromArgb(170, 204, 245);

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
                button.ForeColor = active ? Color.FromArgb(12, 24, 41) : button.Enabled ? Text : Muted;
                button.FlatAppearance.BorderColor = active ? Accent : Border;
                button.FlatAppearance.MouseOverBackColor = active ? Color.FromArgb(107, 169, 250) : Selection;
                button.FlatAppearance.MouseDownBackColor = active ? Color.FromArgb(88, 156, 245) : Input;
            }
            button.EnabledChanged += (_, _) => Refresh();
            Refresh();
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
            BackColor = SettingsSurface.Window;
            ForeColor = SettingsSurface.Text;
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = preferred;
            ShowIcon = false;
            StartPosition = FormStartPosition.Manual;
            // Seed the display before DPI-sensitive controls create their handles.
            var screen = Screen.FromPoint(Cursor.Position).WorkingArea;
            Location = new Point(screen.Left + 16, screen.Top + 16);
            DoubleBuffered = true;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (SystemInformation.HighContrast) return;
            int darkTitleBar = 1;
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

            BackgroundColor = SettingsSurface.Panel;
            BorderStyle = BorderStyle.FixedSingle;
            GridColor = SettingsSurface.Border;
            CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
            ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
            DefaultCellStyle = MakeStyle(SettingsSurface.Panel, SettingsSurface.Text, true);
            ColumnHeadersDefaultCellStyle = MakeStyle(SettingsSurface.Input, SettingsSurface.Muted, true);
            Columns.Add(new DataGridViewTextBoxColumn { HeaderText = name, FillWeight = 77, MinimumWidth = 140,
                SortMode = DataGridViewColumnSortMode.NotSortable });
            Columns.Add(new DataGridViewTextBoxColumn { HeaderText = state, FillWeight = 23, MinimumWidth = 80,
                SortMode = DataGridViewColumnSortMode.NotSortable });
        }

        private static DataGridViewCellStyle MakeStyle(Color background, Color text, bool wrap)
        {
            return new DataGridViewCellStyle
            {
                BackColor = background, ForeColor = text, SelectionBackColor = SettingsSurface.Selection,
                SelectionForeColor = SettingsSurface.SelectedText, WrapMode = wrap ? DataGridViewTriState.True : DataGridViewTriState.False,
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
                Rows[heading].DefaultCellStyle = MakeStyle(SettingsSurface.Input, SettingsSurface.GroupText, true);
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
