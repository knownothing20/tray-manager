using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace SysFloat.Tray
{
    internal static class ShellTrayInventory
    {
        internal enum Area { Visible, Overflow }
        internal sealed record Entry(string Label, Area Location);

        public static List<Entry> Read()
        {
            var result = new List<Entry>();
            var desktop = AutomationElement.RootElement;
            var shellRoots = desktop.FindAll(TreeScope.Children, new OrCondition(
                Class("Shell_TrayWnd"), Class("Shell_SecondaryTrayWnd"),
                Class("TopLevelWindowForOverflowXamlIsland"), Class("NotifyIconOverflowWindow")));
            foreach (AutomationElement root in shellRoots)
            {
                try
                {
                    bool overflow = root.Current.ClassName is "TopLevelWindowForOverflowXamlIsland" or "NotifyIconOverflowWindow";
                    var buttons = root.FindAll(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.AutomationIdProperty, "NotifyItemIcon"));
                    foreach (AutomationElement button in buttons)
                    {
                        string label = button.Current.Name?.Trim();
                        if (!string.IsNullOrEmpty(label) && !button.Current.IsOffscreen)
                            result.Add(new Entry(label, overflow ? Area.Overflow : Area.Visible));
                    }
                }
                catch (ElementNotAvailableException) { }
                catch (COMException) { }
            }
            return result;
        }

        private static PropertyCondition Class(string name) =>
            new PropertyCondition(AutomationElement.ClassNameProperty, name);
    }
}
