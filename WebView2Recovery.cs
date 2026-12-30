using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using static Orbit.Visuals;

namespace Orbit;

// Expose this action only for local WebView2 startup failures. Neither remote
// messages nor incoming calls should open the help dialog automatically.
internal static class WebView2Recovery
{
    internal static Button HelpButton()
    {
        const string caption = "Как исправить";
        var action = Button(Label(caption, 12, Dark, true), WebViewRuntimeSupport.ShowHelp, OrbitPalette.Accent);
        AutomationProperties.SetName(action, caption);
        action.ToolTip = "Проверка WebView2 и восстановление звонков";
        action.VerticalAlignment = VerticalAlignment.Center;
        return action;
    }
}