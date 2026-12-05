using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace SysFloat.UI
{
    internal sealed class TrayMenuRenderer : ToolStripProfessionalRenderer
    {
        public static readonly Color Surface = Color.FromArgb(252, 253, 255);
        public static readonly Color Text = Color.FromArgb(29, 39, 52);
        public static readonly Color Quiet = Color.FromArgb(83, 99, 118);
        public static readonly Color Line = Color.FromArgb(222, 229, 237);
        public static readonly Color Selection = Color.FromArgb(230, 239, 252);
        public static readonly Color Accent = Color.FromArgb(29, 91, 167);

        public TrayMenuRenderer() { RoundedEdges = false; }

        internal void Style(ToolStripDropDown menu)
        {
            if (SystemInformation.HighContrast)
            {
                menu.RenderMode = ToolStripRenderMode.System;
                return;
            }

            menu.Renderer = this;
            menu.BackColor = Surface;
            menu.ForeColor = Text;
            if (menu is ToolStripDropDownMenu items)
            {
                items.ShowImageMargin = false;
                items.ShowCheckMargin = true;
            }

            void Layout()
            {
                int unit = Math.Max(1, menu.DeviceDpi) / 96;
                float scale = Math.Max(96, menu.DeviceDpi) / 96f;
                int Inset(int size) => (int)Math.Round(size * scale);
                var padding = new Padding(Inset(5), Inset(5), Inset(5), Inset(6));
                if (menu.Padding != padding) menu.Padding = padding;
                foreach (ToolStripItem item in menu.Items)
                {
                    if (item is ToolStripSeparator) continue;
                    item.Margin = new Padding(0, unit, 0, unit);
                    item.Padding = item is ToolStripLabel
                        ? new Padding(Inset(10), Inset(5), Inset(18), Inset(2))
                        : new Padding(Inset(8), Inset(6), Inset(20), Inset(6));
                }
            }

            void Clip()
            {
                if (menu.Width < 20 || menu.Height < 20) return;
                using var path = Round(new Rectangle(0, 0, menu.Width, menu.Height), Scale(menu, 12));
                var previous = menu.Region;
                menu.Region = new Region(path);
                previous?.Dispose();
            }

            menu.Opening += (_, _) => { Layout(); Clip(); };
            menu.SizeChanged += (_, _) => Clip();
            Layout();
        }

        private static int Scale(ToolStrip strip, int value) =>
            (int)Math.Round(value * Math.Max(96, strip?.DeviceDpi ?? 96) / 96f);

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using var brush = new SolidBrush(Surface);
            e.Graphics.FillRectangle(brush, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            var rectangle = new Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            if (rectangle.Width < 20 || rectangle.Height < 20) return;
            using var line = new Pen(Line);
            using var path = Round(rectangle, Scale(e.ToolStrip, 12));
            var previous = e.Graphics.SmoothingMode;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.DrawPath(line, path);
            e.Graphics.SmoothingMode = previous;
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Enabled || !e.Item.Selected) return;
            var bounds = new Rectangle(Point.Empty, e.Item.Size);
            bounds.Inflate(-Scale(e.ToolStrip, 2), 0);
            if (bounds.Width <= 0 || bounds.Height <= 0) return;
            using var path = Round(bounds, Scale(e.ToolStrip, 7));
            using var brush = new SolidBrush(Selection);
            var previous = e.Graphics.SmoothingMode;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.FillPath(brush, path);
            e.Graphics.SmoothingMode = previous;
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item is ToolStripLabel || !e.Item.Enabled ? Quiet : Text;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            var rect = e.ArrowRectangle;
            var center = new Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
            using var pen = new Pen(Quiet, 1.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            int dx = Scale(e.Item.Owner, 2), dy = Scale(e.Item.Owner, 4);
            int direction = e.Direction == ArrowDirection.Left ? -1 : 1;
            var previous = e.Graphics.SmoothingMode;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.DrawLines(pen, new[]
            {
                new Point(center.X - dx * direction, center.Y - dy),
                new Point(center.X + dx * direction, center.Y),
                new Point(center.X - dx * direction, center.Y + dy)
            });
            e.Graphics.SmoothingMode = previous;
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            using var pen = new Pen(Line);
            int inset = Scale(e.ToolStrip, 9);
            int top = e.Item.Height / 2;
            e.Graphics.DrawLine(pen, inset, top, e.Item.Width - inset, top);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            if (e.Item is not ToolStripMenuItem item || !item.Checked) return;
            var r = e.ImageRectangle;
            int x = r.Left + r.Width / 2;
            int y = r.Top + r.Height / 2;
            int size = Scale(e.ToolStrip, 3);
            using var pen = new Pen(Accent, 1.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            e.Graphics.DrawLines(pen, new[] { new Point(x-size, y), new Point(x, y+size), new Point(x+size+2, y-size-1) });
        }

        private static GraphicsPath Round(Rectangle bounds, int radius)
        {
            var path = new GraphicsPath();
            int diameter = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
            path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
            path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
            path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
