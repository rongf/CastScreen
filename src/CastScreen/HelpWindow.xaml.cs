using System.Windows;

namespace CastScreen;

/// <summary>帮助窗口：怎么投屏、各设置项的含义、播放窗口操作、搜不到设备时的排查。</summary>
public partial class HelpWindow : Window
{
    private static HelpWindow? _instance;

    public static void ShowSingle(Window owner)
    {
        if (_instance == null)
        {
            _instance = new HelpWindow { Owner = owner };
            Core.UiScale.Attach(_instance);
            _instance.Closed += (_, _) => _instance = null;
            _instance.Show();
        }
        else
        {
            _instance.Activate();
        }
    }

    private HelpWindow() => InitializeComponent();
}
