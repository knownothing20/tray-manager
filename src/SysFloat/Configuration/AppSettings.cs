using System;
using System.Globalization;

namespace SysFloat.Configuration
{
    public enum WidgetLayout
    {
        Horizontal,
        Vertical,
        Expanded,
        Mini
    }

    public enum WidgetOpacity
    {
        Opaque = 100,
        Percent75 = 75,
        Percent50 = 50
    }

    public enum DockEdge
    {
        None = 0,
        Left = 1,
        Right = 2,
        Top = 3,
        Bottom = 4
    }

    public enum ClockTimeZone
    {
        Pacific = 0,
        Beijing = 1,
        Utc = 2,
        Local = 3
    }

    public enum UILanguage
    {
        Chinese = 0,
        English = 1
    }

    public enum AppTheme
    {
        Light,
        Dark
    }

    public class AppSettings
    {
        public WidgetLayout Layout { get; set; } = WidgetLayout.Horizontal;
        public int Left { get; set; } = -1;
        public int Top { get; set; } = -1;
        public bool Visible { get; set; } = true;
        public bool AlwaysOnTop { get; set; } = true;
        public bool Locked { get; set; }
        public bool SnapToEdges { get; set; } = true;
        public bool EdgeAutoHide { get; set; } = true;
        public DockEdge DockedEdge { get; set; } = DockEdge.None;
        public int ScalePercent { get; set; } = 100;
        public WidgetOpacity Opacity { get; set; } = WidgetOpacity.Opaque;
        public ClockTimeZone ClockZone { get; set; } = ClockTimeZone.Pacific;
        public UILanguage Language { get; set; } = DetectDefaultLanguage();
        public AppTheme Theme { get; set; } = AppTheme.Light;

        /// <summary>按系统界面语言自动选择默认语言：中文系统用中文，其余用英文。</summary>
        public static UILanguage DetectDefaultLanguage()
        {
            try
            {
                string twoLetter = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
                return string.Equals(twoLetter, "zh", StringComparison.OrdinalIgnoreCase)
                    ? UILanguage.Chinese : UILanguage.English;
            }
            catch { return UILanguage.English; }
        }

        public bool PowerSavingMode { get; set; } = false;
        public int SamplingIntervalSeconds { get; set; } = 3;
        public bool HighLoadAlertsEnabled { get; set; } = true;
        public int HighLoadThresholdPercent { get; set; } = 90;
        public int HighLoadDurationSeconds { get; set; } = 30;
        public bool AlertPopupEnabled { get; set; } = false;

        public void Normalize()
        {
            if (!Enum.IsDefined(typeof(WidgetLayout), Layout))
                Layout = WidgetLayout.Horizontal;

            if (!Enum.IsDefined(typeof(WidgetOpacity), Opacity))
                Opacity = WidgetOpacity.Opaque;

            if (!Enum.IsDefined(typeof(DockEdge), DockedEdge))
                DockedEdge = DockEdge.None;

            if (!Enum.IsDefined(typeof(ClockTimeZone), ClockZone))
                ClockZone = ClockTimeZone.Pacific;

            if (!Enum.IsDefined(typeof(UILanguage), Language))
                Language = DetectDefaultLanguage();

            if (!Enum.IsDefined(typeof(AppTheme), Theme))
                Theme = AppTheme.Light;

            if (SamplingIntervalSeconds <= 1)
                SamplingIntervalSeconds = 1;
            else if (SamplingIntervalSeconds <= 3)
                SamplingIntervalSeconds = 3;
            else
                SamplingIntervalSeconds = 5;

            HighLoadThresholdPercent = Math.Max(1, Math.Min(100, HighLoadThresholdPercent));
            HighLoadDurationSeconds = Math.Max(1, Math.Min(300, HighLoadDurationSeconds));

            ScalePercent = Math.Max(50, Math.Min(200, ScalePercent));
            ScalePercent = (int)Math.Round(ScalePercent / 5.0) * 5;
        }
    }
}
